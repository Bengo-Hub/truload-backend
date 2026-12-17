using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using Serilog;
using FluentValidation;
using FluentValidation.AspNetCore;
using Hangfire;
using Hangfire.PostgreSql;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models.Identity;
using TruLoad.Backend.Repositories.UserManagement;
using TruLoad.Backend.Repositories.UserManagement.Interfaces;
using TruLoad.Backend.Repositories.Auth;
using TruLoad.Backend.Repositories.Auth.Interfaces;
using TruLoad.Backend.Repositories.Weighing;
using TruLoad.Backend.Repositories.Weighing.Interfaces;
using TruLoad.Backend.Data.Repositories.Weighing;
using TruLoad.Backend.Services.Interfaces;
using TruLoad.Backend.Services.Implementations;
using TruLoad.Backend.Services.Interfaces.Authorization;
using TruLoad.Backend.Services.Implementations.Authorization;
using TruLoad.Backend.Services.Interfaces.Auth;
using TruLoad.Backend.Services.Implementations.Auth;
using TruLoad.Backend.Data.Configurations.SystemConfiguration;
using QuestPDF.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Infrastructure;
using TruLoad.Backend.Services.Implementations.Infrastructure;
using TruLoad.Backend.Data.Repositories.Infrastructure;
using TruLoad.Backend.Repositories.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Weighing;
using TruLoad.Backend.Services.Implementations.Weighing;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Authorization.Handlers;
using TruLoad.Backend.Authorization.Policies;
using Microsoft.AspNetCore.Authorization;
using TruLoad.Backend.Repositories.Audit;
using TruLoad.Backend.Repositories.Audit.Interfaces;
using TruLoad.Backend.Infrastructure.Security;
using TruLoad.Backend.Repositories.CaseManagement;
using TruLoad.Backend.Services.Interfaces.CaseManagement;
using TruLoad.Backend.Services.Implementations.CaseManagement;
using TruLoad.Backend.Services.Interfaces.Shared;
using TruLoad.Backend.Services.Implementations.Shared;
using TruLoad.Backend.Services.Interfaces.Prosecution;
using TruLoad.Backend.Services.Implementations.Prosecution;
using TruLoad.Backend.Services.Interfaces.Financial;
using TruLoad.Backend.Services.Implementations.Financial;
using TruLoad.Backend.Services.Interfaces.Subscription;
using TruLoad.Backend.Services.Implementations.Subscription;
using TruLoad.Backend.Services.Interfaces.Yard;
using TruLoad.Backend.Services.Implementations.Yard;
using TruLoad.Backend.Services.Interfaces.System;
using TruLoad.Backend.Services.Implementations.System;
using TruLoad.Backend.Services.Interfaces.Analytics;
using TruLoad.Backend.Services.Implementations.Analytics;
using TruLoad.Backend.Services.Interfaces.Integration;
using TruLoad.Backend.Services.Implementations.Integration;
using TruLoad.Backend.Services.Interfaces.Reporting;
using TruLoad.Backend.Services.Implementations.Reporting;
using TruLoad.Backend.Services.Interfaces.Portal;
using TruLoad.Backend.Services.Implementations.Portal;
using TruLoad.Backend.Services.BackgroundJobs;
using TruLoad.Backend.Services.Implementations.Reporting.Modules;
using TruLoad.Backend.DTOs.Analytics;
using TruLoad.Backend.DTOs.Integration;
using TruLoad.Backend.Configuration;
using TruLoad.Backend.Infrastructure.Storage;

// Set QuestPDF License
QuestPDF.Settings.License = LicenseType.Community;

// One-off maintenance command: move local media files to object storage, then exit
// (see Infrastructure/Storage/MediaMigrationCommand.cs). Runs before the web host is built.
if (args.Length > 0 && args[0] == TruLoad.Backend.Infrastructure.Storage.MediaMigrationCommand.Name)
{
    var commandConfig = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    Environment.Exit(await TruLoad.Backend.Infrastructure.Storage.MediaMigrationCommand.RunAsync(args[1..], commandConfig));
}

var builder = WebApplication.CreateBuilder(args);

// ===== Logging =====
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateLogger();

builder.Host.UseSerilog();

// ===== Services =====
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new TruLoad.Backend.Json.NullableDateTimeJsonConverter());
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });
builder.Services.AddMemoryCache();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "TruLoad API",
        Version = "v1",
        Description = "Intelligent Weighing and Enforcement Solution API\n\n[Hangfire Dashboard](/hangfire)"
    });

    // Avoid schema ID collisions when DTOs share names across namespaces
    options.CustomSchemaIds(type => type.FullName?.Replace('.', '_'));

    // Add server URLs for dev and production environments
    options.AddServer(new Microsoft.OpenApi.Models.OpenApiServer
    {
        Url = "http://localhost:4000",
        Description = "Development Server (Local)"
    });
    
    options.AddServer(new Microsoft.OpenApi.Models.OpenApiServer
    {
        Url = "https://truloadapi.codevertexafrica.com",
        Description = "Production Server"
    });

    options.AddServer(new Microsoft.OpenApi.Models.OpenApiServer
    {
        Url = "https://kuraweighapi.kura.go.ke",
        Description = "Production Server (KuraWeigh)"
    });

    // JWT Bearer
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: 'Bearer {token}'",
        Name = "Authorization",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });

    // API Key
    options.AddSecurityDefinition("ApiKey", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Description = "API Key needed to access the endpoints. Example: 'X-API-KEY: {key}'",
        Name = "X-API-KEY",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey
    });

    // Separate security requirements = OR logic (Bearer OR ApiKey)
    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "ApiKey"
                }
            },
            new string[] {}
        }
    });
});

