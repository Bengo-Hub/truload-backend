using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;

namespace TruLoad.Backend.Common;

/// <summary>
/// Per-organisation settings for out-of-court settlements, kept in
/// <c>Organization.MetadataJson</c>. Nothing is copied per tenant: an organisation only stores a
/// key when its admin changes it, otherwise the platform default below applies.
/// </summary>
public static class SettlementSettings
{
    public const string RequiredBeforeInvoiceKey = "settlement_required_before_invoice";
    public const string OffenceTextDriverKey = "settlement_offence_text_driver";
    public const string OffenceTextOwnerKey = "settlement_offence_text_owner";
    public const string RepeatOffenderBasisKey = "repeat_offender_basis";

    public const string RepeatBasisVehicle = "vehicle";
    public const string RepeatBasisVehicleOrParty = "vehicle_or_party";

    /// <summary>Wording from KURA's form for the driver (Traffic Act Cap 403).</summary>
    public const string DefaultOffenceTextDriver =
        "Using a motor vehicle on road with a load greater than the load specified contrary to section 56(1) as read with " +
        "section 58(1) of the Traffic Act and rule no. 41(2) of the Traffic (Amendment) Rules (2008), Chapter 403 Laws of Kenya.";

    /// <summary>Wording from KURA's form for the owner (Traffic Act Cap 403).</summary>
    public const string DefaultOffenceTextOwner =
        "Permitting the use of a laden motor vehicle on the road with a load that exceeds the maximum weight provided for such " +
        "a vehicle contrary to section 55(2) and the Twelfth Schedule as read with section 58(1) and rule no. 41(2) of the " +
        "Traffic (Amendment) Rules, 2008 of the Traffic Act, Chapter 403 Laws of Kenya.";

    public sealed record Values(
        bool RequiredBeforeInvoice,
        bool RequiredIsDefault,
        string OffenceTextDriver,
        string OffenceTextOwner,
        string RepeatOffenderBasis);

    public static Values From(string? metadataJson, string? defaultActCode)
    {
        var required = OrganizationMetadataHelper.GetString(metadataJson, RequiredBeforeInvoiceKey);
        // Default: on where the enforced Act is the Traffic Act (KURA settles at the station on a
        // signed form), off for EAC enforcement. The tenant admin can change it either way.
        var requiredDefault = defaultActCode == null || !defaultActCode.StartsWith("EAC", StringComparison.OrdinalIgnoreCase);
        var basis = OrganizationMetadataHelper.GetString(metadataJson, RepeatOffenderBasisKey);

        return new Values(
            required is null ? requiredDefault : string.Equals(required, "true", StringComparison.OrdinalIgnoreCase),
            required is null,
            NonEmpty(OrganizationMetadataHelper.GetString(metadataJson, OffenceTextDriverKey)) ?? DefaultOffenceTextDriver,
            NonEmpty(OrganizationMetadataHelper.GetString(metadataJson, OffenceTextOwnerKey)) ?? DefaultOffenceTextOwner,
            basis is RepeatBasisVehicleOrParty ? RepeatBasisVehicleOrParty : RepeatBasisVehicle);
    }

    public static async Task<Values> LoadAsync(TruLoadDbContext db, Guid organizationId, CancellationToken ct = default)
    {
        var metadata = organizationId == Guid.Empty
            ? null
            : await db.Organizations.IgnoreQueryFilters()
                .Where(o => o.Id == organizationId).Select(o => o.MetadataJson).FirstOrDefaultAsync(ct);
        var defaultAct = await db.ApplicationSettings
            .Where(s => s.SettingKey == "compliance.default_act_code").Select(s => s.SettingValue).FirstOrDefaultAsync(ct);
        return From(metadata, defaultAct ?? "TRAFFIC_ACT");
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
