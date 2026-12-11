using Application.DTOs;

namespace Application.IServices
{
    public interface IExpenseService
    {
        Task<ExpenseDto> CreateAsync(ExpenseCreateDto dto, int? createdBy, CancellationToken ct);
        Task<ExpenseDto> UpdateAsync(int id, ExpenseUpdateDto dto, CancellationToken ct);
        Task<bool> DeleteAsync(int id, CancellationToken ct);
        Task<ExpenseDto?> GetByIdAsync(int id, CancellationToken ct);
        Task<PagedExpensesResult> QueryAsync(ExpenseFilter filter, CancellationToken ct);
        Task<RegenerateJournalsResultDto> RegenerateAllJournalsAsync(CancellationToken ct);

        /// <summary>
        /// Validates rows read from an Excel file. With <paramref name="commit"/>
        /// false nothing is written (preview). With it true, every valid row is
        /// saved with its journal entries in one transaction: either all of them
        /// land or none do, and nothing is saved while any row has an error.
        /// </summary>
        Task<ExpenseImportResultDto> ImportAsync(
            IReadOnlyList<ExpenseImportRow> rows,
            bool commit,
            bool skipDuplicates,
            int? createdBy,
            CancellationToken ct);
    }
}
