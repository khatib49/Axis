using Application.DTOs;
using Application.IServices;
using AxisAPI.Controllers;
using ClosedXML.Excel;
using Domain.Entities;
using FluentAssertions;
using Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit;

namespace Tests.Accounting
{
    /// <summary>The HTTP side of Entries › Import: upload handling, preview, import and the template.</summary>
    public class ExpenseImportControllerTests : IDisposable
    {
        private readonly ApplicationDbContext _db;
        private readonly ExpenseController _ctl;
        private static readonly DateTime LastMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-1);

        public ExpenseImportControllerTests()
        {
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options);
            ExpenseImportTests.Seed(_db);
            _ctl = new ExpenseController(ExpenseImportTests.NewService(_db));
        }

        public void Dispose() => _db.Dispose();

        private static IFormFile Upload(byte[] bytes, string name = "entries.xlsx") =>
            new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);

        private static byte[] Xlsx(params object?[][] rows)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Entries");
            string[] h = { "Date", "To date", "Category", "Amount", "Paid by", "Comment" };
            for (var i = 0; i < h.Length; i++) ws.Cell(1, i + 1).Value = h[i];
            for (var r = 0; r < rows.Length; r++)
                for (var c = 0; c < rows[r].Length; c++)
                    ws.Cell(r + 2, c + 1).Value = rows[r][c] switch
                    {
                        null => Blank.Value,
                        DateTime d => d,
                        string s => s,
                        int n => n,
                        double n => n,
                        _ => throw new ArgumentException()
                    };
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            return ms.ToArray();
        }

        private static string Message(IActionResult r) =>
            r.Should().BeOfType<BadRequestObjectResult>().Subject.Value!.GetType().GetProperty("message")!
                .GetValue(((BadRequestObjectResult)r).Value)!.ToString()!;

        [Fact]
        public async Task Preview_then_import_a_file()
        {
            var file = Xlsx(
                new object?[] { LastMonth, null, "Employees Salaries", 82, "Cash", "Final salary" },
                new object?[] { LastMonth.ToString("dd/MM/yyyy"), null, "rent", "$1,200.00", "card", "Rent" });

            var preview = (await _ctl.ImportPreview(Upload(file), default)).Should().BeOfType<OkObjectResult>()
                .Subject.Value.Should().BeOfType<ExpenseImportResultDto>().Subject;
            preview.ReadyRows.Should().Be(2);
            preview.ReadyAmount.Should().Be(1282m);
            _db.Set<Expense>().Count().Should().Be(0);

            var done = (await _ctl.Import(Upload(file), true, default)).Should().BeOfType<OkObjectResult>()
                .Subject.Value.Should().BeOfType<ExpenseImportResultDto>().Subject;
            done.Committed.Should().BeTrue(done.Message);
            done.ImportedCount.Should().Be(2);
            _db.Set<Expense>().Count().Should().Be(2);
            _db.JournalEntries.Count().Should().Be(2);

            // Uploading the same file again imports nothing.
            var again = (OkObjectResult)await new ExpenseController(ExpenseImportTests.NewService(_db)).Import(Upload(file), true, default);
            ((ExpenseImportResultDto)again.Value!).Committed.Should().BeFalse();
            _db.Set<Expense>().Count().Should().Be(2);
        }

        [Fact]
        public async Task A_file_with_a_bad_row_imports_nothing()
        {
            var file = Xlsx(
                new object?[] { LastMonth, null, "Rent", 100, null, null },
                new object?[] { LastMonth, null, "Not a category", 10, null, null });

            var r = (OkObjectResult)await _ctl.Import(Upload(file), true, default);

            var dto = (ExpenseImportResultDto)r.Value!;
            dto.Committed.Should().BeFalse();
            dto.ErrorRows.Should().Be(1);
            _db.Set<Expense>().Count().Should().Be(0);
        }

        [Fact]
        public async Task Files_that_cannot_be_read_get_a_clear_message()
        {
            Message(await _ctl.ImportPreview(null, default)).Should().Contain("Choose an Excel file");
            Message(await _ctl.ImportPreview(Upload(new byte[] { 1, 2, 3 }, "old.xls"), default)).Should().Contain(".xlsx");
            Message(await _ctl.ImportPreview(Upload("a,b"u8.ToArray(), "data.csv"), default)).Should().Contain("CSV");
            Message(await _ctl.ImportPreview(Upload("hello"u8.ToArray()), default)).Should().Contain("Excel workbook");

            using var wb = new XLWorkbook();
            wb.AddWorksheet("S").Cell(1, 1).Value = "Name";
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            Message(await _ctl.ImportPreview(Upload(ms.ToArray()), default)).Should().Contain("Date, Category and Amount");
        }

        [Fact]
        public async Task The_template_downloads_as_xlsx_with_the_categories()
        {
            var cats = new Mock<IExpenseCategoryService>();
            cats.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<ExpenseCategoryDto>
            {
                new(2, "Rent", null, 51, "5100", "Rent", false),
                new(1, "Employees Salaries", null, null, null, null, false),
            });

            var file = (await _ctl.ImportTemplate(cats.Object, default)).Should().BeOfType<FileContentResult>().Subject;

            file.FileDownloadName.Should().Be("entries-import-template.xlsx");
            using var wb = new XLWorkbook(new MemoryStream(file.FileContents));
            wb.Worksheet("Categories").Cell(2, 1).GetString().Should().Be("Employees Salaries");
            wb.Worksheet("Categories").Cell(3, 2).GetString().Should().Be("5100 Rent");

            // The template, filled in, goes straight back in.
            var ws = wb.Worksheet("Entries");
            ws.Cell(2, 1).Value = LastMonth;
            ws.Cell(2, 3).Value = "Rent";
            ws.Cell(2, 4).Value = 500;
            using var filled = new MemoryStream();
            wb.SaveAs(filled);
            var r = (ExpenseImportResultDto)((OkObjectResult)await _ctl.Import(Upload(filled.ToArray()), true, default)).Value!;
            r.Committed.Should().BeTrue(r.Message);
            _db.Set<Expense>().Single().PaymentMethod.Should().Be("Cash");
        }
    }
}