// Media upload (branding logos/images). Production: set Media__StoragePath to tuload-backend-media mount (e.g. /mnt/tuload-backend-media).
builder.Services.Configure<MediaUploadOptions>(options =>
{
    builder.Configuration.GetSection(MediaUploadOptions.SectionName).Bind(options);
    var envPath = Environment.GetEnvironmentVariable("MEDIA_STORAGE_PATH");
    if (!string.IsNullOrWhiteSpace(envPath)) options.StoragePath = envPath.Trim();
});

// Database (PostgreSQL)
// Apply connection pool limits to prevent exhaustion on shared PG (max_connections=200).
// Npgsql defaults to MaxPoolSize=100 which is far too high for a shared instance.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

var csBuilder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
if (!csBuilder.ConnectionString.Contains("MaxPoolSize", StringComparison.OrdinalIgnoreCase))
{
    csBuilder.MaxPoolSize = int.Parse(builder.Configuration["Database:MaxPoolSize"] ?? "6");
    csBuilder.MinPoolSize = int.Parse(builder.Configuration["Database:MinPoolSize"] ?? "2");
    csBuilder.ConnectionIdleLifetime = int.Parse(builder.Configuration["Database:ConnectionIdleLifetime"] ?? "60");
    // Include error details for debugging (connection pool issues, timeouts, etc.)
    csBuilder.IncludeErrorDetail = true;
    connectionString = csBuilder.ConnectionString;
}

// Hangfire connection.
// IMPORTANT: Hangfire.PostgreSql relies on session-scoped features (advisory locks,
// server-side prepared statements) that PgBouncer transaction-mode pooling does NOT
// support. Running Hangfire through PgBouncer causes "duplicate key ... jobparameter_pkey"
// errors and recurring jobs being auto-disabled, and its pool competes with request
// connections. So — exactly like EF Core migrations — Hangfire must use a DIRECT
// PostgreSQL connection (bypassing PgBouncer). Precedence:
//   1. Explicit ConnectionStrings:HangfireConnection (if an operator set one)
//   2. The main connection string rewritten to the direct host (Database:DirectHost)
//   3. The main connection string as-is (dev, where PgBouncer isn't used)
var explicitHangfire = builder.Configuration.GetConnectionString("HangfireConnection");
string hangfireConnectionString;
if (!string.IsNullOrWhiteSpace(explicitHangfire))
{
    hangfireConnectionString = explicitHangfire;
}
else
{
    var hb = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    var hfDirectHost = builder.Configuration["Database:DirectHost"];
    if (!string.IsNullOrWhiteSpace(hfDirectHost))
    {
        hb.Host = hfDirectHost;
        hb.Port = int.TryParse(builder.Configuration["Database:DirectPort"], out var hfPort) ? hfPort : 5432;
    }
    // Keep the Hangfire pool small — these are now DIRECT connections counting against
    // PostgreSQL max_connections, multiplied across replicas.
    hb.MaxPoolSize = int.Parse(builder.Configuration["Database:HangfireMaxPoolSize"] ?? "8");
    hb.MinPoolSize = int.Parse(builder.Configuration["Database:HangfireMinPoolSize"] ?? "1");
    hb.ConnectionIdleLifetime = int.Parse(builder.Configuration["Database:ConnectionIdleLifetime"] ?? "60");
    hb.IncludeErrorDetail = true;
    hangfireConnectionString = hb.ConnectionString;
}

// Per-tenant database routing: tenants with a dedicated DB (e.g. kura → kuraweigh) get
// their own connection string; all others share the default truload database.
// Configure via env var: TENANTDATABASES__KURA=Host=...;Database=kuraweigh;...
// or appsettings.json TenantDatabases.kura (injected via K8s secret at runtime).
var tenantConnProvider = new TruLoad.Backend.Services.Infrastructure.TenantConnectionStringProvider(
    builder.Configuration, connectionString);
builder.Services.AddSingleton(tenantConnProvider);

builder.Services.AddHttpContextAccessor();

builder.Services.AddDbContext<TruLoadDbContext>((serviceProvider, options) =>
{
    // ITenantContext is populated by TenantContextMiddleware before any controller runs.
    // Using it here (scoped factory) means the DbContext created for controllers gets the
    // correct per-tenant connection string (e.g. kura → kuraweigh DB).
    // The middleware itself uses an inner scope with its own DbContext to avoid this dependency.
    var tenantCtx = serviceProvider.GetService<ITenantContext>();
    var orgCode = tenantCtx?.OrganizationCode;
    var tenantSlug = !string.IsNullOrWhiteSpace(orgCode) ? orgCode.ToLower() : null;

    var resolvedConnString = tenantConnProvider.Resolve(tenantSlug, tenantCtx?.IsTestMode ?? false);
    options.UseNpgsql(resolvedConnString, npgsqlOptions => npgsqlOptions.UseVector());
});

// ASP.NET Core Identity
builder.Services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
{
    // Disable built-in password validators — DynamicPasswordValidator reads policy from DB
    options.Password.RequireDigit = false;
    options.Password.RequiredLength = 1;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;

    // Lockout settings
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;

    // User settings
    options.User.RequireUniqueEmail = true;
    options.SignIn.RequireConfirmedEmail = false; // Set to true when email service is integrated
})
.AddEntityFrameworkStores<TruLoadDbContext>()
.AddDefaultTokenProviders();

// Dynamic password policy from DB settings (replaces static Identity password options)
builder.Services.AddScoped<IPasswordValidator<ApplicationUser>, DynamicPasswordValidator>();

// Cookie auth for Hangfire dashboard (browser-based login)
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/hangfire/login";
    options.Cookie.Name = "TruLoad.Auth";
    options.ExpireTimeSpan = TimeSpan.FromMinutes(60);
});

// Redis (StackExchange.Redis)
var redisConnection = builder.Configuration.GetSection("Redis")["ConnectionString"]
    ?? throw new InvalidOperationException("Redis connection string not found.");

builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = redisConnection;
});

// HTTP Client Factory
builder.Services.AddHttpClient();

// Authentication & JWT (Local Token Issuance)
var jwtSecret = builder.Configuration["Jwt:SecretKey"]
    ?? throw new InvalidOperationException("JWT secret key not configured.");
