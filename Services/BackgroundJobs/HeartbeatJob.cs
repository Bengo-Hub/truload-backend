using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Services.Infrastructure;

namespace TruLoad.Backend.Services.BackgroundJobs;

/// <summary>
/// Writes an availability heartbeat every five minutes on every database (see
/// <see cref="Models.System.ServiceHeartbeat"/>). Monthly availability for the support report is
/// the share of five minute slots with a heartbeat.
///
/// Safe by design: one insert per database per run (a second replica writing the same slot is a
/// no-op), a short timeout per database, no retries (the next slot is the retry), and rows older
/// than <see cref="RetentionDays"/> are pruned in one bounded delete.
/// </summary>
public class HeartbeatJob
{
    public const int RetentionDays = 400;
    private static readonly TimeSpan PerDatabaseTimeout = TimeSpan.FromSeconds(20);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantConnectionStringProvider _connections;
    private readonly ILogger<HeartbeatJob> _logger;

    public HeartbeatJob(IServiceScopeFactory scopeFactory, TenantConnectionStringProvider connections, ILogger<HeartbeatJob> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _logger = logger;
    }

    [DisableConcurrentExecution(timeoutInSeconds: 120)]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public Task ExecuteAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var slot = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute / 5 * 5, 0, DateTimeKind.Utc);
        var instance = Environment.MachineName;

        return TenantDatabaseScopes.ForEachDatabaseAsync(_scopeFactory, _connections, async (sp, label, token) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(PerDatabaseTimeout);
            var db = sp.GetRequiredService<TruLoadDbContext>();

            var sw = Stopwatch.StartNew();
            await db.Database.ExecuteSqlRawAsync("SELECT 1", timeout.Token);
            var latency = (int)sw.ElapsedMilliseconds;

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO service_heartbeats (slot_start, recorded_at, db_latency_ms, instance) VALUES ({slot}, {DateTime.UtcNow}, {latency}, {instance}) ON CONFLICT (slot_start) DO NOTHING",
                timeout.Token);

            // Pruning runs once an hour (first slot of the hour) and touches only expired rows.
            if (slot.Minute == 0)
            {
                var cutoff = slot.AddDays(-RetentionDays);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM service_heartbeats WHERE slot_start < {cutoff}", timeout.Token);
            }
        }, _logger, ct);
    }
}
