using Hangfire;
using TruLoad.Backend.Services.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Infrastructure;

namespace TruLoad.Backend.Services.BackgroundJobs;

/// <summary>
/// Hangfire recurring job that refreshes all materialized views every 30 minutes.
/// Dashboard and report endpoints read from these views
/// instead of expensive live aggregations on weighing_transactions.
///
/// Refreshes every database: the shared default one and each dedicated tenant database.
/// Before this, the job only reached the default database, so a dedicated tenant's views
/// (KURA on kuraweigh) were refreshed only when the API restarted.
/// </summary>
public class MaterializedViewRefreshJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantConnectionStringProvider _connections;
    private readonly ILogger<MaterializedViewRefreshJob> _logger;

    public MaterializedViewRefreshJob(
        IServiceScopeFactory scopeFactory,
        TenantConnectionStringProvider connections,
        ILogger<MaterializedViewRefreshJob> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _logger = logger;
    }

    /// <summary>
    /// Refreshes all materialized views on every database via the DB function.
    /// One run at a time across replicas; a failed run retries twice with growing delays,
    /// and the next scheduled run follows 30 minutes later in any case.
    /// </summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2, DelaysInSeconds = new[] { 120, 600 }, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("[MaterializedViewRefreshJob] Starting scheduled MV refresh");
        await TenantDatabaseScopes.ForEachDatabaseAsync(_scopeFactory, _connections, async (sp, label, token) =>
        {
            var mvService = sp.GetRequiredService<IMaterializedViewService>();
            await mvService.RefreshAllAsync(token);
            _logger.LogInformation("[MaterializedViewRefreshJob] Refreshed views on {Database}", label);
        }, _logger, ct);
        _logger.LogInformation("[MaterializedViewRefreshJob] Scheduled MV refresh completed");
    }
}
