using TruLoad.Backend.Middleware;

namespace TruLoad.Backend.Services.Infrastructure;

/// <summary>
/// Runs background work once per database: the shared default database and every dedicated
/// tenant database (for example kura on kuraweigh).
///
/// A Hangfire job has no HTTP request, so a plain DI scope always resolves the default database
/// and a dedicated tenant database would never be reached. Each pass here gets its own scope
/// whose <see cref="TenantContext"/> names the tenant, so the normal DbContext factory routes the
/// scope to that tenant's database. The organisation id stays empty, which turns the tenant query
/// filter off for the scope, as a cross-tenant maintenance job needs.
///
/// One database failing is logged and does not stop the others; the call then throws, so
/// Hangfire records the run as failed and retries it on its bounded schedule.
/// </summary>
public static class TenantDatabaseScopes
{
    public static async Task ForEachDatabaseAsync(
        IServiceScopeFactory scopeFactory,
        TenantConnectionStringProvider connections,
        Func<IServiceProvider, string, CancellationToken, Task> work,
        ILogger logger,
        CancellationToken ct = default)
    {
        var targets = new List<(string Label, string? Slug)> { ("default", null) };
        targets.AddRange(connections.GetDedicatedTenantDatabases().Select(t => (t.Slug, (string?)t.Slug)));

        var failed = new List<string>();
        foreach (var (label, slug) in targets)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var tenant = scope.ServiceProvider.GetRequiredService<TenantContext>();
            tenant.OrganizationCode = slug ?? string.Empty;
            tenant.IsTestMode = false;

            try
            {
                await work(scope.ServiceProvider, label, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "[TenantDatabaseScopes] Work failed on database {Database}", label);
                failed.Add(label);
            }
        }

        if (failed.Count > 0)
            throw new InvalidOperationException($"Background work failed on database(s): {string.Join(", ", failed)}");
    }
}
