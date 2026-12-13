using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TruLoad.Backend.Common.Constants;
using TruLoad.Backend.Services.Implementations.Reporting;

namespace TruLoad.Backend.Services.Implementations.Infrastructure.PdfDocuments;

/// <summary>
/// Base class for all PDF document generators.
/// Provides common document structure, branding, logo rendering, and status images.
/// All official documents inherit from this for consistent branding.
/// </summary>
public abstract class BaseDocument
{
    private static readonly string ImagesBasePath = Path.Combine(
        Directory.GetCurrentDirectory(), "wwwroot", "images");

    protected readonly string KuraBlack = BrandingConstants.Colors.KuraBlack;
    protected readonly string KuraBlue = BrandingConstants.Colors.KuraBlue;
    protected readonly string OfficialRed = BrandingConstants.Colors.OfficialRed;
    protected readonly string OfficialGreen = BrandingConstants.Colors.OfficialGreen;

    // Logo sizes - large enough for official documents
    protected const float LogoWidth = 120;
    protected const float LogoHeight = 90;
    protected const float SmallLogoWidth = 80;
    protected const float SmallLogoHeight = 60;

    public abstract byte[] Generate();

    /// <summary>
    /// Resolves the organization logo file to use for document branding.
    /// Commercial documents fall back to the TruLoad logo; enforcement documents fall back to the KURA logo.
    /// </summary>
    public static string ResolveOrgLogo(string? orgLogoFile, bool isCommercial = false)
    {
        // Try org-specific logo first. SVG is explicitly excluded: QuestPDF's Image() decodes via
        // SkiaSharp, which cannot rasterize SVG at all — LoadLogo would hand it raw SVG bytes and
        // crash the whole document with DocumentComposeException("Cannot decode the provided
        // image"). Confirmed live: Organization.LogoUrl can be an .svg (branding assets are often
        // authored as SVG for the web UI), so this isn't a hypothetical edge case — treat an SVG
        // org logo the same as "no usable org logo" and fall through to the raster fallback below.
        if (!string.IsNullOrEmpty(orgLogoFile) &&
            !orgLogoFile.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            var orgPath = Path.Combine(ImagesBasePath, orgLogoFile);
            if (File.Exists(orgPath))
                return orgLogoFile;
        }

        // Commercial: fall back to TruLoad logo, never KURA
        if (isCommercial)
        {
            var truloadPath = Path.Combine(ImagesBasePath, BrandingConstants.Logos.TruLoadLogo);
            if (File.Exists(truloadPath))
                return BrandingConstants.Logos.TruLoadLogo;
            // If TruLoad PNG is also absent, return the name so the header renders without a logo rather than showing KURA
            return BrandingConstants.Logos.TruLoadLogo;
        }

        // Enforcement: try TruLoad then KURA
        var truloadFallback = Path.Combine(ImagesBasePath, BrandingConstants.Logos.TruLoadLogo);
        if (File.Exists(truloadFallback))
            return BrandingConstants.Logos.TruLoadLogo;

        return BrandingConstants.Logos.KuraLogo;
    }

