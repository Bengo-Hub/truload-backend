using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.Common;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.User;
using TruLoad.Backend.DTOs.Weighing;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models;
using TruLoad.Backend.Repositories.UserManagement.Interfaces;
using TruLoad.Backend.Services.Interfaces.Weighing;

namespace TruLoad.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
public class StationsController : ControllerBase
{
    private readonly IStationRepository _stationRepository;
    private readonly IWeighingService _weighingService;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<StationsController> _logger;
    private readonly TruLoadDbContext _context;

    public StationsController(
        IStationRepository stationRepository,
        IWeighingService weighingService,
        ITenantContext tenantContext,
        ILogger<StationsController> logger,
        TruLoadDbContext context)
    {
        _stationRepository = stationRepository;
        _weighingService = weighingService;
        _tenantContext = tenantContext;
        _logger = logger;
        _context = context;
    }

    /// <summary>
    /// Get the station linked to the current authenticated user.
    /// Returns the user's assigned station based on their stationId from JWT claims.
    /// </summary>
    /// <summary>
    /// Stations the signed-in user can work at, for the station switcher. HQ users, Superuser and
    /// System Admin get every active station of their organisation; others get their primary
    /// station and their assigned stations (user_stations).
    /// </summary>
    [HttpGet("my-stations")]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(List<StationDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<StationDto>>> GetMyStations(CancellationToken cancellationToken)
    {
        Guid? primaryId = Guid.TryParse(User.FindFirst("station_id")?.Value, out var p) ? p : null;
        var isHq = User.FindFirst("is_hq_user")?.Value == "true" || User.IsInRole("Superuser") || User.IsInRole("System Admin");
        var userIdValue = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;

        var query = _context.Stations.AsNoTracking().Where(s => s.IsActive && s.DeletedAt == null);
        if (isHq)
        {
            if (_tenantContext.OrganizationId != Guid.Empty)
                query = query.Where(s => s.OrganizationId == _tenantContext.OrganizationId);
        }
        else
        {
            var ids = new List<Guid>();
            if (primaryId.HasValue) ids.Add(primaryId.Value);
            if (Guid.TryParse(userIdValue, out var userId))
                ids.AddRange(await _context.UserStations.AsNoTracking()
                    .Where(us => us.UserId == userId).Select(us => us.StationId).ToListAsync(cancellationToken));
            query = query.Where(s => ids.Contains(s.Id));
        }

        var stations = await query.OrderBy(s => s.Name).ToListAsync(cancellationToken);
        var result = stations.Select(s =>
        {
            var dto = MapToDto(s);
            dto.IsPrimary = primaryId == s.Id;
            return dto;
        }).OrderByDescending(d => d.IsPrimary).ToList();
        return Ok(result);
    }

    [HttpGet("my-station")]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(StationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StationDto>> GetMyStation(CancellationToken cancellationToken)
    {
        // The station the user switched to (X-Station-ID). The tenant middleware has already
        // checked the user may work there: primary, assigned, or any station for HQ users.
        if (Request.Headers.TryGetValue(TenantContextMiddleware.StationIdHeader, out var header)
            && Guid.TryParse(header.FirstOrDefault(), out var workingStationId))
        {
            var working = await _context.Stations.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == workingStationId && s.IsActive && s.DeletedAt == null, cancellationToken);
            if (working != null)
                return Ok(MapToDto(working));
        }

        // Get user's station ID from claims (added during JWT generation)
        var stationIdClaim = User.FindFirst("station_id")?.Value;

        if (string.IsNullOrEmpty(stationIdClaim) || !Guid.TryParse(stationIdClaim, out var stationId))
        {
            _logger.LogInformation("User {UserId} does not have a linked station (e.g. Superuser or Global Admin)", User.FindFirst("sub")?.Value);
            var defaultStation = await _context.Stations.FirstOrDefaultAsync(s => s.IsDefault && s.IsActive && s.DeletedAt == null, cancellationToken);
            if (defaultStation != null)
            {
                _logger.LogDebug("Returning fallback default station: {StationCode}", defaultStation.Code);
                return Ok(MapToDto(defaultStation));
            }
            return NoContent();
        }

        var station = await _stationRepository.GetByIdAsync(stationId, cancellationToken);
        if (station == null)
        {
            _logger.LogWarning("Station {StationId} linked to user not found", stationId);
            var defaultStation = await _context.Stations.FirstOrDefaultAsync(s => s.IsDefault && s.IsActive && s.DeletedAt == null, cancellationToken);
            if (defaultStation != null)
            {
                _logger.LogDebug("Returning fallback default station: {StationCode}", defaultStation.Code);
                return Ok(MapToDto(defaultStation));
            }
            return NoContent();
        }

        _logger.LogDebug("Returning user's linked station: {StationCode}", station.Code);
        return Ok(MapToDto(station));
    }

    [HttpGet("{id:guid}")]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(StationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StationDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var station = await _stationRepository.GetByIdAsync(id, cancellationToken);
        if (station == null)
        {
            return NotFound(new { message = "Station not found" });
        }

        return Ok(MapToDto(station));
    }

    [HttpGet]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(IEnumerable<StationDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<StationDto>>> GetAll(
        [FromQuery] bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var stations = await _stationRepository.GetAllAsync(includeInactive, cancellationToken);
        return Ok(stations.Select(MapToDto));
    }

    [HttpGet("type/{stationType}")]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(IEnumerable<StationDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<StationDto>>> GetByType(string stationType, CancellationToken cancellationToken)
    {
        var stations = await _stationRepository.GetByTypeAsync(stationType, cancellationToken);
        return Ok(stations.Select(MapToDto));
    }

    [HttpGet("organization/{organizationId:guid}")]
    [HasPermission("station.read")]
    [ProducesResponseType(typeof(IEnumerable<StationDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<StationDto>>> GetByOrganization(Guid organizationId, CancellationToken cancellationToken)
    {
        var stations = await _stationRepository.GetByOrganizationIdAsync(organizationId, cancellationToken);
        return Ok(stations.Select(MapToDto));
    }

    [HttpPost]
    [HasPermission("station.create")]
    [ProducesResponseType(typeof(StationDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<StationDto>> Create([FromBody] CreateStationRequest request, CancellationToken cancellationToken)
    {
        // Check if code already exists
        if (await _stationRepository.CodeExistsAsync(request.Code, cancellationToken: cancellationToken))
        {
            return BadRequest(new { message = "Station code already exists" });
        }

        var station = new Station
        {
            Id = Guid.NewGuid(),
            Code = request.Code,
            Name = request.Name,
            StationType = request.StationType,
            OrganizationId = request.OrganizationId,
            Location = request.Location,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            SupportsBidirectional = request.SupportsBidirectional,
            BoundACode = request.BoundACode,
            BoundBCode = request.BoundBCode,
            OperatingHoursStart = request.OperatingHoursStart,
            OperatingHoursEnd = request.OperatingHoursEnd,
            PrinterConfiguration = request.PrinterConfiguration,
            TicketTemplate = request.TicketTemplate,
            DefaultWeighingMode = request.DefaultWeighingMode,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var created = await _stationRepository.CreateAsync(station, cancellationToken);
        _logger.LogInformation("Station created: {StationId}, Code: {Code}, Type: {Type}", created.Id, created.Code, created.StationType);

        return CreatedAtAction(nameof(GetById), new { id = created.Id }, MapToDto(created));
    }

    [HttpPut("{id:guid}")]
    [HasPermission("station.update")]
    [ProducesResponseType(typeof(StationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<StationDto>> Update(Guid id, [FromBody] UpdateStationRequest request, CancellationToken cancellationToken)
    {
        var station = await _stationRepository.GetByIdAsync(id, cancellationToken);
        if (station == null)
        {
            return NotFound(new { message = "Station not found" });
        }

        if (request.Code != null && request.Code != station.Code)
        {
            if (await _stationRepository.CodeExistsAsync(request.Code, id, cancellationToken))
            {
                return BadRequest(new { message = "Station code already exists" });
            }
            station.Code = request.Code;
        }

        if (request.Name != null) station.Name = request.Name;
        if (request.StationType != null) station.StationType = request.StationType;
        if (request.Location != null) station.Location = request.Location;
        if (request.Latitude.HasValue) station.Latitude = request.Latitude;
        if (request.Longitude.HasValue) station.Longitude = request.Longitude;
        if (request.SupportsBidirectional.HasValue) station.SupportsBidirectional = request.SupportsBidirectional.Value;
        if (request.IsActive.HasValue) station.IsActive = request.IsActive.Value;
        if (request.BoundACode != null) station.BoundACode = request.BoundACode;
        if (request.BoundBCode != null) station.BoundBCode = request.BoundBCode;
        if (request.OperatingHoursStart.HasValue) station.OperatingHoursStart = request.OperatingHoursStart;
        if (request.OperatingHoursEnd.HasValue) station.OperatingHoursEnd = request.OperatingHoursEnd;
        if (request.PrinterConfiguration != null) station.PrinterConfiguration = request.PrinterConfiguration;
        if (request.TicketTemplate != null) station.TicketTemplate = request.TicketTemplate;
        if (request.DefaultWeighingMode != null) station.DefaultWeighingMode = request.DefaultWeighingMode;

        var updated = await _stationRepository.UpdateAsync(station, cancellationToken);
        _logger.LogInformation("Station updated: {StationId}", updated.Id);

        return Ok(MapToDto(updated));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission("station.delete")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var station = await _stationRepository.GetByIdAsync(id, cancellationToken);
        if (station == null)
        {
            return NotFound(new { message = "Station not found" });
        }

        await _stationRepository.DeleteAsync(id, cancellationToken);
        _logger.LogInformation("Station deleted: {StationId}", id);

        return NoContent();
    }

    /// <summary>
    /// Gets performance metrics for all stations.
    /// </summary>
    [HttpGet("performance")]
    [HasPermission("station.read")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(List<StationPerformanceDto>), 200)]
    public async Task<IActionResult> GetStationPerformance(
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] string? complianceBasis,
        CancellationToken ct)
    {
        try
        {
            var orgId = _tenantContext.OrganizationId;
            var basis = ComplianceBasis.Resolve(complianceBasis, await OverloadReportingMode.ResolveAsync(_context, orgId, ct));
            var stations = await _stationRepository.GetByOrganizationIdAsync(orgId, ct);
            var stationMap = stations.ToDictionary(s => s.Id, s => s.Name);
            var stationIds = stationMap.Keys.ToHashSet();

            // East Africa Time calendar days, the same as every other dashboard endpoint (this one
            // used to relabel the dates as UTC, shifting each day by three hours).
            var (from, toExclusive) = WeighingQueryHelpers.ResolveEatDayRange(dateFrom, dateTo);

            // Aggregated in SQL per station (was: every row loaded and grouped in memory).
            // Finished weighings only, like the dashboard and reports.
            var aggregates = await _context.WeighingTransactions
                .AsNoTracking()
                .Where(wt => wt.DeletedAt == null && wt.CaptureStatus == "captured"
                    && wt.StationId.HasValue && stationIds.Contains(wt.StationId.Value)
                    && wt.WeighedAt >= from && wt.WeighedAt < toExclusive)
                .GroupBy(wt => wt.StationId!.Value)
                .Select(g => new
                {
                    StationId = g.Key,
                    Total = g.Count(),
                    Legal = g.Count(wt => wt.ControlStatus == "Compliant"),
                    Overloaded = g.Count(wt => wt.OverloadType == OverloadTypes.Gross || wt.OverloadType == OverloadTypes.Both
                                               || (wt.OverloadType == null && wt.ControlStatus == "Overloaded")),
                    AxleOverload = g.Count(wt => wt.OverloadType == OverloadTypes.Axle || wt.OverloadType == OverloadTypes.Both
                                                 || (wt.OverloadType == null && wt.ControlStatus == "Warning")),
                    AxleOnly = g.Count(wt => wt.OverloadType == OverloadTypes.Axle
                                             || (wt.OverloadType == null && wt.ControlStatus == "Warning")),
                    RevenueKes = g.Sum(wt => wt.TotalFeeKes),
                    RevenueUsd = g.Sum(wt => wt.TotalFeeUsd),
                    AvgProcessing = g.Average(wt => (double?)wt.ProcessingTimeSeconds)
                })
                .ToListAsync(ct);

            var result = aggregates
                .Select(a => new StationPerformanceDto
                {
                    StationId = a.StationId,
                    StationName = stationMap.TryGetValue(a.StationId, out var name) ? name : "Unknown",
                    TotalWeighings = a.Total,
                    OverloadedCount = a.Overloaded,
                    AxleOverloadCount = a.AxleOverload,
                    ComplianceRate = ComplianceBasis.Rate(basis, a.Total, a.Legal, a.Overloaded, a.AxleOverload, a.AxleOnly),
                    ComplianceBasis = basis,
                    RevenueKes = a.RevenueKes,
                    RevenueUsd = a.RevenueUsd,
                    AvgProcessingTime = a.AvgProcessing.HasValue ? Math.Round((decimal)a.AvgProcessing.Value, 0) : 0
                })
                .OrderByDescending(s => s.RevenueKes + s.RevenueUsd)
                .ToList();

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting station performance");
            return StatusCode(500, "An error occurred while getting station performance.");
        }
    }

    private static StationDto MapToDto(Station station)
    {
        return new StationDto
        {
            Id = station.Id,
            Code = station.Code,
            Name = station.Name,
            StationType = station.StationType,
            OrganizationId = station.OrganizationId,
            OrganizationName = station.Organization?.Name,
            Location = station.Location,
            Latitude = station.Latitude,
            Longitude = station.Longitude,
            SupportsBidirectional = station.SupportsBidirectional,
            BoundACode = station.BoundACode,
            BoundBCode = station.BoundBCode,
            IsActive = station.IsActive,
            IsHq = station.IsHq,
            OperatingHoursStart = station.OperatingHoursStart,
            OperatingHoursEnd = station.OperatingHoursEnd,
            PrinterConfiguration = station.PrinterConfiguration,
            TicketTemplate = station.TicketTemplate,
            DefaultWeighingMode = station.DefaultWeighingMode,
            CreatedAt = station.CreatedAt,
            UpdatedAt = station.UpdatedAt
        };
    }
}




