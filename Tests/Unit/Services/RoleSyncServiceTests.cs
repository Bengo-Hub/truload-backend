using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TruLoad.Backend.Data;
using TruLoad.Backend.Services.Background;
using TruLoad.Backend.Tests.Integration.Helpers;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Services;

/// <summary>
/// The role sync to auth-api: SSO codes, the request body auth decodes, the retry and give-up paths,
/// and idempotent bodies.
/// </summary>
public class RoleSyncServiceTests
{
    // The exact field names of auth-api's syncServiceRolesRequest (internal/httpapi/handlers/rbac_handler.go).
    private static readonly string[] AuthRequestFields = { "service", "complete", "roles" };
    private static readonly string[] AuthRoleFields = { "role_code", "name", "description", "scope", "permissions", "customer" };

    [Theory]
    [InlineData("STATION_MANAGER", "truload_station_manager")]
    [InlineData("TRANSPORTER_ADMIN", "truload_transporter_admin")]
    [InlineData("custom_role", "truload_custom_role")]
    [InlineData("SUPERUSER", null)]
    [InlineData("MIDDLEWARE_SERVICE", null)]
    [InlineData("", null)]
    public void ToSsoCode_PrefixesAndKeepsPlatformRolesOut(string local, string? expected)
    {
        Assert.Equal(expected, SsoRoleCatalogue.ToSsoCode(local));
    }

    [Theory]
    [InlineData("truload_station_manager", "STATION_MANAGER")]
    [InlineData("TRULOAD_auditor", "AUDITOR")]
    [InlineData("truload_superuser", null)]
    [InlineData("truload_middleware_service", null)]
    [InlineData("station_manager", null)]
    [InlineData("truload_", null)]
    [InlineData("admin", null)]
    public void FromSsoCode_MapsBackOnlyTruLoadRoles(string sso, string? expected)
    {
        Assert.Equal(expected, SsoRoleCatalogue.FromSsoCode(sso));
    }

    private static readonly SsoRole[] Sample =
    {
        new("truload_station_manager", "TruLoad Station Manager", "Runs a station", new[] { "weighing.read", "weighing.read", " ", "case.read" }, false),
        new("truload_transporter_viewer", "TruLoad Transporter Viewer", null, new[] { "portal.access" }, true),
        new("truload_station_manager", "Duplicate", null, Array.Empty<string>(), false),
    };

