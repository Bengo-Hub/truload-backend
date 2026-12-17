using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Text.Json;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.Services.Interfaces;
using TruLoad.Backend.Services.Interfaces.Weighing;
using TruLoad.Backend.Services.Interfaces.Integration;
using TruLoad.Backend.Services.Interfaces.Yard;
using TruLoad.Backend.DTOs.Integration;
using TruLoad.Backend.Models.Weighing;
using TruLoad.Backend.Models;
using TruLoad.Backend.DTOs.Weighing;
using TruLoad.Backend.DTOs.Shared;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Data.Repositories.Weighing;
using TruLoad.Backend.Repositories.Weighing.Interfaces;
using TruLoad.Backend.Services.Implementations.Reporting;
using System.Security.Claims;

namespace TruLoad.Backend.Controllers.WeighingOperations;

[ApiController]
[Route("api/v1/weighing-transactions")]
[Authorize]
[EnableRateLimiting("weighing")]
public class WeighingController : ControllerBase
{
    private readonly IWeighingService _weighingService;
    private readonly IVehicleRepository _vehicleRepository;
    private readonly IKeNHAService _kenhaService;
    private readonly IVehicleTagService _vehicleTagService;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<WeighingController> _logger;
    private readonly TruLoadDbContext _context;
    private readonly ICacheService _cacheService;
    private readonly IToleranceRepository _toleranceRepository;
    private readonly IAxleGroupAggregationService _axleGroupAggregationService;

    public WeighingController(
        IWeighingService weighingService,
        IVehicleRepository vehicleRepository,
        IKeNHAService kenhaService,
        IVehicleTagService vehicleTagService,
        ITenantContext tenantContext,
        ILogger<WeighingController> logger,
        TruLoadDbContext context,
        ICacheService cacheService,
        IToleranceRepository toleranceRepository,
        IAxleGroupAggregationService axleGroupAggregationService)
    {
        _weighingService = weighingService;
        _vehicleRepository = vehicleRepository;
        _kenhaService = kenhaService;
        _vehicleTagService = vehicleTagService;
        _tenantContext = tenantContext;
        _logger = logger;
        _context = context;
        _cacheService = cacheService;
        _toleranceRepository = toleranceRepository;
        _axleGroupAggregationService = axleGroupAggregationService;
    }

