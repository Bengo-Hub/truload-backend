using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models;
using TruLoad.Backend.Services.Implementations.Weighing;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Services;

public class HqWeighingGuardTests
{
    private readonly Guid _org = Guid.NewGuid();
    private readonly TruLoadDbContext _db = new(new DbContextOptionsBuilder<TruLoadDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private async Task<Guid> AddAsync(string code, bool isHq, bool isActive = true, Guid? org = null)
    {
        var station = new Station
        {
            Id = Guid.NewGuid(), Code = code, Name = code, OrganizationId = org ?? _org, IsHq = isHq, IsActive = isActive
        };
        _db.Stations.Add(station);
        await _db.SaveChangesAsync();
        return station.Id;
    }

    [Fact]
    public async Task Hq_IsRefused_AndAFieldStationIsAllowed()
    {
        var hq = await AddAsync("KURA-HQ", isHq: true);
        var kisumu = await AddAsync("NYZ-MOBILE-01", isHq: false);

        await FluentActions.Awaiting(() => _db.EnsureCanWeighAtAsync(hq)).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => _db.EnsureCanWeighAtAsync(kisumu)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task Hq_IsAllowed_WhenTheOrganisationHasNoOtherActiveStation()
    {
        var hq = await AddAsync("MSS-HQ", isHq: true);
        await AddAsync("OLD", isHq: false, isActive: false);
        await AddAsync("ELSEWHERE", isHq: false, org: Guid.NewGuid());

        await FluentActions.Awaiting(() => _db.EnsureCanWeighAtAsync(hq)).Should().NotThrowAsync();
    }
}
