using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;

namespace TruLoad.Backend.Services.Background;

/// <summary>
/// TruLoad's roles as the SSO (auth-api) knows them. Role codes are global across every service in
/// auth, so each TruLoad role is pushed as "truload_" plus its lower-case code (STATION_MANAGER
/// becomes truload_station_manager), scope "truload". SSO sign-in maps the code back (FromSsoCode).
/// SUPERUSER (platform owners only, granted from the is_platform_owner claim) and MIDDLEWARE_SERVICE
/// (a machine account) are never pushed, so no tenant admin can hand them out from auth.
/// </summary>
public static class SsoRoleCatalogue
{
    public const string Scope = "truload";
    public const string Prefix = "truload_";

    /// <summary>Role codes kept out of auth.</summary>
    public static readonly IReadOnlySet<string> NotPushed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SUPERUSER", "MIDDLEWARE_SERVICE",
    };

    /// <summary>The transporter self-service portal roles: customer-facing in auth.</summary>
    public static readonly IReadOnlySet<string> CustomerRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "TRANSPORTER_ADMIN", "TRANSPORTER_MANAGER", "TRANSPORTER_VIEWER",
    };

    /// <summary>The roles RoleSeeder creates; the unused-role report never lists them.</summary>
    public static readonly IReadOnlySet<string> SeededRoleCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SUPERUSER", "SYSTEM_ADMIN", "STATION_MANAGER", "WEIGHING_OPERATOR", "ENFORCEMENT_OFFICER",
        "INSPECTOR", "AUDITOR", "MIDDLEWARE_SERVICE", "MIDDLEWARE_OPERATOR", "COMMERCIAL_MANAGER",
        "COMMERCIAL_SUPERVISOR", "COMMERCIAL_OPERATOR", "COMMERCIAL_FINANCE", "COMMERCIAL_AUDITOR",
        "TRANSPORTER_ADMIN", "TRANSPORTER_MANAGER", "TRANSPORTER_VIEWER",
    };

    /// <summary>The SSO code of a TruLoad role code, or null for a role kept out of auth.</summary>
    public static string? ToSsoCode(string? localCode)
    {
        var code = (localCode ?? string.Empty).Trim();
        if (code.Length < 2 || NotPushed.Contains(code))
            return null;
        return Prefix + code.ToLowerInvariant();
    }

    /// <summary>The TruLoad role code an SSO role code stands for, or null when it is not a TruLoad role.</summary>
    public static string? FromSsoCode(string? ssoCode)
    {
        var code = (ssoCode ?? string.Empty).Trim();
        if (!code.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || code.Length <= Prefix.Length)
            return null;
        var local = code[Prefix.Length..].ToUpperInvariant();
        return NotPushed.Contains(local) ? null : local;
    }
}

/// <summary>One role in the push.</summary>
public sealed record SsoRole(string Code, string Name, string? Description, IReadOnlyList<string> Permissions, bool Customer);

/// <summary>
/// The body auth-api's POST /api/v1/s2s/roles/sync reads (syncServiceRolesRequest in
/// internal/httpapi/handlers/rbac_handler.go). Keep the JSON names in step with it.
/// </summary>
public static class RoleSyncPayload
{
    public sealed class WireRole
    {
        [JsonPropertyName("role_code")] public string RoleCode { get; init; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
        [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
        [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
        [JsonPropertyName("permissions")] public List<string> Permissions { get; init; } = new();
        [JsonPropertyName("customer")] public bool Customer { get; init; }
    }

    public sealed class WireRequest
    {
        [JsonPropertyName("service")] public string Service { get; init; } = string.Empty;
        [JsonPropertyName("complete")] public bool Complete { get; init; }
        [JsonPropertyName("roles")] public List<WireRole> Roles { get; init; } = new();
    }

    /// <summary>
    /// The complete-catalogue body: roles sorted by code, duplicates dropped, permissions sorted and
    /// de-duplicated. The same catalogue always gives the same JSON, so repeated pushes are identical.
    /// </summary>
    public static string Build(IEnumerable<SsoRole> roles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var wire = new List<WireRole>();
        foreach (var r in roles)
        {
            var code = (r.Code ?? string.Empty).Trim();
            if (code.Length < 2 || !seen.Add(code))
                continue;
            wire.Add(new WireRole
            {
                RoleCode = code,
                Name = string.IsNullOrWhiteSpace(r.Name) ? code : r.Name.Trim(),
                Description = (r.Description ?? string.Empty).Trim(),
                Scope = SsoRoleCatalogue.Scope,
                Permissions = r.Permissions.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())
                    .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList(),
                Customer = r.Customer,
            });
        }
        if (wire.Count == 0)
            throw new InvalidOperationException("role sync: empty catalogue");
        var body = new WireRequest
        {
            Service = SsoRoleCatalogue.Scope,
            Complete = true,
            Roles = wire.OrderBy(w => w.RoleCode, StringComparer.Ordinal).ToList(),
        };
        return JsonSerializer.Serialize(body);
    }
}

/// <summary>Asks for a role sync after a role or its permissions changed. Never blocks.</summary>
public interface IRoleSyncTrigger
{
    void Trigger();
}

/// <summary>A one-slot channel: triggers that arrive while a sync runs collapse into one more sync.</summary>
public sealed class RoleSyncTrigger : IRoleSyncTrigger
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Trigger() => _channel.Writer.TryWrite(true);

    public ChannelReader<bool> Reader => _channel.Reader;
}

/// <summary>Retry policy of the role sync: exponential backoff with equal jitter, capped and bounded.</summary>
public sealed class RoleSyncRetryPolicy
{
    public int MaxAttempts { get; init; } = 6;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The delay after the given failed attempt (1-based): half fixed, half random.</summary>
    public TimeSpan Delay(int attempt, Random random)
    {
        var exp = BaseDelay;
        for (var i = 1; i < attempt && exp < MaxDelay; i++)
            exp += exp;
        if (exp > MaxDelay)
            exp = MaxDelay;
        var half = exp / 2;
        return half + TimeSpan.FromTicks((long)(random.NextDouble() * half.Ticks));
    }

