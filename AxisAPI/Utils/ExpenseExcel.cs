using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Application.DTOs;
using ClosedXML.Excel;

namespace AxisAPI.Utils
{
    /// <summary>
    /// Reads Entries (expenses) from an .xlsx file and builds the import
    /// template. Columns are found by their header text, in any order, so a
    /// sheet exported from elsewhere works as long as it has a Date, Category
    /// and Amount column. Dates may be real Excel dates or text such as
    /// 2026-10-18, 18/10/2026 or "Oct 18, 2026" (slashes are read day first).
    /// </summary>
    public static class ExpenseExcel
    {
        public sealed class ExcelImportException : Exception
        {
            public ExcelImportException(string message) : base(message) { }
        }

        private enum Field { From, To, Category, Amount, PaidBy, Comment }

        // Header text → field, compared after lower-casing and dropping everything
        // but letters and digits ("Amount ($)" → "amount", "Paid by" → "paidby").
        private static readonly Dictionary<string, Field> HeaderAliases = new()
        {
            ["date"] = Field.From, ["fromdate"] = Field.From, ["from"] = Field.From, ["startdate"] = Field.From,
            ["start"] = Field.From, ["day"] = Field.From, ["entrydate"] = Field.From, ["التاريخ"] = Field.From,
            ["todate"] = Field.To, ["to"] = Field.To, ["enddate"] = Field.To, ["end"] = Field.To, ["until"] = Field.To,
            ["category"] = Field.Category, ["categoryname"] = Field.Category, ["الفئة"] = Field.Category, ["الصنف"] = Field.Category,
            ["amount"] = Field.Amount, ["amountusd"] = Field.Amount, ["total"] = Field.Amount, ["value"] = Field.Amount,
            ["cost"] = Field.Amount, ["المبلغ"] = Field.Amount,
            ["paidby"] = Field.PaidBy, ["paymentmethod"] = Field.PaidBy, ["payment"] = Field.PaidBy,
            ["method"] = Field.PaidBy, ["paidwith"] = Field.PaidBy,
            ["comment"] = Field.Comment, ["comments"] = Field.Comment, ["description"] = Field.Comment,
            ["notes"] = Field.Comment, ["note"] = Field.Comment, ["details"] = Field.Comment, ["memo"] = Field.Comment,
            ["ملاحظات"] = Field.Comment,
        };

        private static readonly string[] TextDateFormats =
        {
            "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyy.MM.dd",
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffZ",
            "d/M/yyyy", "dd/MM/yyyy", "d-M-yyyy", "dd-MM-yyyy", "d.M.yyyy", "dd.MM.yyyy", "d/M/yy", "dd/MM/yy",
            "d/M/yyyy H:mm", "d/M/yyyy H:mm:ss",
            "MMM d, yyyy", "MMMM d, yyyy", "MMM d yyyy", "MMMM d yyyy", "MMM dd, yyyy",
            "d MMM yyyy", "d MMMM yyyy", "dd MMM yyyy", "d-MMM-yyyy", "dd-MMM-yyyy", "d-MMM-yy", "dd-MMM-yy",
            "ddd, MMM d, yyyy", "dddd, MMMM d, yyyy",
        };

        private static readonly string[] MonthFirstFormats = { "M/d/yyyy", "MM/dd/yyyy", "M/d/yy", "M-d-yyyy" };

        private static string NormHeader(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s.ToLowerInvariant())
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            return sb.ToString();
        }