var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException("JWT issuer not configured.");
var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException("JWT audience not configured.");

// Guard against default Superset credentials shipping to production.
if (builder.Environment.IsProduction())
{
    var supersetPassword = builder.Configuration["Superset:Password"];
    if (supersetPassword is "admin123" or "changeme" or "password" or "admin" or null or "")
        throw new InvalidOperationException(
            "Superset:Password is set to a default or empty value. Set a real password via Kubernetes Secret (SUPERSET__PASSWORD).");
}

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtIssuer,
        ValidAudience = jwtAudience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
        ClockSkew = TimeSpan.Zero
    };

    // SignalR sends JWT as query parameter for WebSocket connections
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;
            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        }
    };
});

// Authorization & Permission-Based Policies (defined in AuthorizationServiceExtensions.cs)
builder.Services.AddAuthorizationBuilder()
    .AddPermissionPolicies();

builder.Services.AddScoped<IAuthorizationHandler, PermissionRequirementHandler>();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();

// CORS
var allowedOrigins = builder.Configuration["CORS:AllowedOrigins"]?.Split(',')
    ?? new[] { "http://localhost:3000" };

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

// Health Checks
builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString, name: "postgres")
    .AddRedis(redisConnection, name: "redis");

// FluentValidation
builder.Services.AddValidatorsFromAssemblyContaining<Program>();
builder.Services.AddFluentValidationAutoValidation();

// Version service (used by HealthController)
builder.Services.AddSingleton<IVersionService, VersionService>();

// Rate Limiting (Performance optimization - prevents API abuse)
builder.Services.AddSingleton<RateLimitSettings>();
builder.Services.AddTruLoadRateLimiting();

// Multi-tenant context (Organization/Station resolution from headers/claims/default)
builder.Services.AddTenantContext();

// Commercial mode filter (blocks enforcement-only routes for CommercialWeighing tenants)
builder.Services.AddCommercialModeFilter();

// Response Compression (Performance optimization - reduces bandwidth)
builder.Services.AddTruLoadResponseCompression();

// Repositories (User/Role now handled by Identity UserManager/RoleManager)
builder.Services.AddScoped<IOrganizationRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.OrganizationRepository>();
builder.Services.AddScoped<IDepartmentRepository, TruLoad.Backend.Repositories.UserManagement.DepartmentRepository>();
builder.Services.AddScoped<IStationRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.StationRepository>();
builder.Services.AddScoped<IWorkShiftRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.WorkShiftRepository>();
builder.Services.AddScoped<IUserShiftRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.UserShiftRepository>();
builder.Services.AddScoped<IShiftRotationRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.ShiftRotationRepository>();
builder.Services.AddScoped<IRotationShiftRepository, TruLoad.Backend.Repositories.UserManagement.Repositories.RotationShiftRepository>();

// Infrastructure services
builder.Services.AddSingleton<PasswordHasher>();

// Permission repositories
builder.Services.AddScoped<IPermissionRepository, PermissionRepository>();

// Axle repositories
builder.Services.AddScoped<IAxleConfigurationRepository, AxleConfigurationRepository>();

// Audit repositories
builder.Services.AddScoped<IAuditLogRepository, AuditLogRepository>();

builder.Services.AddScoped<IAxleWeightReferenceRepository, AxleWeightReferenceRepository>();
builder.Services.AddScoped<ITyreTypeRepository, TyreTypeRepository>();
builder.Services.AddScoped<IAxleGroupRepository, AxleGroupRepository>();
builder.Services.AddScoped<IAxleFeeScheduleRepository, AxleFeeScheduleRepository>();
builder.Services.AddScoped<IToleranceRepository, ToleranceRepository>();
builder.Services.AddScoped<IWeighingRepository, WeighingRepository>();
builder.Services.AddScoped<IVehicleRepository, VehicleRepository>();
builder.Services.AddScoped<IDriverRepository, DriverRepository>();
builder.Services.AddScoped<ITransporterRepository, TransporterRepository>();
builder.Services.AddScoped<IPermitRepository, PermitRepository>();
builder.Services.AddScoped<IProhibitionRepository, ProhibitionRepository>();
builder.Services.AddScoped<IDocumentRepository, DocumentRepository>();
builder.Services.AddScoped<IScaleTestRepository, ScaleTestRepository>();
builder.Services.AddScoped<ICargoTypesRepository, CargoTypesRepository>();
builder.Services.AddScoped<IOriginsDestinationsRepository, OriginsDestinationsRepository>();
builder.Services.AddScoped<IRoadsRepository, RoadsRepository>();
builder.Services.AddScoped<IVehicleMakesRepository, VehicleMakesRepository>();

// Infrastructure services (File Storage with SHA-256 checksums)
builder.Services.AddScoped<IPdfService, QuestPdfService>();
builder.Services.AddScoped<IEscPosTicketService, EscPosTicketService>();
// Platform object storage (R2 private bucket, OBJECT_STORAGE_* env). When it is configured,
// files go there; without it (local development) they stay on local disk.
builder.Services.AddSingleton<IObjectStorage, S3ObjectStorage>();
if (ObjectStorageOptions.FromConfiguration(builder.Configuration).IsConfigured)
    builder.Services.AddScoped<IBlobStorageService, ObjectStorageBlobStorageService>();
else
    builder.Services.AddScoped<IBlobStorageService, LocalBlobStorageService>();

// Notification Service Configuration
builder.Services.Configure<NotificationServiceOptions>(
    builder.Configuration.GetSection(NotificationServiceOptions.SectionName));

// Shared Notification Service (HTTP client integration with Go notifications-service)
builder.Services.AddHttpClient<INotificationService, NotificationService>();
// Background-safe dispatcher: sends workflow emails off-request using a fresh DI scope
// (the request scope — DbContext/TenantContext — is disposed before fire-and-forget tasks run).
builder.Services.AddSingleton<IBackgroundNotificationDispatcher, BackgroundNotificationDispatcher>();

