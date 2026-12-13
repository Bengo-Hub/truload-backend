namespace TruLoad.Backend.Models;

/// <summary>
/// An archive of audit log rows that passed the organisation's retention period. The rows are
/// written as a gzip CSV to private object storage, and only then deleted from the database.
/// Tenant admins are emailed a link and can download the archive from the security settings.
/// </summary>
public class AuditLogExport
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Null for rows with no organisation (platform events).</summary>
    public Guid? OrganizationId { get; set; }

    /// <summary>Oldest and newest <c>created_at</c> in the archive.</summary>
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    public int RowCount { get; set; }

    /// <summary>Private object storage path of the .csv.gz file.</summary>
    public string BlobPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>Retention in days that applied when the archive was made.</summary>
    public int RetentionDays { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
