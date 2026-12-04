using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.Prosecution;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models.System;
using TruLoad.Backend.Services.Interfaces.Prosecution;
using TruLoad.Backend.Services.Interfaces.Infrastructure;

namespace TruLoad.Backend.Controllers.Prosecution;

/// <summary>
/// API controller for prosecution case management.
/// Handles charge calculation, case creation, and status tracking.
/// </summary>
[ApiController]
[Route("api/v1/prosecutions")]
[Authorize]
public class ProsecutionController : ControllerBase
{
    private readonly IProsecutionService _prosecutionService;
    private readonly IPdfService _pdfService;
    private readonly ITenantContext _tenantContext;
    private readonly TruLoadDbContext _context;

    public ProsecutionController(
        IProsecutionService prosecutionService,
        IPdfService pdfService,
        ITenantContext tenantContext,
        TruLoadDbContext context)
    {
        _prosecutionService = prosecutionService;
        _pdfService = pdfService;
        _tenantContext = tenantContext;
        _context = context;
    }

    /// <summary>
    /// Get prosecution default settings (court, complainant, county, subcounty, road) for pre-filling create prosecution / case register forms.
    /// </summary>
    [HttpGet("defaults")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetDefaults(CancellationToken ct)
    {
        var settings = await _context.Set<ApplicationSettings>()
            .AsNoTracking()
            .Where(s => s.Category == SettingKeys.CategoryProsecution && s.DeletedAt == null)
            .ToListAsync(ct);

        string? Get(string key) => settings.FirstOrDefault(s => s.SettingKey == key)?.SettingValue;
        var settlement = await TruLoad.Backend.Common.SettlementSettings.LoadAsync(_context, _tenantContext.OrganizationId, ct);

        var defaults = new
        {
            defaultCourtId = Get(SettingKeys.ProsecutionDefaultCourtId),
            defaultComplainantOfficerId = Get(SettingKeys.ProsecutionDefaultComplainantOfficerId),
            defaultCountyId = Get(SettingKeys.ProsecutionDefaultCountyId),
            defaultSubcountyId = Get(SettingKeys.ProsecutionDefaultSubCountyId),
            defaultRoadId = Get(SettingKeys.ProsecutionDefaultRoadId),
            settlementRequiredBeforeInvoice = settlement.RequiredBeforeInvoice,
            settlementRequiredIsDefault = settlement.RequiredIsDefault,
            repeatOffenderBasis = settlement.RepeatOffenderBasis,
            settlementOffenceTextDriver = settlement.OffenceTextDriver,
            settlementOffenceTextOwner = settlement.OffenceTextOwner,
        };
        return Ok(defaults);
    }

    /// <summary>
    /// Update prosecution default settings (court, complainant, county, subcounty, road).
    /// </summary>
    [HttpPut("defaults")]
    [HasPermission("prosecution.update")]
    public async Task<IActionResult> UpdateDefaults([FromBody] UpdateProsecutionDefaultsRequest request, CancellationToken ct)
    {
        var settings = await _context.Set<ApplicationSettings>()
            .Where(s => s.Category == SettingKeys.CategoryProsecution && s.DeletedAt == null)
            .ToListAsync(ct);

        void UpdateOrAdd(string key, string? value, string displayName)
        {
            var setting = settings.FirstOrDefault(s => s.SettingKey == key);
            if (setting != null)
            {
                setting.SettingValue = value ?? string.Empty;
                setting.UpdatedAt = DateTime.UtcNow;
            }
            else if (!string.IsNullOrEmpty(value))
            {
                _context.Set<ApplicationSettings>().Add(new ApplicationSettings
                {
                    SettingKey = key,
                    SettingValue = value,
                    Category = SettingKeys.CategoryProsecution,
                    DisplayName = displayName,
                    SettingType = "String",
                    IsEditable = true
                });
            }
        }

        UpdateOrAdd(SettingKeys.ProsecutionDefaultCourtId, request.DefaultCourtId, "Default Court");
        UpdateOrAdd(SettingKeys.ProsecutionDefaultComplainantOfficerId, request.DefaultComplainantOfficerId, "Default Complainant Officer");
        UpdateOrAdd(SettingKeys.ProsecutionDefaultCountyId, request.DefaultCountyId, "Default County");
        UpdateOrAdd(SettingKeys.ProsecutionDefaultSubCountyId, request.DefaultSubcountyId, "Default Subcounty");
        UpdateOrAdd(SettingKeys.ProsecutionDefaultRoadId, request.DefaultRoadId, "Default Road");

        // Settlement settings live on the organisation, so each tenant sets its own.
        if (request.SettlementRequiredBeforeInvoice.HasValue || request.RepeatOffenderBasis != null
            || request.SettlementOffenceTextDriver != null || request.SettlementOffenceTextOwner != null)
        {
            if (request.RepeatOffenderBasis is not (null or TruLoad.Backend.Common.SettlementSettings.RepeatBasisVehicle
                    or TruLoad.Backend.Common.SettlementSettings.RepeatBasisVehicleOrParty))
                return BadRequest(new { message = "repeatOffenderBasis must be 'vehicle' or 'vehicle_or_party'." });

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.Id == _tenantContext.OrganizationId, ct);
            if (org == null)
                return NotFound(new { message = "Organisation not found." });

            var changes = new Dictionary<string, string>();
            if (request.SettlementRequiredBeforeInvoice.HasValue)
                changes[TruLoad.Backend.Common.SettlementSettings.RequiredBeforeInvoiceKey] = request.SettlementRequiredBeforeInvoice.Value ? "true" : "false";
            if (request.RepeatOffenderBasis != null)
                changes[TruLoad.Backend.Common.SettlementSettings.RepeatOffenderBasisKey] = request.RepeatOffenderBasis;
            if (request.SettlementOffenceTextDriver != null)
                changes[TruLoad.Backend.Common.SettlementSettings.OffenceTextDriverKey] = request.SettlementOffenceTextDriver.Trim();
            if (request.SettlementOffenceTextOwner != null)
                changes[TruLoad.Backend.Common.SettlementSettings.OffenceTextOwnerKey] = request.SettlementOffenceTextOwner.Trim();
            org.MetadataJson = TruLoad.Backend.Common.OrganizationMetadataHelper.MergeMetadata(org.MetadataJson, changes);
        }

        await _context.SaveChangesAsync(ct);
        return Ok(new { message = "Prosecution defaults updated successfully" });
    }