// Permission services
builder.Services.AddScoped<ICacheService, CacheService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IPermissionVerificationService, PermissionVerificationService>();
builder.Services.AddScoped<IOwnershipCheckService, OwnershipCheckService>();

// Status lookup service (centralized cached lookups for status/type entities)
builder.Services.AddScoped<IStatusLookupService, StatusLookupService>();

// Auth services
builder.Services.AddScoped<IJwtService, JwtService>();
builder.Services.AddScoped<IWeighingService, WeighingService>();
builder.Services.AddScoped<ICommercialWeighingService, CommercialWeighingService>();
builder.Services.AddScoped<ICommercialTariffService, CommercialTariffService>();
builder.Services.AddScoped<ITwoFactorService, TwoFactorService>();

// Document numbering service (Sprint 22)
builder.Services.AddScoped<IDocumentNumberService, DocumentNumberService>();

// Sprint 11: Axle Group Aggregation & Fee/Demerit Services
builder.Services.AddScoped<IAxleTypeFeeRepository, AxleTypeFeeRepository>();
builder.Services.AddScoped<IDemeritPointsRepository, DemeritPointsRepository>();
builder.Services.AddScoped<IAxleGroupAggregationService, AxleGroupAggregationService>();

// Case Management repositories
builder.Services.AddScoped<ICaseRegisterRepository, CaseRegisterRepository>();
builder.Services.AddScoped<ISpecialReleaseRepository, SpecialReleaseRepository>();

// Case Management services
builder.Services.AddScoped<ICaseRegisterService, CaseRegisterService>();
builder.Services.AddScoped<ISpecialReleaseService, SpecialReleaseService>();
builder.Services.AddScoped<ICourtHearingService, CourtHearingService>();
builder.Services.AddScoped<ICourtService, CourtService>();
builder.Services.AddScoped<ICaseSubfileService, CaseSubfileService>();
builder.Services.AddScoped<ICasePartyService, CasePartyService>();
builder.Services.AddScoped<ICaseDocumentService, CaseDocumentService>();
builder.Services.AddScoped<IArrestWarrantService, ArrestWarrantService>();
builder.Services.AddScoped<ICaseClosureChecklistService, CaseClosureChecklistService>();
builder.Services.AddScoped<ICaseAssignmentLogService, CaseAssignmentLogService>();
builder.Services.AddScoped<ILoadCorrectionMemoService, LoadCorrectionMemoService>();
builder.Services.AddScoped<IComplianceCertificateService, ComplianceCertificateService>();

// Prosecution services
builder.Services.AddScoped<IProsecutionService, ProsecutionService>();
builder.Services.AddHttpClient(nameof(TruLoad.Backend.Services.Implementations.Auth.AuthApiSignatureClient),
    c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<TruLoad.Backend.Services.Implementations.Auth.AuthApiSignatureClient>();
builder.Services.AddScoped<TruLoad.Backend.Services.Implementations.Prosecution.SignatureService>();
builder.Services.AddScoped<TruLoad.Backend.Services.Implementations.Prosecution.SettlementService>();

// Financial services
builder.Services.AddScoped<IInvoiceService, InvoiceService>();
builder.Services.AddScoped<IReceiptService, ReceiptService>();
builder.Services.AddScoped<ICurrencyService, CurrencyService>();
builder.Services.AddSingleton<ExchangeRateSyncJob>();
builder.Services.AddSingleton<TruLoad.Backend.Services.BackgroundJobs.ReportScheduleJob>();

// Integration & Payment services (Sprint 15: eCitizen/Pesaflow)
builder.Services.AddSingleton<IEncryptionService, AesGcmEncryptionService>();
builder.Services.AddScoped<IIntegrationConfigService, IntegrationConfigService>();
builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(sp =>
    StackExchange.Redis.ConnectionMultiplexer.Connect(redisConnection));
builder.Services.AddHttpClient<IECitizenService, ECitizenService>(c =>
    c.Timeout = TimeSpan.FromSeconds(30));

// Treasury-api integration (commercial tenants)
builder.Services.AddHttpClient<ITreasuryService, TreasuryService>(c =>
    c.Timeout = TimeSpan.FromSeconds(30));

// MarketFlow CRM integration: files transporters as CRM contacts (commercial tenants)
builder.Services.AddHttpClient<ICrmService, CrmService>(c =>
    c.Timeout = TimeSpan.FromSeconds(15));

// Subscriptions-api integration (commercial tenants)
builder.Services.AddHttpClient<ISubscriptionService, SubscriptionService>(c =>
    c.Timeout = TimeSpan.FromSeconds(15));

// NATS-driven subscription cache invalidation
builder.Services.AddHostedService<TruLoad.Backend.Services.Background.SubscriptionCacheInvalidationService>();

// NATS-driven codevertex-demo auth persona sync (commercial weighing operator/finance demo staff)
builder.Services.AddHostedService<TruLoad.Backend.Services.Background.AuthDemoSyncService>();

// Role catalogue sync to auth-api (POST /api/v1/s2s/roles/sync): at startup in the background and
// after every role change (RolesController triggers it), with bounded retries.
builder.Services.AddSingleton<TruLoad.Backend.Services.Background.RoleSyncTrigger>();
builder.Services.AddSingleton<TruLoad.Backend.Services.Background.IRoleSyncTrigger>(sp =>
    sp.GetRequiredService<TruLoad.Backend.Services.Background.RoleSyncTrigger>());
builder.Services.AddHttpClient(nameof(TruLoad.Backend.Services.Background.RoleSyncService));
builder.Services.AddHostedService<TruLoad.Backend.Services.Background.RoleSyncService>();

// KeNHA & NTSA integration services
builder.Services.AddHttpClient<IKeNHAService, KeNHAService>(c =>
    c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient<INTSAService, NTSAService>(c =>
    c.Timeout = TimeSpan.FromSeconds(30));

// Reverse-geocoding: road name via the already-deployed Valhalla routing engine (ns `logistics`,
// real Kenya OSM data) - reused instead of standing up a separate geocoding service. County/
// sub-county resolution is a separate, currently-inert seam (see NotConfiguredCountyBoundaryResolver)
// pending a real Kenya admin-boundary dataset.
builder.Services.Configure<ValhallaOptions>(builder.Configuration.GetSection(ValhallaOptions.SectionName));
builder.Services.AddSingleton<ICountyBoundaryResolver, NotConfiguredCountyBoundaryResolver>();
builder.Services.AddHttpClient<IGeocodingService, GeocodingService>((sp, c) =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ValhallaOptions>>().Value;
    c.BaseAddress = new Uri(opts.BaseUrl);
    c.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds);
});
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.GeocodeBackfillJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.OverloadTypeBackfillJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.AuditLogRetentionJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.HeartbeatJob>();

