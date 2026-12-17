using System.Reflection;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models.CaseManagement;
using TruLoad.Backend.Models.Financial;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Models.Weighing;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Common;

/// <summary>
/// The station limit is in every tenant query and the station lookup runs on every insert, so both
/// must translate to PostgreSQL SQL. The in-memory provider used elsewhere cannot prove that.
/// </summary>
public class StationFilterSqlTests
{
    private static TruLoadDbContext NpgsqlContext(TenantContext tenant) => new(
        new DbContextOptionsBuilder<TruLoadDbContext>()
            .UseNpgsql("Host=localhost;Database=translation_only;Username=x;Password=x", o => o.UseVector())
            .Options, tenant);

    [Fact]
    public void The_station_limit_translates_for_tables_and_views()
    {
        using var db = NpgsqlContext(new TenantContext
        {
            OrganizationId = Guid.NewGuid(),
            AccessibleStationIds = [Guid.NewGuid(), Guid.NewGuid()]
        });

        Assert.Contains("station_id", db.WeighingTransactions.Where(w => w.DeletedAt == null).ToQueryString());
        Assert.Contains("station_id", db.Invoices.Where(i => i.Weighing != null && i.Weighing.StationId != null).ToQueryString());
        Assert.Contains("station_id", db.MvDailyWeighingStats.GroupBy(m => m.WeighingDate)
            .Select(g => new { g.Key, Total = g.Sum(m => m.TotalWeighings) }).ToQueryString());
    }

    [Theory]
    [InlineData(typeof(WeighingTransaction))]
    [InlineData(typeof(CaseRegister))]
    [InlineData(typeof(ProsecutionCase))]
    [InlineData(typeof(Invoice))]
    public void The_parent_station_lookup_translates(Type parent)
    {
        using var db = NpgsqlContext(new TenantContext());
        var lookup = typeof(TruLoadDbContext).GetMethod("StationOf", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var query = (IQueryable<Guid?>)lookup.Invoke(db, [parent, Guid.NewGuid()])!;

        Assert.Contains("station_id", query.ToQueryString());
    }
}
