using Application.DTOs;
using Application.IServices;
using Application.Mapping;
using Domain.Entities;
using Infrastructure.IRepositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Application.Services
{
    public class ExpenseService : IExpenseService
    {
        private readonly IBaseRepository<Expense> _expenseRepo;
        private readonly IBaseRepository<ExpenseCategory> _catRepo;
        private readonly IUnitOfWork _uow;
        private readonly IJournalService _journalService; 
        private readonly ILogger<ExpenseService> _logger;

        public ExpenseService(IBaseRepository<Expense> expenseRepo, IBaseRepository<ExpenseCategory> catRepo,
            IUnitOfWork unitOfWork, IJournalService journalService, ILogger<ExpenseService> logger)
        {
            _expenseRepo = expenseRepo;
            _catRepo = catRepo;
            _uow = unitOfWork;
            _logger = logger;
            _journalService = journalService;
        }

        // In ExpenseService.cs - Update CreateJournalEntryFromExpenseAsync call
        public async Task<ExpenseDto> CreateAsync(
            ExpenseCreateDto dto,
            int? createdBy,
            CancellationToken ct)
        {
            await EnsureCategoryExists(dto.CategoryId, ct);
            // Picked dates are Beirut calendar days — see BusinessDate.
            var fromDay = BusinessDate.ToDay(dto.FromDate);
            var toDay = BusinessDate.ToDay(dto.ToDate);
            ValidateDates(fromDay, toDay);
            if (dto.Amount <= 0)
                throw new ArgumentException("Amount must be greater than 0.");

            var entity = new Expense
            {
                FK_CategoryId = dto.CategoryId,
                Amount = dto.Amount,
                PaymentMethod = dto.PaymentMethod,
                Comment = dto.Comment,
                FromDate = fromDay,
                ToDate = toDay,
                CreatedBy = createdBy,
                CreatedOn = DateTime.UtcNow,
            };

            await _expenseRepo.AddAsync(entity, ct);
            await _uow.SaveChangesAsync(ct);

            try
            {
                var journalResult = await _journalService
                    .CreateJournalEntryFromExpenseAsync(entity.Id, ct);

                if (journalResult.Success)
                {
                    _logger.LogInformation(
                        "Journal entry {EntryNumber} created for expense {ExpenseId}",
                        journalResult.Data?.EntryNumber,
                        entity.Id);
                }
                else
                {
                    _logger.LogWarning(
                        "Failed to create journal entry for expense {ExpenseId}: {Error}",
                        entity.Id,
                        journalResult.Message);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Exception creating journal entry for expense {ExpenseId}",
                    entity.Id);
            }

            var catName = await _catRepo.Query()
                .Where(c => c.Id == entity.FK_CategoryId)
                .Select(c => c.Name)
                .FirstAsync(ct);

            return Map(entity, catName);
        }

        public async Task<ExpenseDto> UpdateAsync(int id, ExpenseUpdateDto dto, CancellationToken ct)
        {
            await EnsureCategoryExists(dto.CategoryId, ct);
            var fromDay = BusinessDate.ToDay(dto.FromDate);
            var toDay = BusinessDate.ToDay(dto.ToDate);
            ValidateDates(fromDay, toDay);
            if (dto.Amount <= 0) throw new ArgumentException("Amount must be greater than 0.");

            var entity = await _expenseRepo.Query().FirstOrDefaultAsync(e => e.Id == id, ct)
                         ?? throw new KeyNotFoundException("Expense not found.");

            entity.FK_CategoryId = dto.CategoryId;
            entity.Amount = dto.Amount;
            entity.PaymentMethod = dto.PaymentMethod;
            entity.Comment = dto.Comment;
            entity.FromDate = fromDay;
            entity.ToDate = toDay;

            _expenseRepo.Update(entity);

            await _uow.SaveChangesAsync(ct);

            try
            {
                await _journalService.DeleteJournalEntriesForExpenseAsync(id, ct);
                await _journalService.CreateJournalEntryFromExpenseAsync(id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to regenerate journal entries after updating expense {ExpenseId}",
                    id);
            }

            var catName = (await _catRepo.Query().Where(c => c.Id == entity.FK_CategoryId)
                                    .Select(c => c.Name).FirstAsync(ct));

            return Map(entity, catName);
        }

        public async Task<bool> DeleteAsync(int id, CancellationToken ct)
        {
            var entity = await _expenseRepo.Query().FirstOrDefaultAsync(e => e.Id == id, ct);
            if (entity is null) return false;

            try
            {
                await _journalService.DeleteJournalEntriesForExpenseAsync(id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to delete journal entries for expense {ExpenseId}",
                    id);
            }

            _expenseRepo.Remove(entity);

            await _uow.SaveChangesAsync(ct);
            return true;
        }

        public async Task<RegenerateJournalsResultDto> RegenerateAllJournalsAsync(CancellationToken ct)
        {
            var processed = 0;
            var succeeded = 0;
            var failed = 0;
            var errors = new List<string>();

            var allIds = await _expenseRepo.Query()
                .OrderBy(e => e.Id)
                .Select(e => e.Id)
                .ToListAsync(ct);

            foreach (var expenseId in allIds)
            {
                processed++;
                var transactionStarted = false;
                try
                {
                    await _uow.BeginTransactionAsync(ct);
                    transactionStarted = true;

                    await _journalService.DeleteJournalEntriesForExpenseAsync(expenseId, ct);
                    var result = await _journalService.CreateJournalEntryFromExpenseAsync(expenseId, ct);

                    if (result.Success)
                    {
                        await _uow.CommitAsync(ct);
                        transactionStarted = false;
                        succeeded++;
                    }
                    else
                    {
                        await _uow.RollbackAsync(ct);
                        transactionStarted = false;
                        failed++;
                        errors.Add($"Expense {expenseId}: {result.Message}");
                        _logger.LogWarning(
                            "Regenerate failed for expense {ExpenseId}, rolled back: {Message}",
                            expenseId,
                            result.Message);
                    }
                }
                catch (Exception ex)
                {
                    if (transactionStarted)
                    {
                        try { await _uow.RollbackAsync(ct); }
                        catch (Exception rbEx)
                        {
                            _logger.LogError(rbEx,
                                "Rollback failed for expense {ExpenseId}",
                                expenseId);
                        }
                    }
                    failed++;
                    errors.Add($"Expense {expenseId}: {ex.GetBaseException().Message}");
                    _logger.LogError(ex,
                        "Error regenerating journals for expense {ExpenseId}",
                        expenseId);
                }
                finally
                {
                    // Each expense is processed in isolation; clear tracked state so the
                    // next iteration sees fresh DB values and a poisoned tracker after a
                    // rollback cannot leak into subsequent saves.
                    _uow.ResetChangeTracker();
                }
            }

            return new RegenerateJournalsResultDto(processed, succeeded, failed, errors);
        }

        // ── Excel import ────────────────────────────────────────────────────

        public const int MaxImportRows = 5000;
        private const int MaxCommentLength = 2000;
        private static readonly string[] KnownPaymentMethods = { "Cash", "Card", "Bank transfer", "Cheque", "Whish", "OMT" };

        private static string Norm(string? s) =>
            string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

        private static string DupKey(int categoryId, DateTime from, DateTime to, decimal amount, string? comment) =>
            $"{categoryId}|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{amount:0.00}|{Norm(comment)}";

        public async Task<ExpenseImportResultDto> ImportAsync(
            IReadOnlyList<ExpenseImportRow> rows,
            bool commit,
            bool skipDuplicates,
            int? createdBy,
            CancellationToken ct)
        {
            if (rows.Count > MaxImportRows)
                throw new ArgumentException($"The file has {rows.Count:N0} rows; the most one import takes is {MaxImportRows:N0}. Split it into smaller files.");

            var categories = await _catRepo.Query()
                .Select(c => new { c.Id, c.Name })
                .ToListAsync(ct);
            var catByName = new Dictionary<string, (int Id, string Name)>();
            foreach (var c in categories)
                catByName.TryAdd(Norm(c.Name), (c.Id, c.Name));

            // Pass 1: validate each row on its own.
            var work = new List<ImportWork>(rows.Count);
            foreach (var r in rows)
            {
                var errors = new List<string>(r.Errors);
                var w = new ImportWork { Row = r, Errors = errors };

                DateTime? from = r.FromDate.HasValue ? BusinessDate.ToDay(r.FromDate.Value) : null;
                DateTime? to = r.ToDate.HasValue ? BusinessDate.ToDay(r.ToDate.Value) : from;
                if (r.FromDate is null && !r.Errors.Any(e => e.StartsWith("Date", StringComparison.Ordinal)))
                    errors.Add("Date is missing.");
                if (from.HasValue && (from.Value.Year < 2000 || from.Value.Year > 2100))
                    errors.Add($"Date {from:yyyy-MM-dd} looks wrong.");
                if (r.ToDate.HasValue && to.HasValue && (to.Value.Year < 2000 || to.Value.Year > 2100))
                    errors.Add($"To date {to:yyyy-MM-dd} looks wrong.");
                if (from.HasValue && to.HasValue && from.Value > to.Value)
                    errors.Add($"To date {to:yyyy-MM-dd} is before the date {from:yyyy-MM-dd}.");
                w.From = from;
                w.To = to;

                if (string.IsNullOrWhiteSpace(r.Category))
                    errors.Add("Category is missing.");
                else if (catByName.TryGetValue(Norm(r.Category), out var cat))
                    (w.CategoryId, w.CategoryName) = cat;
                else
                    errors.Add($"No category named \"{r.Category.Trim()}\". Add it under Entries Management › Categories first, or fix the spelling.");

                if (r.Amount is null)
                {
                    if (!r.Errors.Any(e => e.StartsWith("Amount", StringComparison.Ordinal)))
                        errors.Add("Amount is missing.");
                }
                else
                {
                    var amount = Math.Round(r.Amount.Value, 2, MidpointRounding.AwayFromZero);
                    if (amount <= 0) errors.Add("Amount must be more than 0.");
                    w.Amount = amount;
                }

                var pm = r.PaymentMethod?.Trim();
                w.PaymentMethod = string.IsNullOrEmpty(pm)
                    ? "Cash"
                    : KnownPaymentMethods.FirstOrDefault(k => string.Equals(k, pm, StringComparison.OrdinalIgnoreCase)) ?? pm;
                if (w.PaymentMethod.Length > 100) errors.Add("Paid by is too long (100 characters max).");

                var comment = r.Comment?.Trim();
                w.Comment = string.IsNullOrEmpty(comment) ? null : comment;
                if (w.Comment?.Length > MaxCommentLength) errors.Add($"Comment is too long ({MaxCommentLength:N0} characters max).");

                work.Add(w);
            }

            // Pass 2: duplicates — against entries already saved, and within the file.
            var valid = work.Where(w => w.Errors.Count == 0).ToList();
            if (valid.Count > 0)
            {
                var minFrom = valid.Min(w => w.From!.Value);
                var maxFrom = valid.Max(w => w.From!.Value);
                var existing = await _expenseRepo.Query()
                    .Where(e => e.FromDate >= minFrom && e.FromDate <= maxFrom)
                    .Select(e => new { e.Id, e.FK_CategoryId, e.FromDate, e.ToDate, e.Amount, e.Comment })
                    .ToListAsync(ct);
                var existingKeys = new Dictionary<string, int>();
                foreach (var e in existing)
                    existingKeys.TryAdd(DupKey(e.FK_CategoryId, e.FromDate, e.ToDate, e.Amount, e.Comment), e.Id);

                var seenInFile = new Dictionary<string, int>();
                foreach (var w in valid)
                {
                    var key = DupKey(w.CategoryId!.Value, w.From!.Value, w.To!.Value, w.Amount!.Value, w.Comment);
                    if (existingKeys.TryGetValue(key, out var existingId))
                    {
                        w.Duplicate = true;
                        w.Warnings.Add($"Already saved as entry #{existingId} (same date, category, amount and comment).");
                    }
                    if (seenInFile.TryGetValue(key, out var firstRow))
                        w.Warnings.Add($"Same as row {firstRow} in this file.");
                    else
                        seenInFile[key] = w.Row.RowNumber;
                }
            }

            ExpenseImportResultDto Result(bool committed, string? message, int imported, bool afterImport)
            {
                var errorRows = work.Count(w => w.Errors.Count > 0);
                var dupRows = work.Count(w => w.Errors.Count == 0 && w.Duplicate);
                var toImport = work.Where(w => w.Errors.Count == 0 && (!w.Duplicate || !skipDuplicates)).ToList();
                return new ExpenseImportResultDto(
                    committed,
                    work.Count,
                    toImport.Count,
                    errorRows,
                    dupRows,
                    imported,
                    toImport.Sum(w => w.Amount ?? 0m),
                    message,
                    work.Select(w => new ExpenseImportRowResultDto(
                        w.Row.RowNumber,
                        w.From?.ToString("yyyy-MM-dd"),
                        w.To?.ToString("yyyy-MM-dd"),
                        w.CategoryId,
                        w.CategoryName ?? w.Row.Category?.Trim(),
                        w.Amount ?? w.Row.Amount,
                        w.PaymentMethod,
                        w.Comment,
                        w.Errors.Count > 0 ? ExpenseImportStatus.Error
                            : afterImport ? (w.ExpenseId.HasValue ? ExpenseImportStatus.Imported : ExpenseImportStatus.Skipped)
                            : w.Duplicate ? ExpenseImportStatus.Duplicate
                            : ExpenseImportStatus.Ready,
                        w.Errors,
                        w.Warnings,
                        w.ExpenseId)).ToList());
            }

            if (!commit)
                return Result(false, null, 0, false);

            var errorCount = work.Count(w => w.Errors.Count > 0);
            if (errorCount > 0)
                return Result(false, $"{errorCount} row{(errorCount == 1 ? " has" : "s have")} errors. Nothing was imported — fix them in the file and upload it again.", 0, false);

            var rowsToSave = work.Where(w => !w.Duplicate || !skipDuplicates).ToList();
            if (rowsToSave.Count == 0)
                return Result(false, work.Count == 0 ? "The file has no entries." : "Every entry in the file is already saved. Nothing was imported.", 0, false);

            ImportWork? current = null;
            await _uow.BeginTransactionAsync(ct);
            try
            {
                var now = DateTime.UtcNow;
                foreach (var w in rowsToSave)
                {
                    current = w;
                    var entity = new Expense
                    {
                        FK_CategoryId = w.CategoryId!.Value,
                        Amount = w.Amount!.Value,
                        PaymentMethod = w.PaymentMethod,
                        Comment = w.Comment,
                        FromDate = w.From!.Value,
                        ToDate = w.To!.Value,
                        CreatedBy = createdBy,
                        CreatedOn = now,
                    };
                    await _expenseRepo.AddAsync(entity, ct);
                    await _uow.SaveChangesAsync(ct);

                    var journal = await _journalService.CreateJournalEntryFromExpenseAsync(entity.Id, ct);
                    if (!journal.Success)
                        throw new InvalidOperationException(journal.Error ?? journal.Message ?? "Could not create its journal entry.");

                    w.ExpenseId = entity.Id;
                }
                await _uow.CommitAsync(ct);
            }
            catch (Exception ex)
            {
                try { await _uow.RollbackAsync(CancellationToken.None); }
                catch (Exception rbEx) { _logger.LogError(rbEx, "Rollback failed during expense import"); }
                _uow.ResetChangeTracker();
                foreach (var w in work) w.ExpenseId = null;

                _logger.LogError(ex, "Expense import failed at row {Row}", current?.Row.RowNumber);
                var where = current is null ? "" : $"Row {current.Row.RowNumber}: ";
                var reason = ex is OperationCanceledException ? "The import was cancelled." : ex.GetBaseException().Message.Trim();
                if (!reason.EndsWith('.')) reason += ".";
                return Result(false, $"{where}{reason} Nothing was imported.", 0, false);
            }

            _logger.LogInformation("Imported {Count} expenses from Excel", rowsToSave.Count);
            var skipped = work.Count - rowsToSave.Count;
            return Result(true,
                $"Imported {rowsToSave.Count:N0} entr{(rowsToSave.Count == 1 ? "y" : "ies")}" +
                (skipped > 0 ? $", skipped {skipped:N0} already saved." : "."),
                rowsToSave.Count, true);
        }

        private sealed class ImportWork
        {
            public ExpenseImportRow Row = default!;
            public List<string> Errors = new();
            public List<string> Warnings = new();
            public DateTime? From;
            public DateTime? To;
            public int? CategoryId;
            public string? CategoryName;
            public decimal? Amount;
            public string PaymentMethod = "Cash";
            public string? Comment;
            public bool Duplicate;
            public int? ExpenseId;
        }

        public async Task<ExpenseDto?> GetByIdAsync(int id, CancellationToken ct)
        {
            var q = from e in _expenseRepo.Query()
                    join c in _catRepo.Query() on e.FK_CategoryId equals c.Id
                    where e.Id == id
                    select new ExpenseDto(
                        e.Id, e.FK_CategoryId, c.Name, e.Amount, e.PaymentMethod, e.Comment,
                        e.FromDate, e.ToDate, e.CreatedBy, e.CreatedOn
                    );

            return await q.FirstOrDefaultAsync(ct);
        }

        public async Task<PagedExpensesResult> QueryAsync(ExpenseFilter filter, CancellationToken ct)
        {
            var q = from e in _expenseRepo.Query()
                    join c in _catRepo.Query() on e.FK_CategoryId equals c.Id
                    select new
                    {
                        e,
                        c.Name,
                        // Mapped to an Equity account = owner drawing, not an expense.
                        IsDrawing = c.Account != null && c.Account.AccountType.TypeName == "Equity"
                    };

            if (filter.From.HasValue)
                q = q.Where(x => x.e.ToDate >= filter.From.Value.Date);  // overlaps range

            if (filter.To.HasValue)
                q = q.Where(x => x.e.FromDate <= filter.To.Value.Date);  // overlaps range

            if (filter.CategoryId.HasValue)
                q = q.Where(x => x.e.FK_CategoryId == filter.CategoryId.Value);

            var totalCount = await q.CountAsync(ct);
            var totalAmountAll = await q.Where(x => !x.IsDrawing).SumAsync(x => (decimal?)x.e.Amount, ct) ?? 0m;
            var totalDrawingsAll = await q.Where(x => x.IsDrawing).SumAsync(x => (decimal?)x.e.Amount, ct) ?? 0m;

            var itemsQ = q
                .OrderByDescending(x => x.e.FromDate)
                .Skip((filter.Page - 1) * filter.PageSize)
                .Take(filter.PageSize);

            var items = await itemsQ
                .Select(x => new ExpenseDto(
                    x.e.Id, x.e.FK_CategoryId, x.Name, x.e.Amount, x.e.PaymentMethod, x.e.Comment,
                    x.e.FromDate, x.e.ToDate, x.e.CreatedBy, x.e.CreatedOn
                ))
                .ToListAsync(ct);

            var totalAmountPage = items.Sum(i => i.Amount);

            return new PagedExpensesResult(
                filter.Page, filter.PageSize, totalCount, totalAmountPage, totalAmountAll, items, totalDrawingsAll
            );
        }

        private static void ValidateDates(DateTime from, DateTime to)
        {
            if (from.Date > to.Date)
                throw new ArgumentException("FromDate must be on or before ToDate.");
        }

        private async Task EnsureCategoryExists(int categoryId, CancellationToken ct)
        {
            var exists = await _catRepo.Query().AnyAsync(c => c.Id == categoryId, ct);
            if (!exists) throw new ArgumentException("Invalid CategoryId.");
        }

        private static ExpenseDto Map(Expense e, string categoryName) =>
            new(e.Id, e.FK_CategoryId, categoryName, e.Amount, e.PaymentMethod, e.Comment,
                e.FromDate, e.ToDate, e.CreatedBy, e.CreatedOn);
    }
}
