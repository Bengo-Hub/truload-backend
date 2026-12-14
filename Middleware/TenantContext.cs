using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;

namespace TruLoad.Backend.Middleware;

/// <summary>
/// Provides access to the current tenant (Organization) and outlet (Station) context.
/// Resolves IDs with layered fallback: Request Headers → User Claims → Default (KURA).
/// Inject ITenantContext in services/controllers to access current org/station.
/// </summary>
public interface ITenantContext
{
    /// <summary>
    /// Current Organization ID (tenant). Never null after middleware runs.
    /// </summary>
    Guid OrganizationId { get; }

    /// <summary>
    /// Current Station ID (outlet/branch). May be null if not specified.
    /// </summary>
    Guid? StationId { get; }

    /// <summary>
    /// True for users who may work at every station of the organisation (HQ station users,
    /// Superuser, System Admin). For them <see cref="StationId"/> is only the working station
    /// (where new records are made); reads are not narrowed to it, so a case, weighing or
    /// prosecution from another station still opens.
    /// </summary>
    bool CanAccessAllStations { get; }

    /// <summary>
    /// Organization code for the current tenant (e.g., "KENHA", "KURA").
    /// </summary>
    string OrganizationCode { get; }

    /// <summary>
    /// Indicates whether the tenant was resolved from headers (explicit) or fallback.
    /// </summary>
    bool IsExplicitTenant { get; }

    /// <summary>
    /// True when the request originated from a test domain (kuraweightest.*)
    /// or includes X-Env: test. Forces routing to the shared truload DB instead of
    /// any dedicated tenant DB, allowing test access to live-branded domains.
    /// </summary>
    bool IsTestMode { get; }
}

/// <summary>
/// Scoped implementation of ITenantContext - populated by TenantContextMiddleware.
/// </summary>
public class TenantContext : ITenantContext
{
    public Guid OrganizationId { get; set; }
    public Guid? StationId { get; set; }
    public bool CanAccessAllStations { get; set; }
    public string OrganizationCode { get; set; } = string.Empty;
    public bool IsExplicitTenant { get; set; }
    public bool IsTestMode { get; set; }
}

