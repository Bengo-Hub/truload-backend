using Hangfire;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.Services.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Weighing;

namespace TruLoad.Backend.Services.BackgroundJobs;

/// <summary>
/// Fills <c>OverloadType</c>, <c>AxleOverloadKg</c>, <c>AxleGroupsOverloadedCount</c> and the
/// stored axle group totals on weighings captured before those columns existed.
///
/// How it stays safe and bounded:
/// <list type="bullet">
/// <item>Runs on every database (default and dedicated tenant databases).</item>
/// <item>Pages of <see cref="BatchSize"/> untyped rows, at most <see cref="MaxBatchesPerRun"/>
/// pages per database per run, with a short pause between pages so live weighing is not starved.
/// Whatever is left is picked up by the next hourly run; once nothing is left a run costs one
/// indexed lookup.</item>
/// <item>One run at a time across replicas, and a failed run retries twice with growing delays.</item>
/// <item>A row whose recompute throws is not retried forever: it gets the type implied by its old
/// status (Overloaded is gross, Warning is axle, anything else none) and a warning is logged.</item>
/// </list>
/// The gross side always comes from the stored <c>OverloadKg</c> decided at weighing time; only the
/// axle group side is recomputed, through the same aggregation service the live path uses.
/// </summary>
public class OverloadTypeBackfillJob
{
    public const int BatchSize = 500;
    public const int MaxBatchesPerRun = 40;
    private static readonly TimeSpan PauseBetweenBatches = TimeSpan.FromMilliseconds(250);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantConnectionStringProvider _connections;
    private readonly ILogger<OverloadTypeBackfillJob> _logger;

    public OverloadTypeBackfillJob(
        IServiceScopeFactory scopeFactory,
        TenantConnectionStringProvider connections,
        ILogger<OverloadTypeBackfillJob> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 1800)]
    [AutomaticRetry(Attempts = 2, DelaysInSeconds = new[] { 300, 1800 }, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public Task ExecuteAsync(CancellationToken ct = default) =>
        TenantDatabaseScopes.ForEachDatabaseAsync(_scopeFactory, _connections,
            (sp, label, token) => BackfillDatabaseAsync(
                sp.GetRequiredService<TruLoadDbContext>(),
                sp.GetRequiredService<IAxleGroupAggregationService>(),
                label, token),
            _logger, ct);

    /// <summary>Backfills one database. Returns the number of rows written.</summary>
    public async Task<int> BackfillDatabaseAsync(
        TruLoadDbContext db, IAxleGroupAggregationService aggregation, string label, CancellationToken ct)
    {
        var written = 0;
        var fallbacks = 0;

        for (var batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            ct.ThrowIfCancellationRequested();

            // Every row in a batch leaves with a type set (recomputed or fallback), so the next
            // query can never return the same rows again and the loop always moves forward.
            var rows = await db.WeighingTransactions
                .IgnoreQueryFilters()
                .Include(w => w.WeighingAxles)
                .Where(w => w.OverloadType == null)
                .OrderBy(w => w.WeighedAt)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (rows.Count == 0) break;

            foreach (var row in rows)
            {
                if (row.WeighingAxles.Count == 0 || row.GvwPermissibleKg == 0)
                {
                    row.OverloadType = FallbackType(row.ControlStatus, row.OverloadKg);
                    continue;
                }

                try
                {
                    var result = await aggregation.CalculateComplianceAsync(row.Id);
                    var overloadedGroups = result.GroupResults
                        .Where(g => g.Status == OverloadClassification.GroupOverloadStatus)
                        .ToList();
                    row.AxleGroupsOverloadedCount = overloadedGroups.Count;
                    row.AxleOverloadKg = overloadedGroups.Count == 0 ? 0 : overloadedGroups.Max(g => g.OverloadKg);
                    row.OverloadType = OverloadTypes.Classify(row.OverloadKg, overloadedGroups.Count);

                    foreach (var group in result.GroupResults)
                    foreach (var detail in group.Axles)
                    {
                        var axle = row.WeighingAxles.FirstOrDefault(a => a.AxleNumber == detail.AxleNumber);
                        if (axle == null) continue;
                        axle.GroupAggregateWeightKg ??= group.GroupWeightKg;
                        axle.GroupPermissibleWeightKg ??= group.EffectiveLimitKg;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fallbacks++;
                    row.OverloadType = FallbackType(row.ControlStatus, row.OverloadKg);
                    _logger.LogWarning(ex,
                        "[OverloadTypeBackfillJob] {Database}: recompute failed for weighing {Id}; stored {Type} from its status instead",
                        label, row.Id, row.OverloadType);
                }
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            written += rows.Count;

            if (rows.Count < BatchSize) break;
            await Task.Delay(PauseBetweenBatches, ct);
        }

        if (written > 0)
            _logger.LogInformation(
                "[OverloadTypeBackfillJob] {Database}: classified {Count} weighings ({Fallbacks} from status only)",
                label, written, fallbacks);

        return written;
    }

    /// <summary>The type implied by a legacy status, used when the axle groups cannot be recomputed.</summary>
    public static string FallbackType(string? controlStatus, int grossOverloadKg) => controlStatus switch
    {
        "Overloaded" => OverloadTypes.Gross,
        "Warning" when grossOverloadKg <= 0 => OverloadTypes.Axle,
        _ => OverloadTypes.None,
    };
}
