using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models;
using TruLoad.Backend.Models.Common;
using TruLoad.Backend.Models.Identity;
using TruLoad.Backend.Models.Weighing;
using TruLoad.Backend.Models.System;
using TruLoad.Backend.Models.Infrastructure;
using TruLoad.Backend.Models.Technical;
using TruLoad.Backend.Data.Configurations.Weighing;
using TruLoad.Backend.Data.Configurations.UserManagement;
using TruLoad.Backend.Data.Configurations.AxleConfiguration;
using TruLoad.Backend.Data.Configurations.Traffic;
using TruLoad.Backend.Data.Configurations.SystemConfiguration;
using TruLoad.Backend.Data.Configurations.Infrastructure;
using TruLoad.Backend.Data.Configurations.CaseManagement;
using TruLoad.Backend.Models.CaseManagement;
using TruLoad.Backend.Models.Yard;
using TruLoad.Backend.Models.Prosecution;
using TruLoad.Backend.Models.Financial;
using TruLoad.Backend.Models.Offline;
using TruLoad.Backend.Data.Configurations.Yard;
using TruLoad.Backend.Data.Configurations.Prosecution;
using TruLoad.Backend.Data.Configurations.Financial;
using TruLoad.Backend.Data.Configurations.Offline;
using Microsoft.EntityFrameworkCore.Metadata;
using TruLoad.Backend.Models.Notifications;
using TruLoad.Backend.Models.Views;
using TruLoad.Backend.Models.Portal;
using TruLoad.Backend.Data.Configurations.Portal;
using TruLoad.Backend.Data.Configurations.Reporting;
using TruLoad.Backend.Models.Reporting;


namespace TruLoad.Backend.Data;

/// <summary>
/// Custom model cache key factory that creates separate caches for InMemory and PostgreSQL providers.
/// This is necessary because Vector properties must be ignored for InMemory but mapped for PostgreSQL.
/// </summary>
public class TruLoadModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
    {
        if (context is TruLoadDbContext truLoadContext)
        {
            return (context.GetType(), truLoadContext.IsInMemoryProvider, designTime);
        }
        return (context.GetType(), designTime);
    }
}

/// <summary>
/// Main database context for TruLoad application
/// Uses ASP.NET Core Identity for local authentication
///
/// PERFORMANCE OPTIMIZATIONS:
/// - Vector index configuration is conditional based on context type (design-time vs runtime)
/// - pgvector extension creation is now handled by Docker init script (01-init-extensions.sql)
/// - Design-time factory (TruLoadDbContextFactory) skips expensive index config during 'dotnet ef' commands
///
/// DEPRECATED/REMOVED:
/// - EnsurePgVectorExtension() and EnsurePgVectorExtensionAsync() - no longer needed, extension created at init
/// - Redundant pgvector check in Program.cs startup
/// </summary>
public class TruLoadDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>
{
    /// <summary>
    /// Indicates whether this context is using the InMemory provider (for testing).
    /// Used by TruLoadModelCacheKeyFactory to create separate model caches.
    /// </summary>
    public bool IsInMemoryProvider { get; }

    private readonly ITenantContext _tenantContext;