// Yard services
builder.Services.AddScoped<IYardService, YardService>();
builder.Services.AddScoped<IVehicleTagService, VehicleTagService>();

// System Settings services
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<IActConfigurationService, ActConfigurationService>();
builder.Services.AddScoped<IBackupService, BackupService>();
// Pluggable remote backup destination (rclone mirror; local StoragePath = primary + fallback)
builder.Services.AddScoped<IBackupDestinationStore, TruLoad.Backend.Services.Implementations.System.Backup.BackupDestinationStore>();
builder.Services.AddScoped<IRcloneMirror, TruLoad.Backend.Services.Implementations.System.Backup.RcloneMirror>();

// Materialized view refresh + partition lifecycle management
builder.Services.AddScoped<IMaterializedViewService, MaterializedViewService>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.MaterializedViewRefreshJob>();

// Analytics services (Superset integration)
builder.Services.Configure<SupersetOptions>(builder.Configuration.GetSection(SupersetOptions.SectionName));
builder.Services.Configure<OllamaOptions>(builder.Configuration.GetSection(OllamaOptions.SectionName));
builder.Services.AddHttpClient<ISupersetService, SupersetService>();

// SignalR for real-time analytics
builder.Services.AddSignalR();

// Transporter Self-Service Portal
builder.Services.AddScoped<ITransporterPortalService, TransporterPortalService>();

// Reporting services (modular per-module report generation)
builder.Services.AddScoped<IReportService, ReportService>();
builder.Services.AddScoped<IModuleReportGenerator, WeighingReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, ProsecutionReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, CaseReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, FinancialReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, YardReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, SecurityReportGenerator>();
builder.Services.AddScoped<IModuleReportGenerator, CommercialReportGenerator>();

// ===== Hangfire Background Jobs =====
// Hangfire now uses separate, more generous connection pool settings to avoid
// starving request-handling EF Core connections. See HangfireConnection configuration.
builder.Services.AddHangfire(config =>
    config.UsePostgreSqlStorage(c =>
        c.UseNpgsqlConnection(hangfireConnectionString))
    .WithJobExpirationTimeout(TimeSpan.FromHours(48))
    // Increase max server connections to handle recurring job spikes
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings());

builder.Services.AddHangfireServer(options =>
{
    options.WorkerCount = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Production" ? 10 : 5;
    options.Queues = new[] { "critical", "default", "payments" };
    options.ServerName = $"TruLoad-{Environment.MachineName}";
    // Increase server timeout to prevent premature disconnects during recurring job execution
    options.ServerTimeout = TimeSpan.FromMinutes(5);
    options.SchedulePollingInterval = TimeSpan.FromSeconds(15);
});

// Register background job services
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.PesaflowInvoiceSyncJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.Implementations.Financial.PesaflowWebhookProcessor>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.StaleWeighingNotificationJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.PortalDailySummaryJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.PortalAnomalyAlertJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.BackgroundJobs.BulkDownloadJob>();
builder.Services.AddScoped<TruLoad.Backend.Services.Implementations.Shared.NotificationBackgroundJob>();

// Hangfire job retention: auto-delete succeeded/failed jobs after 48 hours
// Automatic retry with exponential backoff: 3 retries at 1m, 10m, 60m intervals
GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute
{
    Attempts = 3,
    // Exponential backoff per retry attempt: 1m, 10m, then 1h.
    DelaysInSeconds = new[] { 60, 600, 3600 }
});

// ===== App Configuration =====
var app = builder.Build();

