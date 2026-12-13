using TruLoad.Backend.Models.Weighing;

namespace TruLoad.Backend.Common;

/// <summary>
/// The one definition of "overloaded" for stats, filters, dashboards and reports.
///
/// The compliance engine stores <see cref="WeighingTransaction.OverloadType"/> once per weighing:
/// <list type="bullet">
/// <item><c>gross</c>: only the gross vehicle weight is over its limit after tolerance.</item>
/// <item><c>axle</c>: only one or more axle groups are over (beyond the operational allowance).</item>
/// <item><c>both</c>: gross and at least one axle group are over.</item>
/// <item><c>none</c>: nothing over. An axle group inside the operational allowance stays none.</item>
/// </list>
/// A Traffic Act only tenant (KURA) counts gross overloads; a tenant enforcing the EAC Act as well
/// (KeNHA) reads gross and axle side by side. See <see cref="OverloadReportingMode"/>.
/// </summary>
public static class OverloadTypes
{
    public const string None = "none";
    public const string Gross = "gross";
    public const string Axle = "axle";
    public const string Both = "both";

    /// <summary>Filter values accepted by ticket search, dashboards and reports.</summary>
    public const string FilterAny = "any";
    public const string FilterGross = "gross";
    public const string FilterAxle = "axle";
    public const string FilterAxleOnly = "axle_only";
    public const string FilterGrossOnly = "gross_only";
    public const string FilterBoth = "both";

    public static readonly string[] FilterValues = [FilterAny, FilterGross, FilterGrossOnly, FilterAxle, FilterAxleOnly, FilterBoth];

    /// <summary>Classifies a weighing from its gross overload and its count of overloaded axle groups.</summary>
    public static string Classify(int grossOverloadKg, int axleGroupsOverloaded) =>
        (grossOverloadKg > 0, axleGroupsOverloaded > 0) switch
        {
            (true, true) => Both,
            (true, false) => Gross,
            (false, true) => Axle,
            _ => None,
        };

    /// <summary>True when the stored type counts as a gross overload (gross or both).</summary>
    public static bool IsGross(string? overloadType) => overloadType is Gross or Both;

    /// <summary>True when the stored type counts as an axle overload (axle or both).</summary>
    public static bool IsAxle(string? overloadType) => overloadType is Axle or Both;

    /// <summary>
    /// Applies an overload type filter. Rows weighed before the column existed and not yet
    /// backfilled (null type) fall back to the old rule, so a filter never silently drops them:
    /// gross matches a null type with status Overloaded, axle matches a null type with status Warning.
    /// Unknown values return the query unchanged.
    /// </summary>
    public static IQueryable<WeighingTransaction> ApplyFilter(IQueryable<WeighingTransaction> query, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return query;

        return filter.Trim().ToLowerInvariant() switch
        {
            FilterAny => query.Where(w => (w.OverloadType != null && w.OverloadType != None)
                                          || (w.OverloadType == null && (w.ControlStatus == "Overloaded" || w.ControlStatus == "Warning"))),
            FilterGross => query.Where(w => w.OverloadType == Gross || w.OverloadType == Both
                                            || (w.OverloadType == null && w.ControlStatus == "Overloaded")),
            FilterGrossOnly => query.Where(w => w.OverloadType == Gross),
            FilterAxle => query.Where(w => w.OverloadType == Axle || w.OverloadType == Both
                                           || (w.OverloadType == null && w.ControlStatus == "Warning")),
            FilterAxleOnly => query.Where(w => w.OverloadType == Axle
                                               || (w.OverloadType == null && w.ControlStatus == "Warning")),
            FilterBoth => query.Where(w => w.OverloadType == Both),
            _ => query,
        };
    }

    /// <summary>Display label for a stored overload type.</summary>
    public static string Label(string? overloadType) => overloadType switch
    {
        Gross => "Gross (GVW)",
        Axle => "Axle",
        Both => "Gross and axle",
        None => "None",
        _ => "",
    };
}

/// <summary>
/// Copies the overload split from a compliance result onto the weighing. Used by the live
/// compliance path and by the backfill job, so both store exactly the same thing.
/// </summary>
public static class OverloadClassification
{
    /// <summary>An axle group counts as overloaded only beyond the operational allowance (status OVERLOAD).</summary>
    public const string GroupOverloadStatus = "OVERLOAD";

    public static void Apply(WeighingTransaction transaction, TruLoad.Backend.DTOs.Weighing.WeighingComplianceResultDto result)
    {
        var overloadedGroups = result.GroupResults.Where(g => g.Status == GroupOverloadStatus).ToList();
        transaction.AxleGroupsOverloadedCount = overloadedGroups.Count;
        transaction.AxleOverloadKg = overloadedGroups.Count == 0 ? 0 : overloadedGroups.Max(g => g.OverloadKg);
        transaction.OverloadType = OverloadTypes.Classify((int)result.GvwOverloadKg, overloadedGroups.Count);
    }
}