    public TruLoadDbContext(DbContextOptions<TruLoadDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        _tenantContext = tenantContext;
        IsInMemoryProvider = options.Extensions.Any(e =>
            e.GetType().FullName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Design-time constructor used by TruLoadDbContextFactory (dotnet ef commands).</summary>
    public TruLoadDbContext(DbContextOptions<TruLoadDbContext> options)
        : this(options, new TenantContext()) { }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        // Register custom model cache key factory to support different models for InMemory vs PostgreSQL
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, TruLoadModelCacheKeyFactory>();
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        if (IsInMemoryProvider)
        {
            // For InMemory provider, ignore types not supported by the InMemory provider
            // This prevents EF from trying to map PostgreSQL-specific types
            configurationBuilder.IgnoreAny<Pgvector.Vector>();
            configurationBuilder.IgnoreAny<System.Text.Json.JsonDocument>();
        }
    }

    // ===== Sprint 1: User Management & Identity =====
    // Note: Users and Roles are managed by Identity (AspNetUsers, AspNetRoles tables)
    public DbSet<Organization> Organizations { get; set; } = null!;
    public DbSet<Department> Departments { get; set; } = null!;
    public DbSet<Permission> Permissions { get; set; } = null!;
    public DbSet<RolePermission> RolePermissions { get; set; } = null!;
    public DbSet<WorkShift> WorkShifts { get; set; } = null!;
    public DbSet<WorkShiftSchedule> WorkShiftSchedules { get; set; } = null!;
    public DbSet<ShiftRotation> ShiftRotations { get; set; } = null!;
    public DbSet<RotationShift> RotationShifts { get; set; } = null!;
    public DbSet<UserShift> UserShifts { get; set; } = null!;
    public DbSet<Station> Stations { get; set; } = null!;
    public DbSet<TruLoad.Backend.Models.Identity.UserStation> UserStations { get; set; } = null!;
    public DbSet<AuditLog> AuditLogs { get; set; } = null!;
    public DbSet<AuditLogExport> AuditLogExports { get; set; } = null!;
    public DbSet<Document> Documents { get; set; } = null!;

    // ===== Database Seeding History =====
    public DbSet<DatabaseSeedingHistory> DatabaseSeedingHistory { get; set; } = null!;

    // ===== Reference Data & Infrastructure =====
    public DbSet<ScaleTest> ScaleTests { get; set; } = null!;
    public DbSet<CargoTypes> CargoTypes { get; set; } = null!;
    public DbSet<OriginsDestinations> OriginsDestinations { get; set; } = null!;
    public DbSet<VehicleMake> VehicleMakes { get; set; } = null!;
    public DbSet<VehicleModel> VehicleModels { get; set; } = null!;
    public DbSet<Roads> Roads { get; set; } = null!;
    public DbSet<RoadCounty> RoadCounties { get; set; } = null!;
    public DbSet<RoadSubcounty> RoadSubcounties { get; set; } = null!;
    public DbSet<Counties> Counties { get; set; } = null!;
    public DbSet<Subcounty> Subcounties { get; set; } = null!;
    public DbSet<HardwareHealthLog> HardwareHealthLogs { get; set; } = null!;
    public DbSet<WeighbridgeHardware> WeighbridgeHardware { get; set; } = null!;
    
    // ===== Weighing Operations: Axle Configurations & References =====
    public DbSet<TyreType> TyreTypes { get; set; } = null!;
    public DbSet<AxleGroup> AxleGroups { get; set; } = null!;
    public DbSet<AxleConfiguration> AxleConfigurations { get; set; } = null!;
    public DbSet<AxleWeightReference> AxleWeightReferences { get; set; } = null!;
    public DbSet<AxleFeeSchedule> AxleFeeSchedules { get; set; } = null!;
    public DbSet<WeighingAxle> WeighingAxles { get; set; } = null!;
    public DbSet<WeighingTransaction> WeighingTransactions { get; set; } = null!;
    public DbSet<WeighingCaptureEvent> WeighingCaptureEvents { get; set; } = null!;
    public DbSet<ProhibitionOrder> ProhibitionOrders { get; set; } = null!;
    
    // ===== Vehicle & Permit Management =====
    public DbSet<VehicleOwner> VehicleOwners { get; set; } = null!;
    public DbSet<Transporter> Transporters { get; set; } = null!;
    public DbSet<Vehicle> Vehicles { get; set; } = null!;
    public DbSet<Permit> Permits { get; set; } = null!;
    
    // ===== Traffic: Driver & Demerit Points Management =====
    public DbSet<Driver> Drivers { get; set; } = null!;
    public DbSet<DriverDemeritRecord> DriverDemeritRecords { get; set; } = null!;

    // ===== Commercial Weighing =====
    public DbSet<CommercialToleranceSetting> CommercialToleranceSettings { get; set; } = null!;
    public DbSet<VehicleTareHistory> VehicleTareHistory { get; set; } = null!;

    // ===== System Configuration =====
    public DbSet<PermitType> PermitTypes { get; set; } = null!;
    public DbSet<ToleranceSetting> ToleranceSettings { get; set; } = null!;

    // ===== Sprint 11: Fee & Demerit Points System =====
    public DbSet<AxleTypeOverloadFeeSchedule> AxleTypeOverloadFeeSchedules { get; set; } = null!;
    public DbSet<DemeritPointSchedule> DemeritPointSchedules { get; set; } = null!;
    public DbSet<PenaltySchedule> PenaltySchedules { get; set; } = null!;
    
    // ===== Sprint 10: Case Management & Special Release =====
    public DbSet<CaseRegister> CaseRegisters { get; set; } = null!;
    public DbSet<CaseSubfile> CaseSubfiles { get; set; } = null!;

    // Technical / Calibration
    public DbSet<AnnualCalibrationRecord> AnnualCalibrationRecords { get; set; } = null!;

    public DbSet<SpecialRelease> SpecialReleases { get; set; } = null!;
    public DbSet<ArrestWarrant> ArrestWarrants { get; set; } = null!;
    public DbSet<CourtHearing> CourtHearings { get; set; } = null!;
    public DbSet<CaseClosureChecklist> CaseClosureChecklists { get; set; } = null!;
    public DbSet<LoadCorrectionMemo> LoadCorrectionMemos { get; set; } = null!;
    public DbSet<ComplianceCertificate> ComplianceCertificates { get; set; } = null!;
    public DbSet<CaseAssignmentLog> CaseAssignmentLogs { get; set; } = null!;
    public DbSet<CaseParty> CaseParties { get; set; } = null!;
    public DbSet<Court> Courts { get; set; } = null!;

    // ===== Case Management Configuration/Taxonomy Tables =====
    public DbSet<ViolationType> ViolationTypes { get; set; } = null!;
    public DbSet<LegalSection> LegalSections { get; set; } = null!;
    public DbSet<ActDefinition> ActDefinitions { get; set; } = null!;
    public DbSet<CaseManager> CaseManagers { get; set; } = null!;
    public DbSet<HearingType> HearingTypes { get; set; } = null!;
    public DbSet<HearingStatus> HearingStatuses { get; set; } = null!;
    public DbSet<HearingOutcome> HearingOutcomes { get; set; } = null!;
    public DbSet<DispositionType> DispositionTypes { get; set; } = null!;
    public DbSet<CaseStatus> CaseStatuses { get; set; } = null!;
    public DbSet<ReleaseType> ReleaseTypes { get; set; } = null!;
    public DbSet<WarrantStatus> WarrantStatuses { get; set; } = null!;
    public DbSet<SubfileType> SubfileTypes { get; set; } = null!;
    public DbSet<ClosureType> ClosureTypes { get; set; } = null!;
    public DbSet<CaseReviewStatus> CaseReviewStatuses { get; set; } = null!;

    // ===== Yard & Tags Module =====
    public DbSet<YardEntry> YardEntries { get; set; } = null!;
    public DbSet<VehicleTag> VehicleTags { get; set; } = null!;
    public DbSet<TagCategory> TagCategories { get; set; } = null!;

    // ===== Prosecution Module =====
    public DbSet<ProsecutionCase> ProsecutionCases { get; set; } = null!;
    public DbSet<CaseSettlement> CaseSettlements { get; set; } = null!;
    public DbSet<Models.System.ServiceHeartbeat> ServiceHeartbeats { get; set; } = null!;
    public DbSet<PersonSignature> PersonSignatures { get; set; } = null!;

    // ===== Financial Module =====
    public DbSet<Invoice> Invoices { get; set; } = null!;
    public DbSet<PaymentCallback> PaymentCallbacks { get; set; } = null!;
    public DbSet<Receipt> Receipts { get; set; } = null!;
    public DbSet<ExchangeRate> ExchangeRates { get; set; } = null!;
    public DbSet<CommercialTariffRule> CommercialTariffRules { get; set; } = null!;
    public DbSet<CommercialTariffAccrual> CommercialTariffAccruals { get; set; } = null!;

    // ===== Exchange Rate API Settings =====
    public DbSet<ExchangeRateApiSettings> ExchangeRateApiSettings { get; set; } = null!;

    // ===== Offline Support Module =====
    public DbSet<DeviceSyncEvent> DeviceSyncEvents { get; set; } = null!;

    // ===== System Settings =====
    public DbSet<ApplicationSettings> ApplicationSettings { get; set; } = null!;
    public DbSet<ScheduledReport> ScheduledReports { get; set; } = null!;

    // ===== Portal: Team Management =====
    public DbSet<PortalTeamMembership> PortalTeamMemberships { get; set; } = null!;
    public DbSet<PortalTeamInvitation> PortalTeamInvitations { get; set; } = null!;

    // ===== Auth: Refresh Tokens & Push Subscriptions =====
    public DbSet<TruLoad.Backend.Models.Identity.RefreshToken> RefreshTokens { get; set; } = null!;
    public DbSet<PushSubscription> PushSubscriptions { get; set; } = null!;
    public DbSet<UserNotification> UserNotifications { get; set; } = null!;

    // ===== Document Conventions & Sequences (Sprint 22) =====
    public DbSet<DocumentConvention> DocumentConventions { get; set; } = null!;
    public DbSet<DocumentSequence> DocumentSequences { get; set; } = null!;

    // ===== Integration Configuration (Sprint 15: eCitizen) =====
    public DbSet<IntegrationConfig> IntegrationConfigs { get; set; } = null!;

    // ===== Read-Only Database Views (Keyless Entities) =====
    public DbSet<ActiveVehicleTag> ActiveVehicleTags { get; set; } = null!;
    public DbSet<YardStatusSummary> YardStatusSummaries { get; set; } = null!;
    public DbSet<ActiveCase> ActiveCases { get; set; } = null!;
    public DbSet<PendingCourtHearing> PendingCourtHearings { get; set; } = null!;
    public DbSet<ActiveArrestWarrant> ActiveArrestWarrants { get; set; } = null!;
    public DbSet<RecentCompliantWeighing> RecentCompliantWeighings { get; set; } = null!;
    public DbSet<PendingSpecialRelease> PendingSpecialReleases { get; set; } = null!;
    public DbSet<ActivePermit> ActivePermits { get; set; } = null!;

    // ===== Materialized Views for Dashboards =====
    public DbSet<MvDailyWeighingStats> MvDailyWeighingStats { get; set; } = null!;
    public DbSet<MvChargeSummary> MvChargeSummaries { get; set; } = null!;
    public DbSet<MvAxleGroupViolation> MvAxleGroupViolations { get; set; } = null!;
    public DbSet<MvDriverDemeritRanking> MvDriverDemeritRankings { get; set; } = null!;
    public DbSet<MvVehicleViolationHistory> MvVehicleViolationHistories { get; set; } = null!;
    public DbSet<MvStationPerformanceScorecard> MvStationPerformanceScorecards { get; set; } = null!;

    public DbSet<SavedReportConfig> SavedReportConfigs { get; set; } = null!;


    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Register pgvector extension when available
        if (!IsInMemoryProvider)
            modelBuilder.HasPostgresExtension("vector");

        // ===== Apply Module-Specific Configurations (always applied) =====
        modelBuilder.ApplyUserManagementConfigurations();
        modelBuilder.ApplySystemConfigurationConfigurations();
        modelBuilder.ApplyAxleConfigurationConfigurations();
        modelBuilder.ApplyTrafficConfigurations();
        modelBuilder.ApplyCaseManagementConfigurations();
        modelBuilder.ApplyWeighingConfigurations();
        modelBuilder.ApplyInfrastructureConfigurations();
        modelBuilder.ApplyGeographicConfigurations();
        modelBuilder.ApplyYardConfigurations();
        modelBuilder.ApplyProsecutionConfigurations();
        modelBuilder.ApplyFinancialConfigurations();
        modelBuilder.ApplyOfflineConfigurations();
        modelBuilder.ApplyPortalConfigurations();
        modelBuilder.ApplyReportingConfigurations();

        // ===== Database Views & Keyless Entities Configuration =====
        modelBuilder.Entity<ActiveVehicleTag>(e => { e.HasNoKey(); e.ToView("active_vehicle_tags"); });
        modelBuilder.Entity<YardStatusSummary>(e => { e.HasNoKey(); e.ToView("yard_status_summary"); });
        modelBuilder.Entity<ActiveCase>(e => { e.HasNoKey(); e.ToView("active_cases"); });
        modelBuilder.Entity<PendingCourtHearing>(e => { e.HasNoKey(); e.ToView("pending_court_hearings"); });
        modelBuilder.Entity<ActiveArrestWarrant>(e => { e.HasNoKey(); e.ToView("active_arrest_warrants"); });
        modelBuilder.Entity<RecentCompliantWeighing>(e => { e.HasNoKey(); e.ToView("recent_compliant_weighings"); });
        modelBuilder.Entity<PendingSpecialRelease>(e => { e.HasNoKey(); e.ToView("pending_special_releases"); });
        modelBuilder.Entity<Models.System.DocumentSequence>(entity =>
        {
            entity.Property(e => e.RowVersion)
                .HasColumnName("xmin")
                .HasColumnType("xid")
                .ValueGeneratedOnAddOrUpdate()
                .IsConcurrencyToken();
        });



        modelBuilder.Entity<MvDailyWeighingStats>(e => { e.HasNoKey(); e.ToView("mv_daily_weighing_stats"); });
        modelBuilder.Entity<MvChargeSummary>(e => { e.HasNoKey(); e.ToView("mv_charge_summaries"); });
        modelBuilder.Entity<MvAxleGroupViolation>(e => { e.HasNoKey(); e.ToView("mv_axle_group_violations"); });
        modelBuilder.Entity<MvDriverDemeritRanking>(e => { e.HasNoKey(); e.ToView("mv_driver_demerit_rankings"); });
        modelBuilder.Entity<MvVehicleViolationHistory>(e => { e.HasNoKey(); e.ToView("mv_vehicle_violation_history"); });
        modelBuilder.Entity<MvStationPerformanceScorecard>(e => { e.HasNoKey(); e.ToView("mv_station_performance_scorecard"); });

        // Force snake_case names for all view entities so EF Core queries them correctly
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            // Only apply to views/materialized views
            if (entity.GetViewName() != null || entity.GetTableName() == null)
            {
                foreach (var property in entity.GetProperties())
                {
                    // Skip if the property has an explicit column name mapping (e.g. from [Column] attribute)
                    // We check if the store-specific column name is different from the property name
                    var storeObject = StoreObjectIdentifier.Create(entity, StoreObjectType.Table) 
                                   ?? StoreObjectIdentifier.Create(entity, StoreObjectType.View);
                    
                    if (storeObject.HasValue)
                    {
                        var explicitName = property.GetColumnName(storeObject.Value);
                        if (explicitName != null && explicitName != property.Name)
                            continue;
                    }

                    // Convert PascalCase to snake_case with better handling for numbers
                    // e.g. Last30Days -> last_30_days
                    var name = property.Name;
                    var snakeCaseName = string.Concat(name.Select((x, i) => 
                        i > 0 && (char.IsUpper(x) || (char.IsDigit(x) && !char.IsDigit(name[i-1]))) 
                        ? "_" + x.ToString() 
                        : x.ToString())).ToLower();
                    
                    property.SetColumnName(snakeCaseName);
                }
            }
        }

