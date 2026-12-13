using System.IO.Compression;
using System.Text;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models;
using TruLoad.Backend.Services.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Shared;

namespace TruLoad.Backend.Services.BackgroundJobs;

/// <summary>
/// Archives audit log rows older than each organisation's retention period (Common/AuditRetention),
/// then removes them from the database.
///
/// How it stays safe and bounded:
/// <list type="bullet">
/// <item>Runs daily on every database (default and dedicated tenant databases).</item>
/// <item>Per organisation and run, at most <see cref="MaxRowsPerArchive"/> rows, streamed into a
/// gzip CSV on a temporary file (never held in memory). A larger backlog clears over the next runs.</item>
/// <item>Rows are deleted only after the archive is stored and recorded; the record and the deletes
/// share one transaction. A failure leaves the rows in place for the next run.</item>
/// <item>One run at a time across replicas; a failed run retries twice with growing delays, then stops.</item>
/// <item>Tenant admins (users holding <c>system.audit_logs</c>) are emailed a link to the archive.
/// An email failure never undoes the archive; the archive stays listed in the security settings.</item>
/// </list>
/// </summary>
public class AuditLogRetentionJob
{
    public const int MaxRowsPerArchive = 50_000;
    private const int DeleteChunk = 1_000;
    public const string ExportFolder = "audit-exports";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantConnectionStringProvider _connections;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuditLogRetentionJob> _logger;

