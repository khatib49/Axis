using Application.DTOs;

namespace Application.IServices
{
    /// <summary>The cashier's money count for one business day: 04:00 Beirut → next day 04:00.</summary>
    public interface IDayReceiptService
    {
        /// <param name="businessDate">Day the window starts on; null = the business day running now.</param>
        Task<DayReceiptDto> BuildAsync(DateOnly? businessDate, CancellationToken ct = default);
    }
}
