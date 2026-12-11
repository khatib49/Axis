namespace Application.DTOs
{
    /// <summary>
    /// One data row read from an imported Excel sheet, before validation.
    /// Values the reader could not understand are null, with the reason in
    /// <see cref="Errors"/> (e.g. a date cell holding "next week").
    /// </summary>
    public record ExpenseImportRow(
        int RowNumber,
        DateTime? FromDate,
        DateTime? ToDate,
        string? Category,
        decimal? Amount,
        string? PaymentMethod,
        string? Comment,
        IReadOnlyList<string> Errors
    );

    public static class ExpenseImportStatus
    {
        public const string Ready = "ready";          // valid, will be imported
        public const string Duplicate = "duplicate";  // valid, but the same entry already exists
        public const string Error = "error";          // must be fixed before anything is imported
        public const string Imported = "imported";
        public const string Skipped = "skipped";      // duplicate left out on import
    }

    public record ExpenseImportRowResultDto(
        int RowNumber,
        string? FromDate,      // "YYYY-MM-DD"
        string? ToDate,        // "YYYY-MM-DD"
        int? CategoryId,
        string? CategoryName,
        decimal? Amount,
        string? PaymentMethod,
        string? Comment,
        string Status,
        List<string> Errors,
        List<string> Warnings,
        int? ExpenseId
    );

    public record ExpenseImportResultDto(
        bool Committed,
        int TotalRows,
        int ReadyRows,
        int ErrorRows,
        int DuplicateRows,
        int ImportedCount,
        decimal ReadyAmount,
        string? Message,
        List<ExpenseImportRowResultDto> Rows
    );
}
