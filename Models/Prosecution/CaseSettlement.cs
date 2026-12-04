using TruLoad.Backend.Models.CaseManagement;
using TruLoad.Backend.Models.Common;

namespace TruLoad.Backend.Models.Prosecution;

/// <summary>
/// Out-of-court settlement acknowledgement for one defendant (driver or vehicle owner) on a case:
/// the party admits the Traffic Act offence, agrees to pay the prescribed fine at the station and
/// pledges to take part in road safety education, and the enforcement officer confirms it. It is
/// KURA's "Out of court settlement, Driver / Owner" form, signed on screen or uploaded as a signed
/// paper copy.
///
/// The form data is kept as a snapshot (<see cref="FormSnapshotJson"/>) because the document must
/// show what was signed even if the driver, vehicle or weighing record is edited later. The
/// signature images are copies made at signing time for the same reason.
/// </summary>
public class CaseSettlement : TenantAwareEntity
{
    public Guid CaseRegisterId { get; set; }
    public Guid? ProsecutionCaseId { get; set; }
    public Guid? CasePartyId { get; set; }

    /// <summary>driver or owner (see <see cref="SettlementPartyRoles"/>).</summary>
    public string PartyRole { get; set; } = SettlementPartyRoles.Driver;

    /// <summary>Driver or vehicle owner the party is, when known; used to find their saved signature.</summary>
    public Guid? PartyDriverId { get; set; }
    public Guid? PartyVehicleOwnerId { get; set; }

    /// <summary>draft, party_signed, confirmed or void (see <see cref="SettlementStatuses"/>).</summary>
    public string Status { get; set; } = SettlementStatuses.Draft;

    /// <summary>digital (signed on screen) or scanned (signed paper copy uploaded).</summary>
    public string Method { get; set; } = SettlementMethods.Digital;

    /// <summary>Number from the tenant's document numbering (type out_of_court_settlement).</summary>
    public string? DocumentNumber { get; set; }

    /// <summary>Everything the form shows, as signed (jsonb).</summary>
    public string FormSnapshotJson { get; set; } = "{}";

    public bool AcknowledgedPayment { get; set; }
    public bool AcknowledgedEducation { get; set; }

    public string? PartySignatureBlobPath { get; set; }
    public DateTime? PartySignedAt { get; set; }

    public Guid? OfficerUserId { get; set; }
    public string? OfficerName { get; set; }
    public string? OfficerSignatureBlobPath { get; set; }
    public DateTime? ConfirmedAt { get; set; }

    /// <summary>Signed paper copy, when uploaded (Models.Infrastructure.Document).</summary>
    public Guid? ScannedDocumentId { get; set; }

    public string? VoidReason { get; set; }
    public DateTime? VoidedAt { get; set; }
    public Guid? VoidedByUserId { get; set; }

    public CaseRegister? CaseRegister { get; set; }
    public ProsecutionCase? ProsecutionCase { get; set; }
}

public static class SettlementPartyRoles
{
    public const string Driver = "driver";
    public const string Owner = "owner";
    public static bool IsValid(string? value) => value is Driver or Owner;
}

public static class SettlementStatuses
{
    public const string Draft = "draft";
    public const string PartySigned = "party_signed";
    public const string Confirmed = "confirmed";
    public const string Void = "void";
}

public static class SettlementMethods
{
    public const string Digital = "digital";
    public const string Scanned = "scanned";
}