    /// <summary>
    /// Searches weighing transactions with filters, pagination, and sorting.
    /// Results are automatically scoped to the user's station if assigned.
    /// </summary>
    /// <param name="request">Search filters and pagination parameters</param>
    /// <returns>Paginated list of weighing transactions</returns>
    [HttpGet]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(PagedResponse<WeighingTransactionDto>), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Search([FromQuery] SearchWeighingRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            // Use tenant context station if not explicitly provided in request
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var stationId = (request.StationId == null && isHqOrAdmin) ? null : (request.StationId ?? _tenantContext.StationId);

            _logger.LogDebug(
                "Searching weighing transactions: StationId={StationId}, OrgId={OrgId}",
                stationId, _tenantContext.OrganizationId);

            var (items, totalCount) = await _weighingService.SearchTransactionsAsync(
                stationId,
                request.VehicleRegNo,
                request.FromDate,
                request.ToDate,
                request.ControlStatus,
                request.IsCompliant,
                request.OperatorId,
                request.Skip,
                request.PageSize,
                request.SortBy,
                request.SortOrder,
                request.WeighingType,
                request.State,
                request.AxleConfiguration,
                request.SearchTicketNo,
                request.FromTime,
                request.ToTime,
                ToSearchExtras(request));

            var dtos = items.Select(t => MapToDto(t)).ToList();

            var result = PagedResponse<WeighingTransactionDto>.Create(
                dtos, totalCount, request.PageNumber, request.PageSize);

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching weighing transactions");
            return StatusCode(500, "An error occurred while searching weighing transactions.");
        }
    }

    /// <summary>
    /// Exports the commercial ticket list matching the given filters as CSV. Takes the same
    /// filters as <see cref="Search"/> (including FromTime/ToTime) and reuses the Reports module's
    /// shared CSV writer (<c>BaseReportGenerator.GenerateCsv</c>) rather than a new serializer.
    /// Columns are commercial-ticket fields only - enforcement-only fields (overload/compliance/
    /// tags/case) belong to the separate Reports module, not this export.
    /// </summary>
    [HttpGet("export")]
    [Authorize(Policy = "Permission:weighing.export")]
    [Produces("text/csv")]
    [ProducesResponseType(typeof(FileContentResult), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Export([FromQuery] SearchWeighingRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var stationId = (request.StationId == null && isHqOrAdmin) ? null : (request.StationId ?? _tenantContext.StationId);

            // Not paginated - streams up to a sane cap so a single export request can't attempt
            // to dump the entire table (mirrors SearchTransactionsLightAsync's existing cap).
            var (items, _) = await _weighingService.SearchTransactionsAsync(
                stationId,
                request.VehicleRegNo,
                request.FromDate,
                request.ToDate,
                request.ControlStatus,
                request.IsCompliant,
                request.OperatorId,
                skip: 0,
                take: 20000,
                request.SortBy,
                request.SortOrder,
                request.WeighingType,
                request.State,
                request.AxleConfiguration,
                request.SearchTicketNo,
                request.FromTime,
                request.ToTime,
                ToSearchExtras(request));

            var commercialItems = items.Where(t => t.WeighingMode == "commercial").ToList();

            // Batch-fetch the weighing fee per ticket (commercial fee lives on the Invoice record,
            // not on WeighingTransaction) - same lookup CommercialWeighingService.GetCommercialResultAsync
            // uses, just batched instead of per-row.
            var transactionIds = commercialItems.Select(t => t.Id).ToList();
            var feesByWeighingId = await _context.Invoices
                .AsNoTracking()
                .Where(i => i.WeighingId.HasValue && transactionIds.Contains(i.WeighingId.Value)
                    && i.InvoiceType == "commercial_weighing_fee")
                .ToDictionaryAsync(i => i.WeighingId!.Value, i => i.AmountDue);

            var headers = new[]
            {
                "Ticket Number", "Date/Time", "Station", "Vehicle Reg", "Transporter", "Driver",
                "Cargo Type", "Tare (kg)", "Gross (kg)", "Net (kg)", "Adjusted Net (kg)",
                "Tare Source", "Status", "Fee (KES)"
            };

            var rows = commercialItems.Select(t => new[]
            {
                t.TicketNumber ?? string.Empty,
                t.WeighedAt.ToString("yyyy-MM-dd HH:mm"),
                t.Station?.Name ?? string.Empty,
                t.VehicleRegNumber ?? string.Empty,
                t.SnapshotTransporterName ?? t.Transporter?.Name ?? string.Empty,
                t.SnapshotDriverName ?? (t.Driver != null ? $"{t.Driver.FullNames} {t.Driver.Surname}".Trim() : string.Empty),
                t.SnapshotCargoTypeName ?? t.Cargo?.Name ?? string.Empty,
                t.TareWeightKg?.ToString() ?? string.Empty,
                t.GrossWeightKg?.ToString() ?? string.Empty,
                t.NetWeightKg?.ToString() ?? string.Empty,
                t.AdjustedNetWeightKg?.ToString() ?? string.Empty,
                t.TareSource ?? string.Empty,
                t.ControlStatus ?? string.Empty,
                feesByWeighingId.TryGetValue(t.Id, out var fee) ? fee.ToString("F2") : string.Empty,
            });

            var csvBytes = BaseReportGenerator.GenerateCsv(headers, rows);
            return File(csvBytes, "text/csv", $"weighing-tickets_{DateTime.UtcNow:yyyyMMdd}.csv");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error exporting weighing tickets");
            return StatusCode(500, "An error occurred while exporting weighing tickets.");
        }
    }

    /// <summary>
    /// Gets axle violation distribution by axle type (Steering, SingleDrive, Tandem, Tridem, etc.).
    /// Must be declared before [HttpGet("{id}")] so the path is not matched as an id.
    /// </summary>
    [HttpGet("axle-type-violations")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<OverloadDistributionDto>), 200)]
    public async Task<IActionResult> GetAxleTypeViolations(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var grouped = await BuildAxleViolationDistributionAsync(dateFrom, dateTo, stationId, ct);
            return Ok(grouped);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting axle type violations");
            return StatusCode(500, "An error occurred while getting axle type violations.");
        }
    }

    /// <summary>
    /// Builds the axle-violation-by-type distribution using the SAME group-level, DB-driven
    /// tolerance logic as <see cref="IAxleGroupAggregationService"/> (Kenya law tolerates axle
    /// GROUPS, e.g. Tandem/Tridem, not individual axles) — NOT a raw per-axle
    /// measured-minus-permissible diff, which flags axles the authoritative compliance engine
    /// considers fully compliant (any group within its tolerance-adjusted limit). Grouping/tolerance
    /// resolution mirrors <see cref="TruLoad.Backend.Services.Implementations.Weighing.AxleGroupAggregationService.AggregateAxleGroupsAsync"/>
    /// exactly, but done set-based over the date range instead of per-transaction, and with the
    /// ToleranceSetting lookups cached per (legalFramework, isSingleAxle) combination (at most a
    /// handful system-wide) rather than re-queried per axle group — this endpoint can cover a wide
    /// date range, so a per-transaction async loop would be an N+1 query risk.
    /// </summary>
    private async Task<List<OverloadDistributionDto>> BuildAxleViolationDistributionAsync(
        DateTime? dateFrom, DateTime? dateTo, Guid? stationId, CancellationToken ct)
    {
        // Only weighings that can hold an axle overload: typed axle/both, or legacy rows not yet
        // typed. A compliant or gross-only weighing never reaches the axle scan.
        var weighings = _context.WeighingTransactions.AsNoTracking()
            .Where(wt => wt.CaptureStatus == "captured" && wt.DeletedAt == null)
            .Where(wt => wt.OverloadType == OverloadTypes.Axle || wt.OverloadType == OverloadTypes.Both
                         || (wt.OverloadType == null && !wt.IsCompliant));

        if (dateFrom.HasValue || dateTo.HasValue)
        {
            var (rangeFromUtc, rangeToUtcExclusive) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);
            weighings = weighings.Where(wt => wt.WeighedAt >= rangeFromUtc && wt.WeighedAt < rangeToUtcExclusive);
        }
        if (stationId.HasValue)
            weighings = weighings.Where(wt => wt.StationId == stationId.Value);

        // One row per axle group, summed in SQL. The limit stored at weighing time
        // (GroupPermissibleWeightKg) is used when present; legacy rows fall back to today's rule.
        var groups = await (
            from wa in _context.WeighingAxles.AsNoTracking()
            join wt in weighings on wa.WeighingId equals wt.Id
            group new { wa, wt } by new
            {
                wa.WeighingId,
                wa.AxleGrouping,
                LegalFramework = wt.Act != null && wt.Act.ActType == "EAC" ? "EAC" : "TRAFFIC_ACT",
                wt.OperationalAllowanceUsed
            } into g
            select new
            {
                g.Key.LegalFramework,
                g.Key.OperationalAllowanceUsed,
                AxleType = g.Max(x => x.wa.AxleType),
                AxleCount = g.Count(),
                MeasuredKg = g.Sum(x => x.wa.MeasuredWeightKg),
                PermissibleKg = g.Sum(x => x.wa.PermissibleWeightKg),
                StoredLimitKg = g.Max(x => x.wa.GroupPermissibleWeightKg)
            }).ToListAsync(ct);

        var toleranceCache = new Dictionary<(string LegalFramework, bool IsSingleAxle), (int? FixedKg, decimal Pct)>();
        var violatingByType = new Dictionary<string, int>();

        foreach (var g in groups)
        {
            int limitKg;
            if (g.StoredLimitKg.HasValue)
            {
                limitKg = g.StoredLimitKg.Value;
            }
            else
            {
                var cacheKey = (g.LegalFramework, g.AxleCount <= 1);
                if (!toleranceCache.TryGetValue(cacheKey, out var rule))
                {
                    rule = await _axleGroupAggregationService.ResolveGroupToleranceRuleAsync(g.AxleCount <= 1, g.LegalFramework);
                    toleranceCache[cacheKey] = rule;
                }
                var toleranceKg = rule.FixedKg ?? (rule.Pct > 0 ? (int)Math.Round(g.PermissibleKg * (rule.Pct / 100m)) : 0);
                limitKg = g.PermissibleKg + toleranceKg;
            }

            // An axle overload is a group over its limit beyond the operational allowance, the
            // same rule as the stored overload type.
            var allowanceKg = g.OperationalAllowanceUsed > 0 ? g.OperationalAllowanceUsed : 200;
            var overloadKg = g.MeasuredKg - limitKg;
            if (overloadKg > allowanceKg)
            {
                var type = string.IsNullOrEmpty(g.AxleType) ? "Other" : g.AxleType;
                violatingByType[type] = violatingByType.GetValueOrDefault(type) + 1;
            }
        }

        var grouped = violatingByType
            .Select(kv => new OverloadDistributionDto { Name = kv.Key, Count = kv.Value, Percentage = 0 })
            .OrderByDescending(x => x.Count)
            .ToList();

        var total = grouped.Sum(x => x.Count);
        foreach (var item in grouped)
            item.Percentage = total > 0 ? Math.Round((decimal)item.Count * 100 / total, 2) : 0;

        return grouped;
    }

    /// <summary>
    /// Gets axle violation distribution by axle type. Alias for analytics; respects dateFrom, dateTo, stationId.
    /// Must be declared before [HttpGet("{id}")] so the path is not matched as an id.
    /// </summary>
    [HttpGet("axle-violations")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<OverloadDistributionDto>), 200)]
    public async Task<IActionResult> GetAxleViolations(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var grouped = await BuildAxleViolationDistributionAsync(dateFrom, dateTo, stationId, ct);
            return Ok(grouped);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting axle violations");
            return StatusCode(500, "An error occurred while getting axle violations.");
        }
    }

    /// <summary>
    /// Gets a weighing transaction by ID.
    /// </summary>
    /// <param name="id">Transaction ID</param>
    /// <returns>Weighing transaction details with axle weights and compliance info</returns>
    [HttpGet("{id}")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingTransactionDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetById(Guid id)
    {
        try
        {
            var transaction = await _weighingService.GetTransactionAsync(id);
            if (transaction == null)
            {
                return NotFound($"Weighing transaction {id} not found");
            }

            var dto = MapToDto(transaction);
            return Ok(dto);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving weighing transaction {TransactionId}", id);
            return StatusCode(500, "An error occurred while retrieving the weighing transaction.");
        }
    }

    /// <summary>
    /// Initiates a new weighing transaction.
    /// Provide either VehicleId or VehicleRegNo. When VehicleRegNo is provided,
    /// the backend will look up the vehicle by reg number and auto-create it if not found.
    /// </summary>
    /// <param name="request">Weighing transaction details</param>
    /// <returns>Created transaction with ID and initial status</returns>
    [HttpPost]
    [Authorize(Policy = "Permission:weighing.create")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingTransactionDto), 201)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Create([FromBody] CreateWeighingRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var userGuid))
        {
            return Unauthorized("User ID not found in claims");
        }

        try
        {
            // Resolve vehicle: either by VehicleId or VehicleRegNo (lookup/create)
            Guid vehicleId;
            string vehicleRegNo;

            if (request.VehicleId.HasValue && request.VehicleId.Value != Guid.Empty)
            {
                vehicleId = request.VehicleId.Value;
                var vehicle = await _vehicleRepository.GetByIdAsync(vehicleId);
                vehicleRegNo = vehicle?.RegNo ?? request.VehicleRegNo?.Trim().ToUpper() ?? string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(request.VehicleRegNo))
            {
                var normalizedRegNo = request.VehicleRegNo.Trim().ToUpper();
                var existingVehicle = await _vehicleRepository.GetByRegNoAsync(normalizedRegNo);

                if (existingVehicle != null)
                {
                    vehicleId = existingVehicle.Id;
                    _logger.LogInformation("Found existing vehicle {RegNo} with ID {VehicleId}", normalizedRegNo, vehicleId);
                }
                else
                {
                    // Auto-create vehicle with just the registration number
                    var newVehicle = new Vehicle { RegNo = normalizedRegNo };
                    var created = await _vehicleRepository.CreateAsync(newVehicle);
                    vehicleId = created.Id;
                    _logger.LogInformation("Auto-created vehicle {RegNo} with ID {VehicleId}", normalizedRegNo, vehicleId);
                }
                vehicleRegNo = normalizedRegNo;
            }
            else
            {
                return BadRequest("Either VehicleId or VehicleRegNo must be provided.");
            }

            // Run sequentially to avoid DbContext concurrency issues
            // (all services share the same scoped DbContext)
            var transaction = await _weighingService.InitiateWeighingAsync(
                request.StationId,
                userGuid,
                vehicleId,
                vehicleRegNo,
                request.Bound,
                request.ScaleTestId,
                request.DriverId,
                request.TransporterId,
                request.WeighingType ?? "static",
                request.ActId,
                request.RoadId,
                request.SubcountyId,
                request.LocationTown,
                request.LocationSubcounty,
                request.LocationCounty,
                request.LocationLat,
                request.LocationLng,
                request.OriginId,
                request.DestinationId,
                request.CargoId,
                request.ClientLocalId);

            // Reload with includes so MapToDto gets Vehicle, Driver, Transporter, Origin, Destination, Cargo, Road, Subcounty, etc.
            var loaded = await _weighingService.GetTransactionAsync(transaction.Id);
            var transactionForDto = loaded ?? transaction;

            // Tag checks are informational — run after transaction is safely created
            var kenhaTag = await CheckKeNHATagAsync(vehicleRegNo);
            var localTags = await _vehicleTagService.CheckVehicleTagsAsync(vehicleRegNo);

            var dto = MapToDto(transactionForDto);
            dto.KeNHATagAlert = kenhaTag;
            dto.OpenTags = localTags;

            return CreatedAtAction(nameof(GetById), new { id = transaction.Id }, dto);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating weighing transaction");
            return StatusCode(500, "An error occurred while creating the weighing transaction.");
        }
    }

    /// <summary>
    /// Updates weighing transaction details (vehicle info, driver, etc.).
    /// </summary>
    /// <param name="id">Transaction ID</param>
    /// <param name="request">Updated transaction details</param>
    /// <returns>Updated transaction</returns>
    [HttpPut("{id}")]
    [Authorize(Policy = "Permission:weighing.update")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingTransactionDto), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateWeighingRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var transaction = await _weighingService.GetTransactionAsync(id);
            if (transaction == null)
            {
                return NotFound($"Weighing transaction {id} not found");
            }

            // Update only provided fields (include all metadata for weight ticket / compliance)
            if (!string.IsNullOrEmpty(request.VehicleRegNumber))
                transaction.VehicleRegNumber = request.VehicleRegNumber;

            if (request.DriverId.HasValue)
                transaction.DriverId = request.DriverId;

            if (request.TransporterId.HasValue)
                transaction.TransporterId = request.TransporterId;

            if (request.ActId.HasValue)
                transaction.ActId = request.ActId;

            if (request.OriginId.HasValue)
                transaction.OriginId = request.OriginId;

            if (request.DestinationId.HasValue)
                transaction.DestinationId = request.DestinationId;

            if (request.CargoId.HasValue)
                transaction.CargoId = request.CargoId;

            if (request.RoadId.HasValue)
                transaction.RoadId = request.RoadId;
            if (request.LocationTown != null)
                transaction.LocationTown = request.LocationTown;
            if (request.LocationSubcounty != null)
                transaction.LocationSubcounty = request.LocationSubcounty;
            if (request.LocationCounty != null)
                transaction.LocationCounty = request.LocationCounty;
            if (request.LocationLat.HasValue)
                transaction.LocationLat = request.LocationLat;
            if (request.SubcountyId.HasValue)
            {
                var subcountyExists = await _context.Subcounties.AsNoTracking().AnyAsync(s => s.Id == request.SubcountyId.Value);
                if (!subcountyExists)
                {
                    return BadRequest($"SubcountyId '{request.SubcountyId.Value}' is not valid. The subcounty may have been removed or does not exist.");
                }
                transaction.SubcountyId = request.SubcountyId;
            }
            if (request.LocationLng.HasValue)
                transaction.LocationLng = request.LocationLng;

            await _weighingService.UpdateTransactionAsync(transaction);

            // Reload with includes so MapToDto has Origin, Destination, Cargo, Vehicle, etc. populated
            var reloaded = await _weighingService.GetTransactionAsync(id);
            var dto = MapToDto(reloaded ?? transaction);
            return Ok(dto);
        }
        catch (KeyNotFoundException)
        {
            return NotFound($"Weighing transaction {id} not found");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == "23503")
        {
            _logger.LogWarning(ex, "Foreign key violation updating weighing transaction {TransactionId}", id);
            return BadRequest("One or more reference values (e.g. Subcounty, Road, Driver, Transporter) are invalid or do not exist. Check the selected location and entity IDs.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating weighing transaction {TransactionId}", id);
            return StatusCode(500, "An error occurred while updating the weighing transaction.");
        }
    }

    /// <summary>
    /// Deletes a weighing transaction (only allowed in Pending status).
    /// </summary>
    /// <param name="id">Transaction ID</param>
    /// <returns>No content on success</returns>
    [HttpDelete("{id}")]
    [Authorize(Policy = "Permission:weighing.delete")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Delete(Guid id)
    {
        try
        {
            var transaction = await _weighingService.GetTransactionAsync(id);
            if (transaction == null)
            {
                return NotFound($"Weighing transaction {id} not found");
            }

            if (transaction.CaptureStatus.ToUpper() != "PENDING")
            {
                return BadRequest($"Cannot delete weighing in status '{transaction.ControlStatus}'. Only Pending transactions can be deleted.");
            }

            await _weighingService.DeleteTransactionAsync(id);
            return NoContent();
        }
        catch (InvalidOperationException ex)
        {
            // Business-rule validation (e.g. non-Pending status) should return 400, not 500
            return BadRequest(ex.Message);
        }
        catch (KeyNotFoundException)
        {
            return NotFound($"Weighing transaction {id} not found");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting weighing transaction {TransactionId}", id);
            return StatusCode(500, "An error occurred while deleting the weighing transaction.");
        }
    }

    /// <summary>
    /// Captures axle weights for a weighing transaction.
    /// Unified endpoint for all weighing modes (Static, WIM, Mobile):
    /// Frontend sends array of WeighingAxle objects regardless of capture mode.
    /// Backend calculates GVW and validates compliance.
    /// </summary>
    /// <param name="id">Transaction ID</param>
    /// <param name="request">Captured axle weights (multiple axles in single call)</param>
    /// <returns>Updated transaction with compliance status</returns>
    [HttpPost("{id}/capture-weights")]
    [Authorize(Policy = "Permission:weighing.create")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingResultDto), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CaptureWeights(Guid id, [FromBody] CaptureWeightsRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        if (request.Axles == null || !request.Axles.Any())
        {
            return BadRequest("At least one axle weight must be provided");
        }

        try
        {
            // Map DTOs to entities (configId resolved by service layer if not provided)
            var axles = request.Axles.Select(dto => new WeighingAxle
            {
                AxleNumber = dto.AxleNumber,
                MeasuredWeightKg = dto.MeasuredWeightKg,
                AxleConfigurationId = dto.AxleConfigurationId.HasValue && dto.AxleConfigurationId.Value != Guid.Empty
                    ? dto.AxleConfigurationId.Value
                    : Guid.Empty,
                WeighingId = id,
                CapturedAt = DateTime.UtcNow
            }).ToList();

            // CaptureWeightsAsync saves axles, resolves config, and runs compliance
            var transaction = await _weighingService.CaptureWeightsAsync(id, axles);

            var resultDto = await MapToResultDtoAsync(transaction);
            return Ok(resultDto);
        }
        catch (KeyNotFoundException)
        {
            return NotFound($"Weighing transaction {id} not found");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error capturing weights for transaction {TransactionId}", id);
            return StatusCode(500, "An error occurred while capturing weights.");
        }
    }

    /// <summary>
    /// Processes autoweigh capture from TruConnect middleware.
    /// Creates weighing transaction, captures weights, and calculates compliance in a single operation.
    /// Supports idempotency via optional ClientLocalId field.
    /// </summary>
    /// <param name="request">Autoweigh capture data from middleware</param>
    /// <returns>Compliance result with weighing details</returns>
    [HttpPost("autoweigh")]
    [Authorize(Policy = "Permission:weighing.webhook")]
    [EnableRateLimiting("autoweigh")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(AutoweighResultDto), 201)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Autoweigh([FromBody] AutoweighCaptureRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        if (request.Axles == null || !request.Axles.Any())
        {
            return BadRequest("At least one axle weight must be provided");
        }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var userGuid))
        {
            return Unauthorized("User ID not found in claims");
        }

        try
        {
            var result = await _weighingService.ProcessAutoweighAsync(request, userGuid);

            _logger.LogInformation(
                "Autoweigh processed: Transaction={TransactionId}, Vehicle={VehicleReg}, GVW={GvwKg}kg, Status={Status}",
                result.WeighingId, result.VehicleRegNumber, result.GvwMeasuredKg, result.ControlStatus);

            return CreatedAtAction(nameof(GetById), new { id = result.WeighingId }, result);
        }
        catch (InvalidOperationException ex)
        {
            // Scale test not found or other validation errors
            _logger.LogWarning(ex, "Autoweigh validation failed");
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing autoweigh");
            return StatusCode(500, "An error occurred while processing the autoweigh request.");
        }
    }

    /// <summary>
    /// Downloads the weight ticket PDF for a completed weighing transaction.
    /// </summary>
    /// <param name="id">Transaction ID</param>
    /// <returns>PDF document</returns>
    [HttpGet("{id}/ticket/pdf")]
    // Surfaced/linked from the case register too, so case officers (case.read) can view the
    // weight ticket without also needing weighing.read.
    [HasAnyPermission("weighing.read", "case.read")]
    // No [Produces("application/pdf")] - it triggers ASP.NET Core's strict content-negotiation
    // check and 406s any client whose Accept header doesn't explicitly include "application/pdf"
    // (confirmed live 2026-09-05 - a plain API client got a 406 fetching this exact endpoint).
    // File() below already sets the real response content-type; this attribute was only ever
    // Swagger documentation, and an actively harmful one.
    [ProducesResponseType(typeof(FileResult), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetWeightTicketPdf(Guid id)
    {
        try
        {
            var transaction = await _weighingService.GetTransactionAsync(id);
            if (transaction == null)
            {
                return NotFound($"Weighing transaction {id} not found");
            }

            var pdfBytes = await _weighingService.GenerateWeightTicketPdfAsync(id);
            return File(pdfBytes, "application/pdf", $"WeightTicket_{transaction.TicketNumber}.pdf");
        }
        catch (KeyNotFoundException)
        {
            return NotFound($"Weighing transaction {id} not found");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating weight ticket PDF for transaction {TransactionId}", id);
            return StatusCode(500, "An error occurred while generating the weight ticket PDF.");
        }
    }

    /// <summary>
    /// Initiates a reweigh cycle for a non-compliant vehicle.
    /// </summary>
    /// <param name="request">Original weighing ID and new ticket number</param>
    /// <returns>New reweigh transaction</returns>
    [HttpPost("reweigh")]
    [Authorize(Policy = "Permission:weighing.create")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingTransactionDto), 201)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> StartReweigh([FromBody] InitiateReweighRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var userGuid))
        {
            return Unauthorized("User ID not found in claims");
        }

        try
        {
            var transaction = await _weighingService.InitiateReweighAsync(
                request.OriginalWeighingId,
                request.ReweighTicketNumber,
                userGuid,
                request.ReliefTruckRegNumber,
                request.ReliefTruckEmptyWeightKg);
            
            var dto = MapToDto(transaction);
            return CreatedAtAction(nameof(GetById), new { id = transaction.Id }, dto);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (KeyNotFoundException)
        {
            return NotFound("Original weighing transaction not found.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error initiating reweigh transaction");
            return StatusCode(500, "An error occurred while initiating the reweigh transaction.");
        }
    }

    // ============================================================================
    // Dashboard Statistics Endpoints
    // ============================================================================

    /// <summary>
    /// Gets weighing statistics for the dashboard.
    /// Supports date range filtering.
    /// </summary>
    [HttpGet("statistics")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(WeighingStatisticsDto), 200)]
    public async Task<IActionResult> GetStatistics(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        [FromQuery] string? weighingType,
        [FromQuery] string? controlStatus,
        [FromQuery] string? complianceBasis,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            // Centralized EAT-aware day-boundary resolution (Common/WeighingQueryHelpers.cs) - fixes
            // the confirmed bug where SpecifyKind(...,Utc) relabelled the client's calendar date as
            // UTC instead of converting from Nairobi local time, shifting every "selected day" by 3h.
            var (from, toExclusive) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);
            var to = toExclusive.AddTicks(-1);

            WeighingStatsAggregate agg;
            int uniqueTransporters;

            var liveRange = _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.DeletedAt == null && wt.WeighedAt >= from && wt.WeighedAt < toExclusive)
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId);

            // MV has no WeighingType/ControlStatus columns to filter BY (it only has pre-aggregated
            // counts per status) — query live table directly whenever either filter is active.
            bool useDirectQuery = !string.IsNullOrWhiteSpace(weighingType) || !string.IsNullOrWhiteSpace(controlStatus);
            if (useDirectQuery)
            {
                var q = liveRange;
                if (!string.IsNullOrWhiteSpace(weighingType))
                    q = q.Where(wt => wt.WeighingType == weighingType);
                // A chosen status can be an unfinished one such as Pending, so these figures follow
                // the tickets list for that status. Without one they count finished weighings only.
                if (!string.IsNullOrWhiteSpace(controlStatus))
                    q = WeighingQueryHelpers.ApplyControlStatusFilter(q, controlStatus);
                else
                    q = q.Where(wt => wt.CaptureStatus == "captured");

                // One SQL statement for every count and sum (was ~9 round trips).
                agg = await WeighingStatsAggregate.ComputeAsync(q, ct);
                uniqueTransporters = await q.Where(wt => wt.TransporterId != null).Select(wt => wt.TransporterId).Distinct().CountAsync(ct);
            }
            else
            {
                var captured = liveRange.Where(wt => wt.CaptureStatus == "captured");

                // weighing_date in the MV is an EAT date, so these bounds must be EAT dates too
                var fromEatDate = WeighingQueryHelpers.ToEatDate(from);
                var toEatDate = WeighingQueryHelpers.ToEatDate(to);
                var todayEatDate = WeighingQueryHelpers.ToEatDate(DateTime.UtcNow);
                var todayStartUtc = WeighingQueryHelpers.CurrentEatDayStartUtc();
                var rows = await _context.MvDailyWeighingStats
                    .AsNoTracking()
                    .Where(m => m.WeighingDate >= fromEatDate && m.WeighingDate <= toEatDate)
                    .Where(m => !effectiveStationId.HasValue || m.StationId == effectiveStationId)
                    .Where(m => m.WeighingDate < todayEatDate) // Exclude today - use live data below
                    .ToListAsync(ct);

                // Today comes live (the MV may not be refreshed yet), in one statement.
                var today = toExclusive > todayStartUtc
                    ? await WeighingStatsAggregate.ComputeAsync(captured.Where(wt => wt.WeighedAt >= todayStartUtc), ct)
                    : WeighingStatsAggregate.Empty;

                // The MV has no USD-fee, net-weight or distinct-transporter columns; those come live
                // for the full range, in one statement plus the distinct count.
                var liveTotals = await captured
                    .GroupBy(_ => 1)
                    .Select(g => new { Usd = g.Sum(w => w.TotalFeeUsd), Net = g.Sum(w => (long)(w.NetWeightKg ?? 0)) })
                    .FirstOrDefaultAsync(ct);
                uniqueTransporters = await captured
                    .Where(wt => wt.TransporterId != null)
                    .Select(wt => wt.TransporterId)
                    .Distinct()
                    .CountAsync(ct);

                agg = new WeighingStatsAggregate
                {
                    Total = (int)rows.Sum(m => m.TotalWeighings) + today.Total,
                    Legal = (int)rows.Sum(m => m.LegalCount) + today.Legal,
                    Warning = (int)rows.Sum(m => m.WarningCount) + today.Warning,
                    Overloaded = (int)rows.Sum(m => m.OverloadedCount) + today.Overloaded,
                    GrossOverload = (int)rows.Sum(m => m.GrossOverloadCount) + today.GrossOverload,
                    AxleOverload = (int)rows.Sum(m => m.AxleOverloadCount) + today.AxleOverload,
                    AxleOnlyOverload = (int)rows.Sum(m => m.AxleOnlyOverloadCount) + today.AxleOnlyOverload,
                    BothOverload = (int)rows.Sum(m => m.BothOverloadCount) + today.BothOverload,
                    FeesKes = rows.Sum(m => m.TotalFeesKes ?? 0) + today.FeesKes,
                    FeesUsd = liveTotals?.Usd ?? 0,
                    NetWeightKg = liveTotals?.Net ?? 0,
                    GrossOverloadKgSum = rows.Sum(m => m.GrossOverloadKgSum ?? 0) + today.GrossOverloadKgSum,
                    GrossOverloadKgCount = (int)rows.Sum(m => m.GrossOverloadKgCount) + today.GrossOverloadKgCount,
                    AxleOverloadKgSum = rows.Sum(m => m.AxleOverloadKgSum ?? 0) + today.AxleOverloadKgSum,
                    AxleOverloadKgCount = (int)rows.Sum(m => m.AxleOverloadKgCount) + today.AxleOverloadKgCount,
                };
            }

            var totalWeighings = agg.Total;
            var legalCount = agg.Legal;
            var overloadedCount = agg.Overloaded;
            var warningCount = agg.Warning;
            var reportingMode = await OverloadReportingMode.ResolveAsync(_context, _tenantContext.OrganizationId, ct);
            var basis = ComplianceBasis.Resolve(complianceBasis, reportingMode);
            int CompliantOn(string b) => ComplianceBasis.Compliant(b, agg.Total, agg.Legal, agg.GrossOverload, agg.AxleOverload, agg.AxleOnlyOverload);
            var compliantCount = CompliantOn(basis);
            var complianceRate = ComplianceBasis.Rate(compliantCount, totalWeighings);
            var complianceRates = ComplianceBasis.Values.ToDictionary(b => b, b => ComplianceBasis.Rate(CompliantOn(b), totalWeighings));
            var totalFeesKes = agg.FeesKes;
            var totalFeesUsd = agg.FeesUsd;
            var totalNetWeightKg = agg.NetWeightKg;
            var avgOverloadKg = agg.AvgGrossOverloadKg;

            // Commercial tariff-engine revenue and tolerance-exception count for the same range —
            // computed unconditionally (independent of the MV-vs-direct-query branch above, since
            // neither depends on weighingType/controlStatus and the MV has no columns for either).
            // See WeighingStatisticsDto.TariffRevenueKes for why this can't just reuse totalFeesKes.
            // NOTE: `@from` (not `from`) is required in the `where` clauses below — plain `from`
            // is a contextual query-syntax keyword, and this method already has a local variable
            // named `from` (from ResolveEatDayRange), which the parser otherwise misreads as the
            // start of a nested query clause (CS1525) rather than a value reference.
            var tariffRevenueKes = await (
                from inv in _context.Invoices.AsNoTracking()
                join wt in _context.WeighingTransactions.AsNoTracking() on inv.WeighingId equals wt.Id
                where inv.InvoiceType == "commercial_weighing_fee"
                    && wt.WeighedAt >= @from && wt.WeighedAt < toExclusive && wt.DeletedAt == null
                    && (!effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                select inv.AmountDue
            ).SumAsync(ct)
            + await (
                from acc in _context.CommercialTariffAccruals.AsNoTracking()
                join wt in _context.WeighingTransactions.AsNoTracking() on acc.WeighingId equals wt.Id
                where wt.WeighedAt >= @from && wt.WeighedAt < toExclusive && wt.DeletedAt == null
                    && (!effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                select acc.ComputedAmountKes
            ).SumAsync(ct);

            var toleranceExceededCount = await _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < toExclusive && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                .CountAsync(wt => wt.ToleranceExceeded, ct);

            return Ok(new WeighingStatisticsDto
            {
                TotalWeighings = totalWeighings,
                LegalCount = legalCount,
                OverloadedCount = overloadedCount,
                WarningCount = warningCount,
                ComplianceRate = complianceRate,
                ComplianceBasis = basis,
                CompliantCount = compliantCount,
                ComplianceRates = complianceRates,
                TotalFeesKes = totalFeesKes,
                TotalFeesUsd = totalFeesUsd,
                AvgOverloadKg = avgOverloadKg,
                TotalNetWeightKg = totalNetWeightKg,
                UniqueTransporters = uniqueTransporters,
                TariffRevenueKes = tariffRevenueKes,
                ToleranceExceededCount = toleranceExceededCount,
                GrossOverloadCount = agg.GrossOverload,
                AxleOverloadCount = agg.AxleOverload,
                AxleOnlyOverloadCount = agg.AxleOnlyOverload,
                BothOverloadCount = agg.BothOverload,
                AvgAxleOverloadKg = agg.AvgAxleOverloadKg,
                OverloadReportingMode = reportingMode
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting weighing statistics");
            return StatusCode(500, "An error occurred while getting weighing statistics.");
        }
    }

    /// <summary>
    /// Gets compliance trend data for charts.
    /// Returns daily compliance/overload counts over the date range.
    /// </summary>
    [HttpGet("compliance-trend")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<ComplianceTrendDto>), 200)]
    public async Task<IActionResult> GetComplianceTrend(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (from, to) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            // Server-side GROUP BY using composite index IX_weighing_transactions_station_status_date
            var trendData = await _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < to && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                // Group by the EAT-local calendar date (not the raw UTC date) so an early-morning
                // EAT weighing (e.g. 01:00 EAT = 22:00 UTC the previous day) lands on the day the
                // officer actually weighed it on, not the day before.
                .GroupBy(wt => wt.WeighedAt.AddHours(3).Date)
                .OrderBy(g => g.Key)
                .Select(g => new
                {
                    Date = g.Key,
                    Compliant = g.Count(t => t.ControlStatus == "Compliant"),
                    Overloaded = g.Count(t => t.ControlStatus == "Overloaded"),
                    Warning = g.Count(t => t.ControlStatus == "Warning"),
                    // Same conditions as OverloadTypes.ApplyFilter, including the legacy fallback.
                    GrossOverload = g.Count(t => t.OverloadType == OverloadTypes.Gross || t.OverloadType == OverloadTypes.Both
                                                 || (t.OverloadType == null && t.ControlStatus == "Overloaded")),
                    AxleOnly = g.Count(t => t.OverloadType == OverloadTypes.Axle
                                            || (t.OverloadType == null && t.ControlStatus == "Warning")),
                    Both = g.Count(t => t.OverloadType == OverloadTypes.Both)
                })
                .ToListAsync(ct);

            var trend = trendData.Select(d => new ComplianceTrendDto
            {
                Name = d.Date.ToString("MMM dd"),
                Compliant = d.Compliant,
                Overloaded = d.Overloaded,
                Warning = d.Warning,
                GrossOverload = d.GrossOverload,
                AxleOnly = d.AxleOnly,
                Both = d.Both
            }).ToList();

            return Ok(trend);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting compliance trend");
            return StatusCode(500, "An error occurred while getting compliance trend.");
        }
    }

    /// <summary>
    /// Gets tonnage-trend data for commercial weighing charts/reports, bucketed by
    /// hour/day/week/month (EAT-local) - built for tenants (e.g. quarry/waste-treatment) who bill
    /// their own downstream client off periodic tonnage rollups, and for the equivalent Dashboard/
    /// Reports "tonnage trend" chart. Unlike <see cref="GetComplianceTrend"/> (SQL-translatable daily
    /// GroupBy), week/month buckets aren't expressible as a translatable LINQ GroupBy key, so rows
    /// are materialized first and bucketed in memory via <see cref="WeighingQueryHelpers.BucketEatStart"/>.
    /// </summary>
    [HttpGet("tonnage-trend")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<TonnageTrendDto>), 200)]
    public async Task<IActionResult> GetTonnageTrend(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        [FromQuery] Guid? transporterId,
        [FromQuery] TonnageTrendGranularity granularity = TonnageTrendGranularity.Day,
        CancellationToken ct = default)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (from, toExclusive) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            var baseQuery = _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < toExclusive && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                .Where(wt => !transporterId.HasValue || wt.TransporterId == transporterId);

            // SQL sums per EAT hour (hourly trend) or EAT day (the rest), so at most 24 rows a day
            // reach memory instead of every weighing. Week and month buckets are then folded from
            // these partial sums with the same rule as before (BucketFromEatLocal).
            var partials = await WeighingQueryHelpers
                .TonnagePartials(baseQuery, byHour: granularity == TonnageTrendGranularity.Hour)
                .ToListAsync(ct);

            var trend = partials
                .GroupBy(p => WeighingQueryHelpers.BucketFromEatLocal(p.EatLocal, granularity))
                .OrderBy(g => g.Key)
                .Select(g => new TonnageTrendDto
                {
                    Name = WeighingQueryHelpers.FormatBucketLabel(g.Key, granularity),
                    PeriodStart = g.Key,
                    TotalNetWeightKg = g.Sum(p => p.NetWeightKg),
                    TransactionCount = g.Sum(p => p.Count),
                })
                .ToList();

            return Ok(trend);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting tonnage trend");
            return StatusCode(500, "An error occurred while getting tonnage trend.");
        }
    }

    /// <summary>
    /// Gets tolerance-exception-rate trend data for commercial weighing charts, bucketed by EAT
    /// calendar day - built for the "how often does declared weight disagree with measured weight
    /// beyond the org's configured tolerance" business question, the commercial-only counterpart to
    /// <see cref="GetComplianceTrend"/>'s enforcement compliant/overloaded/warning breakdown. Uses the
    /// same SQL-translatable daily GroupBy pattern (day-only grain, no hour/week/month need here).
    /// </summary>
    [HttpGet("tolerance-trend")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<ToleranceTrendDto>), 200)]
    public async Task<IActionResult> GetToleranceTrend(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (from, to) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            var trendData = await _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < to && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                .GroupBy(wt => wt.WeighedAt.AddHours(3).Date)
                .OrderBy(g => g.Key)
                .Select(g => new
                {
                    Date = g.Key,
                    Total = g.Count(),
                    ToleranceExceeded = g.Count(t => t.ToleranceExceeded)
                })
                .ToListAsync(ct);

            var trend = trendData.Select(d => new ToleranceTrendDto
            {
                Name = d.Date.ToString("MMM dd"),
                TotalWeighings = d.Total,
                ToleranceExceededCount = d.ToleranceExceeded,
                ToleranceExceptionRate = d.Total > 0 ? Math.Round((decimal)d.ToleranceExceeded / d.Total * 100, 1) : 0
            }).ToList();

            return Ok(trend);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting tolerance trend");
            return StatusCode(500, "An error occurred while getting tolerance trend.");
        }
    }

    /// <summary>
    /// Gets overload distribution by severity bands.
    /// </summary>
    [HttpGet("overload-distribution")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<OverloadDistributionDto>), 200)]
    public async Task<IActionResult> GetOverloadDistribution(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (from, to) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            // Tenant and database in the key: an HQ user has no station, so without them one
            // tenant's cached chart could be served to another.
            var cacheKey = $"dashboard:overload-dist:{_tenantContext.OrganizationCode}:{_tenantContext.OrganizationId}:{(_tenantContext.IsTestMode ? "test" : "live")}:{from:yyyyMMddHHmm}:{to:yyyyMMddHHmm}:{effectiveStationId}:{string.Join("+", _tenantContext.AccessibleStationIds.Order())}";
            var cached = await _cacheService.GetStringAsync(cacheKey, ct);
            if (cached != null)
                return Ok(JsonSerializer.Deserialize<List<OverloadDistributionDto>>(cached));

            // Project only the overload percentage from DB (avoids loading full records).
            // "ControlStatus == \"OVERLOAD\"" was a confirmed bug - that value is never persisted
            // (the real value is "Overloaded"), so this chart was always empty.
            var pcts = await WeighingQueryHelpers
                .ApplyControlStatusFilter(
                    _context.WeighingTransactions.AsNoTracking()
                        .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < to && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                        .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                        .Where(wt => wt.GvwPermissibleKg > 0),
                    "Overloaded")
                .Select(wt => (double)wt.OverloadKg / (double)wt.GvwPermissibleKg * 100)
                .ToListAsync(ct);

            var total = pcts.Count;
            var bands = new List<(string Name, double Min, double Max)>
            {
                ("0-5%",    0,   5),
                ("5-10%",   5,  10),
                ("10-20%", 10,  20),
                ("20-50%", 20,  50),
                (">50%",   50, double.MaxValue)
            };

            var distribution = bands.Select(b =>
            {
                var count = pcts.Count(p => p >= b.Min && (b.Max == double.MaxValue || p < b.Max));
                return new OverloadDistributionDto
                {
                    Name = b.Name,
                    Count = count,
                    Percentage = total > 0 ? Math.Round((decimal)count / total * 100, 1) : 0
                };
            }).ToList();

            await _cacheService.SetStringAsync(cacheKey, JsonSerializer.Serialize(distribution), TimeSpan.FromMinutes(5), ct);
            return Ok(distribution);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting overload distribution");
            return StatusCode(500, "An error occurred while getting overload distribution.");
        }
    }

    /// <summary>
    /// Gets vehicle type distribution.
    /// </summary>
    [HttpGet("vehicle-distribution")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<object>), 200)]
    public async Task<IActionResult> GetVehicleDistribution(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (from, to) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            var cacheKey = $"dashboard:vehicle-dist:{_tenantContext.OrganizationCode}:{_tenantContext.OrganizationId}:{(_tenantContext.IsTestMode ? "test" : "live")}:{from:yyyyMMddHHmm}:{to:yyyyMMddHHmm}:{effectiveStationId}:{string.Join("+", _tenantContext.AccessibleStationIds.Order())}";
            var cached = await _cacheService.GetStringAsync(cacheKey, ct);
            if (cached != null)
                return Ok(JsonSerializer.Deserialize<List<object>>(cached));

            // Server-side GroupBy by WeighingType — avoids loading full records + axle joins
            var data = await _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.WeighedAt >= from && wt.WeighedAt < to && wt.DeletedAt == null && wt.CaptureStatus == "captured")
                .Where(wt => !effectiveStationId.HasValue || wt.StationId == effectiveStationId)
                .GroupBy(wt => wt.WeighingType)
                .OrderBy(g => g.Key)
                .Select(g => new { Name = g.Key ?? "Unknown", Value = g.Count() })
                .ToListAsync(ct);

            var json = JsonSerializer.Serialize(data);
            await _cacheService.SetStringAsync(cacheKey, json, TimeSpan.FromMinutes(5), ct);
            return Ok(data);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting vehicle distribution");
            return StatusCode(500, "An error occurred while getting vehicle distribution.");
        }
    }

    /// <summary>
    /// Gets daily weighing volume trend.
    /// </summary>
    [HttpGet("daily-volume")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<object>), 200)]
    public async Task<IActionResult> GetDailyVolume(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? stationId,
        CancellationToken ct)
    {
        try
        {
            var isHqOrAdmin = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
            var effectiveStationId = (stationId == null && isHqOrAdmin) ? null : (stationId ?? _tenantContext.StationId);
            var (fromUtc, toUtcExclusive) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            // weighing_date in the MV is an EAT date, so these bounds must be EAT dates too
            var from = WeighingQueryHelpers.ToEatDate(fromUtc);
            var to = WeighingQueryHelpers.ToEatDate(toUtcExclusive.AddTicks(-1));

            var rows = await _context.MvDailyWeighingStats
                .AsNoTracking()
                .Where(m => m.WeighingDate >= from && m.WeighingDate <= to)
                .Where(m => !effectiveStationId.HasValue || m.StationId == effectiveStationId)
                .ToListAsync(ct);

            var volume = rows
                .GroupBy(m => m.WeighingDate)
                .OrderBy(g => g.Key)
                .Select(g => new
                {
                    name = g.Key.ToString("MMM dd"),
                    total = g.Sum(m => m.TotalWeighings)
                })
                .ToList();

            return Ok(volume);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting daily volume");
            return StatusCode(500, "An error occurred while getting daily volume.");
        }
    }

    // ============================================================================
    // KeNHA Tag Verification
    // ============================================================================

    /// <summary>
    /// Checks if a vehicle has an existing KeNHA tag/prohibition.
    /// Only returns data when KeNHA integration is configured and active.
    /// Called by the capture screen after vehicle number plate is entered.
    /// </summary>
    /// <param name="regNo">Vehicle registration number</param>
    /// <returns>Tag alert if found, null if no tag or integration unavailable</returns>
    [HttpGet("kenha-tag-check/{regNo}")]
    [Authorize(Policy = "Permission:weighing.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(KeNHATagAlertDto), 200)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> CheckKeNHATag(string regNo)
    {
        var alert = await CheckKeNHATagAsync(regNo);
        if (alert == null)
            return NoContent();

        return Ok(alert);
    }

    /// <summary>
    /// Background KeNHA tag check. Returns null if integration is unavailable or no tag found.
    /// Gracefully handles all errors to never block the weighing workflow.
    /// </summary>
    private async Task<KeNHATagAlertDto?> CheckKeNHATagAsync(string regNo)
    {
        try
        {
            if (!await _kenhaService.IsAvailableAsync())
                return null;

            var result = await _kenhaService.VerifyVehicleTagAsync(regNo);
            if (result == null || !result.HasTag)
                return null;

            var alertLevel = result.TagStatus?.ToLower() switch
            {
                "open" => "critical",
                "closed" => "info",
                _ => "warning"
            };

            return new KeNHATagAlertDto
            {
                HasTag = true,
                TagStatus = result.TagStatus,
                TagCategory = result.TagCategory,
                Reason = result.Reason,
                Station = result.Station,
                TagDate = result.TagDate,
                TagUid = result.TagUid,
                AlertLevel = alertLevel,
                Message = $"Vehicle has an existing KeNHA tag ({result.TagStatus}): {result.Reason ?? result.TagCategory ?? "Unknown reason"}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "KeNHA tag check failed for {RegNo}, continuing without tag data", regNo);
            return null;
        }
    }

    // ============================================================================
    // DTO Mapping Methods
    // ============================================================================

    /// <summary>
    /// Maps WeighingTransaction entity to WeighingTransactionDto.
    /// </summary>
    private WeighingTransactionDto MapToDto(WeighingTransaction transaction)
    {
        var axles = transaction.WeighingAxles?.ToList() ?? new List<WeighingAxle>();
        var isMultiDeck = transaction.WeighingType == "multideck" || transaction.WeighingType == "static";

        // Axle configuration: prefer vehicle's; when vehicle has none (e.g. mobile auto-created vehicle), use config from weighing axles
        var axleConfigCode = transaction.Vehicle?.AxleConfiguration?.AxleCode
            ?? axles.OrderBy(a => a.AxleNumber).Select(a => a.AxleConfiguration?.AxleCode).FirstOrDefault(ac => !string.IsNullOrEmpty(ac));

        return new WeighingTransactionDto
        {
            Id = transaction.Id,
            TicketNumber = transaction.TicketNumber,
            VehicleId = transaction.VehicleId,
            VehicleRegNumber = transaction.VehicleRegNumber,
            DriverId = transaction.DriverId,
            TransporterId = transaction.TransporterId,
            StationId = transaction.StationId ?? Guid.Empty,
            WeighedByUserId = transaction.WeighedByUserId,
            WeighingType = transaction.WeighingType,
            Bound = transaction.Bound,
            GvwMeasuredKg = transaction.GvwMeasuredKg,
            GvwPermissibleKg = transaction.GvwPermissibleKg,
            OverloadKg = transaction.OverloadKg,
            ExcessKg = Math.Max(0, transaction.OverloadKg),
            ControlStatus = transaction.ControlStatus,
            OverloadType = transaction.OverloadType,
            AxleOverloadKg = transaction.AxleOverloadKg,
            AxleGroupsOverloadedCount = transaction.AxleGroupsOverloadedCount,
            TotalFeeUsd = transaction.TotalFeeUsd,
            TotalFeeKes = transaction.TotalFeeKes,
            ChargingCurrency = transaction.Act?.ChargingCurrency ?? "KES",
            IsCompliant = transaction.IsCompliant,
            IsSentToYard = transaction.IsSentToYard,
            ViolationReason = transaction.ViolationReason,
            CaptureStatus = transaction.CaptureStatus,
            CaptureSource = transaction.CaptureSource,
            WeighedAt = transaction.WeighedAt,
            IsSync = transaction.IsSync,
            ReweighCycleNo = transaction.ReweighCycleNo,
            OriginalWeighingId = transaction.OriginalWeighingId,
            HasPermit = transaction.HasPermit,

            // Vehicle details (vehicle may be auto-created with only reg number on mobile). Use empty string instead of null for display.
            VehicleMake = transaction.Vehicle?.Make ?? string.Empty,
            VehicleModel = transaction.Vehicle?.Model ?? string.Empty,
            VehicleType = transaction.Vehicle?.VehicleType ?? string.Empty,
            AxleConfiguration = axleConfigCode ?? string.Empty,
            IsMultiDeck = isMultiDeck,

            // People
            DriverName = transaction.Driver?.FullNames ?? string.Empty,
            TransporterName = transaction.Transporter?.Name ?? string.Empty,
            WeighedByUserName = transaction.WeighedByUser?.FullName ?? string.Empty,

            // Station
            StationName = transaction.Station?.Name ?? string.Empty,
            StationCode = transaction.Station?.Code ?? string.Empty,

            // Scale test (daily calibration verification for this session)
            ScaleTestId = transaction.ScaleTestId,
            ScaleTestResult = transaction.ScaleTest?.Result,
            ScaleTestCarriedAt = transaction.ScaleTest?.CarriedAt,

            // Timing — ProcessingTimeSeconds is set at CaptureStatus="captured"; null for pre-migration records
            TimeTakenSeconds = transaction.ProcessingTimeSeconds,

            // Deck weights from axle groupings (A/B/C/D) — only for static/multideck
            DeckAWeightKg = isMultiDeck ? NullIfZero(axles.Where(a => a.AxleGrouping == "A").Sum(a => a.MeasuredWeightKg)) : null,
            DeckBWeightKg = isMultiDeck ? NullIfZero(axles.Where(a => a.AxleGrouping == "B").Sum(a => a.MeasuredWeightKg)) : null,
            DeckCWeightKg = isMultiDeck ? NullIfZero(axles.Where(a => a.AxleGrouping == "C").Sum(a => a.MeasuredWeightKg)) : null,
            DeckDWeightKg = isMultiDeck ? NullIfZero(axles.Where(a => a.AxleGrouping == "D").Sum(a => a.MeasuredWeightKg)) : null,

            // Route & Cargo. Use empty string for display fields so response does not return null.
            OriginId = transaction.OriginId,
            DestinationId = transaction.DestinationId,
            CargoId = transaction.CargoId,
            SourceLocation = transaction.Origin?.Name ?? string.Empty,
            DestinationLocation = transaction.Destination?.Name ?? string.Empty,
            CargoType = transaction.Cargo?.Name ?? string.Empty,
            CargoDescription = transaction.Cargo?.Category ?? string.Empty,

            RoadId = transaction.RoadId,
            RoadName = transaction.Road?.Name ?? string.Empty,
            RoadCode = transaction.Road?.Code ?? string.Empty,
            SubcountyId = transaction.SubcountyId,
            LocationSubcounty = transaction.LocationSubcounty ?? string.Empty,
            LocationTown = transaction.LocationTown ?? string.Empty,
            LocationCounty = transaction.LocationCounty ?? string.Empty,
            LocationLat = transaction.LocationLat,
            LocationLng = transaction.LocationLng,

            WeighingAxles = axles.Select(a => new WeighingAxleDto
            {
                Id = a.Id,
                AxleNumber = a.AxleNumber,
                MeasuredWeightKg = a.MeasuredWeightKg,
                PermissibleWeightKg = a.PermissibleWeightKg,
                OverloadKg = a.OverloadKg,
                AxleConfigurationId = a.AxleConfigurationId,
                AxleWeightReferenceId = a.AxleWeightReferenceId,
                CapturedAt = a.CapturedAt
            }).ToList()
        };
    }

    private static int? NullIfZero(int value) => value == 0 ? null : value;

    private static WeighingSearchExtras ToSearchExtras(SearchWeighingRequest request) => new(
        request.OverloadType,
        request.TransporterId,
        request.CargoType,
        request.HasPermit,
        request.IsSentToYard,
        request.MinOverloadKg,
        request.MaxOverloadKg);

    /// <summary>
    /// Maps WeighingTransaction entity to WeighingResultDto (compliance focused).
    /// Uses stored tolerance values from CalculateComplianceAsync and includes
    /// group-level compliance results for frontend display.
    /// </summary>
    private async Task<WeighingResultDto> MapToResultDtoAsync(WeighingTransaction transaction)
    {
        // Use stored tolerance values (computed by CalculateComplianceAsync).
        // Fallback to DB lookup for legacy transactions without stored tolerance.
        int gvwToleranceKg = transaction.GvwToleranceKg;
        string gvwToleranceDisplay = transaction.GvwToleranceDisplay ?? "0% (strict)";

        // Tolerance rows are keyed by framework "EAC" or "TRAFFIC_ACT"; the Act's code is
        // "EAC_ACT", so the code must not be passed as the framework.
        string framework = transaction.Act?.ActType?.Equals("EAC", StringComparison.OrdinalIgnoreCase) == true
            ? "EAC"
            : "TRAFFIC_ACT";

        if (gvwToleranceKg == 0 && string.IsNullOrEmpty(transaction.GvwToleranceDisplay))
        {
            string fw = framework;
            gvwToleranceKg = await _toleranceRepository.CalculateToleranceKgAsync(
                fw, "GVW", transaction.GvwPermissibleKg);
            var gvwSetting = await _toleranceRepository.GetToleranceAsync(fw, "GVW");
            if (gvwSetting != null && gvwToleranceKg > 0)
            {
                gvwToleranceDisplay = gvwSetting.TolerancePercentage > 0
                    ? $"{gvwSetting.TolerancePercentage:0.##}%"
                    : gvwSetting.ToleranceKg is > 0
                        ? $"{gvwSetting.ToleranceKg.Value:N0} kg"
                        : "0% (strict)";
            }
        }

        int gvwEffectiveLimitKg = transaction.GvwPermissibleKg + gvwToleranceKg;

        // Build group results from stored axle data for frontend compliance display
        List<AxleGroupResultDto>? groupResults = null;
        if (transaction.WeighingAxles != null && transaction.WeighingAxles.Any())
        {
            string currency = transaction.Act?.ChargingCurrency ?? "KES";
            int opTolerance = transaction.OperationalAllowanceUsed > 0
                ? transaction.OperationalAllowanceUsed : 200;
            groupResults = await _axleGroupAggregationService.AggregateAxleGroupsAsync(
                transaction.WeighingAxles.ToList(), framework, opTolerance, currency);

            // Show each group's limit as it was decided at weighing time. The recompute above uses
            // today's tolerance settings; where the weighing stored its group limit, that wins, so
            // an old ticket never changes after a tolerance setting is edited.
            foreach (var group in groupResults)
            {
                var stored = transaction.WeighingAxles
                    .FirstOrDefault(a => a.AxleGrouping == group.GroupLabel && a.GroupPermissibleWeightKg.HasValue);
                if (stored?.GroupPermissibleWeightKg is not int storedLimit) continue;

                group.EffectiveLimitKg = storedLimit;
                group.ToleranceKg = Math.Max(0, storedLimit - group.GroupPermissibleKg);
                group.OverloadKg = Math.Max(0, group.GroupWeightKg - storedLimit);
                group.Status = group.OverloadKg <= 0 ? "LEGAL"
                    : group.OverloadKg <= opTolerance ? "WARNING"
                    : OverloadClassification.GroupOverloadStatus;
            }
        }

        return new WeighingResultDto
        {
            WeighingId = transaction.Id,
            TicketNumber = transaction.TicketNumber,
            VehicleRegNumber = transaction.VehicleRegNumber,
            GvwMeasuredKg = transaction.GvwMeasuredKg,
            GvwPermissibleKg = transaction.GvwPermissibleKg,
            GvwOverloadKg = transaction.OverloadKg,
            GvwToleranceKg = gvwToleranceKg,
            GvwEffectiveLimitKg = gvwEffectiveLimitKg,
            GvwToleranceDisplay = gvwToleranceDisplay,
            OverloadKg = transaction.OverloadKg,
            OverallStatus = transaction.ControlStatus == "Compliant" ? "LEGAL"
                : transaction.ControlStatus == "Warning" ? "WARNING"
                : transaction.ControlStatus == "Overloaded" ? "OVERLOAD"
                : transaction.ControlStatus,
            IsCompliant = transaction.IsCompliant,
            ControlStatus = transaction.ControlStatus,
            OverloadType = transaction.OverloadType,
            AxleOverloadKg = transaction.AxleOverloadKg,
            AxleGroupsOverloadedCount = transaction.AxleGroupsOverloadedCount,
            ViolationReason = transaction.ViolationReason,
            IsSentToYard = transaction.IsSentToYard,
            CaptureStatus = transaction.CaptureStatus ?? string.Empty,
            VehicleId = transaction.VehicleId,
            TotalFeeUsd = transaction.TotalFeeUsd,
            TotalFeeKes = transaction.TotalFeeKes,
            ChargingCurrency = transaction.Act?.ChargingCurrency ?? "KES",
            HasPermit = transaction.HasPermit,
            ReweighCycleNo = transaction.ReweighCycleNo,
            WeighedAt = transaction.WeighedAt,
            OperationalToleranceKg = transaction.OperationalAllowanceUsed,
            AxleToleranceDisplay = transaction.AxleToleranceDisplay,
            GroupResults = groupResults,
            AxleCompliance = transaction.WeighingAxles?.Select(a => new AxleComplianceDto
            {
                AxleNumber = a.AxleNumber,
                MeasuredWeightKg = a.MeasuredWeightKg,
                PermissibleWeightKg = a.PermissibleWeightKg,
                OverloadKg = a.OverloadKg,
                IsCompliant = a.OverloadKg <= 0
            }).ToList() ?? new()
        };
    }

    /// <summary>
    /// Permanently delete a weighing transaction and all its related records from the database.
    /// Superuser-only — this action is irreversible.
    /// </summary>
    [HttpDelete("{id}/hard")]
    [Authorize(Roles = "Superuser")]
    public async Task<IActionResult> HardDeleteTransaction(Guid id, CancellationToken ct)
    {
        var transaction = await _context.WeighingTransactions
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == id, ct);

        if (transaction == null)
            return NotFound(new { message = "Weighing transaction not found" });

        _context.WeighingTransactions.Remove(transaction);
        await _context.SaveChangesAsync(ct);

        return NoContent();
    }

    /// <summary>
    /// Permanently delete a tare record from the database.
    /// Superuser-only — this action is irreversible.
    /// </summary>
    [HttpDelete("tares/{id}/hard")]
    [Authorize(Roles = "Superuser")]
    public async Task<IActionResult> HardDeleteTare(Guid id, CancellationToken ct)
    {
        var tare = await _context.VehicleTareHistory
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == id, ct);

        if (tare == null)
            return NotFound(new { message = "Tare record not found" });

        _context.VehicleTareHistory.Remove(tare);
        await _context.SaveChangesAsync(ct);

        return NoContent();
    }
}
