using TruLoad.Backend.Models.Weighing;

namespace TruLoad.Backend.Common;

/// <summary>
/// Ticket search filters beyond the original positional list: the gross / axle overload type,
/// plus six filters the search request always declared but the query never applied
/// (transporter, cargo type, permit, sent to yard, minimum and maximum gross overload).
/// </summary>
public sealed record WeighingSearchExtras(
    string? OverloadType = null,
    Guid? TransporterId = null,
    string? CargoType = null,
    bool? HasPermit = null,
    bool? IsSentToYard = null,
    int? MinOverloadKg = null,
    int? MaxOverloadKg = null)
{
    public IQueryable<WeighingTransaction> Apply(IQueryable<WeighingTransaction> query)
    {
        query = OverloadTypes.ApplyFilter(query, OverloadType);

        if (TransporterId.HasValue)
            query = query.Where(t => t.TransporterId == TransporterId.Value);
        if (!string.IsNullOrWhiteSpace(CargoType))
        {
            var cargo = CargoType.Trim();
            query = query.Where(t => t.Cargo != null && (t.Cargo.Code == cargo || t.Cargo.Name == cargo));
        }
        if (HasPermit.HasValue)
            query = query.Where(t => t.HasPermit == HasPermit.Value);
        if (IsSentToYard.HasValue)
            query = query.Where(t => t.IsSentToYard == IsSentToYard.Value);
        if (MinOverloadKg.HasValue)
            query = query.Where(t => t.OverloadKg >= MinOverloadKg.Value);
        if (MaxOverloadKg.HasValue)
            query = query.Where(t => t.OverloadKg <= MaxOverloadKg.Value);

        return query;
    }
}