// ── Startup database helpers ─────────────────────────────────────────────────
//
// Seeding version — increment this number to force a re-seed of ALL databases.
// Bumped 28->29: commit 8c3613b (2026-08-27) added a self-healing correction to
// UserManagementSeeder that repoints CODEVERTEX-DEMO's SsoTenantSlug from the dead-end value
// "truload" to the real auth-api tenant "codevertex-demo" — but SeedingVersion was never bumped
// alongside it, so the fix has been dead code on every already-seeded environment since it was
// written (the version gate at the top of SeedDatabaseAsync short-circuits before the seeder
// pipeline runs). Confirmed live: SSO login into CODEVERTEX-DEMO was failing with auth-api's
// "tenant not found" because the org's live SsoTenantSlug was still "truload". All seeders are
// idempotent by design (DatabaseSeeder.cs) — this just lets the pipeline actually run again.
// Bumped 29->30: same class of mistake, caught this time before it went stale. Commit
// (RolePermissionSeeder.cs) added config.read to MIDDLEWARE_SERVICE for the 2026-09-11
// offline-weighing redesign's ConfigSyncService.syncToleranceSettings() - deployed once
// already without bumping this, confirmed live via a real TruConnect sync test still getting
// 403 on GET /api/v1/acts/tolerances after that deploy (the new pod ran, but the version gate
// skipped RolePermissionSeeder.SeedAsync entirely since the DB already recorded v29 as applied).
// Bumped 30->31: found via the SAME live TruConnect sync test, next layer down - GET
// /api/v1/Stations 402'd with subscription_required/NONE for BOTH the correctly-permissioned
// middleware-demo@truconnect.local service account and admin@demo.codevertexafrica.com, despite
// SubscriptionEnforcementMiddleware having an explicit "demo orgs bypass subscription gating
// entirely" check (org.IsDemo). Root cause: CODEVERTEX-DEMO's IsDemo column was never set to
// true anywhere in the codebase (UserManagementSeeder.cs's org literal simply never included
// it) - this bump ships that fix plus a self-heal for the already-existing live row (and the
// same latent gap for ENFORCEMENT-DEMO/the AuthDemoSyncService-managed outlet orgs).
//
// Bumped 31->32 (2026-09-12): none of the CommercialWeighing demo orgs (CODEVERTEX-DEMO,
// -QUARRY, -WASTE) ever had SelectedLegalFramework set, found live via TruConnect's own
// commercial capture screen - picking a multi-axle configuration had no effect (the N-axle
// pre-compliance capture path requires this org setting to be non-null), which looked
// exactly like a stuck/broken capture flow to an operator with no explanation shown. Self-
// heals all three to TRAFFIC_ACT (Kenya-based demos, matching the seeded tolerance data).
// v33: WEIGHING_OPERATOR gained config.read, station.read, weighing.read and weighing.webhook
// so operators can sign in to TruConnect with their own TruLoad account.
// v34: added the weighing.auto_record_alert_minutes setting.
// v35: prosecution.settlement.create, prosecution.settlement.confirm and signature.manage were
// added to the permission list on 4 Dec 2026 but never seeded on live (no version bump), so
// officers could not sign settlements on screen. Users sign in again to receive the new claims.
const int SeedingVersion = 35;
const string SeedingName = "InitialSeed";

// Builds a direct-to-PostgreSQL connection string for migrations.
// EF Core advisory locks require a persistent session, which PgBouncer transaction-mode
// pooling doesn't provide. Set Database:DirectHost in config (K8s env: DATABASE__DIRECTHOST)
// to the raw PostgreSQL host (bypassing PgBouncer). Falls back to the host already in
// the connection string (safe for dev where PgBouncer isn't used).
string BuildMigrationConnectionString(string cs)
{
    var b = new Npgsql.NpgsqlConnectionStringBuilder(cs);
    var directHost = builder.Configuration["Database:DirectHost"];
    if (!string.IsNullOrWhiteSpace(directHost))
    {
        b.Host = directHost;
        b.Port = int.TryParse(builder.Configuration["Database:DirectPort"], out var p) ? p : 5432;
    }
    b.Pooling = false;
    return b.ConnectionString;
}

// Applies any pending EF Core migrations to the given database.
async Task ApplyMigrationsAsync(string migCs, string dbLabel)
{
    var opts = new DbContextOptionsBuilder<TruLoadDbContext>()
        .UseNpgsql(migCs, o => o.UseVector())
        .Options;
    using var ctx = new TruLoadDbContext(opts);
    var pending = ctx.Database.GetPendingMigrations().ToList();
    if (pending.Count == 0)
    {
        Log.Information("[{Db}] ✓ No pending migrations", dbLabel);
        return;
    }
    Log.Information("[{Db}] Applying {Count} pending migration(s): {Names}",
        dbLabel, pending.Count, string.Join(", ", pending));
    ctx.Database.Migrate();
    Log.Information("[{Db}] ✓ Migrations applied", dbLabel);
}

// Seeds a database using the full TruLoad seeder.
// Builds a scoped mini-DI container so RoleManager/UserManager are bound to the
// correct DbContext — avoids any coupling with the main app's DI scope.
// dedicatedTenantCode: a dedicated tenant database (KURA on kuraweigh) is seeded with that tenant's
// own organisation and the platform organisation only; other agencies, demo and commercial data live
// in the shared database.
async Task SeedDatabaseAsync(string migCs, string dbLabel, string? dedicatedTenantCode = null)
{
    // Build a lightweight DI container with just what the seeder needs.
    var services = new ServiceCollection();
    services.AddLogging(lb => lb.AddSerilog());
    services.AddDbContext<TruLoadDbContext>(o => o.UseNpgsql(migCs, npg => npg.UseVector()));
    services.AddIdentity<ApplicationUser, ApplicationRole>(o =>
    {
        // Match main app's permissive password options so the seeder's hashed passwords pass.
        o.Password.RequireDigit = false;
        o.Password.RequiredLength = 1;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireLowercase = false;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.AllowedForNewUsers = true;
        o.User.RequireUniqueEmail = true;
        o.SignIn.RequireConfirmedEmail = false;
    })
    .AddEntityFrameworkStores<TruLoadDbContext>()
    .AddDefaultTokenProviders();

    // ASP0000 warns about building a second copy of the APP's singletons. This is a separate,
    // purpose-built ServiceCollection for the seeder (see the comment above), disposed right
    // after seeding, so no app singleton is duplicated.
#pragma warning disable ASP0000
    await using var sp = services.BuildServiceProvider();
#pragma warning restore ASP0000
    using var scope = sp.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();

    var alreadySeeded = await db.DatabaseSeedingHistory
        .AsNoTracking()
        .AnyAsync(s => s.SeedingName == SeedingName && s.Version == SeedingVersion && s.IsCompleted);

    if (alreadySeeded)
    {
        Log.Information("[{Db}] ✓ Seeding already completed (v{Version})", dbLabel, SeedingVersion);
        return;
    }

    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var seedLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var sw = System.Diagnostics.Stopwatch.StartNew();

    Log.Information("[{Db}] Starting seeding v{Version}...", dbLabel, SeedingVersion);
    await TruLoad.Data.Seeders.DatabaseSeeder.SeedAsync(db, roleManager, userManager, seedLogger, dedicatedTenantCode);
    sw.Stop();

    db.DatabaseSeedingHistory.Add(new TruLoad.Backend.Models.Infrastructure.DatabaseSeedingHistory
    {
        SeedingName = SeedingName,
        Version = SeedingVersion,
        IsCompleted = true,
        DurationMs = sw.ElapsedMilliseconds,
        Notes = "Initial database seeding completed",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    });
    await db.SaveChangesAsync();
    Log.Information("[{Db}] ✓ Seeding completed in {Duration}ms", dbLabel, sw.ElapsedMilliseconds);
}

