using Application.Services;
using Domain.Entities;
using FluentAssertions;
using Infrastructure.Repositories;
using Xunit;

namespace Tests.TillControls
{
    /// <summary>Dashboard daily sales by business day: 04:00 Beirut → next day 04:00.</summary>
    public class BusinessDaySalesTests : IDisposable
    {
        private readonly TillFixture _f = new();
        public void Dispose() => _f.Dispose();

        private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

        private TransactionRecordService Svc() => new(
            repo: new BaseRepository<TransactionRecord>(_f.Db), repoSetting: null!, repoSettingItem: null!,
            repoRoom: null!, repoGame: null!, repoItem: null!, repoTrxItem: null!, repoStatus: null!, userManager: null!,
            repoDiscount: null!, repoSet: null!, loyaltyService: null!, uow: null!, mapper: null!, logger: null!,
            httpContextAccessor: null!, journalService: null!, repoKitchenBar: null!, hubContext: null!,
            repoAuditLog: null!, repoAdminAuditLog: null!, repoRecipeLine: null!, stockService: null!,
            printDispatch: null!, walletService: null!, repoItemAddOn: null!, repoTrxItemAddOn: null!,
            repoEventReg: new BaseRepository<EventRegistration>(_f.Db), repoVariant: null!, repoTrxItemVariant: null!);

        [Fact]
        public async Task Sales_after_midnight_count_on_the_evening_before()
        {
            _f.AddPaidTransaction(1, 99, paidOn: Utc(2026, 11, 25, 1, 30));          // 03:30 Beirut 25th → day 24
            var game = _f.AddPaidTransaction(2, 20, paidOn: Utc(2026, 11, 25, 2));   // 04:00 → day 25
            _f.AddPaidTransaction(3, 30, paidOn: Utc(2026, 11, 25, 22, 30));         // 00:30 on 26th → day 25
            _f.AddPaidTransaction(4, 10, paidOn: Utc(2026, 11, 26, 1, 59));          // 03:59 on 26th → day 25
            _f.AddPaidTransaction(5, 77, paidOn: Utc(2026, 11, 26, 2));              // 04:00 on 26th → day 26
            var t = _f.Db.Set<TransactionRecord>().Find(game.Id)!;
            t.GameId = 1;
            _f.Db.SaveChanges();
            _f.Db.ChangeTracker.Clear();

            var days = await Svc().GetDailySalesByBusinessDayAsync(new DateOnly(2026, 11, 24), new DateOnly(2026, 11, 26), null);

            days.Select(d => (d.Date, d.GamesTotal, d.ItemsTotal, d.GrandTotal)).Should().Equal(
                (Utc(2026, 11, 24, 0), 0m, 99m, 99m),
                (Utc(2026, 11, 25, 0), 20m, 40m, 60m),
                (Utc(2026, 11, 26, 0), 0m, 77m, 77m));
            days.Should().OnlyContain(d => d.Date.Kind == DateTimeKind.Utc);
        }

        [Fact]
        public async Task Single_day_is_zero_filled_and_excludes_neighbours()
        {
            _f.AddPaidTransaction(1, 99, paidOn: Utc(2026, 11, 25, 1, 30)); // belongs to the 24th

            var days = await Svc().GetDailySalesByBusinessDayAsync(new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 25), null);

            days.Should().ContainSingle();
            days[0].GrandTotal.Should().Be(0);
        }
    }
}
