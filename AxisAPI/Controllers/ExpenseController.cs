using Application.DTOs;
using Application.IServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AxisAPI.Utils;

namespace AxisAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ExpenseController : ControllerBase
    {
        private readonly IExpenseService _svc;
        public ExpenseController(IExpenseService svc) => _svc = svc;

        [HttpGet("{id:int}")]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<ExpenseDto>> GetById(int id, CancellationToken ct)
        {
            var dto = await _svc.GetByIdAsync(id, ct);
            return dto is null ? NotFound() : Ok(dto);
        }

        [HttpGet]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<PagedExpensesResult>> Query(
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            [FromQuery] int? categoryId,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            CancellationToken ct = default)
        {
            var result = await _svc.QueryAsync(new ExpenseFilter(from, to, categoryId, page, pageSize), ct);
            return Ok(result);
        }

        [HttpPost]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<ExpenseDto>> Create([FromBody] ExpenseCreateDto dto, CancellationToken ct)
        {
            // If you have auth, get user id from claims; here we accept none:
            int? createdBy = null;
            var created = await _svc.CreateAsync(dto, createdBy, ct);
            return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
        }

        [HttpPut("{id:int}")]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<ExpenseDto>> Update(int id, [FromBody] ExpenseUpdateDto dto, CancellationToken ct)
        {
            var updated = await _svc.UpdateAsync(id, dto, ct);
            return Ok(updated);
        }

        [HttpDelete("{id:int}")]
        [Authorize(Roles = "admin")]
        public async Task<IActionResult> Delete(int id, CancellationToken ct)
        {
            var ok = await _svc.DeleteAsync(id, ct);
            return ok ? NoContent() : NotFound();
        }

        // ── Excel import ────────────────────────────────────────────────────

        /// <summary>The .xlsx to fill in: Entries sheet with a category dropdown, plus Categories and How to sheets.</summary>
        [HttpGet("import/template")]
        [Authorize(Roles = "admin")]
        public async Task<IActionResult> ImportTemplate([FromServices] IExpenseCategoryService categories, CancellationToken ct)
        {
            var cats = await categories.ListAsync(ct);
            var bytes = ExpenseExcel.BuildTemplate(cats.Select(c => (c.Name,
                c.AccountNumber is null ? null : $"{c.AccountNumber} {c.AccountName}".Trim())));
            return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "entries-import-template.xlsx");
        }

        /// <summary>Reads and checks the file; saves nothing.</summary>
        [HttpPost("import/preview")]
        [Authorize(Roles = "admin")]
        [RequestSizeLimit(15 * 1024 * 1024)]
        public Task<IActionResult> ImportPreview(IFormFile? file, CancellationToken ct)
            => RunImport(file, commit: false, skipDuplicates: true, ct);

        /// <summary>Imports every row, or none of them if any row has an error.</summary>
        [HttpPost("import")]
        [Authorize(Roles = "admin")]
        [RequestSizeLimit(15 * 1024 * 1024)]
        public Task<IActionResult> Import(IFormFile? file, [FromForm] bool skipDuplicates = true, CancellationToken ct = default)
            => RunImport(file, commit: true, skipDuplicates, ct);

        private async Task<IActionResult> RunImport(IFormFile? file, bool commit, bool skipDuplicates, CancellationToken ct)
        {
            if (file is null || file.Length == 0)
                return BadRequest(new { message = "Choose an Excel file (.xlsx) to import." });
            var ext = Path.GetExtension(file.FileName ?? "").ToLowerInvariant();
            if (ext == ".xls")
                return BadRequest(new { message = "Old .xls files aren't supported. In Excel use File › Save As › \"Excel Workbook (.xlsx)\" and upload that." });
            if (ext == ".csv")
                return BadRequest(new { message = "This is a CSV file. Open it in Excel and save it as \"Excel Workbook (.xlsx)\", then upload that." });

            List<ExpenseImportRow> rows;
            try
            {
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, ct);
                ms.Position = 0;
                rows = ExpenseExcel.Parse(ms);
            }
            catch (ExpenseExcel.ExcelImportException ex)
            {
                return BadRequest(new { message = ex.Message });
            }

            try
            {
                var result = await _svc.ImportAsync(rows, commit, skipDuplicates, null, ct);
                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpPost("regenerate-all-journals")]
        [Authorize(Roles = "admin")]
        public async Task<ActionResult<RegenerateJournalsResultDto>> RegenerateAllJournals(CancellationToken ct)
        {
            var result = await _svc.RegenerateAllJournalsAsync(ct);
            return Ok(result);
        }
    }
}
