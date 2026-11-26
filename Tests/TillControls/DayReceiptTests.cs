using Application.Services.TillControls;
using Domain.Entities;
using FluentAssertions;
using Xunit;

namespace Tests.TillControls
{
    /// <summary>The cashier's day runs 04:00 → 04:00 Beirut (UTC+2 in winter, UTC+3 in summer).</summary>
    public class DayReceiptTests : IDisposable
    {
        private readonly TillFixture _f = new();
        public void Dispose() => _f.Dispose();

        private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

        [Fact]
        public void Window_is_4am_to_4am_Beirut_in_winter_and_summer()
        {
            DayReceiptService.WindowUtc(new DateOnly(2026, 11, 25))
                .Should().Be((Utc(2026, 11, 25, 2), Utc(2026, 11, 26, 2)));
            DayReceiptService.WindowUtc(new DateOnly(2026, 7, 10))
                .Should().Be((Utc(2026, 7, 10, 1), Utc(2026, 7, 11, 1)));
        }

        [Fact]
        public void Before_4am_Beirut_is_still_the_previous_business_day()
        {
            // 01:59 UTC = 03:59 Beirut on the 26th → still the 25th's day
            DayReceiptService.CurrentBusinessDate(Utc(2026, 11, 26, 1, 59)).Should().Be(new DateOnly(2026, 11, 25));
            // 02:00 UTC = 04:00 Beirut → the 26th starts
            DayReceiptService.CurrentBusinessDate(Utc(2026, 11, 26, 2)).Should().Be(new DateOnly(2026, 11, 26));
        }

        [Fact]
        public async Task Receipt_counts_the_4am_window_and_splits_cash_wallet_online()
        {
            _f.AddPaidTransaction(1, 99, paidOn: Utc(2026, 11, 25, 1, 30));          // 03:30 Beirut → day before
            var game = _f.AddPaidTransaction(2, 20, paidOn: Utc(2026, 11, 25, 2));   // exactly 04:00 → counts
            _f.AddPaidTransaction(3, 30, paidOn: Utc(2026, 11, 25, 22, 30));         // 00:30 after midnight → same day
            _f.AddPaidTransaction(4, 10, "other@axislb.com", Utc(2026, 11, 26, 1, 59)); // 03:59 → same day
            _f.AddPaidTransaction(5, 77, paidOn: Utc(2026, 11, 26, 2));              // 04:00 next day → next day

            var t2 = _f.Db.Set<TransactionRecord>().Find(game.Id)!;
            t2.GameId = 1; t2.WalletPaidAmount = 5;
            _f.Db.Add(new OnlinePayment
            {
                Code = "OP1", Provider = "MontyPay", Purpose = "Invoice", ReferenceType = "TransactionRecord", ReferenceId = 3,
                Amount = 30, Description = "Invoice #3", Status = "Paid",
            });
            _f.Db.Add(new CashierShift
            {
                Id = 1, RegisterName = "Main", UserId = 1, UserName = "cashier@axislb.com", OpenedOn = Utc(2026, 11, 25, 3),
                Movements =
                {
                    new CashMovement { Type = CashMovementTypes.PayIn, Amount = 15, Reason = "float top-up", CreatedBy = "c", CreatedOn = Utc(2026, 11, 25, 12) },
                    new CashMovement { Type = CashMovementTypes.PayOut, Amount = 4, Reason = "ice", CreatedBy = "c", CreatedOn = Utc(2026, 11, 25, 13) },
                    new CashMovement { Type = CashMovementTypes.PayIn, Amount = 500, Reason = "other day", CreatedBy = "c", CreatedOn = Utc(2026, 11, 24, 12) },
                },
            });
            _f.Db.SaveChanges();
            _f.Db.ChangeTracker.Clear();

            var r = await new DayReceiptService(_f.Db, _f.User).BuildAsync(new DateOnly(2026, 11, 25));

            r.BusinessDate.Should().Be("2026-11-25");
            r.TransactionCount.Should().Be(3);
            r.SalesTotal.Should().Be(60);
            (r.GamingCount, r.GamingTotal).Should().Be((1, 20m));
            (r.ItemsCount, r.ItemsTotal).Should().Be((2, 40m));
            r.WalletPaid.Should().Be(5);
            r.PaidOnline.Should().Be(30);
            r.CashSales.Should().Be(25);
            (r.PayInTotal, r.PayOutTotal).Should().Be((15m, 4m));
            r.ExpectedCash.Should().Be(36);
            r.IsComplete.Should().BeTrue();
            r.ByCashier.Should().BeEquivalentTo(new[]
            {
                new Application.DTOs.DayReceiptCashierDto("cashier@axislb.com", 2, 50, 15),
                new Application.DTOs.DayReceiptCashierDto("other@axislb.com", 1, 10, 10),
            });
        }
    }
}
