using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.Middleware;

namespace TruLoad.Backend.Controllers.System;

/// <summary>
/// The tenant's overload reporting mode: "gross" (Traffic Act only, e.g. KURA, whose headline
/// overload count is gross weight) or "split" (EAC Act as well, e.g. KeNHA, showing gross and axle
/// overloads side by side). Stored in the organisation's metadata; when unset it follows the
/// enforced Act. Tenant admins edit it, so it is not behind the superuser-only settings controller.
/// </summary>
[ApiController]
[Route("api/v1/settings/overload-reporting")]
[Authorize]
public class OverloadReportingSettingsController : ControllerBase
{
    private readonly TruLoadDbContext _context;
    private readonly ITenantContext _tenantContext;

    public OverloadReportingSettingsController(TruLoadDbContext context, ITenantContext tenantContext)
    {
        _context = context;
        _tenantContext = tenantContext;
    }

    public sealed record OverloadReportingSettingDto(string Mode, bool IsDefault);
    public sealed record UpdateOverloadReportingSettingRequest(string Mode);

    [HttpGet]
    [HasPermission("weighing.read")]
    public async Task<ActionResult<OverloadReportingSettingDto>> Get(CancellationToken ct)
    {
        var metadata = await _context.Organizations
            .Where(o => o.Id == _tenantContext.OrganizationId)
            .Select(o => o.MetadataJson)
            .FirstOrDefaultAsync(ct);
        var configured = OrganizationMetadataHelper.GetString(metadata, OverloadReportingMode.MetadataKey);
        var mode = await OverloadReportingMode.ResolveAsync(_context, _tenantContext.OrganizationId, ct);
        return Ok(new OverloadReportingSettingDto(mode, configured is not (OverloadReportingMode.GrossOnly or OverloadReportingMode.Split)));
    }

    [HttpPut]
    [HasPermission("config.update")]
    public async Task<ActionResult<OverloadReportingSettingDto>> Update(
        [FromBody] UpdateOverloadReportingSettingRequest request, CancellationToken ct)
    {
        if (request.Mode is not (OverloadReportingMode.GrossOnly or OverloadReportingMode.Split))
            return BadRequest(new { message = "Mode must be 'gross' or 'split'." });

        var org = await _context.Organizations.FirstOrDefaultAsync(o => o.Id == _tenantContext.OrganizationId, ct);
        if (org == null)
            return NotFound(new { message = "Organisation not found." });

        org.MetadataJson = OrganizationMetadataHelper.MergeMetadata(
            org.MetadataJson,
            new Dictionary<string, string> { [OverloadReportingMode.MetadataKey] = request.Mode });
        await _context.SaveChangesAsync(ct);

        return Ok(new OverloadReportingSettingDto(request.Mode, false));
    }
}