/// <summary>
/// Middleware that resolves and populates tenant context for each request.
/// Resolution order:
/// 1. X-Org-ID / X-Station-ID headers (explicit tenant selection)
/// 2. User claims (org_id, station_id from JWT)
/// 3. Default organization (KURA) as fallback
/// </summary>
public class TenantContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TenantContextMiddleware> _logger;

    // Header names for explicit tenant selection
    public const string OrgIdHeader = "X-Org-ID";
    public const string OrgSlugHeader = "X-Org-Slug";
    public const string StationIdHeader = "X-Station-ID";

    // Default organization code when no tenant can be resolved (for non-superusers without headers/claims)
    public const string DefaultOrgCode = "CODEVERTEX-DEMO";

    public TenantContextMiddleware(RequestDelegate next, ILogger<TenantContextMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, TenantContext tenantContext, IServiceScopeFactory scopeFactory)
    {
        // Skip tenant resolution for public/anonymous endpoints
        if (ShouldSkipTenantResolution(context))
        {
            await _next(context);
            return;
        }

        // Resolve test mode before tenant resolution so it can gate DB routing.
        // Priority: X-Env header > origin/host domain auto-detection.
        var isTestMode = context.Request.Headers.TryGetValue("X-Env", out var envHeader)
            && string.Equals(envHeader.FirstOrDefault(), "test", StringComparison.OrdinalIgnoreCase);

        if (!isTestMode)
        {
            var origin = context.Request.Headers["Origin"].FirstOrDefault() ?? "";
            var host = context.Request.Host.Host;
            isTestMode = origin.Contains("kuraweightest", StringComparison.OrdinalIgnoreCase)
                || host.Contains("kuraweightest", StringComparison.OrdinalIgnoreCase);
        }

        tenantContext.IsTestMode = isTestMode;

        // Use an inner scope so this lookup doesn't consume the request-scoped TruLoadDbContext.
        // Controllers inject TruLoadDbContext later; the factory reads ITenantContext.OrganizationCode
        // which we populate here — the inner scope avoids a chicken-and-egg deadlock.
        await using var innerScope = scopeFactory.CreateAsyncScope();
        var dbContext = innerScope.ServiceProvider.GetRequiredService<TruLoadDbContext>();

        await ResolveTenantAsync(context, tenantContext, dbContext);

        _logger.LogDebug(
            "Tenant context resolved: OrgId={OrgId}, OrgCode={OrgCode}, StationId={StationId}, Explicit={IsExplicit}",
            tenantContext.OrganizationId, tenantContext.OrganizationCode, tenantContext.StationId, tenantContext.IsExplicitTenant);

        // Enforce cross-station access: authenticated users can only access their own station
        // unless they have a privileged role (Superuser, System Admin)
        if (!await IsStationAccessAllowed(context, tenantContext, scopeFactory))
        {
            _logger.LogWarning(
                "Cross-station access denied: User station claim does not match requested StationId={StationId}",
                tenantContext.StationId);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = "Access denied: you do not have permission to access this station's data" });
            return;
        }

        await _next(context);
    }

    /// <summary>
    /// Checks if the authenticated user is allowed to access the resolved station.
    /// Returns true if: unauthenticated, no station in context, user has no station claim,
    /// stations match, or user has Superuser/System Admin role.
    /// </summary>
    private async Task<bool> IsStationAccessAllowed(HttpContext context, TenantContext tenantContext, IServiceScopeFactory scopeFactory)
    {
        var allowed = IsStationAccessAllowedByClaims(context, tenantContext);
        if (allowed != null) return allowed.Value;

        // Not the user's primary station and not an HQ or privileged user: allowed when the
        // station is one of the user's assigned stations (user_stations). The lookup uses a
        // scope bound to the resolved tenant so it reads that tenant's database (kuraweigh for KURA).
        var userIdValue = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? context.User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdValue, out var userId))
            return false;

        await using var scope = scopeFactory.CreateAsyncScope();
        var scoped = scope.ServiceProvider.GetRequiredService<TenantContext>();
        scoped.OrganizationCode = tenantContext.OrganizationCode;
        scoped.IsTestMode = tenantContext.IsTestMode;
        var db = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();
        var stationId = tenantContext.StationId!.Value;
        return await db.UserStations.AsNoTracking().AnyAsync(us => us.UserId == userId && us.StationId == stationId, context.RequestAborted);
    }

    /// <summary>
    /// The claim based part of the station check: true when allowed, false never (the caller then
    /// checks assigned stations), null when the assigned stations decide.
    /// </summary>
    private static bool? IsStationAccessAllowedByClaims(HttpContext context, TenantContext tenantContext)
    {
        // No enforcement needed if user isn't authenticated or no station was resolved
        if (!context.User.Identity?.IsAuthenticated ?? true)
            return true;

        if (!tenantContext.StationId.HasValue)
            return true;

        // Only enforce when station was explicitly requested via header (not from JWT fallback)
        if (!tenantContext.IsExplicitTenant)
            return true;

        // Get user's station from JWT claim
        var userStationClaim = context.User.FindFirst("station_id");
        if (userStationClaim == null || !Guid.TryParse(userStationClaim.Value, out var userStationId))
            return true; // No station claim → don't enforce

        // Station matches → allowed
        if (userStationId == tenantContext.StationId.Value)
            return true;

        // HQ users can access any station (drill-down)
        if (context.User.FindFirst("is_hq_user")?.Value == "true")
            return true;

        // Privileged roles can access any station
        var roles = context.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        if (roles.Contains("Superuser") || roles.Contains("System Admin"))
            return true;

        return null;
    }

    private bool ShouldSkipTenantResolution(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        return path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("/v1/docs", StringComparison.OrdinalIgnoreCase) ||
               context.Request.Method == HttpMethods.Options;
    }

    private async Task ResolveTenantAsync(HttpContext context, TenantContext tenantContext, TruLoadDbContext dbContext)
    {
        Guid? orgId = null;
        Guid? stationId = null;
        bool isExplicit = false;

        // Determine if user is superuser early on
        bool isSuperuser = false;
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var roles = context.User.FindAll(System.Security.Claims.ClaimTypes.Role).Select(c => c.Value).ToList();
            isSuperuser = roles.Contains("Superuser", StringComparer.OrdinalIgnoreCase) || 
                          roles.Contains("SUPERUSER", StringComparer.OrdinalIgnoreCase);
        }

        // Layer 1: Try request headers (explicit tenant selection)
        if (context.Request.Headers.TryGetValue(OrgIdHeader, out var orgIdHeader) &&
            Guid.TryParse(orgIdHeader.FirstOrDefault(), out var headerOrgId))
        {
            orgId = headerOrgId;
            isExplicit = true;
            _logger.LogDebug("Resolved OrgId from header: {OrgId}", orgId);
        }

        // Layer 1b: X-Org-Slug — used by superusers who pass the URL org slug (e.g. "kura")
        // instead of a GUID. Looked up against the default DB so dedicated-DB tenants still route correctly.
        if (!orgId.HasValue &&
            context.Request.Headers.TryGetValue(OrgSlugHeader, out var orgSlugHeader))
        {
            var slug = orgSlugHeader.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(slug))
            {
                var slugOrg = await dbContext.Organizations
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Code == slug.ToUpper() && o.IsActive);

                if (slugOrg != null)
                {
                    orgId = slugOrg.Id;
                    tenantContext.OrganizationCode = slugOrg.Code;
                    isExplicit = true;
                    _logger.LogDebug("Resolved OrgId from X-Org-Slug ({Slug}): {OrgId}", slug, orgId);
                }
                else
                {
                    _logger.LogDebug("X-Org-Slug '{Slug}' not found in organizations table", slug);
                }
            }
        }

        if (context.Request.Headers.TryGetValue(StationIdHeader, out var stationIdHeader) &&
            Guid.TryParse(stationIdHeader.FirstOrDefault(), out var headerStationId))
        {
            stationId = headerStationId;
            _logger.LogDebug("Resolved StationId from header: {StationId}", stationId);
        }

        // Layer 2: Try user claims from JWT (if not resolved from headers)
        if (!orgId.HasValue)
        {
            if (isSuperuser)
            {
                // Superuser without explicit tenant: use JWT org claims to route to their
                // home DB. This ensures /auth/profile and other self-referential requests
                // resolve to the correct DB even without X-Org-ID/X-Org-Slug headers.
                // Explicit tenant overrides (X-Org-Slug / X-Org-ID) from Layer 1 still
                // take precedence and allow managing other tenants' data.
                var orgIdClaim = context.User.FindFirst("org_id") ??
                                 context.User.FindFirst("organization_id") ??
                                 context.User.FindFirst("tenant_id");

                if (orgIdClaim != null && Guid.TryParse(orgIdClaim.Value, out var claimOrgId))
                {
                    orgId = claimOrgId;
                    _logger.LogDebug("Resolved Superuser OrgId from JWT claims (home DB): {OrgId}", orgId);
                }
                else
                {
                    // No org claim — truly cross-tenant (e.g. service accounts, internal calls)
                    _logger.LogDebug("Superuser without org claim — operating in cross-tenant mode");
                }
            }
            else
            {
                // Regular user: resolve org from JWT claims
                var orgIdClaim = context.User.FindFirst("org_id") ??
                                context.User.FindFirst("organization_id") ??
                                context.User.FindFirst("tenant_id");

                if (orgIdClaim != null && Guid.TryParse(orgIdClaim.Value, out var claimOrgId))
                {
                    orgId = claimOrgId;
                    _logger.LogDebug("Resolved OrgId from claims: {OrgId}", orgId);
                }
            }
        }

        // Do not fall back to station from claims when user is HQ (is_hq_user) or Superuser
        if (!stationId.HasValue)
        {
            var isHqUser = context.User.FindFirst("is_hq_user")?.Value == "true";
            if (!isHqUser && !isSuperuser)
            {
                var stationIdClaim = context.User.FindFirst("station_id") ??
                                    context.User.FindFirst("outlet_id");

                if (stationIdClaim != null && Guid.TryParse(stationIdClaim.Value, out var claimStationId))
                {
                    stationId = claimStationId;
                    _logger.LogDebug("Resolved StationId from claims: {StationId}", stationId);
                }
            }
        }

        // Layer 3: Try Domain/Origin-based resolution.
        // Uses both the server Host header and the browser Origin header so that
        // requests from a tenant-branded frontend (e.g. kuraweigh.kura.go.ke →
        // truloadapi.codevertexafrica.com) are routed to the correct tenant DB
        // even on unauthenticated requests (login, forgot-password, etc.).
        // Skip for superusers so they don't get locked into a tenant by URL.
        if (!orgId.HasValue && !isSuperuser)
        {
            var host = context.Request.Host.Host.ToLower();
            // Browser sets Origin on cross-origin requests; use it as secondary signal
            var origin = (context.Request.Headers["Origin"].FirstOrDefault() ?? "").ToLower();
            var domainSignal = string.IsNullOrEmpty(origin) ? host : origin;
            string? slug = null;

            if (domainSignal.Contains("mss.")) slug = "mss";
            else if (domainSignal.Contains("urbanloft.")) slug = "urban-loft";
            else if (domainSignal.Contains("kura.") || domainSignal.Contains("kuraweigh")) slug = "kura";
            else if (domainSignal.Contains("ultichange.")) slug = "ultichange";

            if (slug != null)
            {
                var org = await dbContext.Organizations
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Code == slug.ToUpper() && o.IsActive);

                if (org != null)
                {
                    orgId = org.Id;
                    tenantContext.OrganizationCode = org.Code;
                    _logger.LogDebug("Resolved OrgId from Domain ({Host}): {OrgId}", host, orgId);
                }
            }
        }

        // Layer 4: Fallback to default organization
        if (!orgId.HasValue)
        {
            if (isSuperuser)
            {
                // Platform owner: no tenant context → bypass tenant filters
                _logger.LogDebug("Superuser without explicit tenant — skipping default org fallback (cross-tenant mode)");
            }
            else
            {
                // Regular user: fall back to default org (DefaultOrgCode, CODEVERTEX-DEMO)
                var defaultOrg = await dbContext.Organizations
                    .AsNoTracking()
                    .FirstOrDefaultAsync(o => o.Code == DefaultOrgCode && o.IsActive);

                if (defaultOrg != null)
                {
                    orgId = defaultOrg.Id;
                    tenantContext.OrganizationCode = defaultOrg.Code;
                    _logger.LogDebug("Resolved OrgId from default ({DefaultOrgCode}): {OrgId}", DefaultOrgCode, orgId);
                }
                else
                {
                    _logger.LogWarning("Default organization {DefaultOrgCode} not found in database", DefaultOrgCode);
                }
            }
        }
        else
        {
            // Fetch org code for the resolved org ID (inner scope uses default truload DB).
            // For dedicated-DB tenants (e.g. kura → kuraweigh) the org UUID in the JWT
            // differs from the truload DB UUID; fall back to the JWT org_code claim so
            // the outer-scope factory can still route to the correct tenant DB.
            var org = await dbContext.Organizations
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orgId && o.IsActive);

            if (org != null)
            {
                tenantContext.OrganizationCode = org.Code;
            }
            else
            {
                // Try the org_code JWT claim as a fallback for cross-DB tenants
                var orgCodeClaim = context.User.FindFirst("org_code")?.Value;
                if (!string.IsNullOrWhiteSpace(orgCodeClaim))
                {
                    tenantContext.OrganizationCode = orgCodeClaim;
                    _logger.LogDebug(
                        "Organization {OrgId} not found in default DB — using org_code claim: {OrgCode}",
                        orgId, orgCodeClaim);
                }
                else
                {
                    _logger.LogWarning("Organization {OrgId} not found or inactive", orgId);
                }
            }
        }

        // Validate station belongs to organization (if both specified)
        if (orgId.HasValue && stationId.HasValue)
        {
            var stationBelongsToOrg = await dbContext.Stations
                .AsNoTracking()
                .AnyAsync(s => s.Id == stationId && s.OrganizationId == orgId && s.IsActive);

            if (!stationBelongsToOrg)
            {
                _logger.LogWarning(
                    "Station {StationId} does not belong to Organization {OrgId}, clearing station",
                    stationId, orgId);
                stationId = null;
            }
        }

        // Populate tenant context
        tenantContext.OrganizationId = orgId ?? Guid.Empty;
        tenantContext.StationId = stationId;
        tenantContext.IsExplicitTenant = isExplicit;

        // Same rule as the controllers' isHqOrAdmin and the station access check.
        var user = context.User;
        tenantContext.CanAccessAllStations = user.Identity?.IsAuthenticated == true
            && (user.FindFirst("is_hq_user")?.Value == "true"
                || user.IsInRole("Superuser")
                || user.IsInRole("System Admin"));
    }
}

/// <summary>
/// Extension methods for registering TenantContext services and middleware.
/// </summary>
public static class TenantContextExtensions
{
    /// <summary>
    /// Registers ITenantContext as a scoped service.
    /// Call this in Program.cs before builder.Build().
    /// </summary>
    public static IServiceCollection AddTenantContext(this IServiceCollection services)
    {
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        return services;
    }

    /// <summary>
    /// Adds TenantContextMiddleware to the request pipeline.
    /// Call this after UseAuthentication() and before UseAuthorization().
    /// </summary>
    public static IApplicationBuilder UseTenantContext(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<TenantContextMiddleware>();
    }
}
