using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.CaseManagement;
using TruLoad.Backend.Services.Interfaces.CaseManagement;

namespace TruLoad.Backend.Services.Implementations.CaseManagement;

/// <summary>
/// Aggregates documents from all case-related sources (weighing, prosecution,
/// invoices, receipts, court hearings, subfiles, special releases).
/// </summary>
public class CaseDocumentService : ICaseDocumentService
{
    private readonly TruLoadDbContext _context;

    public CaseDocumentService(TruLoadDbContext context)
    {
        _context = context;
    }

    public async Task<List<CaseDocumentDto>> GetDocumentsByCaseIdAsync(Guid caseRegisterId, CancellationToken ct = default)
    {
        var documents = new List<CaseDocumentDto>();

        var caseRegister = await _context.CaseRegisters
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == caseRegisterId && c.DeletedAt == null, ct);

        if (caseRegister == null) return documents;

        // 1. Weight Ticket (from weighing transaction)
        if (caseRegister.WeighingId.HasValue)
        {
            var weighing = await _context.WeighingTransactions
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == caseRegister.WeighingId && w.DeletedAt == null, ct);

            if (weighing != null)
            {
                documents.Add(new CaseDocumentDto
                {
                    Id = weighing.Id,
                    DocumentType = "WeightTicket",
                    DisplayName = $"Weight Ticket - {weighing.TicketNumber ?? weighing.Id.ToString()[..8]}",
                    ReferenceNo = weighing.TicketNumber,
                    DownloadUrl = $"/api/v1/weighing-transactions/{weighing.Id}/ticket/pdf",
                    Status = weighing.ControlStatus,
                    CreatedAt = weighing.CreatedAt
                });
            }
        }

        // 1b. Prohibition Order
        if (caseRegister.ProhibitionOrderId.HasValue)
        {
            var prohibition = await _context.ProhibitionOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == caseRegister.ProhibitionOrderId && p.DeletedAt == null, ct);

            if (prohibition != null)
            {
                documents.Add(new CaseDocumentDto
                {
                    Id = prohibition.Id,
                    DocumentType = "ProhibitionOrder",
                    DisplayName = $"Prohibition Order - {prohibition.ProhibitionNo}",
                    ReferenceNo = prohibition.ProhibitionNo,
                    DownloadUrl = $"/api/v1/weighing/prohibition-orders/{prohibition.Id}/pdf",
                    Status = prohibition.Status ?? "Open",
                    CreatedAt = prohibition.IssuedAt
                });
            }
        }

        // 2. Prosecution Charge Sheet
        var prosecution = await _context.ProsecutionCases
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.CaseRegisterId == caseRegisterId && p.DeletedAt == null, ct);

        if (prosecution != null)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = prosecution.Id,
                DocumentType = "ChargeSheet",
                DisplayName = $"Charge Sheet - {prosecution.CertificateNo ?? prosecution.Id.ToString()[..8]}",
                ReferenceNo = prosecution.CertificateNo,
                DownloadUrl = $"/api/v1/prosecutions/{prosecution.Id}/charge-sheet",
                Status = prosecution.Status,
                CreatedAt = prosecution.CreatedAt
            });
        }

        // 2b. Out-of-court settlements (confirmed or in progress; void ones stay off the list)
        var settlements = await _context.CaseSettlements
            .AsNoTracking()
            .Where(s => s.CaseRegisterId == caseRegisterId && s.DeletedAt == null && s.Status != "void")
            .ToListAsync(ct);
        foreach (var settlement in settlements)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = settlement.Id,
                DocumentType = "OutOfCourtSettlement",
                DisplayName = $"Out of Court Settlement ({(settlement.PartyRole == "owner" ? "Owner" : "Driver")})"
                              + (settlement.DocumentNumber != null ? $" - {settlement.DocumentNumber}" : string.Empty),
                ReferenceNo = settlement.DocumentNumber,
                DownloadUrl = $"/api/v1/settlements/{settlement.Id}/pdf",
                Status = settlement.Status,
                CreatedAt = settlement.CreatedAt
            });
        }

        // 3. Invoices
        var invoices = await _context.Invoices
            .AsNoTracking()
            .Where(i => i.CaseRegisterId == caseRegisterId && i.DeletedAt == null)
            .ToListAsync(ct);

        foreach (var invoice in invoices)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = invoice.Id,
                DocumentType = "Invoice",
                DisplayName = $"Invoice - {invoice.InvoiceNo}",
                ReferenceNo = invoice.InvoiceNo,
                DownloadUrl = $"/api/v1/invoices/{invoice.Id}/pdf",
                Status = invoice.Status,
                CreatedAt = invoice.CreatedAt
            });
        }

        // 4. Receipts (via invoices)
        var invoiceIds = invoices.Select(i => i.Id).ToList();
        if (invoiceIds.Count > 0)
        {
            var receipts = await _context.Receipts
                .AsNoTracking()
                .Where(r => invoiceIds.Contains(r.InvoiceId) && r.DeletedAt == null)
                .ToListAsync(ct);

            foreach (var receipt in receipts)
            {
                documents.Add(new CaseDocumentDto
                {
                    Id = receipt.Id,
                    DocumentType = "Receipt",
                    DisplayName = $"Receipt - {receipt.ReceiptNo}",
                    ReferenceNo = receipt.ReceiptNo,
                    DownloadUrl = $"/api/v1/receipts/{receipt.Id}/pdf",
                    Status = "Paid",
                    CreatedAt = receipt.CreatedAt
                });
            }
        }

        // 5. Court Minutes (hearings with minute notes)
        var hearings = await _context.CourtHearings
            .AsNoTracking()
            .Where(h => h.CaseRegisterId == caseRegisterId && h.DeletedAt == null && h.MinuteNotes != null)
            .ToListAsync(ct);

        foreach (var hearing in hearings)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = hearing.Id,
                DocumentType = "CourtMinutes",
                DisplayName = $"Court Minutes - {hearing.HearingDate:yyyy-MM-dd}",
                DownloadUrl = $"/api/v1/hearings/{hearing.Id}/minutes",
                CreatedAt = hearing.CreatedAt
            });
        }

        // 6. Special Release Certificates
        var releases = await _context.SpecialReleases
            .AsNoTracking()
            .Include(r => r.ReleaseType)
            .Where(r => r.CaseRegisterId == caseRegisterId && r.DeletedAt == null)
            .ToListAsync(ct);

        foreach (var release in releases)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = release.Id,
                DocumentType = "SpecialReleaseCertificate",
                DisplayName = $"Special Release - {release.CertificateNo ?? release.Id.ToString()[..8]}",
                ReferenceNo = release.CertificateNo,
                DownloadUrl = $"/api/v1/case/special-releases/{release.Id}/certificate/pdf",
                Status = release.IsApproved ? "Approved" : release.IsRejected ? "Rejected" : "Pending",
                CreatedAt = release.CreatedAt
            });
        }

        // 6b. Load Correction Memos (conditional before reweigh, full LCM after)
        var memos = await _context.LoadCorrectionMemos
            .AsNoTracking()
            .Where(m => m.CaseRegisterId == caseRegisterId && m.DeletedAt == null)
            .ToListAsync(ct);

        foreach (var memo in memos)
        {
            var reweighed = memo.ReweighWeighingId.HasValue;
            documents.Add(new CaseDocumentDto
            {
                Id = memo.Id,
                // Distinguish a conditional memo (issued, awaiting reweigh) from a full LCM.
                DocumentType = reweighed ? "LoadCorrectionMemo" : "ConditionalLoadCorrectionMemo",
                DisplayName = (reweighed ? "Load Correction Memo - " : "Conditional Load Correction Memo - ") + memo.MemoNo,
                ReferenceNo = memo.MemoNo,
                // PDF is only renderable once the reweigh exists (see controller).
                DownloadUrl = reweighed ? $"/api/v1/case/memos/{memo.Id}/pdf" : string.Empty,
                Status = memo.ComplianceAchieved ? "Compliant" : reweighed ? "Reweighed" : "Awaiting Reweigh",
                CreatedAt = memo.CreatedAt
            });
        }

        // 6c. Compliance Certificates (issued after a compliant reweigh)
        var certificates = await _context.ComplianceCertificates
            .AsNoTracking()
            .Where(c => c.CaseRegisterId == caseRegisterId && c.DeletedAt == null)
            .ToListAsync(ct);

        foreach (var cert in certificates)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = cert.Id,
                DocumentType = "ComplianceCertificate",
                DisplayName = $"Compliance Certificate - {cert.CertificateNo}",
                ReferenceNo = cert.CertificateNo,
                DownloadUrl = $"/api/v1/case/certificates/{cert.Id}/pdf",
                Status = "Issued",
                CreatedAt = cert.CreatedAt
            });
        }

        // 7. Cover Page (court-escalated cases)
        if (!string.IsNullOrEmpty(caseRegister.CourtCaseNo) || !string.IsNullOrEmpty(caseRegister.PoliceCaseFileNo))
        {
            documents.Add(new CaseDocumentDto
            {
                Id = caseRegister.Id,
                DocumentType = "CoverPage",
                DisplayName = $"Case Cover Page - {caseRegister.CaseNo}",
                ReferenceNo = caseRegister.PoliceCaseFileNo ?? caseRegister.CourtCaseNo,
                DownloadUrl = $"/api/v1/case/{caseRegisterId}/cover-page/pdf",
                Status = "Generated",
                CreatedAt = caseRegister.CreatedAt
            });
        }

        // 8. OB Extract
        if (!string.IsNullOrEmpty(caseRegister.ObExtractFileUrl))
        {
            documents.Add(new CaseDocumentDto
            {
                Id = caseRegister.Id,
                DocumentType = "OBExtract",
                DisplayName = $"OB Extract - {caseRegister.ObNo ?? caseRegister.CaseNo}",
                ReferenceNo = caseRegister.ObNo,
                DownloadUrl = caseRegister.ObExtractFileUrl,
                Status = "Uploaded",
                CreatedAt = caseRegister.CreatedAt
            });
        }

        // 9. Subfiles (uploaded documents)
        var subfiles = await _context.CaseSubfiles
            .AsNoTracking()
            .Where(s => s.CaseRegisterId == caseRegisterId && s.DeletedAt == null)
            .ToListAsync(ct);

        foreach (var subfile in subfiles)
        {
            documents.Add(new CaseDocumentDto
            {
                Id = subfile.Id,
                DocumentType = "Subfile",
                DisplayName = subfile.SubfileName ?? string.Empty,
                DownloadUrl = subfile.FileUrl ?? string.Empty,
                CreatedAt = subfile.CreatedAt
            });
        }

        return documents.OrderByDescending(d => d.CreatedAt).ToList();
    }

    public async Task<CaseDocumentSummaryDto> GetDocumentSummaryAsync(Guid caseRegisterId, CancellationToken ct = default)
    {
        var docs = await GetDocumentsByCaseIdAsync(caseRegisterId, ct);

        return new CaseDocumentSummaryDto
        {
            TotalDocuments = docs.Count,
            WeightTickets = docs.Count(d => d.DocumentType == "WeightTicket"),
            ChargeSheets = docs.Count(d => d.DocumentType == "ChargeSheet"),
            Invoices = docs.Count(d => d.DocumentType == "Invoice"),
            Receipts = docs.Count(d => d.DocumentType == "Receipt"),
            CourtMinutes = docs.Count(d => d.DocumentType == "CourtMinutes"),
            SpecialReleaseCertificates = docs.Count(d => d.DocumentType == "SpecialReleaseCertificate"),
            CoverPages = docs.Count(d => d.DocumentType == "CoverPage"),
            OBExtracts = docs.Count(d => d.DocumentType == "OBExtract"),
            Subfiles = docs.Count(d => d.DocumentType == "Subfile"),
            ProhibitionOrders = docs.Count(d => d.DocumentType == "ProhibitionOrder"),
        };
    }
}
