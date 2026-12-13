using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models.Weighing;
using TruLoad.Backend.Models.CaseManagement;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Models.Financial;
using TruLoad.Backend.DTOs.Weighing;
using TruLoad.Backend.Services.Interfaces.Infrastructure;
using TruLoad.Backend.Services.Implementations.Infrastructure.PdfDocuments;

namespace TruLoad.Backend.Services.Implementations.Infrastructure;

public class QuestPdfService : IPdfService
{
    private readonly TruLoadDbContext _context;
    private readonly Repositories.Weighing.Interfaces.IToleranceRepository _toleranceRepository;
    private readonly Prosecution.SignatureService _signatures;

    public QuestPdfService(TruLoadDbContext context, Repositories.Weighing.Interfaces.IToleranceRepository toleranceRepository,
        Prosecution.SignatureService signatures)
    {
        _context = context;
        _toleranceRepository = toleranceRepository;
        _signatures = signatures;
        // License is registered in Program.cs
    }

    public async Task<byte[]> GenerateWeightTicketAsync(WeighingTransaction transaction)
    {
        string? organizationName = null;
        string? tenantType = null;
        string? orgLogoFile = null;
        string? primaryColor = null;
        string? secondaryColor = null;
        string? organizationAddress = null;
        string? organizationContact = null;

        if (transaction.StationId != Guid.Empty)
        {
            var org = await _context.Stations
                .Where(s => s.Id == transaction.StationId)
                .Select(s => new {
                    s.Organization!.Name,
                    s.Organization.TenantType,
                    s.Organization.LogoUrl,
                    s.Organization.PrimaryColor,
                    s.Organization.SecondaryColor,
                    s.Organization.StreetAddress,
                    s.Organization.PoBox,
                    s.Organization.City,
                    s.Organization.Country,
                    s.Organization.ContactPhone,
                    s.Organization.ContactEmail,
                    s.Organization.Website,
                })
                .FirstOrDefaultAsync();

            if (org != null)
            {
                organizationName = org.Name;
                tenantType = org.TenantType;
                primaryColor = org.PrimaryColor;
                secondaryColor = org.SecondaryColor;
                if (!string.IsNullOrEmpty(org.LogoUrl))
                    orgLogoFile = Path.GetFileName(org.LogoUrl);

                var addressParts = new List<string?> { org.StreetAddress };
                if (!string.IsNullOrWhiteSpace(org.PoBox)) addressParts.Add($"P.O Box {org.PoBox}");
                if (!string.IsNullOrWhiteSpace(org.City) || !string.IsNullOrWhiteSpace(org.Country))
                    addressParts.Add(string.Join(", ", new[] { org.City, org.Country }.Where(v => !string.IsNullOrWhiteSpace(v))));
                organizationAddress = string.Join(", ", addressParts.Where(v => !string.IsNullOrWhiteSpace(v)));
                if (string.IsNullOrWhiteSpace(organizationAddress)) organizationAddress = null;

                var contactParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(org.ContactPhone)) contactParts.Add($"Mobile: {org.ContactPhone}");
                if (!string.IsNullOrWhiteSpace(org.ContactEmail)) contactParts.Add($"Email: {org.ContactEmail}");
                if (!string.IsNullOrWhiteSpace(org.Website)) contactParts.Add($"Web: {org.Website}");
                organizationContact = contactParts.Count > 0 ? string.Join(" | ", contactParts) : null;
            }
        }

        int operationalToleranceKg = transaction.OperationalAllowanceUsed;
        int gvwToleranceKg = transaction.GvwToleranceKg;
        string gvwToleranceDisplay = transaction.GvwToleranceDisplay ?? "0%";
        string axleToleranceDisplay = transaction.AxleToleranceDisplay ?? "0%";

        var weighingOfficer = await _signatures.ResolveUserSignerAsync(transaction.WeighedByUserId);

