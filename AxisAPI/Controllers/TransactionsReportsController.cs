using Application.DTOs;
using Application.IServices;
using Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AxisAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class TransactionsReportsController : ControllerBase
    {
        private readonly ITransactionRecordService _svc;
        private readonly IUsersService _usersService;

        public TransactionsReportsController(ITransactionRecordService svc, IUsersService usersService)
        {
            _svc = svc;
            _usersService = usersService;
        }

        /// <summary>
        /// Item transactions (flattened to one row per item line), multi-filter & paginated.
        /// </summary>
        [HttpGet("item-transactions")]
        [Authorize(Policy = AxisAPI.Utils.StaffPolicy.Name)]
        public async Task<ActionResult<PaginatedResponse<ItemTransactionLineDto>>> GetItemTransactions(
            [FromQuery] TransactionsFilterDto f, CancellationToken ct)
        {
            var result = await _svc.GetItemTransactionsWithDetailsAsync(f, ct);
            return Ok(result);
        }

        /// <summary>
        /// Game transactions (one row per transaction), multi-filter & paginated.
        /// </summary>
        [HttpGet("game-transactions")]
        [Authorize(Policy = AxisAPI.Utils.StaffPolicy.Name)]
        public async Task<ActionResult<PaginatedResponse<GameTransactionDetailsDto>>> GetGameTransactions(
            [FromQuery] TransactionsFilterDto f, CancellationToken ct)
        {
            var result = await _svc.GetGameTransactionsWithDetailsAsync(f, ct);
            return Ok(result);
        }

        [HttpGet("orders/count")]
        [Authorize(Policy = AxisAPI.Utils.StaffPolicy.Name)]
        public async Task<IActionResult> GetOrdersCount([FromQuery] DateTime? from, [FromQuery] DateTime? to,[FromQuery] string? categoryIds, CancellationToken ct)
        {
            var count = await _svc.GetOrdersCountAsync(from, to, categoryIds, ct);

            return Ok(new { ordersCount = count });
        }


        [HttpGet("daily-sales")]
        [Authorize(Roles = "admin,admin_fnb")]
        public async Task<ActionResult<List<DailySalesDto>>> GetDailySales( [FromQuery] DateTime? from, [FromQuery] DateTime? to,
            [FromQuery] string? categoryIds, CancellationToken ct, [FromQuery] bool businessDays = false)
        {
            // businessDays=true: from/to are business dates (yyyy-MM-dd) and each
            // day runs 04:00 Beirut → 04:00 the next day.
            if (businessDays)
            {
                if (!from.HasValue || !to.HasValue)
                    return BadRequest(new { message = "from and to (yyyy-MM-dd) are required with businessDays=true." });
                return Ok(await _svc.GetDailySalesByBusinessDayAsync(
                    DateOnly.FromDateTime(from.Value), DateOnly.FromDateTime(to.Value), categoryIds, ct));
            }
            var data = await _svc.GetDailySalesAsync(from, to, categoryIds, ct);
            return Ok(data);
        }



        [HttpGet("total-sales")]
        [Authorize(Roles = "admin,admin_fnb")]
        public async Task<ActionResult<List<DailySalesDto>>> GetTotalSales([FromQuery] DateTime? from, [FromQuery] DateTime? to,
            [FromQuery] string? categoryIds, CancellationToken ct, [FromQuery] string? segment = null)
        {
            var data = await _svc.GetTotalsAsync(from, to, categoryIds, ct, segment);
            return Ok(data);
        }

        [HttpGet("clients/count")]
        [Authorize(Policy = AxisAPI.Utils.StaffPolicy.Name)]
        public async Task<IActionResult> GetClientUsersCount(CancellationToken ct)
        {
            var count = await _usersService.CountClientUsersAsync(ct);
            return Ok(new { count });
        }

        /// <summary>
        /// Item sales / best-seller report (aggregated per item).
        /// </summary>
        [HttpGet("items/report")]
        [Authorize(Roles = "admin,admin_fnb")]
        public async Task<ActionResult<List<ItemSalesReportDto>>> GetItemSalesReport(
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            [FromQuery] string? categoryIds,
            [FromQuery] int top = 100,
            CancellationToken ct = default)
        {
            var data = await _svc.GetItemSalesReportAsync(from, to, categoryIds, top, ct);
            return Ok(data);
        }

        /// <summary>
        /// Gaming sessions hourly heatmap (grouped by CreatedOn.Hour).
        /// </summary>
        [HttpGet("games/hourly-heatmap")]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<List<GameHourlySalesDto>>> GetGameHourlyHeatmap(
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            [FromQuery] string? categoryIds,
            CancellationToken ct = default)
        {
            //            Front - end can then:

            //Plot Hour on X axis(0–23)

            //Plot SessionsCount or TotalHours or TotalAmount on Y

            //Very easy to see best gaming window(e.g. 18–22).
            var data = await _svc.GetGameHourlySalesAsync(from, to, categoryIds, ct);
            return Ok(data);
        }


    }
}