// Refreshes all PostgreSQL materialized views for the given database.
async Task RefreshMaterializedViewsAsync(string migCs, string dbLabel)
{
    var opts = new DbContextOptionsBuilder<TruLoadDbContext>()
        .UseNpgsql(migCs, o => o.UseVector())
        .Options;
    using var ctx = new TruLoadDbContext(opts);
    try
    {
        await ctx.Database.ExecuteSqlRawAsync("SELECT refresh_all_materialized_views();");
        Log.Information("[{Db}] ✓ Materialized views refreshed", dbLabel);
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "[{Db}] Failed to refresh materialized views — will retry via Hangfire", dbLabel);
    }
}

// ── Startup: apply migrations + seeding to ALL databases ────────────────────
try
{
    // --- Default database ---
    var defaultCs = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    var defaultLabel = defaultCs.Database ?? "default";
    var defaultMigCs = BuildMigrationConnectionString(connectionString);

    Log.Information("=== DB startup: {Db} (default) ===", defaultLabel);
    await ApplyMigrationsAsync(defaultMigCs, defaultLabel);
    await SeedDatabaseAsync(defaultMigCs, defaultLabel);

    // IntegrationConfig seeder runs on the default DB only (platform-wide integrations).
    using (var scope = app.Services.CreateScope())
    {
        var dbCtx = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();
        var encSvc = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
        var intLogger = scope.ServiceProvider.GetRequiredService<ILogger<TruLoad.Backend.Data.Seeders.SystemConfiguration.IntegrationConfigSeeder>>();
        var intSeeder = new TruLoad.Backend.Data.Seeders.SystemConfiguration.IntegrationConfigSeeder(
            dbCtx, encSvc, builder.Configuration, intLogger);
        await intSeeder.SeedAsync();
        Log.Information("[{Db}] ✓ Integration config seeding completed", defaultLabel);
    }

    await RefreshMaterializedViewsAsync(defaultMigCs, defaultLabel);

    // --- Dedicated per-tenant databases ---
    var tenantDbs = tenantConnProvider.GetDedicatedTenantDatabases();
    if (tenantDbs.Count == 0)
    {
        Log.Information("No dedicated tenant databases configured — all tenants share the default DB");
    }
    else
    {
        Log.Information("Found {Count} dedicated tenant database(s): {Slugs}",
            tenantDbs.Count, string.Join(", ", tenantDbs.Select(t => t.Slug)));

        foreach (var (slug, tenantCs) in tenantDbs)
        {
            var tenantLabel = new Npgsql.NpgsqlConnectionStringBuilder(tenantCs).Database ?? slug;
            var tenantMigCs = BuildMigrationConnectionString(tenantCs);

            Log.Information("=== DB startup: {Db} (tenant: {Slug}) ===", tenantLabel, slug);
            try
            {
                await ApplyMigrationsAsync(tenantMigCs, tenantLabel);
                await SeedDatabaseAsync(tenantMigCs, tenantLabel, dedicatedTenantCode: slug);
                await RefreshMaterializedViewsAsync(tenantMigCs, tenantLabel);
            }
            catch (Exception ex)
            {
                // Log and continue — a failing tenant DB must not block the whole app.
                Log.Error(ex, "DB startup failed for tenant {Slug} ({Db}) — continuing", slug, tenantLabel);
            }
        }
    }
}
catch (Exception ex)
{
    Log.Error(ex, "DB startup failed — migrations/seeding incomplete");
    // Don't abort startup; the health check will surface the issue.
}

// Load rate limit settings from DB (uses defaults if DB unavailable)
try
{
    await RateLimitingConfiguration.LoadRateLimitSettingsFromDbAsync(app.Services);
    Log.Information("✓ Rate limit settings loaded from database");
}
catch (Exception ex)
{
    Log.Warning(ex, "Failed to load rate limit settings from DB, using defaults");
}

// Response Compression - MUST be first for all downstream responses
app.UseTruLoadResponseCompression();

// Security headers — applied to every response
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-Permitted-Cross-Domain-Policies"] = "none";
    context.Response.Headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
    await next();
});

// Ensure media directory exists and is writable (avoid permission errors on first upload).
var mediaOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MediaUploadOptions>>().Value;
var mediaPath = mediaOptions.StoragePath;
if (!Path.IsPathRooted(mediaPath)) mediaPath = Path.Combine(app.Environment.ContentRootPath, mediaPath);
try
{
    if (!Directory.Exists(mediaPath)) Directory.CreateDirectory(mediaPath);
    var testFile = Path.Combine(mediaPath, ".write-test");
    global::System.IO.File.WriteAllText(testFile, "");
    global::System.IO.File.Delete(testFile);
    Log.Information("Media directory ready: {MediaPath}", mediaPath);
}
catch (Exception ex)
{
    Log.Warning(ex, "Media directory not writable at {MediaPath}. Uploads will fail until permissions are fixed (see docs/MEDIA_STORAGE.md).", mediaPath);
}
if (Directory.Exists(mediaPath))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(mediaPath),
        RequestPath = "/media"
    });
}
// Anything under /media not on local disk is streamed from the private R2 bucket when
// OBJECT_STORAGE_* is set (production). No-op otherwise.
app.UseObjectStorageMedia();

// Swagger (all environments for now; restrict to dev/staging later)
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "TruLoad API v1");
    c.RoutePrefix = "v1/docs"; // Serve Swagger UI at /v1/docs
});

