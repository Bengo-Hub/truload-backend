namespace TruLoad.Backend.Common;

/// <summary>
/// How long audit log rows stay in the database before they are archived and removed.
/// The tenant admin sets it per organisation (<c>Organization.MetadataJson</c> under
/// <see cref="MetadataKey"/>); the platform default is the application setting
/// <see cref="SettingKey"/>, else <see cref="DefaultDays"/>. Zero keeps rows forever.
/// </summary>
public static class AuditRetention
{
    public const string MetadataKey = "audit_retention_days";
    public const string SettingKey = "audit.retention_days";
    public const int DefaultDays = 365;

    /// <summary>Shortest period accepted, so a typo can never archive recent activity.</summary>
    public const int MinDays = 30;
    public const int MaxDays = 3650;

    /// <summary>Days for an organisation: its own value, else the platform setting, else the default. 0 keeps forever.</summary>
    public static int Resolve(string? organizationMetadataJson, string? platformSetting)
    {
        if (TryParse(OrganizationMetadataHelper.GetString(organizationMetadataJson, MetadataKey), out var own)) return own;
        if (TryParse(platformSetting, out var platform)) return platform;
        return DefaultDays;
    }

    /// <summary>Accepts 0 (keep forever) or a value from <see cref="MinDays"/> to <see cref="MaxDays"/>.</summary>
    public static bool IsValid(int days) => days == 0 || days is >= MinDays and <= MaxDays;

    private static bool TryParse(string? value, out int days) =>
        int.TryParse(value, out days) && IsValid(days);
}