    /// <summary>
    /// Loads an image from wwwroot/images/ as byte array.
    /// Returns null if the file does not exist (graceful degradation).
    /// Public (not just protected) so the Excel report engine (<c>BaseReportGenerator</c>, a
    /// sibling class hierarchy, not a subclass of this one) can reuse the same logo resolution
    /// instead of duplicating the wwwroot/images/ file-loading logic.
    /// </summary>
    public static byte[]? LoadLogo(string fileName)
    {
        var path = Path.Combine(ImagesBasePath, fileName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>
    /// Renders the standard three-column branding row: left logo, centered org info, right logo.
    /// Used by financial documents (Invoice, Receipt) that place their document badge below the org row.
    /// </summary>
    protected void AddOrgBrandingRow(
        ColumnDescriptor col,
        byte[]? primaryLogo,
        byte[]? secondaryLogo,
        string? organizationName,
        string? organizationAddress = null,
        string? organizationContact = null)
    {
        col.Item().Row(row =>
        {
            row.ConstantItem(LogoWidth).AlignMiddle().Column(logoCol =>
            {
                if (primaryLogo != null)
                    logoCol.Item().Width(LogoWidth).Height(LogoHeight).Image(primaryLogo, ImageScaling.FitArea);
            });

            row.RelativeItem().AlignCenter().PaddingHorizontal(5).Column(org =>
            {
                org.Item().AlignCenter().Text(BrandingConstants.Organization.RepublicOfKenya).FontSize(9).SemiBold();
                if (!string.IsNullOrWhiteSpace(organizationName))
                    org.Item().AlignCenter().Text(organizationName).FontSize(12).SemiBold().FontColor(KuraBlue);
                if (!string.IsNullOrWhiteSpace(organizationAddress))
                    org.Item().AlignCenter().Text(organizationAddress).FontSize(8f);
                if (!string.IsNullOrWhiteSpace(organizationContact))
                    org.Item().AlignCenter().Text(organizationContact).FontSize(7.5f);
            });

            row.ConstantItem(LogoWidth).AlignMiddle().Column(logoCol =>
            {
                if (secondaryLogo != null)
                    logoCol.Item().Width(LogoWidth).Height(LogoHeight).Image(secondaryLogo, ImageScaling.FitArea);
            });
        });
    }

    /// <summary>
    /// Composes an official document header with left logo, centered title block, and right logo.
    /// Used by all official documents for consistent branding.
    /// Supports optional organization name display below "REPUBLIC OF KENYA".
    /// </summary>
    protected void ComposeOfficialHeaderWithLogos(
        IContainer container,
        string primaryLogoFile,
        string? secondaryLogoFile,
        string documentTitle,
        string? subtitle = null,
        string? referenceNumber = null,
        string? dateText = null,
        string? titleColor = null,
        string? organizationName = null,
        bool isEnforcement = true,
        string? organizationAddress = null,
        string? organizationContact = null)
    {
        var primaryLogo = LoadLogo(primaryLogoFile);
        var secondaryLogo = secondaryLogoFile != null ? LoadLogo(secondaryLogoFile) : null;
        var headerColor = titleColor ?? KuraBlue;

        container.Column(col =>
        {
            col.Item().Row(row =>
            {
                // Left logo - same fixed box as right for uniform size (right logo is the standard)
                row.ConstantItem(LogoWidth).AlignMiddle().Column(logoCol =>
                {
                    if (primaryLogo != null)
                        logoCol.Item().Width(LogoWidth).Height(LogoHeight).Image(primaryLogo, ImageScaling.FitArea);
                });

                // Center title block
                row.RelativeItem().AlignCenter().PaddingHorizontal(5).Column(center =>
                {
                    if (isEnforcement)
                    {
                        // Government documents: "REPUBLIC OF KENYA" above org name
                        center.Item().AlignCenter().Text(BrandingConstants.Organization.RepublicOfKenya)
                            .FontSize(11).SemiBold();

                        if (!string.IsNullOrEmpty(organizationName))
                        {
                            center.Item().AlignCenter().Text(organizationName)
                                .FontSize(9).SemiBold().FontColor(KuraBlue);
                        }
                    }
                    else
                    {
                        // Commercial tenants: org name as main heading, no "REPUBLIC OF KENYA"
                        if (!string.IsNullOrEmpty(organizationName))
                        {
                            center.Item().AlignCenter().Text(organizationName)
                                .FontSize(11).SemiBold();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(organizationAddress))
                        center.Item().AlignCenter().Text(organizationAddress).FontSize(7.5f);
                    if (!string.IsNullOrWhiteSpace(organizationContact))
                        center.Item().AlignCenter().Text(organizationContact).FontSize(7f);

                    center.Item().AlignCenter().Text(documentTitle)
                        .FontSize(14).Bold().FontColor(headerColor);
                    if (!string.IsNullOrEmpty(subtitle))
                        center.Item().AlignCenter().Text(subtitle).FontSize(9);
                });

                // Right logo - standard size (both logos use same Width x Height for consistent design)
                row.ConstantItem(LogoWidth).AlignMiddle().Column(logoCol =>
                {
                    if (secondaryLogo != null)
                        logoCol.Item().Width(LogoWidth).Height(LogoHeight).Image(secondaryLogo, ImageScaling.FitArea);
                });
            });

            // Reference number and date row
            if (!string.IsNullOrEmpty(referenceNumber) || !string.IsNullOrEmpty(dateText))
            {
                col.Item().PaddingTop(2).Row(row =>
                {
                    if (!string.IsNullOrEmpty(referenceNumber))
                        row.RelativeItem().Text(referenceNumber).FontSize(9).SemiBold();
                    if (!string.IsNullOrEmpty(dateText))
                        row.RelativeItem().AlignRight().Text(dateText).FontSize(9);
                });
            }

            col.Item().PaddingVertical(2).LineHorizontal(1).LineColor(Colors.Black);
        });
    }

    /// <summary>
    /// Composes a triple-logo header: left logo, center coat of arms, right logo.
    /// Used by documents requiring all three official logos.
    /// </summary>
    protected void ComposeTripleLogoHeader(
        IContainer container,
        string leftLogoFile,
        string centerLogoFile,
        string rightLogoFile,
        string documentTitle,
        string? subtitle = null,
        string? referenceNumber = null,
        string? dateText = null,
        string? titleColor = null)
    {
        var leftLogo = LoadLogo(leftLogoFile);
        var centerLogo = LoadLogo(centerLogoFile);
        var rightLogo = LoadLogo(rightLogoFile);
        var headerColor = titleColor ?? KuraBlue;

        container.Column(col =>
        {
            col.Item().Row(row =>
            {
                // Left logo - same fixed box as right for uniform size
                row.ConstantItem(SmallLogoWidth).AlignMiddle().Column(logoCol =>
                {
                    if (leftLogo != null)
                        logoCol.Item().Width(SmallLogoWidth).Height(SmallLogoHeight).Image(leftLogo, ImageScaling.FitArea);
                });

                row.RelativeItem().AlignCenter().PaddingHorizontal(5).Column(center =>
                {
                    if (centerLogo != null)
                        center.Item().AlignCenter().Width(SmallLogoWidth).Height(SmallLogoHeight).Image(centerLogo, ImageScaling.FitArea);

                    center.Item().AlignCenter().Text(BrandingConstants.Organization.RepublicOfKenya)
                        .FontSize(10).SemiBold();
                    center.Item().AlignCenter().Text(documentTitle)
                        .FontSize(13).Bold().FontColor(headerColor);
                    if (!string.IsNullOrEmpty(subtitle))
                        center.Item().AlignCenter().Text(subtitle).FontSize(8);
                });

                // Right logo - same size as left for consistent design
                row.ConstantItem(SmallLogoWidth).AlignMiddle().Column(logoCol =>
                {
                    if (rightLogo != null)
                        logoCol.Item().Width(SmallLogoWidth).Height(SmallLogoHeight).Image(rightLogo, ImageScaling.FitArea);
                });
            });

            if (!string.IsNullOrEmpty(referenceNumber) || !string.IsNullOrEmpty(dateText))
            {
                col.Item().PaddingTop(3).Row(row =>
                {
                    if (!string.IsNullOrEmpty(referenceNumber))
                        row.RelativeItem().Text(referenceNumber).FontSize(10).SemiBold();
                    if (!string.IsNullOrEmpty(dateText))
                        row.RelativeItem().AlignRight().Text(dateText).FontSize(10);
                });
            }

            col.Item().PaddingVertical(3).LineHorizontal(1).LineColor(Colors.Black);
        });
    }

    /// <summary>
    /// Composes a status indicator image based on compliance status.
    /// Uses greenbutton.png for compliant, redbutton.jpg for overloaded, tagged.png for tagged vehicles.
    /// Falls back to colored text if image not found.
    /// </summary>
    protected void ComposeStatusImage(IContainer container, string status, bool isTagged = false)
    {
        string? imageFile;
        string statusText;
        string bgColor;
        string textColor;

        if (isTagged)
        {
            imageFile = "tagged.png";
            statusText = "TAGGED";
            bgColor = "#FEF3C7";
            textColor = "#B45309";
        }
        else
        {
            var normalizedStatus = status?.ToUpperInvariant() ?? "";
            switch (normalizedStatus)
            {
                case "LEGAL" or "COMPLIANT":
                    imageFile = "greenbutton.png";
                    statusText = "LEGAL";
                    bgColor = "#DCFCE7";
                    textColor = OfficialGreen;
                    break;
                case "OVERLOAD" or "OVERLOADED" or "VIOLATION":
                    imageFile = "redbutton.jpg";
                    statusText = "OVERLOADED";
                    bgColor = "#FEE2E2";
                    textColor = OfficialRed;
                    break;
                case "WARNING":
                    imageFile = "tagged.png";
                    statusText = "WARNING";
                    bgColor = "#FEF3C7";
                    textColor = "#B45309";
                    break;
                default:
                    imageFile = null;
                    statusText = status ?? "PENDING";
                    bgColor = "#F3F4F6";
                    textColor = KuraBlack;
                    break;
            }
        }

        var imageBytes = imageFile != null ? LoadLogo(imageFile) : null;

        container.Column(col =>
        {
            if (imageBytes != null)
            {
                col.Item().AlignCenter().Width(40).Height(40).Image(imageBytes, ImageScaling.FitArea);
            }
            col.Item().PaddingTop(3).AlignCenter()
                .Background(bgColor).Padding(5)
                .Text(statusText).FontSize(10).Bold().FontColor(textColor);
        });
    }

    /// <summary>
    /// Composes a conditional cell with color based on compliance status.
    /// Sourced from <see cref="ReportStatusColors"/> - the single shared status/colour mapping
    /// used by both the PDF (here) and Excel (<c>BaseReportGenerator</c>) report engines, so a
    /// status always renders the same colour family regardless of output format.
    /// </summary>
    protected void ComposeConditionalCell(IContainer container, string text, string status)
    {
        var style = ReportStatusColors.Resolve(status);

        container.Background(style.PdfBackgroundHex).Padding(3)
            .Text(text).FontSize(8).FontColor(style.PdfTextHex).SemiBold();
    }

    /// <summary>
    /// Creates standard footer for official documents
    /// </summary>
    protected void ComposeOfficialFooter(IContainer container)
    {
        container.PaddingTop(10).Column(col =>
        {
            col.Item().LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten2);

            col.Item().PaddingTop(3).Row(row =>
            {
                row.RelativeItem().DefaultTextStyle(x => x.FontSize(7)).Text(t =>
                {
                    t.Span("Page ");
                    t.CurrentPageNumber();
                    t.Span(" of ");
                    t.TotalPages();
                });

                row.RelativeItem().AlignCenter().DefaultTextStyle(x => x.FontSize(7).Italic())
                    .Text(BrandingConstants.DocumentFooter.OfficialSealText);

                row.RelativeItem().AlignRight().DefaultTextStyle(x => x.FontSize(7))
                    .Text($"Generated: {DateTime.UtcNow:dd/MM/yyyy HH:mm} EAT");
            });

            col.Item().PaddingTop(2).AlignCenter().DefaultTextStyle(x => x.FontSize(6).Italic())
                .Text(BrandingConstants.DocumentFooter.DisclaimerText);
        });
    }

    /// <summary>
    /// Creates a standard info table row
    /// </summary>
    protected void ComposeInfoRow(IContainer container, string label, string value, bool bold = false)
    {
        container.Row(row =>
        {
            row.ConstantItem(150).Text(label + ":").FontSize(9).SemiBold();

            if (bold)
                row.RelativeItem().Text(value).FontSize(9).SemiBold();
            else
                row.RelativeItem().Text(value).FontSize(9);
        });
    }

    /// <summary>
    /// Creates signature placeholder section
    /// </summary>
    protected void ComposeSignatureBlock(IContainer container, string role, string? officerName = null)
    {
        _signers.TryGetValue(role, out var signer);
        var name = !string.IsNullOrEmpty(officerName) ? officerName : signer?.Name;

        container.Column(c =>
        {
            c.Spacing(3);
            // The officer's saved signature sits on the line; without one the line stays blank for a wet signature.
            if (signer?.Image is { Length: > 0 } image)
                c.Item().Height(34).AlignLeft().Image(image).FitArea();
            c.Item().Text("_______________________________").FontSize(9);
            c.Item().Text(role.ToUpper()).SemiBold().FontSize(8);
            if (!string.IsNullOrEmpty(name))
                c.Item().Text(name).FontSize(8);
            c.Item().Text("Name, Signature & Official Stamp").FontSize(7).Italic();
        });
    }

    private readonly Dictionary<string, DocumentSigner> _signers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sets who signs under a role (the label passed to <see cref="ComposeSignatureBlock"/>), with
    /// their saved signature image when they have one. Set by QuestPdfService before rendering.
    /// </summary>
    public BaseDocument WithSigner(string role, DocumentSigner? signer)
    {
        if (signer != null) _signers[role] = signer;
        return this;
    }
}

/// <summary>An officer named on a document and their saved signature (PNG), if any.</summary>
public sealed record DocumentSigner(string? Name, byte[]? Image);
