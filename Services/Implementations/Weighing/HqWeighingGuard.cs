using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;

namespace TruLoad.Backend.Services.Implementations.Weighing;

/// <summary>
/// Headquarters is an office: a weighing saved there belongs to another station and ends up under
/// the wrong one in every report. Refuses new weighings at HQ, unless the organisation has no other
/// active station (small tenants run their only weighbridge as HQ).
/// </summary>
public static class HqWeighingGuard
{
    public static async Task EnsureCanWeighAtAsync(this TruLoadDbContext db, Guid stationId, CancellationToken ct = default)
    {
        // IgnoreQueryFilters: the caller may be a platform user outside the station's organisation.
        var stations = db.Stations.IgnoreQueryFilters();
        var blocked = await stations.AnyAsync(hq => hq.Id == stationId && hq.IsHq
            && stations.Any(s => s.OrganizationId == hq.OrganizationId && !s.IsHq && s.IsActive && s.DeletedAt == null), ct);

        if (blocked)
            throw new InvalidOperationException(
                "Weighing cannot be recorded at headquarters. Pick the station you are weighing at, then try again.");
    }
}
