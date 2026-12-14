using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.DTOs.Prosecution;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Services.Implementations.Prosecution;

namespace TruLoad.Backend.Controllers.Prosecution;

/// <summary>
/// Out-of-court settlements (station-level settlement signed by the driver or owner and
/// confirmed by the enforcement officer), and the saved signatures used to prefill them.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1")]
public class SettlementController : ControllerBase
{
    private readonly SettlementService _settlements;
    private readonly SignatureService _signatures;
    private readonly ILogger<SettlementController> _logger;

    public SettlementController(SettlementService settlements, SignatureService signatures, ILogger<SettlementController> logger)
    {
        _settlements = settlements;
        _signatures = signatures;
        _logger = logger;
    }

    private Guid UserId =>
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : Guid.Empty;

    private async Task<IActionResult> Run<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    // ── Settlements ──────────────────────────────────────────────────────────

    [HttpGet("cases/{caseId:guid}/settlements")]
    [HasPermission("prosecution.read")]
    public Task<IActionResult> List(Guid caseId, CancellationToken ct) =>
        Run(() => _settlements.ListAsync(caseId, ct));

    [HttpGet("cases/{caseId:guid}/settlements/prefill")]
    [HasPermission("prosecution.read")]
    public Task<IActionResult> Prefill(Guid caseId, CancellationToken ct) =>
        Run(() => _settlements.GetPrefillAsync(caseId, UserId, ct));

    [HttpPost("cases/{caseId:guid}/settlements")]
    [HasPermission("prosecution.settlement.create")]
    public Task<IActionResult> Create(Guid caseId, [FromBody] CreateSettlementRequest request, CancellationToken ct) =>
        Run(() => _settlements.CreateOrUpdateDraftAsync(caseId, request, UserId, ct));

    [HttpPost("settlements/{id:guid}/party-sign")]
    [HasPermission("prosecution.settlement.create")]
    public Task<IActionResult> PartySign(Guid id, [FromBody] SignSettlementRequest request, CancellationToken ct) =>
        Run(() => _settlements.PartySignAsync(id, request, UserId, ct));

    [HttpPost("settlements/{id:guid}/confirm")]
    [HasPermission("prosecution.settlement.confirm")]
    public Task<IActionResult> Confirm(Guid id, [FromBody] ConfirmSettlementRequest request, CancellationToken ct) =>
        Run(() => _settlements.ConfirmAsync(id, request, UserId, ct));

    [HttpPost("settlements/{id:guid}/scanned")]
    [HasPermission("prosecution.settlement.confirm")]
    [RequestSizeLimit(SettlementService.MaxScanBytes + 64 * 1024)]
    public Task<IActionResult> UploadScanned(Guid id, IFormFile file, CancellationToken ct) =>
        Run(() => _settlements.UploadScannedAsync(id, file, UserId, ct));

    [HttpPost("settlements/{id:guid}/void")]
    [HasPermission("prosecution.settlement.confirm")]
    public Task<IActionResult> Void(Guid id, [FromBody] VoidSettlementRequest request, CancellationToken ct) =>
        Run(() => _settlements.VoidAsync(id, request.Reason, UserId, ct));