    /// <summary>
    /// Recent convictions (last N months, default 12) for the offline conviction-tier cache.
    /// The frontend caches this and counts prior convictions per vehicle to pick the correct
    /// fee band while offline; the server reconciles authoritatively on sync.
    /// </summary>
    [HttpGet("recent-convictions")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetRecentConvictions([FromQuery] int months, CancellationToken ct)
    {
        var convictions = await _prosecutionService.GetRecentConvictionsAsync(months <= 0 ? 12 : months, ct);
        return Ok(convictions);
    }

    /// <summary>
    /// Get prosecution case by ID
    /// </summary>
    [HttpGet("{id:guid}")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
    {
        var prosecution = await _prosecutionService.GetByIdAsync(id, ct);
        if (prosecution == null) return NotFound();
        return Ok(prosecution);
    }

    /// <summary>
    /// Get prosecution case by case register ID
    /// </summary>
    [HttpGet("/api/v1/cases/{caseId}/prosecution")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetByCaseId(Guid caseId, CancellationToken ct)
    {
        var prosecution = await _prosecutionService.GetByCaseIdAsync(caseId, ct);
        if (prosecution == null) return NotFound("No prosecution case found for this case");
        return Ok(prosecution);
    }

    /// <summary>
    /// Search prosecution cases with filters
    /// </summary>
    [HttpPost("search")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> Search([FromBody] ProsecutionSearchCriteria criteria, CancellationToken ct)
    {
        var prosecutions = await _prosecutionService.SearchAsync(criteria, ct);
        return Ok(prosecutions);
    }

    /// <summary>
    /// Calculate charges for a weighing transaction
    /// </summary>
    [HttpPost("/api/v1/weighings/{weighingId}/calculate-charges")]
    [HasPermission("prosecution.create")]
    public async Task<IActionResult> CalculateCharges(
        Guid weighingId,
        [FromQuery] string legalFramework = "TRAFFIC_ACT",
        CancellationToken ct = default)
    {
        try
        {
            var result = await _prosecutionService.CalculateChargesAsync(weighingId, legalFramework, ct);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ex.Message);
        }
    }

    /// <summary>
    /// Create prosecution case from a case register
    /// </summary>
    [HttpPost("/api/v1/cases/{caseId}/prosecution")]
    [HasPermission("prosecution.create")]
    public async Task<IActionResult> CreateFromCase(
        Guid caseId,
        [FromBody] CreateProsecutionRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var userId = GetCurrentUserId();

        try
        {
            var prosecution = await _prosecutionService.CreateFromCaseAsync(caseId, request, userId, ct);
            return CreatedAtAction(nameof(GetById), new { id = prosecution.Id }, prosecution);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Update an existing prosecution case
    /// </summary>
    [HttpPut("{id}")]
    [HasPermission("prosecution.update")]
    public async Task<IActionResult> Update(
        Guid id,
        [FromBody] UpdateProsecutionRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var userId = GetCurrentUserId();

        try
        {
            var prosecution = await _prosecutionService.UpdateAsync(id, request, userId, ct);
            return Ok(prosecution);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ex.Message);
        }
    }

    /// <summary>
    /// Delete a prosecution case (soft delete)
    /// </summary>
    [HttpDelete("{id}")]
    [HasPermission("prosecution.update")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var deleted = await _prosecutionService.DeleteAsync(id, ct);
        if (!deleted) return NotFound();
        return NoContent();
    }

    /// <summary>
    /// Get prosecution statistics for dashboard
    /// </summary>
    [HttpGet("statistics")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetStatistics(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
        var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
        var stats = await _prosecutionService.GetStatisticsAsync(dateFrom, dateTo, effectiveStationId, ct);
        return Ok(stats);
    }

    /// <summary>
    /// Get daily prosecution case creation trend
    /// </summary>
    [HttpGet("trend")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetTrend(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        var from = dateFrom.HasValue ? DateTime.SpecifyKind(dateFrom.Value, DateTimeKind.Utc) : DateTime.UtcNow.AddDays(-30);
        // Use exclusive upper bound (day+1) so records from dateTo day are included
        var to = dateTo.HasValue
            ? DateTime.SpecifyKind(dateTo.Value.Date.AddDays(1), DateTimeKind.Utc)
            : DateTime.UtcNow.Date.AddDays(1).ToUniversalTime();
        var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
        var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);

        var trendData = await _context.ProsecutionCases
            .AsNoTracking()
            .Where(p => p.CreatedAt >= from && p.CreatedAt < to && p.DeletedAt == null)
            .Where(p => !effectiveStationId.HasValue || p.StationId == effectiveStationId
                || (p.StationId == null && p.WeighingId.HasValue &&
                    _context.WeighingTransactions.Any(wt => wt.Id == p.WeighingId.Value && wt.StationId == effectiveStationId)))
            .GroupBy(p => p.CreatedAt.Date)
            .OrderBy(g => g.Key)
            .Select(g => new { Date = g.Key, Total = g.Count() })
            .ToListAsync(ct);

        // Build paid-per-day lookup from receipts in the same date range
        var paidByDate = await _context.Receipts
            .AsNoTracking()
            .Where(r => r.DeletedAt == null && r.PaymentDate >= from && r.PaymentDate < to)
            .Where(r => r.Invoice != null && r.Invoice.ProsecutionCaseId != null)
            .Where(r => !effectiveStationId.HasValue || r.Invoice!.ProsecutionCase!.StationId == effectiveStationId
                || (r.Invoice!.ProsecutionCase!.StationId == null && r.Invoice!.ProsecutionCase!.WeighingId.HasValue &&
                    _context.WeighingTransactions.Any(wt => wt.Id == r.Invoice!.ProsecutionCase!.WeighingId.Value && wt.StationId == effectiveStationId)))
            .GroupBy(r => r.PaymentDate.Date)
            .Select(g => new { Date = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var paidLookup = paidByDate.ToDictionary(k => k.Date, v => v.Count);
        var trend = trendData.Select(d => new
        {
            name = d.Date.ToString("MMM dd"),
            newCases = d.Total,
            paid = paidLookup.GetValueOrDefault(d.Date, 0)
        }).ToList();
        return Ok(trend);
    }

    /// <summary>
    /// Get prosecution cases grouped by status
    /// </summary>
    [HttpGet("by-status")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetByStatus(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        var from = dateFrom.HasValue ? DateTime.SpecifyKind(dateFrom.Value, DateTimeKind.Utc) : DateTime.UtcNow.AddDays(-30);
        var to = dateTo.HasValue
            ? DateTime.SpecifyKind(dateTo.Value.Date.AddDays(1), DateTimeKind.Utc)
            : DateTime.UtcNow.Date.AddDays(1).ToUniversalTime();
        var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
        var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);

        var grouped = await _context.ProsecutionCases
            .AsNoTracking()
            .Where(p => p.CreatedAt >= from && p.CreatedAt < to && p.DeletedAt == null)
            .Where(p => !effectiveStationId.HasValue || p.StationId == effectiveStationId
                || (p.StationId == null && p.WeighingId.HasValue &&
                    _context.WeighingTransactions.Any(wt => wt.Id == p.WeighingId.Value && wt.StationId == effectiveStationId)))
            .GroupBy(p => p.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var total = grouped.Sum(g => g.Count);
        var result = grouped
            .OrderByDescending(g => g.Count)
            .Select(g => new
            {
                name = g.Status,
                value = g.Count,
                percentage = total > 0 ? Math.Round((decimal)g.Count / total * 100, 1) : 0
            })
            .ToList();

        return Ok(result);
    }

    /// <summary>
    /// Download charge sheet PDF for a prosecution case
    /// </summary>
    [HttpGet("{id}/charge-sheet")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> DownloadChargeSheet(Guid id, CancellationToken ct)
    {
        try
        {
            var pdfBytes = await _pdfService.GenerateChargeSheetAsync(id, ct);
            var prosecution = await _prosecutionService.GetByIdAsync(id, ct);
            var fileName = $"ChargeSheet_{prosecution?.CertificateNo ?? id.ToString()}.pdf";
            return File(pdfBytes, "application/pdf", fileName);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ex.Message);
        }
        catch (Exception ex)
        {
            return StatusCode(500, $"Failed to generate charge sheet PDF: {ex.Message}");
        }
    }

    /// <summary>
    /// Get conviction history for a vehicle (ordered chronologically)
    /// </summary>
    [HttpGet("conviction-history/{vehicleId}")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetConvictionHistory(Guid vehicleId, CancellationToken ct)
    {
        var history = await _prosecutionService.GetConvictionHistoryAsync(vehicleId, ct);
        return Ok(history);
    }

    /// <summary>
    /// Get habitual offenders report (vehicles with multiple prosecutions)
    /// </summary>
    [HttpGet("habitual-offenders")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> GetHabitualOffenders(
        [FromQuery] int minConvictions = 2,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        var result = await _prosecutionService.GetHabitualOffendersAsync(
            minConvictions, fromDate, toDate, pageNumber, pageSize, ct);
        return Ok(result);
    }

    private Guid GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim))
            throw new UnauthorizedAccessException("User ID not found in claims");
        return Guid.Parse(userIdClaim);
    }
}
