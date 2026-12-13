using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TruLoad.Backend.Common.Constants;
using TruLoad.Backend.DTOs.Prosecution;
using TruLoad.Backend.Models.Prosecution;

namespace TruLoad.Backend.Services.Implementations.Infrastructure.PdfDocuments;

/// <summary>
/// Out-of-court settlement acknowledgement, following KURA's "Out of court settlement, Driver /
/// Owner" form: offence wording, the party's details, the weighing facts, the payment and
/// education statements, the party's signature, the officer's confirmation, and the Rule 41(2)
/// excess load fine schedule (read from the fee schedule table, not fixed in code).
/// </summary>
public class OutOfCourtSettlementDocument : BaseDocument
{
    public sealed record FineBand(int MinKg, int? MaxKg, decimal FirstConvictionKes, decimal SecondConvictionKes);

    private readonly CaseSettlement _settlement;
    private readonly SettlementSnapshot _snapshot;
    private readonly byte[]? _partySignature;
    private readonly byte[]? _officerSignature;
    private readonly IReadOnlyList<FineBand> _bands;
    private readonly string? _organizationName;
    private readonly string? _orgLogoFile;
    private readonly string? _organizationAddress;
    private readonly string? _organizationContact;

    public OutOfCourtSettlementDocument(
        CaseSettlement settlement,
        SettlementSnapshot snapshot,
        byte[]? partySignature,
        byte[]? officerSignature,
        IReadOnlyList<FineBand> bands,
        string? organizationName,
        string? orgLogoFile,
        string? organizationAddress,
        string? organizationContact)
    {
        _settlement = settlement;
        _snapshot = snapshot;
        _partySignature = partySignature;
        _officerSignature = officerSignature;
        _bands = bands;
        _organizationName = organizationName;
        _orgLogoFile = orgLogoFile;
        _organizationAddress = organizationAddress;
        _organizationContact = organizationContact;
    }

    public override byte[] Generate()
    {
        return QuestPDF.Fluent.Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(1.2f, Unit.Centimetre);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontSize(9.5f).FontFamily("Inter"));

