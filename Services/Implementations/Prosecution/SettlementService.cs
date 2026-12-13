using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.Prosecution;
using TruLoad.Backend.Models.Infrastructure;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Models.System;
using TruLoad.Backend.Models.Weighing;
using TruLoad.Backend.Services.Interfaces.Infrastructure;

namespace TruLoad.Backend.Services.Implementations.Prosecution;

/// <summary>
/// Out-of-court settlements (KURA's "Out of court settlement, Driver / Owner" form).
///
/// Flow per defendant: create (form prefilled from the case, weighing, driver, owner and
/// prosecution) -> the party signs (saved signature reused or a new one drawn) -> the officer
/// confirms by signing, which numbers the document. A signed paper copy can be uploaded instead,
/// which confirms it in one step. When the organisation requires it (see
/// <see cref="SettlementSettings"/>), the station-level invoice waits for a confirmed settlement.
/// </summary>
public class SettlementService
{
    public const long MaxScanBytes = 10 * 1024 * 1024;

    private readonly TruLoadDbContext _context;
    private readonly SignatureService _signatures;
    private readonly IBlobStorageService _blobs;
    private readonly IDocumentNumberService _numbers;
    private readonly ILogger<SettlementService> _logger;

    public SettlementService(
        TruLoadDbContext context,
        SignatureService signatures,
        IBlobStorageService blobs,
        IDocumentNumberService numbers,
        ILogger<SettlementService> logger)
    {
        _context = context;
        _signatures = signatures;
        _blobs = blobs;
        _numbers = numbers;
        _logger = logger;
    }

    private sealed record CaseFacts(
        Models.CaseManagement.CaseRegister Case,
        WeighingTransaction? Weighing,
        Vehicle? Vehicle,
        Driver? Driver,
        VehicleOwner? Owner,
        ProsecutionCase? Prosecution);

    private async Task<CaseFacts> LoadCaseAsync(Guid caseId, CancellationToken ct)
    {
        var caseRegister = await _context.CaseRegisters
            .Include(c => c.Weighing).ThenInclude(w => w!.Transporter)
            .Include(c => c.Weighing).ThenInclude(w => w!.Station)
            .FirstOrDefaultAsync(c => c.Id == caseId && c.DeletedAt == null, ct)
            ?? throw new KeyNotFoundException("Case not found.");

        var weighing = caseRegister.Weighing;
        var vehicle = await _context.Vehicles
            .Include(v => v.Owner)
            .Include(v => v.AxleConfiguration)
            .FirstOrDefaultAsync(v => v.Id == caseRegister.VehicleId, ct);

        var driverId = caseRegister.DriverId ?? weighing?.DriverId;
        var driver = driverId.HasValue
            ? await _context.Drivers.FirstOrDefaultAsync(d => d.Id == driverId.Value, ct)
            : null;

        // Owner: the vehicle's owner, else an owner already added to the case as a defendant.
        var owner = vehicle?.Owner;
        if (owner == null)
        {
            var ownerPartyId = await _context.CaseParties
                .Where(p => p.CaseRegisterId == caseId && p.VehicleOwnerId != null && p.IsCurrentlyActive)
                .Select(p => p.VehicleOwnerId)
                .FirstOrDefaultAsync(ct);
            if (ownerPartyId.HasValue)
                owner = await _context.VehicleOwners.FirstOrDefaultAsync(o => o.Id == ownerPartyId.Value, ct);
        }

        var prosecution = await _context.ProsecutionCases
            .Where(p => p.CaseRegisterId == caseId && p.DeletedAt == null)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return new CaseFacts(caseRegister, weighing, vehicle, driver, owner, prosecution);
    }