    [Fact]
    public void Payload_HasExactlyTheFieldsAuthReads()
    {
        using var doc = JsonDocument.Parse(RoleSyncPayload.Build(Sample));
        var root = doc.RootElement;
        Assert.Equal(AuthRequestFields.OrderBy(f => f), root.EnumerateObject().Select(p => p.Name).OrderBy(f => f));
        Assert.Equal("truload", root.GetProperty("service").GetString());
        Assert.True(root.GetProperty("complete").GetBoolean());
        var roles = root.GetProperty("roles").EnumerateArray().ToList();
        Assert.Equal(2, roles.Count);
        foreach (var role in roles)
        {
            Assert.Equal(AuthRoleFields.OrderBy(f => f), role.EnumerateObject().Select(p => p.Name).OrderBy(f => f));
            Assert.Equal("truload", role.GetProperty("scope").GetString());
        }
        Assert.Equal("truload_station_manager", roles[0].GetProperty("role_code").GetString());
        Assert.Equal("Runs a station", roles[0].GetProperty("description").GetString());
        Assert.Equal(new[] { "case.read", "weighing.read" }, roles[0].GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.False(roles[0].GetProperty("customer").GetBoolean());
        Assert.True(roles[1].GetProperty("customer").GetBoolean());
    }

    [Fact]
    public void Payload_IsTheSameWhateverTheOrder()
    {
        var unique = Sample.Take(2).ToArray();
        Assert.Equal(RoleSyncPayload.Build(unique), RoleSyncPayload.Build(unique.Reverse()));
        Assert.Throws<InvalidOperationException>(() => RoleSyncPayload.Build(Array.Empty<SsoRole>()));
    }

    [Fact]
    public void RetryDelay_GrowsAndStaysUnderTheCap()
    {
        var policy = new RoleSyncRetryPolicy { BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(4) };
        var random = new Random(1);
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            var exp = TimeSpan.FromSeconds(Math.Min(4, Math.Pow(2, attempt - 1)));
            var d = policy.Delay(attempt, random);
            Assert.InRange(d, exp / 2, exp);
        }
        Assert.True(RoleSyncRetryPolicy.IsRetryable(HttpStatusCode.ServiceUnavailable));
        Assert.True(RoleSyncRetryPolicy.IsRetryable(HttpStatusCode.TooManyRequests));
        Assert.False(RoleSyncRetryPolicy.IsRetryable(HttpStatusCode.Unauthorized));
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpStatusCode> _status;
        public int Calls;
        public readonly List<string> Bodies = new();
        public readonly List<string?> Keys = new();
        public ScriptedHandler(Func<int, HttpStatusCode> status) => _status = status;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            Keys.Add(request.Headers.TryGetValues("X-API-Key", out var v) ? v.Single() : null);
            Assert.Equal("http://auth.test" + RoleSyncService.SyncPath, request.RequestUri!.ToString());
            return new HttpResponseMessage(_status(Calls));
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public Factory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static async Task<(RoleSyncService svc, List<TimeSpan> delays)> NewService(ScriptedHandler handler, int maxAttempts)
    {
        var db = TestDbContextFactory.Create();
        await TestDbContextFactory.SeedBaseData(db);
        var provider = new ServiceCollection().AddSingleton<TruLoadDbContext>(db).BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:BaseUrl"] = "http://auth.test/",
            ["INTERNAL_SERVICE_KEY"] = "k",
        }).Build();
        var delays = new List<TimeSpan>();
        var svc = new RoleSyncService(provider.GetRequiredService<IServiceScopeFactory>(), new Factory(handler), config,
            new RoleSyncTrigger(), NullLogger<RoleSyncService>.Instance)
        {
            Policy = new RoleSyncRetryPolicy { MaxAttempts = maxAttempts, BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(4) },
            Sleep = (d, _) => { delays.Add(d); return Task.CompletedTask; },
        };
        return (svc, delays);
    }

    [Fact]
    public async Task Sync_RetriesServerErrorsThenSucceeds_WithTheSeededCatalogue()
    {
        var handler = new ScriptedHandler(call => call <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var (svc, delays) = await NewService(handler, 5);

        Assert.True(await svc.SyncAsync(CancellationToken.None));
        Assert.Equal(3, handler.Calls);
        Assert.Equal(2, delays.Count);
        Assert.All(handler.Keys, k => Assert.Equal("k", k));
        // Identical bodies on every attempt; Superuser is never pushed.
        Assert.Single(handler.Bodies.Distinct());
        using var doc = JsonDocument.Parse(handler.Bodies[0]);
        var codes = doc.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("role_code").GetString()).ToList();
        Assert.Equal(new[] { "truload_enforcement_officer", "truload_system_admin" }, codes);
        var admin = doc.RootElement.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("role_code").GetString() == "truload_system_admin");
        Assert.Equal(7, admin.GetProperty("permissions").GetArrayLength());
    }

    [Fact]
    public async Task Sync_GivesUpAfterMaxAttempts()
    {
        var handler = new ScriptedHandler(_ => HttpStatusCode.InternalServerError);
        var (svc, delays) = await NewService(handler, 4);

        Assert.False(await svc.SyncAsync(CancellationToken.None));
        Assert.Equal(4, handler.Calls);
        Assert.Equal(3, delays.Count);
        Assert.All(delays, d => Assert.True(d <= TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task Sync_DoesNotRetryClientErrors()
    {
        var handler = new ScriptedHandler(_ => HttpStatusCode.Unauthorized);
        var (svc, delays) = await NewService(handler, 5);

        Assert.False(await svc.SyncAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task Sync_TwiceSendsTheSameBody()
    {
        var handler = new ScriptedHandler(_ => HttpStatusCode.OK);
        var (svc, _) = await NewService(handler, 3);

        Assert.True(await svc.SyncAsync(CancellationToken.None));
        Assert.True(await svc.SyncAsync(CancellationToken.None));
        Assert.Equal(2, handler.Calls);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
    }

    [Fact]
    public void Trigger_CollapsesIntoOnePendingSync()
    {
        var trigger = new RoleSyncTrigger();
        trigger.Trigger();
        trigger.Trigger();
        trigger.Trigger();
        Assert.True(trigger.Reader.TryRead(out _));
        Assert.False(trigger.Reader.TryRead(out _));
    }
}