    [HttpGet("settlements/{id:guid}/pdf")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> Pdf(Guid id, CancellationToken ct)
    {
        try
        {
            var (pdf, fileName) = await _settlements.GeneratePdfAsync(id, ct);
            return File(pdf, "application/pdf", fileName);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
    }

    [HttpGet("settlements/{id:guid}/scanned")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> Scanned(Guid id, CancellationToken ct)
    {
        try
        {
            var file = await _settlements.OpenScannedAsync(id, ct);
            return file == null ? NotFound(new { message = "No signed copy was uploaded." }) : File(file.Value.Stream, file.Value.MimeType, file.Value.FileName);
        }
        catch (KeyNotFoundException ex) { return NotFound(new { message = ex.Message }); }
    }

    // ── Saved signatures: drivers and owners (signature.manage to change) ────

    [HttpGet("signatures/{ownerType}/{ownerId:guid}/meta")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> SignatureMeta(string ownerType, Guid ownerId, CancellationToken ct)
    {
        if (!IsPartyType(ownerType)) return BadRequest(new { message = "Unknown signature owner type." });
        var s = await _signatures.FindAsync(ownerType, ownerId, ct);
        return Ok(new SignatureMetaDto { Exists = s != null, UpdatedAt = s?.UpdatedAt });
    }

    [HttpGet("signatures/{ownerType}/{ownerId:guid}")]
    [HasPermission("prosecution.read")]
    public async Task<IActionResult> SignatureImage(string ownerType, Guid ownerId, CancellationToken ct)
    {
        if (!IsPartyType(ownerType)) return BadRequest(new { message = "Unknown signature owner type." });
        return await ImageResult(ownerType, ownerId, ct);
    }

    [HttpPut("signatures/{ownerType}/{ownerId:guid}")]
    [HasPermission("signature.manage")]
    public Task<IActionResult> SaveSignature(string ownerType, Guid ownerId, [FromBody] SaveSignatureRequest request, CancellationToken ct)
    {
        if (!IsPartyType(ownerType)) return Task.FromResult<IActionResult>(BadRequest(new { message = "Unknown signature owner type." }));
        return Run(async () =>
        {
            var s = await _signatures.SaveAsync(ownerType, ownerId, request.SignatureDataUrl, UserId, ct);
            return new SignatureMetaDto { Exists = true, UpdatedAt = s.UpdatedAt };
        });
    }

    [HttpDelete("signatures/{ownerType}/{ownerId:guid}")]
    [HasPermission("signature.manage")]
    public async Task<IActionResult> DeleteSignature(string ownerType, Guid ownerId, CancellationToken ct)
    {
        if (!IsPartyType(ownerType)) return BadRequest(new { message = "Unknown signature owner type." });
        await _signatures.DeleteAsync(ownerType, ownerId, ct);
        return NoContent();
    }

    // ── The signed-in officer's own signature ────────────────────────────────

    [HttpGet("me/signature/meta")]
    public async Task<IActionResult> MySignatureMeta(CancellationToken ct)
    {
        var (exists, updatedAt) = await _signatures.UserSignatureMetaAsync(UserId, ct);
        return Ok(new SignatureMetaDto { Exists = exists, UpdatedAt = updatedAt });
    }

    // SSO accounts read and write the signature shared through auth-api; local accounts keep theirs here.
    [HttpGet("me/signature")]
    public async Task<IActionResult> MySignature(CancellationToken ct)
    {
        var image = await _signatures.UserSignatureImageAsync(UserId, ct);
        if (image == null) return NotFound(new { message = "No saved signature." });
        Response.Headers.CacheControl = "no-store";
        return File(image, "image/png");
    }

    [HttpPut("me/signature")]
    public Task<IActionResult> SaveMySignature([FromBody] SaveSignatureRequest request, CancellationToken ct) =>
        Run(async () =>
        {
            var updatedAt = await _signatures.SaveUserSignatureAsync(UserId, request.SignatureDataUrl, ct);
            return new SignatureMetaDto { Exists = true, UpdatedAt = updatedAt };
        });

    [HttpDelete("me/signature")]
    public async Task<IActionResult> DeleteMySignature(CancellationToken ct)
    {
        try { await _signatures.DeleteUserSignatureAsync(UserId, ct); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { message = ex.Message }); }
        return NoContent();
    }

    // Officers' signatures are only reachable through /me, never by id.
    private static bool IsPartyType(string ownerType) =>
        ownerType is SignatureOwnerTypes.Driver or SignatureOwnerTypes.VehicleOwner;

    private async Task<IActionResult> ImageResult(string ownerType, Guid ownerId, CancellationToken ct)
    {
        var stream = await _signatures.OpenAsync(ownerType, ownerId, ct);
        if (stream == null) return NotFound(new { message = "No saved signature." });
        Response.Headers.CacheControl = "no-store";
        return File(stream, "image/png");
    }
}