/// <summary>
/// How a tenant's headline "Overloaded" figure is counted. Stored per organisation in
/// <c>Organization.MetadataJson</c> under <see cref="MetadataKey"/>, editable by the tenant admin.
/// When unset it follows the enforced Act: Traffic Act only gives <see cref="GrossOnly"/>,
/// an EAC Act tenant gives <see cref="Split"/>.
/// </summary>
public static class OverloadReportingMode
{
    public const string MetadataKey = "overload_reporting_mode";

    /// <summary>Headline counts gross overloads only; axle overloads are shown as a separate figure.</summary>
    public const string GrossOnly = "gross";

    /// <summary>Headline counts any overload, with gross, axle only and both broken out.</summary>
    public const string Split = "split";

    /// <summary>Reads the organisation's setting and the database's default Act, then resolves the mode.</summary>
    public static async Task<string> ResolveAsync(TruLoad.Backend.Data.TruLoadDbContext db, Guid organizationId, CancellationToken ct = default)
    {
        string? metadata = null;
        if (organizationId != Guid.Empty)
        {
            metadata = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
                db.Organizations.Where(o => o.Id == organizationId).Select(o => o.MetadataJson), ct);
        }

        var defaultAct = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            db.ApplicationSettings.Where(s => s.SettingKey == "compliance.default_act_code").Select(s => s.SettingValue), ct);

        return Resolve(metadata, defaultAct ?? "TRAFFIC_ACT");
    }

    public static string Resolve(string? organizationMetadataJson, string? defaultActCode)
    {
        var configured = OrganizationMetadataHelper.GetString(organizationMetadataJson, MetadataKey);
        if (configured is GrossOnly or Split) return configured;

        return defaultActCode != null && defaultActCode.StartsWith("EAC", StringComparison.OrdinalIgnoreCase)
            ? Split
            : GrossOnly;
    }
}

/// <summary>
/// What a compliance rate measures. One place computes every rate so the dashboard, station
/// performance and reports always agree.
/// <list type="bullet">
/// <item><see cref="Gvw"/>: weighings whose gross weight is within the limit (axle warnings count as compliant).</item>
/// <item><see cref="Axle"/>: weighings with no axle group overloaded beyond the allowance.</item>
/// <item><see cref="Combined"/>: weighings with neither a gross nor an axle overload.</item>
/// <item><see cref="Strict"/>: only weighings marked Legal; every warning counts against the rate.</item>
/// </list>
/// The default follows the overload reporting mode: gross mode (Traffic Act) uses GVW, split mode (EAC) uses combined.
/// </summary>
public static class ComplianceBasis
{
    public const string Gvw = "gvw";
    public const string Axle = "axle";
    public const string Combined = "combined";
    public const string Strict = "strict";

    public static readonly string[] Values = [Gvw, Axle, Combined, Strict];

    public static string DefaultFor(string reportingMode) =>
        reportingMode == OverloadReportingMode.Split ? Combined : Gvw;

    /// <summary>The requested basis when valid, else the default for the reporting mode.</summary>
    public static string Resolve(string? requested, string reportingMode)
    {
        var value = requested?.Trim().ToLowerInvariant();
        return value != null && Values.Contains(value) ? value : DefaultFor(reportingMode);
    }

    /// <summary>
    /// Compliant count for a basis. <paramref name="grossOverload"/> and <paramref name="axleOverload"/>
    /// both include weighings overloaded on both; <paramref name="axleOnlyOverload"/> excludes them.
    /// </summary>
    public static int Compliant(string basis, int total, int legal, int grossOverload, int axleOverload, int axleOnlyOverload) => basis switch
    {
        Gvw => total - grossOverload,
        Axle => total - axleOverload,
        Combined => total - grossOverload - axleOnlyOverload,
        _ => legal,
    };

    public static decimal Rate(int compliant, int total) =>
        total > 0 ? Math.Round((decimal)Math.Max(compliant, 0) / total * 100, 1) : 0;

    public static decimal Rate(string basis, int total, int legal, int grossOverload, int axleOverload, int axleOnlyOverload) =>
        Rate(Compliant(basis, total, legal, grossOverload, axleOverload, axleOnlyOverload), total);

    public static string Label(string basis) => basis switch
    {
        Gvw => "GVW compliance",
        Axle => "Axle compliance",
        Combined => "GVW and axle compliance",
        _ => "Strict compliance (legal only)",
    };
}