        return await Task.Run(() =>
        {
            var document = new WeightTicketDocument(
                transaction, organizationName, tenantType, orgLogoFile,
                operationalToleranceKg, primaryColor, secondaryColor,
                gvwToleranceKg, gvwToleranceDisplay, axleToleranceDisplay,
                organizationAddress, organizationContact);
            document.WithSigner("Weighing Officer", weighingOfficer);
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateCommercialWeightTicketAsync(CommercialWeighingResultDto result, Guid stationId)
    {
        // Resolve organization info from station for branding
        string? organizationName = null;
        string? orgLogoFile = null;
        string? primaryColor = null;
        string? secondaryColor = null;
        if (stationId != Guid.Empty)
        {
            var orgInfo = await _context.Stations
                .Where(s => s.Id == stationId)
                .Select(s => new {
                    s.Organization!.Name,
                    s.Organization.LogoUrl,
                    s.Organization.PrimaryColor,
                    s.Organization.SecondaryColor
                })
                .FirstOrDefaultAsync();
            organizationName = orgInfo?.Name;
            primaryColor = orgInfo?.PrimaryColor;
            secondaryColor = orgInfo?.SecondaryColor;
            if (!string.IsNullOrEmpty(orgInfo?.LogoUrl))
                orgLogoFile = Path.GetFileName(orgInfo.LogoUrl);
        }

        // Interim = first weight captured but second weight not yet done
        var isInterim = result.SecondWeightKg == null && result.FirstWeightKg != null;

        return await Task.Run(() =>
        {
            var document = new CommercialWeightTicketDocument(
                result, organizationName, orgLogoFile, primaryColor, secondaryColor, isInterim: isInterim);
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateProhibitionOrderAsync(ProhibitionOrder order)
    {
        // ProhibitionOrder is a legal document - keeps Kenya Police + Court of Arms logos
        var issuer = await _signatures.ResolveUserSignerAsync(order.IssuedById);
        return await Task.Run(() =>
        {
            var document = new ProhibitionOrderDocument(order);
            document.WithSigner("Authorized Officer", issuer);
            return document.Generate();
        });
    }

    public async Task<byte[]> GeneratePermitAsync(Permit permit)
    {
        return await Task.Run(() =>
        {
            var document = new PermitDocument(permit);
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateLoadCorrectionMemoAsync(Guid caseRegisterId, WeighingTransaction originalWeighing, WeighingTransaction reweighing)
    {
        return await Task.Run(async () =>
        {
            // Get case number for the document
            var caseRegister = await _context.CaseRegisters
                .Where(c => c.Id == caseRegisterId)
                .Select(c => c.CaseNo)
                .FirstOrDefaultAsync();

            // Resolve org logo from station
            string? orgLogoFile = null;
            if (originalWeighing.StationId.HasValue && originalWeighing.StationId.Value != Guid.Empty)
                orgLogoFile = await ResolveOrgLogoFromStationAsync(originalWeighing.StationId.Value);

            var document = new LoadCorrectionMemoDocument(
                originalWeighing,
                reweighing,
                caseRegister ?? caseRegisterId.ToString(),
                orgLogoFile);
            // The officer who carried out the reweigh signs as supervising officer.
            document.WithSigner("Supervising Officer", await _signatures.ResolveUserSignerAsync(reweighing.WeighedByUserId));
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateComplianceCertificateAsync(Guid caseRegisterId, WeighingTransaction reweighing)
    {
        return await Task.Run(async () =>
        {
            // Get case number for the document
            var caseRegister = await _context.CaseRegisters
                .Where(c => c.Id == caseRegisterId)
                .Select(c => c.CaseNo)
                .FirstOrDefaultAsync();

            var certificateNo = $"COMP-{caseRegister ?? caseRegisterId.ToString()}";

            // Resolve org logo and name from station
            string? orgLogoFile = null;
            string? certOrgName = null;
            if (reweighing.StationId.HasValue && reweighing.StationId.Value != Guid.Empty)
            {
                orgLogoFile = await ResolveOrgLogoFromStationAsync(reweighing.StationId.Value);
                certOrgName = await _context.Stations
                    .Where(s => s.Id == reweighing.StationId.Value)
                    .Select(s => s.Organization!.Name)
                    .FirstOrDefaultAsync();
            }

            var document = new ComplianceCertificateDocument(
                reweighing,
                caseRegister ?? caseRegisterId.ToString(),
                certificateNo,
                orgLogoFile,
                certOrgName);
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateSpecialReleaseCertificateAsync(SpecialRelease specialRelease)
    {
        string? orgLogoFile = null;
        string? organizationName = null;
        string? organizationAddress = null;
        string? organizationContact = null;

        var weighingId = specialRelease.CaseRegister?.WeighingId;
        if (weighingId.HasValue && weighingId.Value != Guid.Empty)
        {
            var stationId = specialRelease.CaseRegister?.Weighing?.StationId
                ?? await _context.WeighingTransactions
                    .Where(w => w.Id == weighingId.Value)
                    .Select(w => w.StationId)
                    .FirstOrDefaultAsync();

            if (stationId.HasValue && stationId.Value != Guid.Empty)
            {
                var org = await _context.Stations
                    .Where(s => s.Id == stationId.Value)
                    .Select(s => new {
                        s.Organization!.Name,
                        s.Organization.LogoUrl,
                        s.Organization.StreetAddress,
                        s.Organization.PoBox,
                        s.Organization.City,
                        s.Organization.Country,
                        s.Organization.ContactPhone,
                        s.Organization.ContactEmail,
                        s.Organization.Website,
                    })
                    .FirstOrDefaultAsync();

                if (org != null)
                {
                    organizationName = org.Name;
                    if (!string.IsNullOrEmpty(org.LogoUrl))
                        orgLogoFile = Path.GetFileName(org.LogoUrl);

                    var addressParts = new List<string?> { org.StreetAddress };
                    if (!string.IsNullOrWhiteSpace(org.PoBox)) addressParts.Add($"P.O Box {org.PoBox}");
                    if (!string.IsNullOrWhiteSpace(org.City) || !string.IsNullOrWhiteSpace(org.Country))
                        addressParts.Add(string.Join(", ", new[] { org.City, org.Country }.Where(v => !string.IsNullOrWhiteSpace(v))));
                    organizationAddress = string.Join(", ", addressParts.Where(v => !string.IsNullOrWhiteSpace(v)));
                    if (string.IsNullOrWhiteSpace(organizationAddress)) organizationAddress = null;

                    var contactParts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(org.ContactPhone)) contactParts.Add($"Mobile: {org.ContactPhone}");
                    if (!string.IsNullOrWhiteSpace(org.ContactEmail)) contactParts.Add($"Email: {org.ContactEmail}");
                    if (!string.IsNullOrWhiteSpace(org.Website)) contactParts.Add($"Web: {org.Website}");
                    organizationContact = contactParts.Count > 0 ? string.Join(" | ", contactParts) : null;
                }
            }
        }

        return await Task.Run(() =>
        {
            var document = new SpecialReleaseCertificateDocument(
                specialRelease, orgLogoFile, organizationName, organizationAddress, organizationContact);
            return document.Generate();
        });
    }

    public async Task<byte[]> GenerateChargeSheetAsync(Guid prosecutionCaseId, CancellationToken ct = default)
    {
        var prosecutionCase = await _context.ProsecutionCases
            .Include(p => p.CaseRegister)
            .Include(p => p.Weighing)
                .ThenInclude(w => w!.Vehicle)
            .Include(p => p.Weighing)
                .ThenInclude(w => w!.Station)
            .Include(p => p.ProsecutionOfficer)
            .Include(p => p.Act)
            .FirstOrDefaultAsync(p => p.Id == prosecutionCaseId && p.DeletedAt == null, ct)
            ?? throw new InvalidOperationException($"Prosecution case {prosecutionCaseId} not found");

        var document = new ChargeSheetDocument(prosecutionCase, prosecutionCase.CaseRegister);
        document.WithSigner("Prosecution Officer", await _signatures.ResolveUserSignerAsync(prosecutionCase.ProsecutionOfficerId, ct));
        return document.Generate();
    }

    public async Task<byte[]> GenerateCourtMinutesAsync(Guid hearingId, CancellationToken ct = default)
    {
        var hearing = await _context.CourtHearings
            .Include(h => h.CaseRegister)
            .Include(h => h.HearingType)
            .Include(h => h.HearingStatus)
            .Include(h => h.HearingOutcome)
            .FirstOrDefaultAsync(h => h.Id == hearingId && h.DeletedAt == null, ct)
            ?? throw new InvalidOperationException($"Court hearing {hearingId} not found");

        var document = new CourtMinutesDocument(hearing, hearing.CaseRegister);
        return document.Generate();
    }

    public async Task<byte[]> GenerateCoverPageAsync(Guid caseRegisterId, CancellationToken ct = default)
    {
        var caseRegister = await _context.CaseRegisters
            .Include(c => c.Weighing)
                .ThenInclude(w => w!.Station)
            .Include(c => c.ComplainantOfficer)
            .Include(c => c.DetentionStation)
            .Include(c => c.CourtHearings)
                .ThenInclude(h => h.HearingType)
            .FirstOrDefaultAsync(c => c.Id == caseRegisterId && c.DeletedAt == null, ct)
            ?? throw new InvalidOperationException($"Case register {caseRegisterId} not found");

        // Resolve court name
        var courtName = caseRegister.CourtId.HasValue
            ? await _context.Set<Models.CaseManagement.Court>()
                .Where(c => c.Id == caseRegister.CourtId.Value)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(ct) ?? "N/A"
            : "N/A";

        // Resolve investigating officer
        var investigatingOfficer = caseRegister.InvestigatingOfficerId.HasValue
            ? await _context.Users
                .Where(u => u.Id == caseRegister.InvestigatingOfficerId.Value)
                .Select(u => new { u.FullName })
                .FirstOrDefaultAsync(ct)
            : null;

        // Resolve driver (accused) info
        var driver = caseRegister.DriverId.HasValue
            ? await _context.Set<Models.Weighing.Driver>()
                .Where(d => d.Id == caseRegister.DriverId.Value)
                .Select(d => new { d.FullNames, d.Surname })
                .FirstOrDefaultAsync(ct)
            : null;
        var accusedName = driver != null ? $"{driver.FullNames} {driver.Surname}".Trim() : string.Empty;

        // Resolve prosecution case for charge details
        var prosecutionCase = await _context.ProsecutionCases
            .Include(p => p.Act)
            .Include(p => p.ProsecutionOfficer)
            .FirstOrDefaultAsync(p => p.CaseRegisterId == caseRegisterId && p.DeletedAt == null, ct);

        // Build hearing entries
        var hearings = caseRegister.CourtHearings
            .OrderBy(h => h.HearingDate)
            .Select(h => new CoverPageHearing
            {
                Date = h.HearingDate,
                Time = h.HearingTime,
                TypeCode = MapHearingTypeCode(h.HearingType?.Code),
                Comments = h.MinuteNotes ?? string.Empty
            })
            .ToList();

        var stationName = caseRegister.DetentionStation?.Name
            ?? caseRegister.Weighing?.Station?.Name
            ?? "N/A";

        var data = new CoverPageData
        {
            PoliceCaseFileNo = caseRegister.PoliceCaseFileNo ?? "N/A",
            ObNo = caseRegister.ObNo ?? "N/A",
            CourtFileNo = caseRegister.CourtCaseNo ?? "N/A",
            CourtName = courtName,
            PoliceStation = stationName,
            Division = string.Empty,
            Province = string.Empty,
            Hearings = hearings,
            ComplainantName = caseRegister.ComplainantOfficer?.FullName ?? string.Empty,
            AccusedName = accusedName,
            ChargeAndSection = prosecutionCase?.Act?.Name ?? caseRegister.ViolationDetails ?? "N/A",
            ResultOfCase = caseRegister.ClosingReason ?? string.Empty,
            InvestigatingOfficerName = investigatingOfficer?.FullName ?? string.Empty,
            CourtProsecutor = prosecutionCase?.ProsecutionOfficer?.FullName ?? string.Empty,
        };

        var document = new CoverPageDocument(data);
        return document.Generate();
    }

    /// <summary>
    /// Maps hearing type codes to cover page abbreviations.
    /// M = Mention, H = Hearing, POG = Plea of Guilty, PONGE = Plea of Not Guilty
    /// </summary>
    private static string MapHearingTypeCode(string? code)
    {
        if (string.IsNullOrEmpty(code)) return string.Empty;
        return code.ToUpperInvariant() switch
        {
            "MENTION" => "M",
            "HEARING" => "H",
            "PLEA_OF_GUILTY" or "POG" => "POG",
            "PLEA_OF_NOT_GUILTY" or "PONGE" => "PONGE",
            _ => code
        };
    }

    public async Task<byte[]> GenerateInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
    {
        var invoice = await _context.Invoices
            .Include(i => i.ProsecutionCase)
                .ThenInclude(p => p!.CaseRegister)
            .Include(i => i.ProsecutionCase)
                .ThenInclude(p => p!.Weighing)
                    .ThenInclude(w => w!.Station)
            .Include(i => i.Receipts)
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.DeletedAt == null, ct)
            ?? throw new InvalidOperationException($"Invoice {invoiceId} not found");

        // Resolve org details (name, address, contact, payment config, logo) from station's organization
        string? organizationName = null;
        string? organizationAddress = null;
        string? organizationContact = null;
        string? orgLogoFile = null;
        InvoiceDocument.OrgPaymentConfig? paymentConfig = null;

        var stationId = invoice.ProsecutionCase?.Weighing?.StationId;
        if (stationId.HasValue && stationId.Value != Guid.Empty)
        {
            var org = await _context.Stations
                .Where(s => s.Id == stationId.Value)
                .Select(s => new
                {
                    s.Organization!.Name,
                    s.Organization.LogoUrl,
                    s.Organization.StreetAddress,
                    s.Organization.PoBox,
                    s.Organization.City,
                    s.Organization.Country,
                    s.Organization.ContactPhone,
                    s.Organization.ContactEmail,
                    s.Organization.Website,
                    s.Organization.PaymentBankName,
                    s.Organization.PaymentBankBranch,
                    s.Organization.PaymentBankAccountNumber,
                    s.Organization.PaymentMpesaPaybillNumber,
                    s.Organization.PaymentMpesaTillNumber,
                })
                .FirstOrDefaultAsync(ct);

            if (org != null)
            {
                organizationName = org.Name;
                if (!string.IsNullOrEmpty(org.LogoUrl))
                    orgLogoFile = Path.GetFileName(org.LogoUrl);

                // Build formatted address from structured fields
                var addressParts = new List<string?> { org.StreetAddress };
                if (!string.IsNullOrWhiteSpace(org.PoBox))
                    addressParts.Add($"P.O Box {org.PoBox}");
                if (!string.IsNullOrWhiteSpace(org.City) || !string.IsNullOrWhiteSpace(org.Country))
                    addressParts.Add(string.Join(", ", new[] { org.City, org.Country }.Where(v => !string.IsNullOrWhiteSpace(v))));
                organizationAddress = string.Join(", ", addressParts.Where(v => !string.IsNullOrWhiteSpace(v)));
                if (string.IsNullOrWhiteSpace(organizationAddress)) organizationAddress = null;

                // Build contact line: Mobile | Email | Web
                var contactParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(org.ContactPhone)) contactParts.Add($"Mobile: {org.ContactPhone}");
                if (!string.IsNullOrWhiteSpace(org.ContactEmail)) contactParts.Add($"Email: {org.ContactEmail}");
                if (!string.IsNullOrWhiteSpace(org.Website)) contactParts.Add($"Web: {org.Website}");
                organizationContact = contactParts.Count > 0 ? string.Join(" | ", contactParts) : null;

                paymentConfig = new InvoiceDocument.OrgPaymentConfig(
                    org.PaymentBankName,
                    org.PaymentBankBranch,
                    org.PaymentBankAccountNumber,
                    org.PaymentMpesaPaybillNumber,
                    org.PaymentMpesaTillNumber);
            }
        }

        // Commercial/treasury invoices should not show the eCitizen secondary logo
        var showSecondaryLogo = invoice.InvoiceType != "commercial_weighing_fee";
        var document = new InvoiceDocument(invoice, organizationName, organizationAddress, organizationContact, orgLogoFile: orgLogoFile, showSecondaryLogo: showSecondaryLogo, paymentConfig: paymentConfig);
        document.WithSigner("Issuing Officer", await _signatures.ResolveUserSignerAsync(await ResolveInvoiceIssuerAsync(invoice, ct), ct));
        return document.Generate();
    }

    public async Task<byte[]> GenerateReceiptAsync(Guid receiptId, CancellationToken ct = default)
    {
        var receipt = await _context.Receipts
            .Include(r => r.Invoice)
                .ThenInclude(i => i!.ProsecutionCase)
                    .ThenInclude(p => p!.CaseRegister)
            .Include(r => r.Invoice)
                .ThenInclude(i => i!.ProsecutionCase)
                    .ThenInclude(p => p!.Weighing)
                        .ThenInclude(w => w!.Vehicle)
            .Include(r => r.Invoice)
                .ThenInclude(i => i!.ProsecutionCase)
                    .ThenInclude(p => p!.Weighing)
                        .ThenInclude(w => w!.Station)
            .Include(r => r.Invoice)
                .ThenInclude(i => i!.Receipts)
            .Include(r => r.ReceivedBy)
            .FirstOrDefaultAsync(r => r.Id == receiptId && r.DeletedAt == null, ct)
            ?? throw new InvalidOperationException($"Receipt {receiptId} not found");

        // Resolve org details (name, address, contact, logo) from station's organization
        string? receiptOrgName = null;
        string? receiptOrgAddress = null;
        string? receiptOrgContact = null;
        string? orgLogoFile = null;

        var stationId = receipt.Invoice?.ProsecutionCase?.Weighing?.StationId;
        if (stationId.HasValue && stationId.Value != Guid.Empty)
        {
            var org = await _context.Stations
                .Where(s => s.Id == stationId.Value)
                .Select(s => new
                {
                    s.Organization!.Name,
                    s.Organization.LogoUrl,
                    s.Organization.StreetAddress,
                    s.Organization.PoBox,
                    s.Organization.City,
                    s.Organization.Country,
                    s.Organization.ContactPhone,
                    s.Organization.ContactEmail,
                    s.Organization.Website,
                })
                .FirstOrDefaultAsync(ct);

            if (org != null)
            {
                receiptOrgName = org.Name;
                if (!string.IsNullOrEmpty(org.LogoUrl))
                    orgLogoFile = Path.GetFileName(org.LogoUrl);

                var addressParts = new List<string?> { org.StreetAddress };
                if (!string.IsNullOrWhiteSpace(org.PoBox))
                    addressParts.Add($"P.O Box {org.PoBox}");
                if (!string.IsNullOrWhiteSpace(org.City) || !string.IsNullOrWhiteSpace(org.Country))
                    addressParts.Add(string.Join(", ", new[] { org.City, org.Country }.Where(v => !string.IsNullOrWhiteSpace(v))));
                receiptOrgAddress = string.Join(", ", addressParts.Where(v => !string.IsNullOrWhiteSpace(v)));
                if (string.IsNullOrWhiteSpace(receiptOrgAddress)) receiptOrgAddress = null;

                var contactParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(org.ContactPhone)) contactParts.Add($"Mobile: {org.ContactPhone}");
                if (!string.IsNullOrWhiteSpace(org.ContactEmail)) contactParts.Add($"Email: {org.ContactEmail}");
                if (!string.IsNullOrWhiteSpace(org.Website)) contactParts.Add($"Web: {org.Website}");
                receiptOrgContact = contactParts.Count > 0 ? string.Join(" | ", contactParts) : null;
            }
        }

        // Commercial/treasury receipts should not show the eCitizen secondary logo
        var showSecondaryLogo = receipt.Invoice?.InvoiceType != "commercial_weighing_fee";
        var document = new ReceiptDocument(receipt, receiptOrgName, receiptOrgAddress, receiptOrgContact, orgLogoFile: orgLogoFile, showSecondaryLogo: showSecondaryLogo);
        document.WithSigner("Cashier/Receiving Officer", await _signatures.ResolveUserSignerAsync(receipt.ReceivedById, ct));
        return document.Generate();
    }

    /// <summary>
    /// The officer who signs an invoice. Invoices carry no issuer of their own: an enforcement
    /// invoice is issued under its prosecution case, so the prosecution officer signs; a commercial
    /// invoice follows its weighing, so the weighing officer signs. The officer is fixed by the
    /// record, so the same signature prints whoever downloads the invoice.
    /// </summary>
    private async Task<Guid?> ResolveInvoiceIssuerAsync(Invoice invoice, CancellationToken ct)
    {
        if (invoice.ProsecutionCaseId is { } caseId)
        {
            var officer = await _context.ProsecutionCases.AsNoTracking()
                .Where(p => p.Id == caseId).Select(p => (Guid?)p.ProsecutionOfficerId).FirstOrDefaultAsync(ct);
            if (officer is { } o && o != Guid.Empty) return o;
        }
        if (invoice.WeighingId is { } weighingId)
        {
            return await _context.WeighingTransactions.AsNoTracking()
                .Where(w => w.Id == weighingId).Select(w => (Guid?)w.WeighedByUserId).FirstOrDefaultAsync(ct);
        }
        return null;
    }

    /// <summary>
    /// Resolves the organization logo filename from a station's organization.
    /// Extracts the filename from Organization.LogoUrl for use in PDF rendering.
    /// </summary>
    private async Task<string?> ResolveOrgLogoFromStationAsync(Guid stationId)
    {
        if (stationId == Guid.Empty) return null;

        var logoUrl = await _context.Stations
            .Where(s => s.Id == stationId)
            .Select(s => s.Organization!.LogoUrl)
            .FirstOrDefaultAsync();

        return !string.IsNullOrEmpty(logoUrl) ? Path.GetFileName(logoUrl) : null;
    }
}
