using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Models.Weighing;

namespace TruLoad.Backend.Common;

/// <summary>
/// Status and overload counts plus sums for a set of weighings, computed in one SQL statement
/// (conditional counts over a single scan). Dashboards used to issue a separate COUNT per status
/// and load rows into memory for averages; this keeps a busy range to one round trip.
/// The gross / axle conditions are the same as <see cref="OverloadTypes.ApplyFilter"/> and the
/// daily stats view, including the fallback for rows not yet backfilled.
/// </summary>
public sealed class WeighingStatsAggregate
{
    public int Total { get; init; }
    public int Legal { get; init; }
    public int Warning { get; init; }
    public int Overloaded { get; init; }
    public int GrossOverload { get; init; }
    public int AxleOverload { get; init; }
    public int AxleOnlyOverload { get; init; }
    public int BothOverload { get; init; }
    public decimal FeesKes { get; init; }
    public decimal FeesUsd { get; init; }
    public long NetWeightKg { get; init; }
    public long GrossOverloadKgSum { get; init; }
    public int GrossOverloadKgCount { get; init; }
    public long AxleOverloadKgSum { get; init; }
    public int AxleOverloadKgCount { get; init; }

    public static readonly WeighingStatsAggregate Empty = new();

    public static async Task<WeighingStatsAggregate> ComputeAsync(IQueryable<WeighingTransaction> query, CancellationToken ct)
    {
        var row = await query
            .GroupBy(_ => 1)
            .Select(g => new WeighingStatsAggregate
            {
                Total = g.Count(),
                Legal = g.Count(w => w.ControlStatus == "Compliant"),
                Warning = g.Count(w => w.ControlStatus == "Warning"),
                Overloaded = g.Count(w => w.ControlStatus == "Overloaded"),
                GrossOverload = g.Count(w => w.OverloadType == OverloadTypes.Gross || w.OverloadType == OverloadTypes.Both
                                             || (w.OverloadType == null && w.ControlStatus == "Overloaded")),
                AxleOverload = g.Count(w => w.OverloadType == OverloadTypes.Axle || w.OverloadType == OverloadTypes.Both
                                            || (w.OverloadType == null && w.ControlStatus == "Warning")),
                AxleOnlyOverload = g.Count(w => w.OverloadType == OverloadTypes.Axle
                                                || (w.OverloadType == null && w.ControlStatus == "Warning")),
                BothOverload = g.Count(w => w.OverloadType == OverloadTypes.Both),
                FeesKes = g.Sum(w => w.TotalFeeKes),
                FeesUsd = g.Sum(w => w.TotalFeeUsd),
                NetWeightKg = g.Sum(w => (long)(w.NetWeightKg ?? 0)),
                GrossOverloadKgSum = g.Sum(w => w.OverloadKg > 0 ? (long)w.OverloadKg : 0L),
                GrossOverloadKgCount = g.Count(w => w.OverloadKg > 0),
                AxleOverloadKgSum = g.Sum(w => (long)w.AxleOverloadKg),
                AxleOverloadKgCount = g.Count(w => w.AxleOverloadKg > 0),
            })
            .FirstOrDefaultAsync(ct);

        return row ?? Empty;
    }

    public decimal AvgGrossOverloadKg => GrossOverloadKgCount > 0 ? Math.Round((decimal)GrossOverloadKgSum / GrossOverloadKgCount, 0) : 0;
    public decimal AvgAxleOverloadKg => AxleOverloadKgCount > 0 ? Math.Round((decimal)AxleOverloadKgSum / AxleOverloadKgCount, 0) : 0;
}