    private static (string First, string Surname) SplitName(string? fullName)
    {
        var parts = (fullName ?? string.Empty).Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => (string.Empty, string.Empty),
            1 => (parts[0], string.Empty),
            _ => (parts[0], parts[1])
        };
    }

    private static decimal PerPartyFeeKes(CaseFacts f) =>
        // Driver and owner are jointly liable, so the prosecution total is two party fees.
        f.Prosecution != null ? Math.Round(f.Prosecution.TotalFeeKes / 2m, 2) : f.Weighing?.TotalFeeKes ?? 0m;

    private static int ConvictionNumber(CaseFacts f) => (f.Prosecution?.OffenseCount ?? 0) >= 1 ? 2 : 1;

    public async Task<SettlementPrefillDto> GetPrefillAsync(Guid caseId, Guid officerUserId, CancellationToken ct = default)
    {
        var f = await LoadCaseAsync(caseId, ct);
        var settings = await SettlementSettings.LoadAsync(_context, f.Case.OrganizationId, ct);
        var existing = await _context.CaseSettlements
            .Where(s => s.CaseRegisterId == caseId && s.Status != SettlementStatuses.Void && s.DeletedAt == null)
            .ToListAsync(ct);
        var transporter = f.Weighing?.Transporter?.Name;

        var parties = new List<SettlementPrefillPartyDto>();

        var driverSettlement = existing.FirstOrDefault(s => s.PartyRole == SettlementPartyRoles.Driver);
        parties.Add(new SettlementPrefillPartyDto
        {
            PartyRole = SettlementPartyRoles.Driver,
            OwnerType = SignatureOwnerTypes.Driver,
            OwnerId = f.Driver?.Id,
            Form = new SettlementFormDto
            {
                FirstName = f.Driver?.FullNames ?? string.Empty,
                Surname = f.Driver?.Surname ?? string.Empty,
                IdNumber = f.Driver?.IdNumber ?? string.Empty,
                Gender = f.Driver?.Gender,
                Nationality = f.Driver?.Nationality,
                Address = f.Driver?.Address,
                TransporterName = transporter
            },
            HasSavedSignature = f.Driver != null && await _signatures.FindAsync(SignatureOwnerTypes.Driver, f.Driver.Id, ct) != null,
            ExistingSettlementId = driverSettlement?.Id,
            ExistingStatus = driverSettlement?.Status
        });

        var (ownerFirst, ownerSurname) = SplitName(f.Owner?.FullName);
        var ownerSettlement = existing.FirstOrDefault(s => s.PartyRole == SettlementPartyRoles.Owner);
        var coveredByDriver = driverSettlement != null && ReadSnapshot(driverSettlement).DriverIsOwner;
        parties.Add(new SettlementPrefillPartyDto
        {
            PartyRole = SettlementPartyRoles.Owner,
            OwnerType = SignatureOwnerTypes.VehicleOwner,
            OwnerId = f.Owner?.Id,
            Form = new SettlementFormDto
            {
                FirstName = ownerFirst,
                Surname = ownerSurname,
                IdNumber = f.Owner?.IdNoOrPassport ?? string.Empty,
                Gender = f.Owner?.Gender,
                Nationality = f.Owner?.Nationality,
                Address = f.Owner?.Address,
                TransporterName = transporter
            },
            HasSavedSignature = f.Owner != null && await _signatures.FindAsync(SignatureOwnerTypes.VehicleOwner, f.Owner.Id, ct) != null,
            CoveredByDriver = coveredByDriver,
            ExistingSettlementId = ownerSettlement?.Id,
            ExistingStatus = ownerSettlement?.Status
        });

        return new SettlementPrefillDto
        {
            CaseId = caseId,
            TicketNumber = f.Weighing?.TicketNumber ?? string.Empty,
            VehicleRegNo = f.Weighing?.VehicleRegNumber ?? f.Vehicle?.RegNo ?? string.Empty,
            VehicleMake = f.Vehicle?.Make,
            AxleCount = f.Vehicle?.AxleConfiguration?.AxleNumber ?? 0,
            GvwKg = f.Weighing?.GvwMeasuredKg ?? 0,
            LegalLimitKg = f.Weighing?.GvwPermissibleKg ?? 0,
            ToleranceKg = f.Weighing?.GvwToleranceKg ?? 0,
            OverloadKg = f.Weighing?.OverloadKg ?? 0,
            ConvictionNumber = ConvictionNumber(f),
            PerPartyFeeKes = PerPartyFeeKes(f),
            OffenceTextDriver = settings.OffenceTextDriver,
            OffenceTextOwner = settings.OffenceTextOwner,
            RequiredBeforeInvoice = settings.RequiredBeforeInvoice,
            OfficerHasSavedSignature = await _signatures.FindAsync(SignatureOwnerTypes.User, officerUserId, ct) != null,
            Parties = parties
        };
    }

    public async Task<List<SettlementDto>> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        var rows = await _context.CaseSettlements
            .Where(s => s.CaseRegisterId == caseId && s.DeletedAt == null)
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task<CaseSettlement> GetAsync(Guid id, CancellationToken ct = default) =>
        await _context.CaseSettlements.FirstOrDefaultAsync(s => s.Id == id && s.DeletedAt == null, ct)
        ?? throw new KeyNotFoundException("Settlement not found.");

    /// <summary>Creates the party's draft, or refreshes it while still a draft (idempotent per case and party).</summary>
    public async Task<SettlementDto> CreateOrUpdateDraftAsync(Guid caseId, CreateSettlementRequest request, Guid userId, CancellationToken ct = default)
    {
        if (!SettlementPartyRoles.IsValid(request.PartyRole))
            throw new ArgumentException("partyRole must be 'driver' or 'owner'.");
        var form = request.Form ?? new SettlementFormDto();
        if (string.IsNullOrWhiteSpace(form.FirstName) || string.IsNullOrWhiteSpace(form.IdNumber))
            throw new ArgumentException("First name and ID or passport number are required.");

        var f = await LoadCaseAsync(caseId, ct);
        var settings = await SettlementSettings.LoadAsync(_context, f.Case.OrganizationId, ct);

        var settlement = await _context.CaseSettlements.FirstOrDefaultAsync(s =>
            s.CaseRegisterId == caseId && s.PartyRole == request.PartyRole
            && s.Status != SettlementStatuses.Void && s.DeletedAt == null, ct);
        if (settlement != null && settlement.Status != SettlementStatuses.Draft)
            throw new InvalidOperationException("This party has already signed. Void the settlement first to start again.");

        var driverIsOwner = request.PartyRole == SettlementPartyRoles.Driver && request.DriverIsOwner;
        if (request.PartyRole == SettlementPartyRoles.Owner)
        {
            var driverSettlement = await _context.CaseSettlements.FirstOrDefaultAsync(s =>
                s.CaseRegisterId == caseId && s.PartyRole == SettlementPartyRoles.Driver
                && s.Status != SettlementStatuses.Void && s.DeletedAt == null, ct);
            if (driverSettlement != null && ReadSnapshot(driverSettlement).DriverIsOwner)
                throw new InvalidOperationException("The driver signed as the owner as well, so no separate owner settlement is needed.");
        }

        Guid? driverId = null, ownerId = null;
        if (request.PartyRole == SettlementPartyRoles.Driver)
        {
            var driver = f.Driver ?? throw new InvalidOperationException("Link a driver to the case before recording the driver's settlement.");
            FillDriverGaps(driver, form);
            driverId = driver.Id;
        }
        else
        {
            var owner = await ResolveOwnerAsync(f, form, ct);
            ownerId = owner.Id;
        }

        var snapshot = new SettlementSnapshot
        {
            PartyRole = request.PartyRole,
            DriverIsOwner = driverIsOwner,
            OwnerOffenceText = driverIsOwner ? settings.OffenceTextOwner : null,
            Form = form,
            CaseNo = f.Case.CaseNo,
            TicketNumber = f.Weighing?.TicketNumber ?? string.Empty,
            VehicleRegNo = f.Weighing?.VehicleRegNumber ?? f.Vehicle?.RegNo ?? string.Empty,
            VehicleMake = f.Vehicle?.Make,
            AxleCount = f.Vehicle?.AxleConfiguration?.AxleNumber ?? 0,
            GvwKg = f.Weighing?.GvwMeasuredKg ?? 0,
            LegalLimitKg = f.Weighing?.GvwPermissibleKg ?? 0,
            ToleranceKg = f.Weighing?.GvwToleranceKg ?? 0,
            OverloadKg = f.Weighing?.OverloadKg ?? 0,
            ConvictionNumber = ConvictionNumber(f),
            PerPartyFeeKes = PerPartyFeeKes(f),
            OffenceText = request.PartyRole == SettlementPartyRoles.Driver ? settings.OffenceTextDriver : settings.OffenceTextOwner,
            StationName = f.Weighing?.Station?.Name,
            WeighedAt = f.Weighing?.WeighedAt ?? f.Case.CreatedAt
        };

        if (settlement == null)
        {
            settlement = new CaseSettlement
            {
                CaseRegisterId = caseId,
                PartyRole = request.PartyRole,
                OrganizationId = f.Case.OrganizationId,
                StationId = f.Weighing?.StationId
            };
            _context.CaseSettlements.Add(settlement);
        }
        settlement.ProsecutionCaseId = f.Prosecution?.Id;
        settlement.PartyDriverId = driverId;
        settlement.PartyVehicleOwnerId = ownerId;
        settlement.CasePartyId = await _context.CaseParties
            .Where(p => p.CaseRegisterId == caseId && p.IsCurrentlyActive
                        && (driverId.HasValue ? p.DriverId == driverId : p.VehicleOwnerId == ownerId))
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);
        settlement.FormSnapshotJson = JsonSerializer.Serialize(snapshot);
        settlement.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(ct);
        return ToDto(settlement);
    }

    public async Task<SettlementDto> PartySignAsync(Guid id, SignSettlementRequest request, Guid userId, CancellationToken ct = default)
    {
        var s = await GetAsync(id, ct);
        if (s.Status != SettlementStatuses.Draft)
            throw new InvalidOperationException("Only a draft settlement can be signed by the party.");
        if (!request.AcknowledgedPayment || !request.AcknowledgedEducation)
            throw new ArgumentException("The party must accept both the fine payment and the education statements.");

        var (ownerType, ownerId) = s.PartyRole == SettlementPartyRoles.Driver
            ? (SignatureOwnerTypes.Driver, s.PartyDriverId)
            : (SignatureOwnerTypes.VehicleOwner, s.PartyVehicleOwnerId);

        s.PartySignatureBlobPath = await _signatures.CopyToDocumentAsync(
            ownerType, ownerId, request.UseSavedSignature, request.SignatureDataUrl, request.SaveToProfile,
            $"settlements/{s.CaseRegisterId}/{s.Id}", userId, ct);
        s.AcknowledgedPayment = true;
        s.AcknowledgedEducation = true;
        s.PartySignedAt = DateTime.UtcNow;
        s.Method = SettlementMethods.Digital;
        s.Status = SettlementStatuses.PartySigned;
        s.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        return ToDto(s);
    }

    public async Task<SettlementDto> ConfirmAsync(Guid id, ConfirmSettlementRequest request, Guid userId, CancellationToken ct = default)
    {
        var s = await GetAsync(id, ct);
        if (s.Status != SettlementStatuses.PartySigned)
            throw new InvalidOperationException("The party must sign before the officer confirms.");

        s.OfficerSignatureBlobPath = await _signatures.CopyToDocumentAsync(
            SignatureOwnerTypes.User, userId, request.UseSavedSignature, request.SignatureDataUrl, request.SaveToProfile,
            $"settlements/{s.CaseRegisterId}/{s.Id}", userId, ct);
        await MarkConfirmedAsync(s, userId, ct);
        await _context.SaveChangesAsync(ct);
        return ToDto(s);
    }

    /// <summary>Uploads a signed paper copy (PDF, JPG or PNG up to 10 MB), which confirms the settlement.</summary>
    public async Task<SettlementDto> UploadScannedAsync(Guid id, IFormFile file, Guid userId, CancellationToken ct = default)
    {
        var s = await GetAsync(id, ct);
        if (s.Status is SettlementStatuses.Confirmed or SettlementStatuses.Void)
            throw new InvalidOperationException("This settlement is already confirmed or void.");
        if (file.Length <= 0 || file.Length > MaxScanBytes)
            throw new ArgumentException("The file must be between 1 byte and 10 MB.");

        await using var input = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        var (mime, ext) = DetectScanType(bytes)
            ?? throw new ArgumentException("Only PDF, JPG or PNG files are accepted.");

        buffer.Position = 0;
        var (path, checksum, size) = await _blobs.SaveAsync(buffer, $"{Guid.NewGuid():N}{ext}", $"settlements/{s.CaseRegisterId}/{s.Id}", ct);
        var document = new Document
        {
            FileName = Path.GetFileName(file.FileName),
            MimeType = mime,
            FileSize = size,
            FilePath = path,
            Checksum = checksum,
            DocumentType = DocumentTypes.OutOfCourtSettlement,
            RelatedEntityType = "case_settlement",
            RelatedEntityId = s.Id,
            UploadedById = userId
        };
        _context.Documents.Add(document);

        s.ScannedDocumentId = document.Id;
        s.Method = SettlementMethods.Scanned;
        s.AcknowledgedPayment = true;
        s.AcknowledgedEducation = true;
        s.PartySignedAt ??= DateTime.UtcNow;
        await MarkConfirmedAsync(s, userId, ct);
        await _context.SaveChangesAsync(ct);
        return ToDto(s);
    }

    public async Task<(Stream Stream, string MimeType, string FileName)?> OpenScannedAsync(Guid id, CancellationToken ct = default)
    {
        var s = await GetAsync(id, ct);
        if (s.ScannedDocumentId == null) return null;
        var doc = await _context.Documents.FirstOrDefaultAsync(d => d.Id == s.ScannedDocumentId, ct);
        if (doc == null || !await _blobs.ExistsAsync(doc.FilePath, ct)) return null;
        return (await _blobs.GetFileStreamAsync(doc.FilePath, ct), doc.MimeType, doc.FileName);
    }

    public async Task<SettlementDto> VoidAsync(Guid id, string reason, Guid userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required to void a settlement.");
        var s = await GetAsync(id, ct);
        if (s.Status == SettlementStatuses.Void)
            return ToDto(s);
        if (s.ProsecutionCaseId.HasValue && await _context.ProsecutionCases.AnyAsync(p => p.Id == s.ProsecutionCaseId && p.Status == "paid", ct))
            throw new InvalidOperationException("The fine has been paid, so this settlement can no longer be voided.");

        s.Status = SettlementStatuses.Void;
        s.VoidReason = reason.Trim();
        s.VoidedAt = DateTime.UtcNow;
        s.VoidedByUserId = userId;
        s.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        return ToDto(s);
    }

    /// <summary>
    /// Invoice gate. When the organisation requires a settlement before the station-level invoice,
    /// at least one defendant (driver or owner) must have a confirmed settlement on the case.
    /// Returns the reason it is blocked, or null when the invoice may be generated.
    /// </summary>
    public static async Task<string?> GetInvoiceBlockReasonAsync(TruLoadDbContext db, ProsecutionCase prosecution, CancellationToken ct = default)
    {
        var settings = await SettlementSettings.LoadAsync(db, prosecution.OrganizationId, ct);
        if (!settings.RequiredBeforeInvoice) return null;

        var confirmed = await db.CaseSettlements.AnyAsync(s =>
            s.CaseRegisterId == prosecution.CaseRegisterId && s.Status == SettlementStatuses.Confirmed && s.DeletedAt == null, ct);
        return confirmed
            ? null
            : "A signed out-of-court settlement is required before the invoice can be generated. " +
              "Record the driver's or owner's settlement and confirm it, or upload the signed form.";
    }

    /// <summary>Renders the settlement document with the organisation's branding and both signatures.</summary>
    public async Task<(byte[] Pdf, string FileName)> GeneratePdfAsync(Guid id, CancellationToken ct = default)
    {
        var s = await GetAsync(id, ct);
        var snapshot = ReadSnapshot(s);

        var org = await _context.Organizations.IgnoreQueryFilters()
            .Where(o => o.Id == s.OrganizationId)
            .Select(o => new { o.Name, o.LogoUrl, o.StreetAddress, o.PoBox, o.City, o.Country, o.ContactPhone, o.ContactEmail, o.Website })
            .FirstOrDefaultAsync(ct);

        string? address = null, contact = null, logo = null;
        if (org != null)
        {
            var parts = new List<string?> { org.StreetAddress };
            if (!string.IsNullOrWhiteSpace(org.PoBox)) parts.Add($"P.O Box {org.PoBox}");
            parts.Add(string.Join(", ", new[] { org.City, org.Country }.Where(v => !string.IsNullOrWhiteSpace(v))));
            address = string.Join(", ", parts.Where(v => !string.IsNullOrWhiteSpace(v)));
            var contacts = new List<string>();
            if (!string.IsNullOrWhiteSpace(org.ContactPhone)) contacts.Add($"Mobile: {org.ContactPhone}");
            if (!string.IsNullOrWhiteSpace(org.ContactEmail)) contacts.Add($"Email: {org.ContactEmail}");
            if (!string.IsNullOrWhiteSpace(org.Website)) contacts.Add($"Web: {org.Website}");
            contact = contacts.Count > 0 ? string.Join(" | ", contacts) : null;
            logo = string.IsNullOrWhiteSpace(org.LogoUrl) ? null : Path.GetFileName(org.LogoUrl);
        }

        // Traffic Act GVW bands, first and second conviction, from the fee schedule table.
        var now = DateTime.UtcNow;
        var feeRows = await _context.AxleFeeSchedules.AsNoTracking()
            .Where(f => f.LegalFramework == "TRAFFIC_ACT" && f.FeeType == "GVW" && f.IsActive
                        && f.EffectiveFrom <= now && (f.EffectiveTo == null || f.EffectiveTo > now))
            .ToListAsync(ct);
        var bands = feeRows
            .GroupBy(f => new { f.OverloadMinKg, f.OverloadMaxKg })
            .OrderBy(g => g.Key.OverloadMinKg)
            .Select(g => new Infrastructure.PdfDocuments.OutOfCourtSettlementDocument.FineBand(
                g.Key.OverloadMinKg,
                g.Key.OverloadMaxKg,
                g.FirstOrDefault(f => f.ConvictionNumber == 1)?.FlatFeeKes ?? 0m,
                g.FirstOrDefault(f => f.ConvictionNumber == 2)?.FlatFeeKes ?? 0m))
            .ToList();

        var document = new Infrastructure.PdfDocuments.OutOfCourtSettlementDocument(
            s, snapshot,
            await _signatures.ReadBlobAsync(s.PartySignatureBlobPath, ct),
            await _signatures.ReadBlobAsync(s.OfficerSignatureBlobPath, ct),
            bands, org?.Name, logo, address, contact);
        var pdf = await Task.Run(document.Generate, ct);
        return (pdf, $"OutOfCourtSettlement_{s.DocumentNumber ?? s.Id.ToString()}.pdf");
    }

    public SettlementSnapshot ReadSnapshot(CaseSettlement s) =>
        JsonSerializer.Deserialize<SettlementSnapshot>(s.FormSnapshotJson) ?? new SettlementSnapshot();

    private async Task MarkConfirmedAsync(CaseSettlement s, Guid userId, CancellationToken ct)
    {
        var officer = await _context.Users.Where(u => u.Id == userId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        s.OfficerUserId = userId;
        s.OfficerName = officer;
        s.ConfirmedAt = DateTime.UtcNow;
        s.Status = SettlementStatuses.Confirmed;
        s.UpdatedAt = DateTime.UtcNow;
        s.DocumentNumber ??= await _numbers.GenerateNumberAsync(s.OrganizationId, s.StationId, DocumentTypes.OutOfCourtSettlement);
    }

    private static void FillDriverGaps(Driver driver, SettlementFormDto form)
    {
        // Only empty fields are filled; existing driver details are never overwritten here.
        if (string.IsNullOrWhiteSpace(driver.IdNumber)) driver.IdNumber = form.IdNumber.Trim();
        if (string.IsNullOrWhiteSpace(driver.Gender) && !string.IsNullOrWhiteSpace(form.Gender)) driver.Gender = form.Gender.Trim();
        if (string.IsNullOrWhiteSpace(driver.Nationality) && !string.IsNullOrWhiteSpace(form.Nationality)) driver.Nationality = form.Nationality.Trim();
        if (string.IsNullOrWhiteSpace(driver.Address) && !string.IsNullOrWhiteSpace(form.Address)) driver.Address = form.Address.Trim();
    }

    private async Task<VehicleOwner> ResolveOwnerAsync(CaseFacts f, SettlementFormDto form, CancellationToken ct)
    {
        var owner = f.Owner;
        var idNumber = form.IdNumber.Trim();
        if (owner == null)
        {
            // IdNoOrPassport is unique, so an owner already on record is reused.
            owner = await _context.VehicleOwners.FirstOrDefaultAsync(o => o.IdNoOrPassport == idNumber, ct);
            if (owner == null)
            {
                owner = new VehicleOwner
                {
                    FullName = $"{form.FirstName.Trim()} {form.Surname?.Trim()}".Trim(),
                    IdNoOrPassport = idNumber,
                    Gender = form.Gender?.Trim(),
                    Nationality = form.Nationality?.Trim(),
                    Address = form.Address?.Trim()
                };
                _context.VehicleOwners.Add(owner);
            }
            if (f.Vehicle != null && f.Vehicle.OwnerId == null)
                f.Vehicle.OwnerId = owner.Id;
            return owner;
        }

        if (string.IsNullOrWhiteSpace(owner.IdNoOrPassport)) owner.IdNoOrPassport = idNumber;
        if (string.IsNullOrWhiteSpace(owner.Gender) && !string.IsNullOrWhiteSpace(form.Gender)) owner.Gender = form.Gender.Trim();
        if (string.IsNullOrWhiteSpace(owner.Nationality) && !string.IsNullOrWhiteSpace(form.Nationality)) owner.Nationality = form.Nationality.Trim();
        if (string.IsNullOrWhiteSpace(owner.Address) && !string.IsNullOrWhiteSpace(form.Address)) owner.Address = form.Address.Trim();
        return owner;
    }

    private static (string Mime, string Ext)? DetectScanType(byte[] b)
    {
        if (b.Length >= 5 && b[0] == 0x25 && b[1] == 0x50 && b[2] == 0x44 && b[3] == 0x46 && b[4] == 0x2D) return ("application/pdf", ".pdf");
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ("image/png", ".png");
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ("image/jpeg", ".jpg");
        return null;
    }

    private SettlementDto ToDto(CaseSettlement s)
    {
        var snapshot = ReadSnapshot(s);
        return new SettlementDto
        {
            Id = s.Id,
            CaseRegisterId = s.CaseRegisterId,
            ProsecutionCaseId = s.ProsecutionCaseId,
            PartyRole = s.PartyRole,
            Status = s.Status,
            Method = s.Method,
            DocumentNumber = s.DocumentNumber,
            PartyName = $"{snapshot.Form.FirstName} {snapshot.Form.Surname}".Trim(),
            PartySignedAt = s.PartySignedAt,
            ConfirmedAt = s.ConfirmedAt,
            OfficerName = s.OfficerName,
            HasScannedCopy = s.ScannedDocumentId.HasValue,
            VoidReason = s.VoidReason,
            DriverIsOwner = snapshot.DriverIsOwner,
            CreatedAt = s.CreatedAt
        };
    }
}
