using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.Models.Prosecution;

namespace TruLoad.Backend.Data.Configurations.Prosecution;

/// <summary>
/// Prosecution Module DbContext Configuration
/// Contains configurations for prosecution cases with automated charge computation
/// </summary>
public static class ProsecutionModuleDbContextConfiguration
{
    /// <summary>
    /// Applies prosecution module configurations to the model builder
    /// </summary>
    public static ModelBuilder ApplyProsecutionConfigurations(this ModelBuilder modelBuilder)
    {
        // ===== ProsecutionCase Entity Configuration =====
        modelBuilder.Entity<ProsecutionCase>(entity =>
        {
            entity.ToTable("prosecution_cases");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .HasDefaultValueSql("gen_random_uuid()");

            entity.Property(e => e.CaseRegisterId)
                .HasColumnName("case_register_id")
                .IsRequired();

            entity.Property(e => e.WeighingId)
                .HasColumnName("weighing_id");

            entity.Property(e => e.ProsecutionOfficerId)
                .HasColumnName("prosecution_officer_id")
                .IsRequired();

            entity.Property(e => e.ActId)
                .HasColumnName("act_id")
                .IsRequired();

            entity.Property(e => e.GvwOverloadKg)
                .HasColumnName("gvw_overload_kg");

            entity.Property(e => e.GvwFeeUsd)
                .HasColumnName("gvw_fee_usd")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.GvwFeeKes)
                .HasColumnName("gvw_fee_kes")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.MaxAxleOverloadKg)
                .HasColumnName("max_axle_overload_kg");

            entity.Property(e => e.MaxAxleFeeUsd)
                .HasColumnName("max_axle_fee_usd")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.MaxAxleFeeKes)
                .HasColumnName("max_axle_fee_kes")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.BestChargeBasis)
                .HasColumnName("best_charge_basis")
                .HasMaxLength(10)
                .HasDefaultValue("gvw");

            entity.Property(e => e.PenaltyMultiplier)
                .HasColumnName("penalty_multiplier")
                .HasColumnType("decimal(5,2)")
                .HasDefaultValue(1.0m);

            entity.Property(e => e.OffenseCount)
                .HasColumnName("offense_count")
                .HasDefaultValue(0);

            entity.Property(e => e.DemeritPoints)
                .HasColumnName("demerit_points")
                .HasDefaultValue(0);

            entity.Property(e => e.TotalFeeUsd)
                .HasColumnName("total_fee_usd")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.TotalFeeKes)
                .HasColumnName("total_fee_kes")
                .HasColumnType("decimal(18,2)");

            entity.Property(e => e.ForexRate)
                .HasColumnName("forex_rate")
                .HasColumnType("decimal(10,4)");

            entity.Property(e => e.CertificateNo)
                .HasColumnName("certificate_no")
                .HasMaxLength(50);

            entity.Property(e => e.CaseNotes)
                .HasColumnName("case_notes")
                .HasColumnType("text");

            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasMaxLength(20)
                .HasDefaultValue("pending");

            entity.Property(e => e.IsActive)
                .HasColumnName("is_active")
                .HasDefaultValue(true);

            entity.Property(e => e.CreatedAt)
                .HasColumnName("created_at")
                .HasDefaultValueSql("NOW()");

            entity.Property(e => e.UpdatedAt)
                .HasColumnName("updated_at")
                .HasDefaultValueSql("NOW()");

            entity.Property(e => e.OrganizationId)
                .HasColumnName("organization_id");

            entity.Property(e => e.StationId)
                .HasColumnName("station_id");

            entity.Property(e => e.DeletedAt)
                .HasColumnName("deleted_at");

            // Relationships
            entity.HasOne(e => e.CaseRegister)
                .WithMany()
                .HasForeignKey(e => e.CaseRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Weighing)
                .WithMany()
                .HasForeignKey(e => new { e.WeighingId, e.OrganizationId })
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ProsecutionOfficer)
                .WithMany()
                .HasForeignKey(e => e.ProsecutionOfficerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Act)
                .WithMany()
                .HasForeignKey(e => e.ActId)
                .OnDelete(DeleteBehavior.Restrict);

            // Indexes
            entity.HasIndex(e => e.CaseRegisterId)
                .IsUnique() // One-to-one with CaseRegister
                .HasDatabaseName("idx_prosecution_cases_case_register_id");

            entity.HasIndex(e => e.WeighingId)
                .HasDatabaseName("idx_prosecution_cases_weighing_id");

            entity.HasIndex(e => e.ProsecutionOfficerId)
                .HasDatabaseName("idx_prosecution_cases_officer_id");

            entity.HasIndex(e => e.CertificateNo)
                .IsUnique()
                .HasDatabaseName("idx_prosecution_cases_certificate_no");

            entity.HasIndex(e => e.Status)
                .HasDatabaseName("idx_prosecution_cases_status");

            entity.HasIndex(e => e.CreatedAt)
                .HasDatabaseName("idx_prosecution_cases_created_at");

            // CaseNotesEmbedding: always mapped with HNSW index
            entity.Property(e => e.CaseNotesEmbedding).HasColumnType("vector(384)");
            entity.HasIndex(e => e.CaseNotesEmbedding)
                .HasMethod("hnsw")
                .HasOperators("vector_cosine_ops");

            // CHECK constraints
            entity.HasCheckConstraint("chk_prosecution_case_basis",
                "best_charge_basis IN ('gvw', 'axle')");

            entity.HasCheckConstraint("chk_prosecution_case_status",
                "status IN ('pending', 'invoiced', 'paid', 'court')");

            entity.HasCheckConstraint("chk_prosecution_penalty_multiplier",
                "penalty_multiplier >= 1.0 AND penalty_multiplier <= 10.0");
        });

        // ===== CaseSettlement: out-of-court settlement per defendant =====
        modelBuilder.Entity<CaseSettlement>(entity =>
        {
            entity.ToTable("case_settlements");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.CaseRegisterId).HasColumnName("case_register_id").IsRequired();
            entity.Property(e => e.ProsecutionCaseId).HasColumnName("prosecution_case_id");
            entity.Property(e => e.CasePartyId).HasColumnName("case_party_id");
            entity.Property(e => e.PartyRole).HasColumnName("party_role").HasMaxLength(20).IsRequired();
            entity.Property(e => e.PartyDriverId).HasColumnName("party_driver_id");
            entity.Property(e => e.PartyVehicleOwnerId).HasColumnName("party_vehicle_owner_id");
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
            entity.Property(e => e.Method).HasColumnName("method").HasMaxLength(20).IsRequired();
            entity.Property(e => e.DocumentNumber).HasColumnName("document_number").HasMaxLength(100);
            entity.Property(e => e.FormSnapshotJson).HasColumnName("form_snapshot").HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.AcknowledgedPayment).HasColumnName("acknowledged_payment");
            entity.Property(e => e.AcknowledgedEducation).HasColumnName("acknowledged_education");
            entity.Property(e => e.PartySignatureBlobPath).HasColumnName("party_signature_path").HasMaxLength(500);
            entity.Property(e => e.PartySignedAt).HasColumnName("party_signed_at");
            entity.Property(e => e.OfficerUserId).HasColumnName("officer_user_id");
            entity.Property(e => e.OfficerName).HasColumnName("officer_name").HasMaxLength(200);
            entity.Property(e => e.OfficerSignatureBlobPath).HasColumnName("officer_signature_path").HasMaxLength(500);
            entity.Property(e => e.ConfirmedAt).HasColumnName("confirmed_at");
            entity.Property(e => e.ScannedDocumentId).HasColumnName("scanned_document_id");
            entity.Property(e => e.VoidReason).HasColumnName("void_reason").HasMaxLength(500);
            entity.Property(e => e.VoidedAt).HasColumnName("voided_at");
            entity.Property(e => e.VoidedByUserId).HasColumnName("voided_by_user_id");
            entity.Property(e => e.OrganizationId).HasColumnName("organization_id");
            entity.Property(e => e.StationId).HasColumnName("station_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.IsActive).HasColumnName("is_active");

            entity.HasOne(e => e.CaseRegister).WithMany().HasForeignKey(e => e.CaseRegisterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ProsecutionCase).WithMany().HasForeignKey(e => e.ProsecutionCaseId).OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => e.CaseRegisterId).HasDatabaseName("ix_case_settlements_case");
            // One live settlement per party on a case; voided ones stay for the audit trail.
            entity.HasIndex(e => new { e.CaseRegisterId, e.PartyRole })
                .IsUnique()
                .HasDatabaseName("uq_case_settlements_live_per_party")
                .HasFilter("status <> 'void' AND deleted_at IS NULL");

            entity.HasCheckConstraint("chk_case_settlement_status",
                "status IN ('draft', 'party_signed', 'confirmed', 'void')");
            entity.HasCheckConstraint("chk_case_settlement_role", "party_role IN ('driver', 'owner')");
            entity.HasCheckConstraint("chk_case_settlement_method", "method IN ('digital', 'scanned')");
        });

        // ===== PersonSignature: one saved signature per person =====
        modelBuilder.Entity<PersonSignature>(entity =>
        {
            entity.ToTable("person_signatures");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.OwnerType).HasColumnName("owner_type").HasMaxLength(20).IsRequired();
            entity.Property(e => e.OwnerId).HasColumnName("owner_id").IsRequired();
            entity.Property(e => e.BlobPath).HasColumnName("blob_path").HasMaxLength(500).IsRequired();
            entity.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64).IsRequired();
            entity.Property(e => e.MimeType).HasColumnName("mime_type").HasMaxLength(50).IsRequired();
            entity.Property(e => e.CapturedByUserId).HasColumnName("captured_by_user_id");
            entity.Property(e => e.OrganizationId).HasColumnName("organization_id");
            entity.Property(e => e.StationId).HasColumnName("station_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.IsActive).HasColumnName("is_active");

            entity.HasIndex(e => new { e.OwnerType, e.OwnerId })
                .IsUnique()
                .HasDatabaseName("uq_person_signatures_owner");
            entity.HasCheckConstraint("chk_person_signature_owner_type",
                "owner_type IN ('driver', 'vehicle_owner', 'user')");
        });

        return modelBuilder;
    }
}
