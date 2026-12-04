using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models.Weighing;

namespace TruLoad.Backend.Data.Repositories.Weighing;

public class WeighingRepository : IWeighingRepository
{
    private readonly TruLoadDbContext _context;

    public WeighingRepository(TruLoadDbContext context)
    {
        _context = context;
    }

    public async Task<WeighingTransaction> CreateTransactionAsync(WeighingTransaction transaction)
    {
        _context.WeighingTransactions.Add(transaction);
        await _context.SaveChangesAsync();
        return transaction;
    }

    public async Task<WeighingTransaction?> GetTransactionByIdAsync(Guid id)
    {
        return await _context.WeighingTransactions
            .AsNoTracking()
            .Include(t => t.WeighingAxles)
                .ThenInclude(wa => wa.AxleConfiguration)
            .Include(t => t.WeighingAxles)
                .ThenInclude(wa => wa.AxleGroup)
            .Include(t => t.WeighingAxles)
                .ThenInclude(wa => wa.TyreType)
            .Include(t => t.Vehicle)
                .ThenInclude(v => v!.AxleConfiguration)
            .Include(t => t.Driver)
            .Include(t => t.Transporter)
            .Include(t => t.Station)
            .Include(t => t.WeighedByUser)
            .Include(t => t.Origin)
            .Include(t => t.Destination)
            .Include(t => t.Cargo)
            .Include(t => t.Road)
            .Include(t => t.Subcounty)
            .Include(t => t.ScaleTest)
            .Include(t => t.Act)
            .FirstOrDefaultAsync(t => t.Id == id);
    }

