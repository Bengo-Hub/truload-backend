using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TruLoad.Backend.Data;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models;
using TruLoad.Backend.Models.CaseManagement;
using TruLoad.Backend.Models.Financial;
using TruLoad.Backend.Models.Identity;
using Xunit;

namespace TruLoad.Backend.Tests.Unit;

/// <summary>
/// Admins see every station; everyone else sees the stations they are assigned to. KURA keeps its
/// stations in its own database, and looking them up in the shared one left its users unrestricted.
/// </summary>
public class StationAccessTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Kisumu = Guid.NewGuid();
    private static readonly Guid Western = Guid.NewGuid();
    private static readonly Guid Nairobi = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly string _run = Guid.NewGuid().ToString("N");

    private static DbContextOptions<TruLoadDbContext> Options(string name) =>
        new DbContextOptionsBuilder<TruLoadDbContext>().UseInMemoryDatabase(name).Options;

    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        // Same routing as Program.cs: the organisation code picks the database.
        services.AddScoped(sp =>
        {
            var tenant = sp.GetRequiredService<ITenantContext>();
            return new TruLoadDbContext(Options(tenant.OrganizationCode == "KURA" ? $"{_run}-kura" : $"{_run}-shared"), tenant);
        });
        return services.BuildServiceProvider();
    }

    private async Task SeedAsync(params Guid[] assigned)
    {
        await using var db = new TruLoadDbContext(Options($"{_run}-kura"));
        foreach (var (id, code) in new[] { (Kisumu, "NYZ"), (Western, "WE"), (Nairobi, "NRB") })
        {
            db.Stations.Add(new Station { Id = id, Code = code, Name = code, OrganizationId = Org, IsActive = true });
            db.Invoices.Add(new Invoice { Id = Guid.NewGuid(), InvoiceNo = code, OrganizationId = Org, StationId = id });
        }
        foreach (var id in assigned)
            db.UserStations.Add(new UserStation { UserId = UserId, StationId = id });
        await db.SaveChangesAsync();
    }

    private async Task<(int Status, List<string> Invoices, TenantContext Tenant)> RequestAsync(
        string role, Guid primary, Guid? requested = null)
    {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<TenantContext>();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, UserId.ToString()),
                new Claim(ClaimTypes.Role, role),
                new Claim("org_id", Org.ToString()),
                new Claim("org_code", "KURA"),
                new Claim("station_id", primary.ToString())
            ], "test"))
        };
        http.Response.Body = new MemoryStream();
        http.Request.Headers[TenantContextMiddleware.OrgIdHeader] = Org.ToString();
        if (requested.HasValue)
            http.Request.Headers[TenantContextMiddleware.StationIdHeader] = requested.Value.ToString();

        var invoices = new List<string>();
        var middleware = new TenantContextMiddleware(async _ =>
        {
            var db = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();
            invoices = await db.Invoices.Select(i => i.InvoiceNo).OrderBy(n => n).ToListAsync();
        }, NullLogger<TenantContextMiddleware>.Instance);

        await middleware.InvokeAsync(http, tenant, provider.GetRequiredService<IServiceScopeFactory>());
        return (http.Response.StatusCode, invoices, tenant);
    }

    [Fact]
    public async Task An_officer_sees_only_their_own_station()
    {
        await SeedAsync();
        var (_, invoices, tenant) = await RequestAsync("Weighing Operator", Kisumu);

        Assert.Equal(["NYZ"], invoices);
        Assert.Equal(Kisumu, tenant.StationId);
    }

    [Fact]
    public async Task An_officer_sees_every_assigned_station_wherever_they_work_now()
    {
        await SeedAsync(Western);
        var (_, invoices, tenant) = await RequestAsync("Weighing Operator", Kisumu, requested: Western);

        Assert.Equal(["NYZ", "WE"], invoices);
        Assert.Equal(Western, tenant.StationId);
    }

    [Fact]
    public async Task An_officer_is_refused_a_station_they_are_not_assigned_to()
    {
        await SeedAsync(Western);
        var (status, invoices, _) = await RequestAsync("Weighing Operator", Kisumu, requested: Nairobi);

        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Empty(invoices);
    }

    [Theory]
    [InlineData("System Admin")]
    [InlineData("Superuser")]
    [InlineData("Middleware Service")]
    public async Task Admins_and_the_service_account_see_every_station(string role)
    {
        await SeedAsync();
        var (_, invoices, _) = await RequestAsync(role, Kisumu, requested: Kisumu);

        Assert.Equal(["NRB", "NYZ", "WE"], invoices);
    }

    [Fact]
    public async Task A_record_made_by_an_admin_elsewhere_belongs_to_the_station_of_its_case()
    {
        var tenant = new TenantContext { OrganizationId = Org, StationId = Nairobi, CanAccessAllStations = true };
        await using var db = new TruLoadDbContext(Options($"{_run}-kura"), tenant);
        var caseId = Guid.NewGuid();
        db.CaseRegisters.Add(new CaseRegister { Id = caseId, CaseNo = "C1", StationId = Kisumu });
        await db.SaveChangesAsync();

        var forCase = new Invoice { Id = Guid.NewGuid(), InvoiceNo = "A", CaseRegisterId = caseId };
        var standalone = new Invoice { Id = Guid.NewGuid(), InvoiceNo = "B" };
        db.Invoices.AddRange(forCase, standalone);
        await db.SaveChangesAsync();

        Assert.Equal(Kisumu, forCase.StationId);
        Assert.Equal(Nairobi, standalone.StationId);
    }
}
