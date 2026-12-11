using Application.DTOs;
using Application.IServices;
using Application.Mapping;
using Application.Services;
using AxisAPI.Utils;
using ClosedXML.Excel;
using Domain.Entities;
using FluentAssertions;
using Infrastructure.Persistence;
using Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Tests.Accounting
{
    /// <summary>
    /// Entries › Import from Excel: the reader finds the columns and copes
    /// with the ways people type dates and amounts; the import checks every
    /// row first, saves nothing while any row is wrong, skips entries already
    /// saved, and books each entry's journal entries like Add entry does.
    /// </summary>
    public class ExpenseImportTests : IDisposable
    {
        private readonly ApplicationDbContext _db;
        private readonly ExpenseService _svc;

        // Last month: always in the past, so its journal entries are posted.
        private static readonly DateTime LastMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-1);

        public ExpenseImportTests()
        {
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);
            Seed(_db);
            _svc = NewService(_db);
        }

        public void Dispose() => _db.Dispose();

        internal static void Seed(ApplicationDbContext db)
        {
            db.AccountTypes.AddRange(
                new AccountType { Id = 1, TypeName = "Asset", NormalBalance = "Debit", DisplayOrder = 1 },
                new AccountType { Id = 3, TypeName = "Equity", NormalBalance = "Credit", DisplayOrder = 3 },
                new AccountType { Id = 5, TypeName = "Expense", NormalBalance = "Debit", DisplayOrder = 5 });
            db.Accounts.AddRange(
                new Account { Id = 10, AccountNumber = "1000", AccountName = "Cash on Hand", AccountTypeId = 1, CurrentBalance = 100_000m },
                new Account { Id = 51, AccountNumber = "5100", AccountName = "Rent", AccountTypeId = 5 },
                new Account { Id = 52, AccountNumber = "5200", AccountName = "Salaries", AccountTypeId = 5 },
                new Account { Id = 59, AccountNumber = "5900", AccountName = "Miscellaneous Expense", AccountTypeId = 5 },
                new Account { Id = 31, AccountNumber = "3150", AccountName = "Omar drawings", AccountTypeId = 3 });
            db.Set<ExpenseCategory>().AddRange(
                new ExpenseCategory { Id = 1, Name = "Employees Salaries", AccountId = 52 },
                new ExpenseCategory { Id = 2, Name = "Rent", AccountId = 51 },
                new ExpenseCategory { Id = 3, Name = "Fnb expenses" },               // no account → 5900
                new ExpenseCategory { Id = 4, Name = "Omar cash out", AccountId = 31 });
            db.SaveChanges();
        }

        internal static ExpenseService NewService(ApplicationDbContext db, IJournalService? journal = null)
        {
            journal ??= new JournalService(
                new BaseRepository<JournalEntry>(db), new BaseRepository<JournalEntryLine>(db), new BaseRepository<Account>(db),
                new BaseRepository<TransactionRecord>(db), new BaseRepository<Expense>(db), new BaseRepository<Category>(db),
                new BaseRepository<EventRegistration>(db), new BaseRepository<OnlineOrder>(db), new UnitOfWork(db),
                new AccountingMapper(), NullLogger<JournalService>.Instance);
            return new ExpenseService(new BaseRepository<Expense>(db), new BaseRepository<ExpenseCategory>(db),
                new UnitOfWork(db), journal, NullLogger<ExpenseService>.Instance);
        }

        internal static ExpenseImportRow Row(int n, DateTime? from, string? category, decimal? amount,
            string? comment = null, DateTime? to = null, string? paidBy = null, params string[] errors)
            => new(n, from, to, category, amount, paidBy, comment, errors);

        private static List<ExpenseImportRow> Parse(XLWorkbook wb)
        {
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            ms.Position = 0;
            return ExpenseExcel.Parse(ms);
        }

        // ── Reading the file ────────────────────────────────────────────────

        [Fact]
        public void The_template_reads_back_with_no_rows_and_lists_the_categories()
        {
            var bytes = ExpenseExcel.BuildTemplate(new[] { ("Rent", (string?)"5100 Rent"), ("Employees Salaries", (string?)null) });

            using var ms = new MemoryStream(bytes);
            ExpenseExcel.Parse(ms).Should().BeEmpty();

            using var wb = new XLWorkbook(new MemoryStream(bytes));
            wb.Worksheet("Entries").Cell(1, 1).GetString().Should().Be("Date");
            wb.Worksheet("Entries").Cell(1, 3).GetString().Should().Be("Category");
            wb.Worksheet("Categories").Cell(2, 1).GetString().Should().Be("Employees Salaries");
            wb.Worksheet("Categories").Cell(3, 1).GetString().Should().Be("Rent");
        }

        [Fact]
        public void A_filled_template_is_read_row_by_row()
        {
            var bytes = ExpenseExcel.BuildTemplate(new[] { ("Rent", (string?)"5100 Rent") });
            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var ws = wb.Worksheet("Entries");
            ws.Cell(2, 1).Value = new DateTime(2026, 10, 18);
            ws.Cell(2, 3).Value = "Employees Salaries";
            ws.Cell(2, 4).Value = 82;
            ws.Cell(2, 5).Value = "Cash";
            ws.Cell(2, 6).Value = "SALARIES AHMAD FINAL SALARY";
            ws.Cell(3, 1).Value = new DateTime(2026, 1, 1);
            ws.Cell(3, 2).Value = new DateTime(2026, 12, 31);
            ws.Cell(3, 3).Value = "Rent";
            ws.Cell(3, 4).Value = 12000.5;

            var rows = Parse(wb);

            rows.Should().HaveCount(2);
            rows[0].Should().BeEquivalentTo(Row(2, new DateTime(2026, 10, 18), "Employees Salaries", 82m, "SALARIES AHMAD FINAL SALARY", paidBy: "Cash"));
            rows[1].Should().BeEquivalentTo(Row(3, new DateTime(2026, 1, 1), "Rent", 12000.50m, to: new DateTime(2026, 12, 31)));
        }

        [Fact]
        public void Columns_are_found_by_name_in_any_order_below_a_title_and_typed_values_are_understood()
        {
            using var wb = new XLWorkbook();
            wb.AddWorksheet("Notes").Cell(1, 1).Value = "nothing here";
            var ws = wb.AddWorksheet("October");
            ws.Cell(1, 1).Value = "Expenses October 2026";
            string[] headers = { "Comment", "Amount ($)", "Category", "Date", "Payment method", "End date" };
            for (var i = 0; i < headers.Length; i++) ws.Cell(3, i + 1).Value = headers[i];

            void Put(int r, string comment, XLCellValue amount, string cat, XLCellValue date, string pm = "", XLCellValue? end = null)
            {
                ws.Cell(r, 1).Value = comment;
                ws.Cell(r, 2).Value = amount;
                ws.Cell(r, 3).Value = cat;
                ws.Cell(r, 4).Value = date;
                ws.Cell(r, 5).Value = pm;
                if (end.HasValue) ws.Cell(r, 6).Value = end.Value;
            }
            Put(4, "real date", 82, "Rent", new DateTime(2026, 10, 18));
            Put(5, "day first", "$1,250.50", "Rent", "18/10/2026", "card");
            Put(6, "month name", "70", "Rent", "Oct 17, 2026");
            Put(7, "serial", 75.255, "Rent", new DateTime(2026, 10, 16).ToOADate());
            // row 8 left blank: skipped
            Put(9, "iso + range", "USD 1250,5", "Rent", "2026-01-01", "", "2026-03-31");
            Put(10, "month first when day > 12", 10, "Rent", "10/25/2026");

            var rows = Parse(wb);

            rows.Select(r => r.RowNumber).Should().Equal(4, 5, 6, 7, 9, 10);
            rows.Should().OnlyContain(r => r.Errors.Count == 0);
            rows.Select(r => r.FromDate).Should().Equal(
                new DateTime(2026, 10, 18), new DateTime(2026, 10, 18), new DateTime(2026, 10, 17),
                new DateTime(2026, 10, 16), new DateTime(2026, 1, 1), new DateTime(2026, 10, 25));
            rows.Select(r => r.Amount).Should().Equal(82m, 1250.50m, 70m, 75.26m, 1250.50m, 10m);
            rows[4].ToDate.Should().Be(new DateTime(2026, 3, 31));
            rows[1].PaymentMethod.Should().Be("card");
            rows[0].Comment.Should().Be("real date");
        }

        [Fact]
        public void Values_that_are_not_dates_or_numbers_are_reported_on_their_row()
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Entries");
            ws.Cell(1, 1).Value = "Date"; ws.Cell(1, 2).Value = "Category"; ws.Cell(1, 3).Value = "Amount";
            ws.Cell(2, 1).Value = "next week"; ws.Cell(2, 2).Value = "Rent"; ws.Cell(2, 3).Value = "abc";

            var row = Parse(wb).Single();

            row.FromDate.Should().BeNull();
            row.Amount.Should().BeNull();
            row.Errors.Should().Contain(e => e.Contains("next week") && e.StartsWith("Date"));
            row.Errors.Should().Contain(e => e.Contains("abc") && e.StartsWith("Amount"));
        }

        [Fact]
        public void A_sheet_without_the_needed_columns_or_a_file_that_is_not_excel_is_refused()
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Sheet1");
            ws.Cell(1, 1).Value = "Name"; ws.Cell(1, 2).Value = "Price";
            ws.Cell(2, 1).Value = "x"; ws.Cell(2, 2).Value = 1;

            FluentActions.Invoking(() => Parse(wb))
                .Should().Throw<ExpenseExcel.ExcelImportException>().WithMessage("*Date, Category and Amount*");

            FluentActions.Invoking(() => ExpenseExcel.Parse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("date,category,amount\n"))))
                .Should().Throw<ExpenseExcel.ExcelImportException>().WithMessage("*Excel workbook*");
        }

        [Theory]
        [InlineData("2026-10-18", 2026, 10, 18)]
        [InlineData("18/10/2026", 2026, 10, 18)]
        [InlineData("1/2/2026", 2026, 2, 1)]       // slashes: day first
        [InlineData("10/25/2026", 2026, 10, 25)]   // …unless the day can't be a month
        [InlineData("18-Oct-2026", 2026, 10, 18)]
        [InlineData("Oct 18, 2026", 2026, 10, 18)]
        [InlineData("18 October 2026", 2026, 10, 18)]
        [InlineData("2026-10-18T00:00:00", 2026, 10, 18)]
        public void Date_text(string text, int y, int m, int d)
        {
            ExpenseExcel.TryParseDateText(text, out var date).Should().BeTrue();
            date.Should().Be(new DateTime(y, m, d));
        }

        [Theory]
        [InlineData("82", 82)]
        [InlineData("$82.00", 82)]
        [InlineData("1,250.50", 1250.50)]
        [InlineData("1 250.5", 1250.5)]
        [InlineData("82,5", 82.5)]
        [InlineData("USD 70", 70)]
        [InlineData("(50)", -50)]
        public void Amount_text(string text, double expected)
        {
            ExpenseExcel.TryParseAmountText(text, out var a).Should().BeTrue();
            a.Should().Be((decimal)expected);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("1.2.3")]
        [InlineData("12,34,5")]
        public void Amount_text_that_is_not_a_number(string text) =>
            ExpenseExcel.TryParseAmountText(text, out _).Should().BeFalse();

        // ── Importing ───────────────────────────────────────────────────────

        [Fact]
        public async Task Preview_checks_every_row_and_saves_nothing()
        {
            var rows = new[]
            {
                Row(2, LastMonth, "employees  SALARIES ", 82m, "Final salary"),
                Row(3, LastMonth.AddDays(1), "Fnb expenses", 75m, paidBy: "card"),
                Row(4, LastMonth, "Unknown cat", 5m),
                Row(5, null, "Rent", null),
            };

            var r = await _svc.ImportAsync(rows, commit: false, skipDuplicates: true, null, default);

            r.Committed.Should().BeFalse();
            r.TotalRows.Should().Be(4);
            r.ReadyRows.Should().Be(2);
            r.ErrorRows.Should().Be(2);
            r.ReadyAmount.Should().Be(157m);
            r.Rows[0].Status.Should().Be("ready");
            r.Rows[0].CategoryId.Should().Be(1);
            r.Rows[0].CategoryName.Should().Be("Employees Salaries");
            r.Rows[0].PaymentMethod.Should().Be("Cash");
            r.Rows[1].PaymentMethod.Should().Be("Card");
            r.Rows[2].Errors.Should().ContainSingle(e => e.Contains("No category named \"Unknown cat\""));
            r.Rows[3].Errors.Should().BeEquivalentTo("Date is missing.", "Amount is missing.");
            _db.Set<Expense>().Count().Should().Be(0);
            _db.JournalEntries.Count().Should().Be(0);
        }

        [Fact]
        public async Task Import_saves_every_row_with_its_journal_entries()
        {
            var rows = new[]
            {
                Row(2, LastMonth, "Employees Salaries", 82m, "Final salary"),
                Row(3, LastMonth.AddDays(2), "Fnb expenses", 75.5m),
                Row(4, LastMonth, "Omar cash out", 100m),
            };

            var r = await _svc.ImportAsync(rows, commit: true, skipDuplicates: true, null, default);

            r.Committed.Should().BeTrue(r.Message);
            r.ImportedCount.Should().Be(3);
            r.Rows.Should().OnlyContain(x => x.Status == "imported" && x.ExpenseId != null);
            r.Message.Should().Be("Imported 3 entries.");

            var saved = _db.Set<Expense>().AsNoTracking().OrderBy(e => e.Id).ToList();
            saved.Should().HaveCount(3);
            saved[0].FromDate.Should().Be(DateTime.SpecifyKind(LastMonth, DateTimeKind.Utc));
            saved[0].ToDate.Should().Be(saved[0].FromDate);
            saved[0].PaymentMethod.Should().Be("Cash");
            saved[0].Comment.Should().Be("Final salary");

            var entries = _db.JournalEntries.AsNoTracking().Include(e => e.Lines).ToList();
            entries.Should().HaveCount(3);
            entries.Should().OnlyContain(e => e.ReferenceType == "Expense" && e.IsPosted);
            var acc = _db.Accounts.AsNoTracking().ToDictionary(a => a.AccountNumber, a => a.CurrentBalance);
            acc["1000"].Should().Be(100_000m - 257.5m);
            acc["5200"].Should().Be(82m);
            acc["5900"].Should().Be(75.5m);
            acc["3150"].Should().Be(100m);
        }

        [Fact]
        public async Task An_entry_spread_over_a_period_gets_one_journal_entry_per_month()
        {
            var from = LastMonth.AddMonths(-2);
            var r = await _svc.ImportAsync(new[] { Row(2, from, "Rent", 3000m, "Rent Q", to: LastMonth.AddMonths(1).AddDays(-1)) },
                commit: true, skipDuplicates: true, null, default);

            r.Committed.Should().BeTrue(r.Message);
            _db.JournalEntries.AsNoTracking().Select(e => e.TotalAmount).ToList()
                .Should().HaveCount(3).And.Subject.Sum().Should().Be(3000m);
        }

        [Fact]
        public async Task Nothing_is_imported_while_any_row_has_an_error()
        {
            var rows = new[]
            {
                Row(2, LastMonth, "Rent", 500m),
                Row(3, LastMonth, "Rent", 0m),
                Row(4, LastMonth.AddDays(5), "Rent", 10m, to: LastMonth),
            };

            var r = await _svc.ImportAsync(rows, commit: true, skipDuplicates: true, null, default);

            r.Committed.Should().BeFalse();
            r.ImportedCount.Should().Be(0);
            r.ErrorRows.Should().Be(2);
            r.Message.Should().Contain("2 rows have errors").And.Contain("Nothing was imported");
            r.Rows[1].Errors.Should().Contain("Amount must be more than 0.");
            r.Rows[2].Errors.Should().ContainSingle(e => e.Contains("is before the date"));
            _db.Set<Expense>().Count().Should().Be(0);
        }

        [Fact]
        public async Task Entries_already_saved_are_skipped_unless_asked_to_import_them()
        {
            await _svc.CreateAsync(new ExpenseCreateDto(1, 82m, "Cash", "Final salary", LastMonth, LastMonth), null, default);
            var rows = new[]
            {
                Row(2, LastMonth, "Employees Salaries", 82m, " final  SALARY "),   // same entry
                Row(3, LastMonth, "Employees Salaries", 82m, "Another person"),
                Row(4, LastMonth, "Employees Salaries", 82m, "Another person"),  // repeated in the file: imported, with a warning
            };

            var preview = await _svc.ImportAsync(rows, commit: false, skipDuplicates: true, null, default);
            preview.DuplicateRows.Should().Be(1);
            preview.ReadyRows.Should().Be(2);
            preview.Rows[0].Status.Should().Be("duplicate");
            preview.Rows[0].Warnings.Should().ContainSingle(w => w.Contains("Already saved as entry #"));
            preview.Rows[2].Warnings.Should().ContainSingle(w => w == "Same as row 3 in this file.");

            var r = await _svc.ImportAsync(rows, commit: true, skipDuplicates: true, null, default);
            r.Committed.Should().BeTrue(r.Message);
            r.ImportedCount.Should().Be(2);
            r.Rows[0].Status.Should().Be("skipped");
            r.Message.Should().Be("Imported 2 entries, skipped 1 already saved.");
            _db.Set<Expense>().Count().Should().Be(3);

            // Importing the same file again: everything is already there.
            var again = await NewService(_db).ImportAsync(rows, commit: true, skipDuplicates: true, null, default);
            again.Committed.Should().BeFalse();
            again.Message.Should().Contain("already saved");
            _db.Set<Expense>().Count().Should().Be(3);

            // …unless duplicates are wanted.
            var forced = await NewService(_db).ImportAsync(rows.Take(1).ToList(), commit: true, skipDuplicates: false, null, default);
            forced.Committed.Should().BeTrue(forced.Message);
            _db.Set<Expense>().Count().Should().Be(4);
        }

        [Fact]
        public async Task An_empty_file_imports_nothing()
        {
            var r = await _svc.ImportAsync(Array.Empty<ExpenseImportRow>(), commit: true, skipDuplicates: true, null, default);
            r.Committed.Should().BeFalse();
            r.Message.Should().Be("The file has no entries.");
        }

        [Fact]
        public async Task Errors_from_reading_the_file_stop_the_import()
        {
            var r = await _svc.ImportAsync(new[] { Row(2, null, "Rent", 5m, errors: "Date \"next week\" isn't a date. Use a real Excel date or YYYY-MM-DD.") },
                commit: true, skipDuplicates: true, null, default);

            r.Committed.Should().BeFalse();
            r.Rows[0].Errors.Should().ContainSingle(); // no extra "Date is missing."
            _db.Set<Expense>().Count().Should().Be(0);
        }

        [Fact]
        public async Task Too_many_rows_are_refused()
        {
            var rows = Enumerable.Range(2, ExpenseService.MaxImportRows + 1).Select(n => Row(n, LastMonth, "Rent", 1m)).ToList();
            await FluentActions.Awaiting(() => _svc.ImportAsync(rows, false, true, null, default))
                .Should().ThrowAsync<ArgumentException>();
        }
    }

    /// <summary>
    /// The all-or-nothing promise needs a real database transaction, which the
    /// in-memory provider ignores. These run against a scratch PostgreSQL
    /// database when AXIS_TEST_PG holds a server connection string
    /// (e.g. "Host=localhost;Username=postgres"); otherwise they do nothing.
    /// </summary>
    public class ExpenseImportPostgresTests
    {
        private static readonly DateTime LastMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-1);

        private static async Task WithScratchDb(Func<Func<ApplicationDbContext>, Task> test)
        {
            var server = Environment.GetEnvironmentVariable("AXIS_TEST_PG");
            if (string.IsNullOrWhiteSpace(server)) return;

            var dbName = "axis_import_test_" + Guid.NewGuid().ToString("N")[..10];
            ApplicationDbContext New() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql($"{server};Database={dbName}").Options);
            await using (var db = New())
            {
                await db.Database.EnsureCreatedAsync();
                ExpenseImportTests.Seed(db);
            }
            try { await test(New); }
            finally
            {
                await using var db = New();
                await db.Database.EnsureDeletedAsync();
            }
        }

        [Fact]
        public Task Import_is_saved_with_journals_and_balances_on_postgres() => WithScratchDb(async newDb =>
        {
            await using (var db = newDb())
            {
                var r = await ExpenseImportTests.NewService(db).ImportAsync(new[]
                {
                    ExpenseImportTests.Row(2, LastMonth, "Employees Salaries", 82m, "Final salary"),
                    ExpenseImportTests.Row(3, LastMonth.AddMonths(-1), "Rent", 600m, "Rent", to: LastMonth.AddMonths(1).AddDays(-1)),
                }, commit: true, skipDuplicates: true, null, default);
                r.Committed.Should().BeTrue(r.Message);
            }

            await using var check = newDb();
            check.Set<Expense>().Count().Should().Be(2);
            check.JournalEntries.Count().Should().Be(3);
            check.JournalEntryLines.Sum(l => l.DebitAmount).Should().Be(682m);
            check.Accounts.Single(a => a.AccountNumber == "1000").CurrentBalance.Should().Be(100_000m - 682m);
        });

        [Fact]
        public Task A_failure_part_way_through_leaves_nothing_saved_on_postgres() => WithScratchDb(async newDb =>
        {
            await using (var db = newDb())
            {
                // Journal booking works for the first two entries, then fails.
                var calls = 0;
                var journal = new Mock<IJournalService>();
                var realJournal = new JournalService(
                    new BaseRepository<JournalEntry>(db), new BaseRepository<JournalEntryLine>(db), new BaseRepository<Account>(db),
                    new BaseRepository<TransactionRecord>(db), new BaseRepository<Expense>(db), new BaseRepository<Category>(db),
                    new BaseRepository<EventRegistration>(db), new BaseRepository<OnlineOrder>(db), new UnitOfWork(db),
                    new AccountingMapper(), NullLogger<JournalService>.Instance);
                journal.Setup(j => j.CreateJournalEntryFromExpenseAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns((int id, CancellationToken ct) => ++calls < 3
                        ? realJournal.CreateJournalEntryFromExpenseAsync(id, ct)
                        : Task.FromResult(new BaseResponse<JournalEntryOneDto>(false, "Cash account (1000) not found", null)));

                var r = await ExpenseImportTests.NewService(db, journal.Object).ImportAsync(new[]
                {
                    ExpenseImportTests.Row(2, LastMonth, "Rent", 10m),
                    ExpenseImportTests.Row(3, LastMonth, "Rent", 20m),
                    ExpenseImportTests.Row(4, LastMonth, "Rent", 30m),
                }, commit: true, skipDuplicates: true, null, default);

                r.Committed.Should().BeFalse();
                r.Message.Should().Be("Row 4: Cash account (1000) not found. Nothing was imported.");
                r.Rows.Should().OnlyContain(x => x.ExpenseId == null);
            }

            await using var check = newDb();
            check.Set<Expense>().Count().Should().Be(0);
            check.JournalEntries.Count().Should().Be(0);
            check.Accounts.Single(a => a.AccountNumber == "1000").CurrentBalance.Should().Be(100_000m);
            check.Accounts.Single(a => a.AccountNumber == "5100").CurrentBalance.Should().Be(0m);
        });
    }
}