    public async Task<WeighingTransaction?> GetTransactionByTicketNumberAsync(string ticketNumber)
    {
        return await _context.WeighingTransactions
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TicketNumber == ticketNumber);
    }

    public async Task<WeighingTransaction> UpdateTransactionAsync(WeighingTransaction transaction)
    {
        // Detach all tracked entities to prevent conflicts
        foreach (var entry in _context.ChangeTracker.Entries().ToList())
        {
            entry.State = EntityState.Detached;
        }

        // Only mark the transaction itself as Modified (not the entire navigation graph)
        _context.Entry(transaction).State = EntityState.Modified;

        // Also mark existing axles as Modified if present
        if (transaction.WeighingAxles != null)
        {
            foreach (var axle in transaction.WeighingAxles)
            {
                _context.Entry(axle).State = EntityState.Modified;
            }
        }

        await _context.SaveChangesAsync();
        return transaction;
    }

    public async Task SaveTransactionWithNewAxlesAsync(WeighingTransaction transaction)
    {
        // Detach all tracked entities to prevent conflicts
        foreach (var entry in _context.ChangeTracker.Entries().ToList())
        {
            entry.State = EntityState.Detached;
        }

        // Mark transaction as Modified
        _context.Entry(transaction).State = EntityState.Modified;

        // Mark axles as Added (they are new, not yet in DB)
        if (transaction.WeighingAxles != null)
        {
            foreach (var axle in transaction.WeighingAxles)
            {
                _context.Entry(axle).State = EntityState.Added;
            }
        }

        await _context.SaveChangesAsync();
    }

    public async Task DeleteAxlesByTransactionIdAsync(Guid transactionId)
    {
        var axles = await _context.WeighingAxles
            .Where(a => a.WeighingId == transactionId)
            .ToListAsync();

        if (axles.Any())
        {
            _context.WeighingAxles.RemoveRange(axles);
            await _context.SaveChangesAsync();
        }
    }

    public async Task DeleteTransactionAsync(Guid id)
    {
        // WeighingTransaction uses a composite key (Id, OrganizationId), so FindAsync(id)
        // will throw. Query by Id instead and let EF generate the correct predicate.
        var transaction = await _context.WeighingTransactions
            .FirstOrDefaultAsync(t => t.Id == id);

        if (transaction != null)
        {
            _context.WeighingTransactions.Remove(transaction);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<(List<WeighingTransaction> Items, int TotalCount)> SearchTransactionsAsync(
        Guid? stationId = null,
        string? vehicleRegNo = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? controlStatus = null,
        bool? isCompliant = null,
        Guid? operatorId = null,
        int skip = 0,
        int take = 50,
        string sortBy = "WeighedAt",
        string sortOrder = "desc",
        string? weighingType = null,
        string? state = null,
        string? axleConfiguration = null,
        string? searchTicketNo = null,
        TimeSpan? fromTime = null,
        TimeSpan? toTime = null,
        TruLoad.Backend.Common.WeighingSearchExtras? extras = null)
    {
        var query = _context.WeighingTransactions
            .AsNoTracking()
            // One query per included collection: the list page joins 11 tables, and a single
            // joined query multiplies rows by the axle count before paging.
            .AsSplitQuery()
            .Include(t => t.WeighingAxles)
                .ThenInclude(wa => wa.AxleConfiguration)
            .Include(t => t.Vehicle)
                .ThenInclude(v => v!.AxleConfiguration)
            .Include(t => t.Driver)
            .Include(t => t.Transporter)
            .Include(t => t.Station)
            .Include(t => t.WeighedByUser)
            .Include(t => t.Origin)
            .Include(t => t.Destination)
            .Include(t => t.Cargo)
            .Include(t => t.ScaleTest)
            .AsQueryable();

        // Apply filters
        if (stationId.HasValue)
            query = query.Where(t => t.StationId == stationId.Value);

        if (!string.IsNullOrWhiteSpace(vehicleRegNo))
            query = query.Where(t => t.VehicleRegNumber.Contains(vehicleRegNo));

        // Centralized EAT-aware day-boundary resolution (see TruLoad.Backend.Common.WeighingQueryHelpers) -
        // this endpoint previously used a raw fromDate.Value/<=toDate.Value with no timezone
        // normalization at all, the only date filter in the codebase that skipped it.
        if (fromDate.HasValue || toDate.HasValue)
        {
            var (rangeFromUtc, rangeToUtcExclusive) = WeighingQueryHelpers.ResolveEatDayRange(fromDate, toDate);
            query = query.Where(t => t.WeighedAt >= rangeFromUtc && t.WeighedAt < rangeToUtcExclusive);
        }

        if (fromTime.HasValue || toTime.HasValue)
            query = WeighingQueryHelpers.ApplyTimeOfDayFilter(query, fromTime, toTime);

        if (!string.IsNullOrWhiteSpace(controlStatus))
            query = WeighingQueryHelpers.ApplyControlStatusFilter(query, controlStatus);

        if (isCompliant.HasValue)
            query = query.Where(t => t.IsCompliant == isCompliant.Value);

        if (operatorId.HasValue)
            query = query.Where(t => t.WeighedByUserId == operatorId.Value);

        if (!string.IsNullOrWhiteSpace(weighingType))
            query = query.Where(t => t.WeighingType == weighingType);

        // "Active"/"Recent" are UI-convenience states (TicketsFilterBar.tsx), not a persisted enum:
        // Active = not yet finalized/closed at the station; Recent = last 24 hours.
        if (string.Equals(state, "Active", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => t.ControlStatus != "Released" && t.ControlStatus != "Voided");
        }
        else if (string.Equals(state, "Recent", StringComparison.OrdinalIgnoreCase))
        {
            var recentSince = DateTime.UtcNow.AddHours(-24);
            query = query.Where(t => t.WeighedAt >= recentSince);
        }
        else if (string.Equals(state, "AwaitingCapture", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => t.CaptureStatus == "auto");
        }

        if (!string.IsNullOrWhiteSpace(axleConfiguration))
            query = query.Where(t => t.Vehicle != null && t.Vehicle.AxleConfiguration != null
                && t.Vehicle.AxleConfiguration.AxleCode == axleConfiguration);

        if (!string.IsNullOrWhiteSpace(searchTicketNo))
            query = query.Where(t => t.TicketNumber.Contains(searchTicketNo));

        if (extras != null)
            query = extras.Apply(query);

        // Get total count before pagination
        var totalCount = await query.CountAsync();

        // Apply sorting
        query = sortBy.ToLower() switch
        {
            "ticketnumber" => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.TicketNumber)
                : query.OrderByDescending(t => t.TicketNumber),
            "vehicleregnumber" => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.VehicleRegNumber)
                : query.OrderByDescending(t => t.VehicleRegNumber),
            "gvwmeasuredkg" => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.GvwMeasuredKg)
                : query.OrderByDescending(t => t.GvwMeasuredKg),
            "overloadkg" => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.OverloadKg)
                : query.OrderByDescending(t => t.OverloadKg),
            "controlstatus" => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.ControlStatus)
                : query.OrderByDescending(t => t.ControlStatus),
            _ => sortOrder.ToLower() == "asc"
                ? query.OrderBy(t => t.WeighedAt)
                : query.OrderByDescending(t => t.WeighedAt)
        };

        // Apply pagination
        var items = await query
            .Skip(skip)
            .Take(take)
            .ToListAsync();

        return (items, totalCount);
    }

    public async Task<(List<WeighingTransaction> Items, int TotalCount)> SearchTransactionsLightAsync(
        Guid? stationId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int take = 10000)
    {
        var query = _context.WeighingTransactions
            .AsNoTracking()
            .AsQueryable();

        if (stationId.HasValue)
            query = query.Where(t => t.StationId == stationId.Value);

        if (fromDate.HasValue || toDate.HasValue)
        {
            var (rangeFromUtc, rangeToUtcExclusive) = WeighingQueryHelpers.ResolveEatDayRange(fromDate, toDate);
            query = query.Where(t => t.WeighedAt >= rangeFromUtc && t.WeighedAt < rangeToUtcExclusive);
        }

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(t => t.WeighedAt)
            .Take(take)
            .ToListAsync();

        return (items, totalCount);
    }

    public async Task<WeighingTransaction?> GetByClientLocalIdAsync(string clientLocalId)
    {
        if (string.IsNullOrWhiteSpace(clientLocalId))
            return null;

        // ClientLocalId is stored as Guid, so try to parse
        if (!Guid.TryParse(clientLocalId, out var parsedId))
            return null;

        // IgnoreQueryFilters: ClientLocalId is a globally-unique UUID, so the idempotency lookup
        // must find the existing weighing regardless of the caller's tenant context. Without this a
        // platform SUPERUSER (context org != the weighing's station org) wouldn't see the row and
        // would create a DUPLICATE instead of returning the existing one (breaking exactly-once sync).
        return await _context.WeighingTransactions
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Include(t => t.WeighingAxles)
            .Include(t => t.Vehicle)
            .Include(t => t.Driver)
            .FirstOrDefaultAsync(t => t.ClientLocalId == parsedId);
    }

    public async Task<WeighingTransaction?> GetLastWeighingByVehicleAsync(Guid vehicleId, int limit = 1)
    {
        return await _context.WeighingTransactions
            .AsNoTracking()
            .Where(t => t.VehicleId == vehicleId)
            .OrderByDescending(t => t.WeighedAt)
            .FirstOrDefaultAsync();
    }

    // How long an auto record can wait for its vehicle's final capture. A rolling window, because a
    // calendar day would split a weighing that crosses midnight.
    private const int AutoRecordMatchWindowHours = 12;

    public async Task<WeighingTransaction?> GetLatestAutoweighByVehicleAsync(
        string vehicleRegNumber,
        Guid stationId,
        string? bound = null)
    {
        var normalizedRegNumber = vehicleRegNumber.ToUpperInvariant().Trim();
        var since = DateTime.UtcNow.AddHours(-AutoRecordMatchWindowHours);

        var query = _context.WeighingTransactions
            .AsNoTracking()
            .Include(t => t.WeighingAxles)
            .Where(t => t.VehicleRegNumber.ToUpper() == normalizedRegNumber)
            .Where(t => t.StationId == stationId)
            .Where(t => t.CaptureStatus == "auto")
            .Where(t => t.WeighedAt >= since);

        if (!string.IsNullOrEmpty(bound))
        {
            query = query.Where(t => t.Bound == bound);
        }

        return await query
            .OrderByDescending(t => t.WeighedAt)
            .FirstOrDefaultAsync();
    }

    public async Task<int> MarkPendingAsNotWeighedAsync(
        string? vehicleRegNumber,
        Guid stationId,
        Guid? excludeTransactionId = null)
    {
        var since = DateTime.UtcNow.AddHours(-AutoRecordMatchWindowHours);

        var query = _context.WeighingTransactions
            .Where(t => t.StationId == stationId)
            .Where(t => t.CaptureStatus == "auto")
            .Where(t => t.WeighedAt >= since);

        if (!string.IsNullOrEmpty(vehicleRegNumber))
        {
            var normalizedRegNumber = vehicleRegNumber.ToUpperInvariant().Trim();
            query = query.Where(t => t.VehicleRegNumber.ToUpper() == normalizedRegNumber);
        }

        if (excludeTransactionId.HasValue)
        {
            query = query.Where(t => t.Id != excludeTransactionId.Value);
        }

        var pendingTransactions = await query.ToListAsync();

        foreach (var transaction in pendingTransactions)
        {
            transaction.CaptureStatus = "not_weighed";
            transaction.SyncAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync();
        return pendingTransactions.Count;
    }
}