    public AuditLogRetentionJob(
        IServiceScopeFactory scopeFactory,
        TenantConnectionStringProvider connections,
        IConfiguration configuration,
        ILogger<AuditLogRetentionJob> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _configuration = configuration;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 3600)]
    [AutomaticRetry(Attempts = 2, DelaysInSeconds = new[] { 600, 3600 }, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public Task ExecuteAsync(CancellationToken ct = default) =>
        TenantDatabaseScopes.ForEachDatabaseAsync(_scopeFactory, _connections,
            (sp, label, token) => RunDatabaseAsync(
                sp.GetRequiredService<TruLoadDbContext>(),
                sp.GetRequiredService<IBlobStorageService>(),
                sp.GetRequiredService<INotificationService>(),
                label, token),
            _logger, ct);

    /// <summary>Archives one database. Returns the archives written.</summary>
    public async Task<List<AuditLogExport>> RunDatabaseAsync(
        TruLoadDbContext db, IBlobStorageService blobs, INotificationService notifications, string label, CancellationToken ct)
    {
        var platformSetting = await db.ApplicationSettings.AsNoTracking()
            .Where(s => s.SettingKey == AuditRetention.SettingKey)
            .Select(s => s.SettingValue)
            .FirstOrDefaultAsync(ct);

        var orgs = await db.Organizations.IgnoreQueryFilters().AsNoTracking()
            .Select(o => new { o.Id, o.Code, o.Name, o.MetadataJson })
            .ToListAsync(ct);

        var written = new List<AuditLogExport>();

        // Each organisation on its own retention; rows with no organisation follow the platform default.
        var targets = orgs.Select(o => (Id: (Guid?)o.Id, Code: o.Code, Name: o.Name, Meta: o.MetadataJson, Days: AuditRetention.Resolve(o.MetadataJson, platformSetting)))
            .Append((Id: (Guid?)null, Code: "platform", Name: "Platform", Meta: (string?)null, Days: AuditRetention.Resolve(null, platformSetting)));

        foreach (var target in targets)
        {
            if (target.Days == 0) continue;
            ct.ThrowIfCancellationRequested();

            var cutoff = DateTime.UtcNow.AddDays(-target.Days);
            try
            {
                var export = await ArchiveAsync(db, blobs, target.Id, target.Code, cutoff, target.Days, ct);
                if (export == null) continue;
                written.Add(export);
                _logger.LogInformation("[AuditLogRetentionJob] {Database}/{Org}: archived {Rows} audit rows older than {Days} days to {Path}",
                    label, target.Code, export.RowCount, target.Days, export.BlobPath);

                if (target.Id is { } orgId)
                    await NotifyAdminsAsync(db, notifications, orgId, target.Code, target.Name, target.Meta, export, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One organisation failing never stops the others; its rows stay for the next run.
                _logger.LogError(ex, "[AuditLogRetentionJob] {Database}/{Org}: archive failed; rows kept for the next run", label, target.Code);
            }
        }

        return written;
    }

    /// <summary>Writes the oldest rows past the cutoff to a gzip CSV, stores it, then deletes them.</summary>
    public static async Task<AuditLogExport?> ArchiveAsync(
        TruLoadDbContext db, IBlobStorageService blobs, Guid? organizationId, string orgCode,
        DateTime cutoff, int retentionDays, CancellationToken ct)
    {
        var rows = db.AuditLogs.AsNoTracking()
            .Where(a => a.OrganizationId == organizationId && a.CreatedAt < cutoff)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Take(MaxRowsPerArchive)
            .Select(a => new
            {
                a.Id, a.CreatedAt, a.UserId, UserName = a.User != null ? a.User.FullName : null,
                a.Action, a.ResourceType, a.ResourceId, a.ResourceName, a.Success, a.HttpMethod,
                a.Endpoint, a.StatusCode, a.IpAddress, a.UserAgent, a.DenialReason, a.RequiredPermission,
                a.OldValues, a.NewValues,
            });

        var ids = new List<Guid>();
        DateTime? from = null, to = null;
        var tempPath = Path.Combine(Path.GetTempPath(), $"audit-{Guid.NewGuid():N}.csv.gz");

        try
        {
            await using (var file = File.Create(tempPath))
            await using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
            {
                await writer.WriteLineAsync("created_at_utc,user_id,user_name,action,resource_type,resource_id,resource_name,success,http_method,endpoint,status_code,ip_address,user_agent,denial_reason,required_permission,old_values,new_values,id");
                await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
                {
                    ids.Add(r.Id);
                    from ??= r.CreatedAt;
                    to = r.CreatedAt;
                    await writer.WriteLineAsync(string.Join(',', new[]
                    {
                        r.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"), r.UserId.ToString(), Csv(r.UserName), Csv(r.Action),
                        Csv(r.ResourceType), r.ResourceId?.ToString() ?? "", Csv(r.ResourceName), r.Success ? "true" : "false",
                        Csv(r.HttpMethod), Csv(r.Endpoint), r.StatusCode?.ToString() ?? "", Csv(r.IpAddress), Csv(r.UserAgent),
                        Csv(r.DenialReason), Csv(r.RequiredPermission), Csv(r.OldValues), Csv(r.NewValues), r.Id.ToString(),
                    }));
                }
            }

            if (ids.Count == 0) return null;

            var folder = $"{ExportFolder}/{(organizationId?.ToString() ?? "platform")}";
            var fileName = $"audit-log-{orgCode.ToLowerInvariant()}-{from:yyyyMMdd}-{to:yyyyMMdd}.csv.gz";
            (string Path, string Checksum, long Size) stored;
            await using (var upload = File.OpenRead(tempPath))
                stored = await blobs.SaveAsync(upload, fileName, folder, ct);

            var export = new AuditLogExport
            {
                OrganizationId = organizationId,
                FromUtc = from!.Value,
                ToUtc = to!.Value,
                RowCount = ids.Count,
                BlobPath = stored.Path,
                SizeBytes = stored.Size,
                Sha256 = stored.Checksum,
                RetentionDays = retentionDays,
            };

            // The archive record and the deletes commit together; if either fails the rows stay.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.AuditLogExports.Add(export);
            await db.SaveChangesAsync(ct);
            foreach (var chunk in ids.Chunk(DeleteChunk))
                await db.AuditLogs.Where(a => chunk.Contains(a.Id)).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();

            return export;
        }
        finally
        {
            try { File.Delete(tempPath); } catch { /* temp file only */ }
        }
    }

    private async Task NotifyAdminsAsync(
        TruLoadDbContext db, INotificationService notifications, Guid orgId, string orgCode, string orgName, string? orgMetadata,
        AuditLogExport export, CancellationToken ct)
    {
        try
        {
            var admins = await (
                from u in db.Users.AsNoTracking()
                join ur in db.UserRoles on u.Id equals ur.UserId
                join rp in db.RolePermissions on ur.RoleId equals rp.RoleId
                join p in db.Permissions on rp.PermissionId equals p.Id
                where u.OrganizationId == orgId && u.Email != null && p.Code == "system.audit_logs"
                select new { u.Email, u.FullName }
            ).Distinct().ToListAsync(ct);

            if (admins.Count == 0) return;

            // A tenant on its own domain sets app_base_url in its metadata; others use the platform frontend.
            var baseUrl = (OrganizationMetadataHelper.GetString(orgMetadata, "app_base_url")
                           ?? _configuration["FrontendUrl"] ?? "https://truload.codevertexafrica.com").TrimEnd('/');
            var link = $"{baseUrl}/{orgCode.ToLowerInvariant()}/setup/security?tab=audit";

            foreach (var admin in admins)
            {
                await notifications.SendEmailAsync(
                    "truload/scheduled_report",
                    admin.Email!,
                    string.IsNullOrWhiteSpace(admin.FullName) ? admin.Email! : admin.FullName,
                    new Dictionary<string, object>
                    {
                        ["report_name"] = $"Audit log archive ({export.RowCount:N0} entries)",
                        ["report_module"] = "audit",
                        ["period_from"] = export.FromUtc.ToString("yyyy-MM-dd"),
                        ["period_to"] = export.ToUtc.ToString("yyyy-MM-dd"),
                        ["format"] = "CSV (gzip)",
                        ["generated_at"] = export.CreatedAt.ToString("yyyy-MM-dd HH:mm UTC"),
                        ["download_link"] = link,
                    },
                    $"{orgName}: audit log archive {export.FromUtc:yyyy-MM-dd} to {export.ToUtc:yyyy-MM-dd}",
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[AuditLogRetentionJob] Archive {ExportId} stored, but the admin email failed", export.Id);
        }
    }

    /// <summary>RFC 4180 field: quoted when it holds a comma, quote or line break.</summary>
    public static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