// Support legacy Swagger URLS (/swagger and /swagger/index.html)
app.MapGet("/", () => Results.Redirect("/v1/docs", false));
app.MapGet("/swagger", () => Results.Redirect("/v1/docs", false));
app.MapGet("/swagger/index.html", () => Results.Redirect("/v1/docs", false));

app.UseSerilogRequestLogging();

// CORS must be before exception handler so error responses include CORS headers
app.UseCors();

// Global exception handler
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exceptionHandlerPathFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
        var exception = exceptionHandlerPathFeature?.Error;

        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogError(exception, "Unhandled exception occurred: {ExceptionDetails}", exception?.ToString());

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;

        var errorResponse = new
        {
            error = new
            {
                code = "INTERNAL_SERVER_ERROR",
                message = "An unexpected error occurred",
                details = app.Environment.IsDevelopment() ? exception?.ToString() : null,
                traceId = context.TraceIdentifier,
                timestamp = DateTime.UtcNow
            }
        };

        await context.Response.WriteAsJsonAsync(errorResponse);
    });
});



app.UseAuthentication();

// Rate Limiting - after authentication, so limits partition by user (anonymous: by client IP)
app.UseTruLoadRateLimiting();

// Tenant context middleware - resolves org/station from headers/claims/default
// Must be after authentication (needs user claims) and before authorization
app.UseTenantContext();

// Commercial mode filter - blocks enforcement-only routes for CommercialWeighing tenants
app.UseCommercialModeFilter();

// Subscription enforcement - returns 402 for CommercialWeighing tenants with expired subscription
app.UseSubscriptionEnforcement();

app.UseAuthorization();

// Audit middleware - must be after Authentication to pick up user claims
app.UseAuditMiddleware();

// Hangfire cookie auth middleware - intercepts /hangfire requests and authenticates
// via Identity cookie (since default scheme is JWT Bearer, cookies aren't checked automatically)
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/hangfire") &&
        !context.Request.Path.StartsWithSegments("/hangfire/login"))
    {
        var authResult = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (!authResult.Succeeded)
        {
            var returnUrl = context.Request.Path + context.Request.QueryString;
            context.Response.Redirect($"/hangfire/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
            return; // Short-circuit before Hangfire can set 401
        }
        context.User = authResult.Principal!;
    }
    await next();
});

app.MapControllers();

// SignalR hubs
app.MapHub<TruLoad.Backend.Hubs.AnalyticsHub>("/hubs/analytics");

// Hangfire Dashboard (admin access only)
app.MapHangfireDashboard("/hangfire", new Hangfire.DashboardOptions
{
    Authorization = new[] { new TruLoad.Backend.Infrastructure.Authorization.HangfireAuthorizationFilter() },
    DashboardTitle = "TruLoad Background Jobs"
});

// Schedule recurring jobs
Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.PesaflowInvoiceSyncJob>(
    "pesaflow-invoice-sync",
    job => job.ExecuteAsync(default),
    "*/15 * * * *", // Every 15 minutes
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "payments"
    });

Hangfire.RecurringJob.AddOrUpdate<ExchangeRateSyncJob>(
    "exchange-rate-sync",
    job => job.ExecuteAsync(),
    "0 0 * * *", // Daily at midnight UTC
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.BackupScheduleJob>(
    "automated-database-backup",
    job => job.ExecuteAsync(),
    "0 2 * * *", // Daily at 2 AM UTC (configurable via settings)
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.MaterializedViewRefreshJob>(
    "mv-refresh",
    job => job.ExecuteAsync(default),
    "*/30 * * * *", // Every 30 minutes
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.ReportScheduleJob>(
    "report-schedule-runner",
    job => job.ExecuteAsync(),
    "*/5 * * * *", // Every 5 minutes — checks for due reports
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

// Availability evidence: one heartbeat per database every five minutes (see HeartbeatJob).
Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.HeartbeatJob>(
    "service-heartbeat",
    j => j.ExecuteAsync(default),
    "*/5 * * * *",
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

// Classifies legacy weighings as gross / axle / both overloads. Bounded per run; once every row
// has a type each hourly run is a single index probe.
Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.OverloadTypeBackfillJob>(
    "overload-type-backfill",
    j => j.ExecuteAsync(default),
    "15 * * * *",
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

// Archives audit log rows past each organisation's retention (default 365 days) to a gzip CSV in
// private storage, emails tenant admins a link, then deletes the archived rows. Bounded per run.
Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.AuditLogRetentionJob>(
    "audit-log-retention",
    j => j.ExecuteAsync(default),
    "40 3 * * *", // 03:40 UTC (06:40 EAT), after the 02:20 UTC database backup
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.StaleWeighingNotificationJob>(
    "stale-weighing-alert",
    j => j.ExecuteAsync(),
    "*/30 * * * *", // Every 30 minutes
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.PortalDailySummaryJob>(
    "portal-daily-summary",
    job => job.ExecuteAsync(),
    "0 4 * * *", // 04:00 UTC = 07:00 EAT
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.CommercialPeriodicBillingJob>(
    "commercial-periodic-billing",
    job => job.ExecuteAsync(),
    "30 4 * * *", // 04:30 UTC = 07:30 EAT, after portal-daily-summary
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });

Hangfire.RecurringJob.AddOrUpdate<TruLoad.Backend.Services.BackgroundJobs.PortalAnomalyAlertJob>(
    "portal-anomaly-alert",
    job => job.ExecuteAsync(),
    "0 * * * *", // Hourly
    new Hangfire.RecurringJobOptions
    {
        TimeZone = TimeZoneInfo.Utc,
        QueueName = "default"
    });


// Health endpoint
app.MapHealthChecks("/health");

// Minimal test endpoint
app.MapGet("/api/v1/ping", () => Results.Ok(new { message = "TruLoad API is running", timestamp = DateTime.UtcNow }))
    .WithTags("System");

try
{
    Log.Information("Starting TruLoad Backend API");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
