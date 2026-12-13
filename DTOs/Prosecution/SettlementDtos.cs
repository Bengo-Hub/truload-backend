namespace TruLoad.Backend.DTOs.Prosecution;

/// <summary>Personal details on the settlement form; written back to the driver or owner when they were missing.</summary>
public class SettlementFormDto
{
    public string FirstName { get; set; } = string.Empty;
    public string Surname { get; set; } = string.Empty;
    public string IdNumber { get; set; } = string.Empty;
    public string? Gender { get; set; }
    public string? Nationality { get; set; }
    public string? Address { get; set; }
    public string? TransporterName { get; set; }
}

public class SettlementPrefillPartyDto
{
    public string PartyRole { get; set; } = "driver";
    /// <summary>driver or vehicle_owner: where this person's saved signature lives.</summary>
    public string OwnerType { get; set; } = "driver";
    public Guid? OwnerId { get; set; }
    public SettlementFormDto Form { get; set; } = new();
    public bool HasSavedSignature { get; set; }
    /// <summary>Owner party only: the driver's settlement already covers the owner (driver is the owner).</summary>
    public bool CoveredByDriver { get; set; }
    public Guid? ExistingSettlementId { get; set; }
    public string? ExistingStatus { get; set; }
}

public class SettlementPrefillDto
{
    public Guid CaseId { get; set; }
    public string TicketNumber { get; set; } = string.Empty;
    public string VehicleRegNo { get; set; } = string.Empty;
    public string? VehicleMake { get; set; }
    public int AxleCount { get; set; }
    public int GvwKg { get; set; }
    public int LegalLimitKg { get; set; }
    public int ToleranceKg { get; set; }
    public int OverloadKg { get; set; }
    public int ConvictionNumber { get; set; } = 1;
    public decimal PerPartyFeeKes { get; set; }
    public string OffenceTextDriver { get; set; } = string.Empty;
    public string OffenceTextOwner { get; set; } = string.Empty;
    public bool RequiredBeforeInvoice { get; set; }
    public bool OfficerHasSavedSignature { get; set; }
    public List<SettlementPrefillPartyDto> Parties { get; set; } = [];
}

public class CreateSettlementRequest
{
    public string PartyRole { get; set; } = "driver";
    public SettlementFormDto Form { get; set; } = new();
    /// <summary>Driver only: the driver is also the vehicle owner, so one settlement covers both offences.</summary>
    public bool DriverIsOwner { get; set; }
}

public class SignSettlementRequest
{
    public string? SignatureDataUrl { get; set; }
    public bool UseSavedSignature { get; set; }
    public bool SaveToProfile { get; set; } = true;
    public bool AcknowledgedPayment { get; set; }
    public bool AcknowledgedEducation { get; set; }
}

public class ConfirmSettlementRequest
{
    public string? SignatureDataUrl { get; set; }
    public bool UseSavedSignature { get; set; }
    public bool SaveToProfile { get; set; } = true;
}

public class VoidSettlementRequest
{
    public string Reason { get; set; } = string.Empty;
}

public class SaveSignatureRequest
{
    public string SignatureDataUrl { get; set; } = string.Empty;
}

public class SignatureMetaDto
{
    public bool Exists { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public class SettlementDto
{
    public Guid Id { get; set; }
    public Guid CaseRegisterId { get; set; }
    public Guid? ProsecutionCaseId { get; set; }
    public string PartyRole { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string? DocumentNumber { get; set; }
    public string PartyName { get; set; } = string.Empty;
    public DateTime? PartySignedAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public string? OfficerName { get; set; }
    public bool HasScannedCopy { get; set; }
    public string? VoidReason { get; set; }
    public bool DriverIsOwner { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Everything the settlement document shows, frozen when the settlement is created.</summary>
public class SettlementSnapshot
{
    public string PartyRole { get; set; } = "driver";
    /// <summary>The driver signed as the owner too; the document carries both offences.</summary>
    public bool DriverIsOwner { get; set; }
    /// <summary>Owner offence wording, used when <see cref="DriverIsOwner"/> is true.</summary>
    public string? OwnerOffenceText { get; set; }
    public SettlementFormDto Form { get; set; } = new();
    public string CaseNo { get; set; } = string.Empty;
    public string TicketNumber { get; set; } = string.Empty;
    public string VehicleRegNo { get; set; } = string.Empty;
    public string? VehicleMake { get; set; }
    public int AxleCount { get; set; }
    public int GvwKg { get; set; }
    public int LegalLimitKg { get; set; }
    public int ToleranceKg { get; set; }
    public int OverloadKg { get; set; }
    public int ConvictionNumber { get; set; } = 1;
    public decimal PerPartyFeeKes { get; set; }
    public string OffenceText { get; set; } = string.Empty;
    public string? StationName { get; set; }
    public DateTime WeighedAt { get; set; }
}