        // Post-configuration adjustments for InMemory provider
        if (IsInMemoryProvider)
        {
            modelBuilder.Entity<Models.Offline.DeviceSyncEvent>().Ignore(e => e.Payload);

            // pgvector Vector properties are not supported by the InMemory provider.
            // Ignore them explicitly so integration tests can run without Npgsql/pgvector.
            modelBuilder.Entity<Models.CaseManagement.CaseRegister>().Ignore(e => e.ViolationDetailsEmbedding);
            modelBuilder.Entity<Models.CaseManagement.CaseSubfile>().Ignore(e => e.ContentEmbedding);
            modelBuilder.Entity<Models.CaseManagement.CourtHearing>().Ignore(e => e.MinuteNotesEmbedding);
            modelBuilder.Entity<Models.Prosecution.ProsecutionCase>().Ignore(e => e.CaseNotesEmbedding);
            modelBuilder.Entity<Models.Yard.VehicleTag>().Ignore(e => e.ReasonEmbedding);
            modelBuilder.Entity<Models.Weighing.WeighingTransaction>().Ignore(e => e.ViolationReasonEmbedding);
            modelBuilder.Entity<Models.Weighing.Vehicle>().Ignore(e => e.DescriptionEmbedding);
        }

        // ===== Global Multi-tenancy Isolation & Column Mapping =====
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (typeof(ITenantAware).IsAssignableFrom(entityType.ClrType))
            {
                // Set column names to snake_case for multi-tenancy columns to satisfy SQL views
                var orgIdProperty = entityType.FindProperty(nameof(ITenantAware.OrganizationId));
                if (orgIdProperty != null)
                {
                    orgIdProperty.SetColumnName("organization_id");
                }

                var stationIdProperty = entityType.FindProperty(nameof(ITenantAware.StationId));
                if (stationIdProperty != null)
                {
                    stationIdProperty.SetColumnName("station_id");
                }

                var method = typeof(TruLoadDbContext)
                    .GetMethod(nameof(ApplyFilter), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    ?.MakeGenericMethod(entityType.ClrType);

                method?.Invoke(this, new object[] { modelBuilder });
            }
        }
    }

    /// <summary>
    /// Records that carry a station but are not owned by it: they belong to a person or to a vehicle
    /// that may turn up anywhere, so a station limit must not hide them.
    /// </summary>
    private static readonly HashSet<Type> OrganisationWideTypes =
    [
        typeof(UserNotification),
        typeof(PushSubscription),
        typeof(SavedReportConfig),
        typeof(PersonSignature),
        typeof(Permit)
    ];

    private void ApplyFilter<T>(ModelBuilder modelBuilder) where T : class, ITenantAware
    {
        if (typeof(T) == typeof(Station))
        {
            // Platform owners (OrgId == Empty when no tenant headers sent) bypass tenant filter
            modelBuilder.Entity<T>().HasQueryFilter(e =>
                _tenantContext.OrganizationId == Guid.Empty || e.OrganizationId == _tenantContext.OrganizationId);
        }
        else if (OrganisationWideTypes.Contains(typeof(T)))
        {
            modelBuilder.Entity<T>().HasQueryFilter(e =>
                _tenantContext.OrganizationId == Guid.Empty || e.OrganizationId == _tenantContext.OrganizationId);
        }
        else
        {
            // Platform owners bypass all tenant filtering; everyone else is filtered by org.
            // Users who may work at every station (HQ, Superuser, System Admin) are never narrowed to
            // their working station: it only decides where new records go (14 Dec 2026 field fix).
            // Everyone else sees their primary and assigned stations, whichever one they work at now.
            modelBuilder.Entity<T>().HasQueryFilter(e =>
                _tenantContext.OrganizationId == Guid.Empty ||
                (e.OrganizationId == _tenantContext.OrganizationId &&
                 (!_tenantContext.IsStationRestricted
                  || e.StationId == null || _tenantContext.AccessibleStationIds.Contains(e.StationId.Value))));
        }
    }

    public override int SaveChanges()
    {
        // The lookups run synchronously here, so the task is already complete.
        ApplyTenantMetadataAsync(q => Task.FromResult(q.FirstOrDefault())).GetAwaiter().GetResult();
        return base.SaveChanges();
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await ApplyTenantMetadataAsync(q => q.FirstOrDefaultAsync(cancellationToken));
        return await base.SaveChangesAsync(cancellationToken);
    }

    private async Task ApplyTenantMetadataAsync(Func<IQueryable<Guid?>, Task<Guid?>> first)
    {
        var added = ChangeTracker.Entries<TenantAwareEntity>()
            .Where(e => e.State == EntityState.Added)
            .ToList();
        var lookups = new Dictionary<(Type, Guid), Guid?>();

        foreach (var entry in added)
        {
            // Auto-populate OrganizationId if not set
            if (entry.Entity.OrganizationId == Guid.Empty)
                entry.Entity.OrganizationId = _tenantContext.OrganizationId;

            if (entry.Entity.StationId != null && entry.Entity.StationId != Guid.Empty)
                continue;

            // A record made for a weighing, case, prosecution or invoice belongs to that record's
            // station. An admin working at another station would otherwise stamp their own and hide
            // it from the officers who need it. Anything else goes to the working station.
            var stationId = await ParentStationAsync(entry, lookups, first) ?? _tenantContext.StationId;
            if (stationId.HasValue)
                entry.Entity.StationId = stationId;
        }
    }

    private static readonly (string Property, Type Parent)[] StationParents =
    [
        ("WeighingId", typeof(WeighingTransaction)),
        ("WeighingTransactionId", typeof(WeighingTransaction)),
        ("CaseRegisterId", typeof(CaseRegister)),
        ("ProsecutionCaseId", typeof(ProsecutionCase)),
        ("InvoiceId", typeof(Invoice))
    ];

    private async Task<Guid?> ParentStationAsync(
        EntityEntry<TenantAwareEntity> entry,
        Dictionary<(Type, Guid), Guid?> lookups,
        Func<IQueryable<Guid?>, Task<Guid?>> first)
    {
        foreach (var (property, parent) in StationParents)
        {
            if (entry.Metadata.FindProperty(property) == null
                || entry.Property(property).CurrentValue is not Guid parentId
                || parentId == Guid.Empty)
                continue;

            if (!lookups.TryGetValue((parent, parentId), out var stationId))
            {
                // A parent saved in the same call is not in the database yet.
                stationId = ChangeTracker.Entries<TenantAwareEntity>()
                        .FirstOrDefault(e => e.Entity.GetType() == parent && e.Entity.Id == parentId)?.Entity.StationId
                    ?? await first(StationOf(parent, parentId));
                lookups[(parent, parentId)] = stationId;
            }

            if (stationId.HasValue && stationId != Guid.Empty)
                return stationId;
        }

        return null;
    }

    // IgnoreQueryFilters: the parent is known by its id and may sit outside the caller's scope.
    private IQueryable<Guid?> StationOf(Type parent, Guid id)
    {
        if (parent == typeof(WeighingTransaction))
            return WeighingTransactions.IgnoreQueryFilters().Where(w => w.Id == id).Select(w => w.StationId);
        if (parent == typeof(CaseRegister))
            return CaseRegisters.IgnoreQueryFilters().Where(c => c.Id == id)
                .Select(c => c.StationId ?? WeighingTransactions.IgnoreQueryFilters()
                    .Where(w => w.Id == c.WeighingId).Select(w => w.StationId).FirstOrDefault());
        if (parent == typeof(ProsecutionCase))
            return ProsecutionCases.IgnoreQueryFilters().Where(p => p.Id == id)
                .Select(p => p.StationId ?? WeighingTransactions.IgnoreQueryFilters()
                    .Where(w => w.Id == p.WeighingId).Select(w => w.StationId).FirstOrDefault());
        return Invoices.IgnoreQueryFilters().Where(i => i.Id == id)
            .Select(i => i.StationId ?? WeighingTransactions.IgnoreQueryFilters()
                .Where(w => w.Id == i.WeighingId).Select(w => w.StationId).FirstOrDefault());
    }
}