        public static List<ExpenseImportRow> Parse(Stream stream)
        {
            XLWorkbook wb;
            try
            {
                wb = new XLWorkbook(stream);
            }
            catch (Exception)
            {
                throw new ExcelImportException(
                    "This file can't be read as an Excel workbook. Save it as \"Excel Workbook (.xlsx)\" and upload it again.");
            }

            using (wb)
            {
                // The template's sheet first, then the rest in order.
                var sheets = wb.Worksheets
                    .OrderBy(ws => string.Equals(ws.Name.Trim(), "Entries", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(ws => ws.Position)
                    .ToList();

                foreach (var ws in sheets)
                {
                    var found = FindHeader(ws);
                    if (found is null) continue;
                    return ReadRows(ws, found.Value.HeaderRow, found.Value.Columns);
                }
            }

            throw new ExcelImportException(
                "Couldn't find the header row. The sheet needs columns named Date, Category and Amount " +
                "(To date, Paid by and Comment are optional). Download the template to see the layout.");
        }

        private static (int HeaderRow, Dictionary<Field, int> Columns)? FindHeader(IXLWorksheet ws)
        {
            var used = ws.RangeUsed();
            if (used is null) return null;
            var firstRow = used.FirstRow().RowNumber();
            var lastRow = Math.Min(used.LastRow().RowNumber(), firstRow + 19);
            var lastCol = used.LastColumn().ColumnNumber();

            for (var r = firstRow; r <= lastRow; r++)
            {
                var cols = new Dictionary<Field, int>();
                for (var c = 1; c <= lastCol; c++)
                {
                    var text = SafeText(ws.Cell(r, c));
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (HeaderAliases.TryGetValue(NormHeader(text), out var f))
                        cols.TryAdd(f, c);
                }
                if (cols.ContainsKey(Field.From) && cols.ContainsKey(Field.Category) && cols.ContainsKey(Field.Amount))
                    return (r, cols);
            }
            return null;
        }

        private static List<ExpenseImportRow> ReadRows(IXLWorksheet ws, int headerRow, Dictionary<Field, int> cols)
        {
            var rows = new List<ExpenseImportRow>();
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? headerRow;

            for (var r = headerRow + 1; r <= lastRow; r++)
            {
                IXLCell? Cell(Field f) => cols.TryGetValue(f, out var c) ? ws.Cell(r, c) : null;

                var cells = cols.Values.Select(c => ws.Cell(r, c)).ToList();
                if (cells.All(c => string.IsNullOrWhiteSpace(SafeText(c)))) continue; // blank row

                var errors = new List<string>();
                var from = ReadDate(Cell(Field.From), "Date", errors);
                var to = ReadDate(Cell(Field.To), "To date", errors);
                var amount = ReadAmount(Cell(Field.Amount), errors);
                var category = NullIfBlank(SafeText(Cell(Field.Category)));
                var paidBy = NullIfBlank(SafeText(Cell(Field.PaidBy)));
                var comment = NullIfBlank(SafeText(Cell(Field.Comment)));

                rows.Add(new ExpenseImportRow(r, from, to, category, amount, paidBy, comment, errors));
            }
            return rows;
        }

        private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        private static XLCellValue SafeValue(IXLCell cell)
        {
            try { return cell.Value; }
            catch { return cell.CachedValue; }
        }

        private static string SafeText(IXLCell? cell)
        {
            if (cell is null) return "";
            var v = SafeValue(cell);
            if (v.IsBlank || v.IsError) return "";
            if (v.IsText) return v.GetText();
            try { return cell.GetFormattedString(); }
            catch { return v.ToString(CultureInfo.InvariantCulture); }
        }

        private static DateTime? ReadDate(IXLCell? cell, string label, List<string> errors)
        {
            if (cell is null) return null;
            var v = SafeValue(cell);
            if (v.IsBlank) return null;
            if (v.IsError) { errors.Add($"{label} cell has an Excel error ({v.GetError()})."); return null; }
            if (v.IsDateTime) return v.GetDateTime().Date;
            if (v.IsNumber)
            {
                var n = v.GetNumber();
                // An Excel date serial (1 = 1900-01-01) stored without date formatting.
                if (n >= 1 && n < 2958466) return DateTime.FromOADate(Math.Floor(n)).Date;
                errors.Add($"{label} \"{n}\" isn't a date.");
                return null;
            }

            var text = (v.IsText ? v.GetText() : cell.GetFormattedString()).Trim();
            if (text.Length == 0) return null;
            if (TryParseDateText(text, out var d)) return d;
            errors.Add($"{label} \"{text}\" isn't a date. Use a real Excel date or YYYY-MM-DD.");
            return null;
        }

        public static bool TryParseDateText(string text, out DateTime date)
        {
            text = Regex.Replace(text.Trim(), @"\s+", " ");
            if (DateTime.TryParseExact(text, TextDateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out date)
                || DateTime.TryParseExact(text, MonthFirstFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out date))
            {
                date = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
                return true;
            }
            date = default;
            return false;
        }

        private static decimal? ReadAmount(IXLCell? cell, List<string> errors)
        {
            if (cell is null) return null;
            var v = SafeValue(cell);
            if (v.IsBlank) return null;
            if (v.IsError) { errors.Add($"Amount cell has an Excel error ({v.GetError()})."); return null; }
            if (v.IsNumber)
            {
                var n = v.GetNumber();
                if (double.IsNaN(n) || double.IsInfinity(n) || Math.Abs(n) > 1_000_000_000d)
                {
                    errors.Add($"Amount \"{n}\" isn't a valid amount.");
                    return null;
                }
                return Math.Round((decimal)n, 2, MidpointRounding.AwayFromZero);
            }
            var text = (v.IsText ? v.GetText() : cell.GetFormattedString()).Trim();
            if (text.Length == 0) return null;
            if (TryParseAmountText(text, out var a)) return a;
            errors.Add($"Amount \"{text}\" isn't a number.");
            return null;
        }

        public static bool TryParseAmountText(string text, out decimal amount)
        {
            amount = 0;
            var s = text.Trim();
            var negative = false;
            if (s.StartsWith('(') && s.EndsWith(')')) { negative = true; s = s[1..^1]; }
            s = Regex.Replace(s, @"(?i)\bUS\$|\bUSD\b|\$| |\s", "");
            if (s.StartsWith('-')) { negative = !negative; s = s[1..]; }
            if (s.Length == 0) return false;

            if (Regex.IsMatch(s, @"^\d{1,3}(,\d{3})+(\.\d+)?$")) s = s.Replace(",", "");   // 1,250.50
            else if (Regex.IsMatch(s, @"^\d+,\d{1,2}$")) s = s.Replace(',', '.');          // 82,50
            if (!Regex.IsMatch(s, @"^\d+(\.\d+)?$")) return false;
            if (!decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)) return false;
            amount = Math.Round(negative ? -d : d, 2, MidpointRounding.AwayFromZero);
            return true;
        }

        // ── Template ────────────────────────────────────────────────────────

        public static byte[] BuildTemplate(IEnumerable<(string Name, string? Account)> categories)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Entries");
            var cats = wb.AddWorksheet("Categories");
            var help = wb.AddWorksheet("How to");

            string[] headers = { "Date", "To date", "Category", "Amount", "Paid by", "Comment" };
            for (var i = 0; i < headers.Length; i++)
            {
                var c = ws.Cell(1, i + 1);
                c.Value = headers[i];
                c.Style.Font.Bold = true;
                c.Style.Font.FontColor = XLColor.White;
                c.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E79");
            }
            const int lastDataRow = 5001;
            ws.Range(2, 1, lastDataRow, 2).Style.DateFormat.Format = "yyyy-mm-dd";
            ws.Range(2, 4, lastDataRow, 4).Style.NumberFormat.Format = "#,##0.00";
            ws.Column(1).Width = 14;
            ws.Column(2).Width = 14;
            ws.Column(3).Width = 32;
            ws.Column(4).Width = 14;
            ws.Column(5).Width = 16;
            ws.Column(6).Width = 60;
            ws.SheetView.FreezeRows(1);

            var list = categories.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            cats.Cell(1, 1).Value = "Category";
            cats.Cell(1, 2).Value = "Posts to account";
            cats.Row(1).Style.Font.Bold = true;
            for (var i = 0; i < list.Count; i++)
            {
                cats.Cell(i + 2, 1).Value = list[i].Name;
                cats.Cell(i + 2, 2).Value = list[i].Account ?? "";
            }
            cats.Column(1).Width = 36;
            cats.Column(2).Width = 40;

            if (list.Count > 0)
            {
                var dv = ws.Range(2, 3, lastDataRow, 3).CreateDataValidation();
                dv.List(cats.Range(2, 1, list.Count + 1, 1), true);
                dv.IgnoreBlanks = true;
                dv.ShowErrorMessage = false; // a typed name is still checked on upload
            }
            var pm = ws.Range(2, 5, lastDataRow, 5).CreateDataValidation();
            pm.List("\"Cash,Card,Bank transfer,Cheque,Whish,OMT\"", true);
            pm.IgnoreBlanks = true;
            pm.ShowErrorMessage = false;

            string[] lines =
            {
                "How to import entries",
                "",
                "1. Fill the Entries sheet: one row per entry, starting on row 2. Keep the header row.",
                "2. Date (required): the day of the entry. Use a real Excel date or YYYY-MM-DD (DD/MM/YYYY also works).",
                "3. To date (optional): for an entry spread over a period (e.g. a year of rent). Leave it empty for a one-day entry.",
                "4. Category (required): pick from the list. It must match a category on the Categories sheet.",
                "5. Amount (required): more than 0, in dollars. No currency sign needed.",
                "6. Paid by (optional): Cash, Card, Bank transfer, Cheque, Whish or OMT. Empty means Cash.",
                "7. Comment (optional): what it was exactly.",
                "",
                "On upload you see every row checked before anything is saved.",
                "Nothing is imported while any row has an error, and entries already saved",
                "(same date, category, amount and comment) are skipped unless you choose otherwise.",
                "Each entry posts to its category's account against 1000 Cash, like Add entry.",
            };
            for (var i = 0; i < lines.Length; i++) help.Cell(i + 1, 1).Value = lines[i];
            help.Cell(1, 1).Style.Font.Bold = true;
            help.Cell(1, 1).Style.Font.FontSize = 14;
            help.Column(1).Width = 110;

            ws.SetTabActive();
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            return ms.ToArray();
        }
    }
}