    /// <summary>Whether an HTTP status is worth another attempt (408, 429 and 5xx).</summary>
    public static bool IsRetryable(HttpStatusCode status) =>
        status == HttpStatusCode.RequestTimeout || status == HttpStatusCode.TooManyRequests || (int)status >= 500;
}

/// <summary>
/// Pushes TruLoad's role catalogue to auth-api (POST {Auth:BaseUrl}/api/v1/s2s/roles/sync,
/// X-API-Key: INTERNAL_SERVICE_KEY): once at startup in the background, then after every role change
/// (RolesController calls IRoleSyncTrigger). Each push is the whole catalogue of active roles with
/// their permission codes, so it is idempotent. A failure retries with RoleSyncRetryPolicy, then gives
/// up with an error log; the next start or role change tries again. Startup never waits for it.
/// </summary>
public sealed class RoleSyncService : BackgroundService
{
    public const string SyncPath = "/api/v1/s2s/roles/sync";

    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly RoleSyncTrigger _trigger;
    private readonly ILogger<RoleSyncService> _logger;
    private readonly Random _random = new();

    public RoleSyncRetryPolicy Policy { get; init; } = new();

    /// <summary>Waits between attempts; tests replace it.</summary>
    public Func<TimeSpan, CancellationToken, Task> Sleep { get; init; } = (d, ct) => Task.Delay(d, ct);

    public RoleSyncService(IServiceScopeFactory scopes, IHttpClientFactory httpClientFactory, IConfiguration configuration,
        RoleSyncTrigger trigger, ILogger<RoleSyncService> logger)
    {
        _scopes = scopes;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _trigger = trigger;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled(out _, out _))
        {
            _logger.LogWarning("Role sync to auth disabled: Auth:BaseUrl (or Auth:SsoIssuer) or INTERNAL_SERVICE_KEY missing");
            return;
        }
        // Yield first so host startup never waits for the first push.
        await Task.Yield();
        await SyncAsync(stoppingToken);
        try
        {
            while (await _trigger.Reader.WaitToReadAsync(stoppingToken))
            {
                while (_trigger.Reader.TryRead(out _)) { }
                await SyncAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private bool Enabled(out string baseUrl, out string apiKey)
    {
        baseUrl = _configuration["Auth:BaseUrl"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = _configuration["Auth:SsoIssuer"] ?? string.Empty;
        baseUrl = baseUrl.Trim().TrimEnd('/');
        apiKey = (_configuration["INTERNAL_SERVICE_KEY"] ?? string.Empty).Trim();
        return baseUrl.Length > 0 && apiKey.Length > 0;
    }

    /// <summary>Loads the active roles with their permission codes under their SSO codes.</summary>
    public static async Task<List<SsoRole>> LoadCatalogueAsync(TruLoadDbContext db, CancellationToken ct)
    {
        var roles = await db.Roles.AsNoTracking()
            .Where(r => r.IsActive && r.DeletedAt == null)
            .Select(r => new { r.Id, r.Code, r.Name, r.Description })
            .ToListAsync(ct);
        var links = await db.RolePermissions.AsNoTracking()
            .Select(rp => new { rp.RoleId, rp.Permission.Code })
            .ToListAsync(ct);
        var permsByRole = links.GroupBy(l => l.RoleId).ToDictionary(g => g.Key, g => g.Select(l => l.Code).ToList());
        var catalogue = new List<SsoRole>();
        foreach (var r in roles)
        {
            var sso = SsoRoleCatalogue.ToSsoCode(r.Code);
            if (sso == null)
                continue;
            catalogue.Add(new SsoRole(sso, "TruLoad " + (r.Name ?? r.Code), r.Description,
                permsByRole.TryGetValue(r.Id, out var p) ? p : new List<string>(),
                SsoRoleCatalogue.CustomerRoles.Contains(r.Code)));
        }
        return catalogue;
    }

    /// <summary>One sync with bounded retries. Returns true when auth accepted the catalogue.</summary>
    public async Task<bool> SyncAsync(CancellationToken ct)
    {
        if (!Enabled(out var baseUrl, out var apiKey))
            return false;
        string body;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();
            body = RoleSyncPayload.Build(await LoadCatalogueAsync(db, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Role sync: the role catalogue could not be loaded");
            return false;
        }

        string? lastError = null;
        for (var attempt = 1; attempt <= Policy.MaxAttempts; attempt++)
        {
            bool retry;
            try
            {
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(Policy.CallTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + SyncPath)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("X-API-Key", apiKey);
                var client = _httpClientFactory.CreateClient(nameof(RoleSyncService));
                using var response = await client.SendAsync(request, callCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Role catalogue synced to auth (attempt {Attempt})", attempt);
                    return true;
                }
                lastError = $"HTTP {(int)response.StatusCode}";
                retry = RoleSyncRetryPolicy.IsRetryable(response.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // A transport error or this call's own timeout.
                lastError = ex.Message;
                retry = true;
            }

            if (!retry || attempt == Policy.MaxAttempts)
                break;
            var delay = Policy.Delay(attempt, _random);
            _logger.LogWarning("Role sync failed ({Error}); retry {Attempt} in {Delay}", lastError, attempt + 1, delay);
            try
            {
                await Sleep(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        _logger.LogError("Role sync gave up after at most {MaxAttempts} attempts ({Error}); the next start or role change tries again",
            Policy.MaxAttempts, lastError);
        return false;
    }
}