                page.Header().Element(ComposeHeader);
                page.Content().PaddingVertical(8).Element(ComposeContent);
                page.Footer().Element(ComposeOfficialFooter);
            });
        }).GeneratePdf();
    }

    private void ComposeHeader(IContainer container)
    {
        ComposeOfficialHeaderWithLogos(
            container,
            !string.IsNullOrWhiteSpace(_orgLogoFile) ? _orgLogoFile! : BrandingConstants.Logos.KuraLogo,
            secondaryLogoFile: null,
            "AXLE LOAD CONTROL AND MONITORING",
            subtitle: "OUT OF COURT SETTLEMENT",
            referenceNumber: $"No: {_settlement.DocumentNumber ?? "DRAFT"} | Case No: {_snapshot.CaseNo}",
            dateText: $"Date: {(_settlement.ConfirmedAt ?? _settlement.CreatedAt).AddHours(3):dd/MM/yyyy}",
            organizationName: _organizationName,
            organizationAddress: _organizationAddress,
            organizationContact: _organizationContact);
    }

    private static string Kg(int value) => $"{value:N0} kg";

    private void ComposeContent(IContainer container)
    {
        var form = _snapshot.Form;
        container.Column(col =>
        {
            col.Spacing(6);

            col.Item().Text(_snapshot.DriverIsOwner
                    ? "Out of court settlement for the driver, who is also the owner:"
                    : _snapshot.PartyRole == SettlementPartyRoles.Driver
                        ? "Out of court settlement for the driver:"
                        : "Out of court settlement for the owner:")
                .SemiBold();
            col.Item().Background(Colors.Grey.Lighten4).Padding(6).Text(_snapshot.OffenceText).FontSize(9).Italic();
            if (_snapshot.DriverIsOwner && !string.IsNullOrWhiteSpace(_snapshot.OwnerOffenceText))
                col.Item().Background(Colors.Grey.Lighten4).Padding(6).Text(_snapshot.OwnerOffenceText!).FontSize(9).Italic();

            col.Item().PaddingTop(4).Text("PARTY DETAILS").FontSize(9.5f).SemiBold();
            col.Item().PaddingLeft(8).Column(p =>
            {
                p.Spacing(2);
                ComposeInfoRow(p.Item(), "Transporter / Company", form.TransporterName ?? "-");
                ComposeInfoRow(p.Item(), "First Name", form.FirstName, true);
                ComposeInfoRow(p.Item(), "Surname", string.IsNullOrWhiteSpace(form.Surname) ? "-" : form.Surname, true);
                ComposeInfoRow(p.Item(), "ID Card or Passport No.", form.IdNumber);
                ComposeInfoRow(p.Item(), "Gender", form.Gender ?? "-");
                ComposeInfoRow(p.Item(), "Nationality", form.Nationality ?? "-");
                ComposeInfoRow(p.Item(), "Address", form.Address ?? "-");
            });

            col.Item().PaddingTop(4).Text("WEIGHING DETAILS").FontSize(9.5f).SemiBold();
            col.Item().PaddingLeft(8).Column(w =>
            {
                w.Spacing(2);
                ComposeInfoRow(w.Item(), "Weighing Ticket ID", _snapshot.TicketNumber);
                ComposeInfoRow(w.Item(), "Vehicle Reg. No.", _snapshot.VehicleRegNo, true);
                ComposeInfoRow(w.Item(), "Make", _snapshot.VehicleMake ?? "-");
                ComposeInfoRow(w.Item(), "Number of Axles", _snapshot.AxleCount > 0 ? _snapshot.AxleCount.ToString() : "-");
                ComposeInfoRow(w.Item(), "Gross Vehicle Weight", Kg(_snapshot.GvwKg));
                ComposeInfoRow(w.Item(), "Legal Limit", Kg(_snapshot.LegalLimitKg));
                ComposeInfoRow(w.Item(), "Tolerance", Kg(_snapshot.ToleranceKg));
                ComposeInfoRow(w.Item(), "Overload", Kg(_snapshot.OverloadKg), true);
                if (!string.IsNullOrWhiteSpace(_snapshot.StationName))
                    ComposeInfoRow(w.Item(), "Station", _snapshot.StationName!);
                ComposeInfoRow(w.Item(), "Weighed At", _snapshot.WeighedAt.AddHours(3).ToString("dd/MM/yyyy HH:mm"));
                ComposeInfoRow(w.Item(), "Conviction", _snapshot.ConvictionNumber >= 2 ? "Second or subsequent" : "First");
                ComposeInfoRow(w.Item(), "Fine (this party)", $"KES {_snapshot.PerPartyFeeKes:N2}", true);
            });

            col.Item().PaddingTop(4).Column(a =>
            {
                a.Spacing(3);
                a.Item().Text(t =>
                {
                    t.Span("Payment of Fine: ").SemiBold();
                    t.Span("I acknowledge the violation and am prepared to pay the prescribed fine for the offence as stated in the citation.");
                });
                a.Item().Text(t =>
                {
                    t.Span("Education and Awareness: ").SemiBold();
                    t.Span("I am willing to participate in any educational programmes or seminars related to vehicle overloading and road " +
                           "safety to further enhance my understanding of the issue and prevent similar infractions in the future.");
                });
            });

            col.Item().PaddingTop(8).Row(row =>
            {
                row.RelativeItem().Element(c => ComposeSigned(c,
                    _snapshot.DriverIsOwner ? "Signed (Driver and owner)"
                        : _snapshot.PartyRole == SettlementPartyRoles.Driver ? "Signed (Driver)" : "Signed (Owner)",
                    $"{form.FirstName} {form.Surname}".Trim(),
                    _partySignature,
                    _settlement.PartySignedAt));
                row.ConstantItem(20);
                row.RelativeItem().Element(c => ComposeSigned(c,
                    $"Confirmed By (Operator: {_organizationName ?? "Enforcement Officer"})",
                    _settlement.OfficerName,
                    _officerSignature,
                    _settlement.ConfirmedAt,
                    stampBox: true));
            });

            if (_settlement.Method == SettlementMethods.Scanned)
                col.Item().Text("A signed paper copy of this settlement was uploaded and is kept with the case.").FontSize(8).Italic();

            if (_bands.Count > 0)
            {
                col.Item().PaddingTop(10).AlignCenter()
                    .Text("RULE NO. 41(2) OF THE TRAFFIC (AMENDMENT) RULES, 2008, TRAFFIC ACT CAP 403: EXCESS LOAD FINE SCHEDULE")
                    .FontSize(8.5f).SemiBold();
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.RelativeColumn(3);
                        c.RelativeColumn(2);
                        c.RelativeColumn(2);
                    });
                    table.Header(h =>
                    {
                        h.Cell().Element(HeaderCell).Text("Excess load (kg)");
                        h.Cell().Element(HeaderCell).AlignRight().Text("1st conviction (KES)");
                        h.Cell().Element(HeaderCell).AlignRight().Text("2nd conviction (KES)");
                    });
                    foreach (var band in _bands)
                    {
                        var label = band.MaxKg.HasValue
                            ? $"{band.MinKg:N0} to {band.MaxKg.Value:N0}"
                            : $"{band.MinKg:N0} or more";
                        table.Cell().Element(BodyCell).Text(label);
                        table.Cell().Element(BodyCell).AlignRight().Text($"{band.FirstConvictionKes:N0}");
                        table.Cell().Element(BodyCell).AlignRight().Text($"{band.SecondConvictionKes:N0}");
                    }
                });
            }
        });
    }

    private static IContainer HeaderCell(IContainer c) =>
        c.Background(Colors.Grey.Lighten3).BorderBottom(0.5f).BorderColor(Colors.Grey.Medium).Padding(3).DefaultTextStyle(x => x.FontSize(8).SemiBold());

    private static IContainer BodyCell(IContainer c) =>
        c.BorderBottom(0.3f).BorderColor(Colors.Grey.Lighten2).Padding(3).DefaultTextStyle(x => x.FontSize(8));

    private static void ComposeSigned(IContainer container, string role, string? name, byte[]? signature, DateTime? signedAt, bool stampBox = false)
    {
        container.Column(c =>
        {
            c.Spacing(2);
            c.Item().Text(role).SemiBold().FontSize(8.5f);
            c.Item().Height(55).Border(0.5f).BorderColor(Colors.Grey.Lighten1).Padding(3).AlignMiddle().AlignCenter().Element(box =>
            {
                if (signature != null)
                    box.Image(signature, ImageScaling.FitArea);
                else
                    box.Text(stampBox ? "Sign and stamp" : "Sign").FontSize(7.5f).FontColor(Colors.Grey.Medium);
            });
            if (!string.IsNullOrWhiteSpace(name))
                c.Item().Text(name).FontSize(8.5f);
            if (signedAt.HasValue)
                c.Item().Text($"{signedAt.Value.AddHours(3):dd/MM/yyyy HH:mm}").FontSize(7.5f).FontColor(Colors.Grey.Darken1);
        });
    }
}
