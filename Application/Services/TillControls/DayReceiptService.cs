using Application.Common;
using Application.DTOs;
using Application.IServices;
using Application.Services.Bi;
using Domain.Entities;
using Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Application.Services.TillControls
{
    /// <summary>
    /// Business-day receipt for counting the drawer. The lounge's day runs from
    /// 04:00 to 04:00 Beirut time, so a sale at 01:30 belongs to the evening
    /// before. Sales are paid transactions (status 6) by the time they were paid,
    /// scoped to the caller's branch like the owner reports. Cash = what wasn't
    /// paid from a wallet or online (MontyPay invoice link / Whish).
    /// </summary>
    public class DayReceiptService : IDayReceiptService
    {
        public const int DayStartHour = 4;

        private readonly ApplicationDbContext _db;
        private readonly ICurrentUserAccessor _user;

        public DayReceiptService(ApplicationDbContext db, ICurrentUserAccessor user)
        {
            _db = db;
            _user = user;
        }

        /// <summary>The business day running at <paramref name="utcNow"/> (before 04:00 Beirut = yesterday).</summary>
        public static DateOnly CurrentBusinessDate(DateTime utcNow)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), BusinessDate.Zone);
            var d = DateOnly.FromDateTime(local);
            return local.Hour < DayStartHour ? d.AddDays(-1) : d;
        }

        /// <summary>[from, to) in UTC: 04:00 Beirut on <paramref name="day"/> → 04:00 the next day (DST-safe).</summary>
        public static (DateTime From, DateTime To) WindowUtc(DateOnly day)
        {
            DateTime At(DateOnly d) => TimeZoneInfo.ConvertTimeToUtc(
                d.ToDateTime(new TimeOnly(DayStartHour, 0), DateTimeKind.Unspecified), BusinessDate.Zone);
            return (At(day), At(day.AddDays(1)));
        }

        public async Task<DayReceiptDto> BuildAsync(DateOnly? businessDate, CancellationToken ct = default)
        {
            var now = DateTime.UtcNow;
            var day = businessDate ?? CurrentBusinessDate(now);
            var (from, to) = WindowUtc(day);
            var scope = await BranchScopedSales.ResolveAsync(_db, _user.BranchId, ct);

            var sales = await BranchScopedSales.Paid(_db, from, to, scope)
                .Select(t => new { t.Id, t.TotalPrice, t.WalletPaidAmount, IsGame = t.GameId != null, t.CreatedBy })
                .ToListAsync(ct);
            var ids = sales.Select(s => s.Id).ToList();

            // Online money per transaction: paid MontyPay invoice links + paid Whish requests.
            var online = new Dictionary<int, decimal>();
            if (ids.Count > 0)
            {
                var links = await _db.Set<OnlinePayment>().AsNoTracking()
                    .Where(p => p.Status == "Paid" && p.ReferenceType == "TransactionRecord"
                             && p.ReferenceId != null && ids.Contains(p.ReferenceId.Value))
                    .Select(p => new { Id = p.ReferenceId!.Value, p.Amount }).ToListAsync(ct);
                var whish = await _db.Set<WhishRequest>().AsNoTracking()
                    .Where(w => w.Status == WhishRequestStatuses.Paid && ids.Contains(w.TransactionId))
                    .Select(w => new { Id = w.TransactionId, w.Amount }).ToListAsync(ct);
                foreach (var p in links.Concat(whish))
                    online[p.Id] = online.GetValueOrDefault(p.Id) + p.Amount;
            }

            var rows = sales.Select(s =>
            {
                var wallet = Math.Clamp(s.WalletPaidAmount, 0m, s.TotalPrice);
                var onl = Math.Clamp(online.GetValueOrDefault(s.Id), 0m, s.TotalPrice - wallet);
                return new { s.TotalPrice, s.IsGame, s.CreatedBy, Wallet = wallet, Online = onl, Cash = s.TotalPrice - wallet - onl };
            }).ToList();

            // Pay-ins / pay-outs recorded on shifts of this branch during the window.
            var movQ = _db.Set<CashMovement>().AsNoTracking().Where(m => m.CreatedOn >= from && m.CreatedOn < to);
            if (scope is not null)
                movQ = scope.IncludesLegacy
                    ? movQ.Where(m => m.Shift.BranchId == scope.BranchId || m.Shift.BranchId == null)
                    : movQ.Where(m => m.Shift.BranchId == scope.BranchId);
            var movements = await movQ.Select(m => new { m.Type, m.Amount }).ToListAsync(ct);
            var payIns = movements.Where(m => m.Type == CashMovementTypes.PayIn).ToList();
            var payOuts = movements.Where(m => m.Type == CashMovementTypes.PayOut).ToList();

            var tenderQ = _db.Set<PaymentTender>().AsNoTracking().Where(t => t.CreatedOn >= from && t.CreatedOn < to);
            var voidQ = _db.Set<VoidRequest>().AsNoTracking().Where(v => v.RequestedOn >= from && v.RequestedOn < to);
            if (scope is not null)
            {
                tenderQ = scope.IncludesLegacy ? tenderQ.Where(t => t.BranchId == scope.BranchId || t.BranchId == null) : tenderQ.Where(t => t.BranchId == scope.BranchId);
                voidQ = scope.IncludesLegacy ? voidQ.Where(v => v.BranchId == scope.BranchId || v.BranchId == null) : voidQ.Where(v => v.BranchId == scope.BranchId);
            }
            var tenders = await tenderQ.Select(t => new { t.CurrencyCode, t.AmountInCurrency, t.AmountInBase }).ToListAsync(ct);
            var voids = await voidQ.Where(v => v.Status == VoidRequestStatuses.Approved)
                .Select(v => new { v.Type, v.Amount }).ToListAsync(ct);
            var voidsOk = voids.Where(v => v.Type == VoidRequestTypes.Void).ToList();
            var refundsOk = voids.Where(v => v.Type == VoidRequestTypes.Refund).ToList();

            var cashSales = rows.Sum(r => r.Cash);
            var payInTotal = payIns.Sum(m => m.Amount);
            var payOutTotal = payOuts.Sum(m => m.Amount);

            return new DayReceiptDto(
                day.ToString("yyyy-MM-dd"), from, to, now, now >= to, scope?.Name,
                rows.Count, rows.Sum(r => r.TotalPrice),
                rows.Count(r => r.IsGame), rows.Where(r => r.IsGame).Sum(r => r.TotalPrice),
                rows.Count(r => !r.IsGame), rows.Where(r => !r.IsGame).Sum(r => r.TotalPrice),
                rows.Sum(r => r.Wallet), rows.Sum(r => r.Online), cashSales,
                payIns.Count, payInTotal, payOuts.Count, payOutTotal,
                cashSales + payInTotal - payOutTotal,
                tenders.GroupBy(t => t.CurrencyCode)
                    .Select(g => new ShiftCurrencyTotalDto(g.Key, g.Sum(x => x.AmountInCurrency), g.Sum(x => x.AmountInBase), g.Count()))
                    .OrderBy(x => x.CurrencyCode).ToList(),
                rows.GroupBy(r => string.IsNullOrWhiteSpace(r.CreatedBy) ? "—" : r.CreatedBy)
                    .Select(g => new DayReceiptCashierDto(g.Key, g.Count(), g.Sum(r => r.TotalPrice), g.Sum(r => r.Cash)))
                    .OrderByDescending(c => c.Sales).ToList(),
                voidsOk.Count, voidsOk.Sum(v => v.Amount ?? 0m),
                refundsOk.Count, refundsOk.Sum(v => v.Amount ?? 0m));
        }
    }
}
