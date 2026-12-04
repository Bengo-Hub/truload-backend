using TruLoad.Backend.Models.Common;

namespace TruLoad.Backend.Models.Prosecution;

/// <summary>
/// A person's saved signature, reused to prefill the next document they sign (for example an
/// out-of-court settlement). One per person: a driver, a vehicle owner or a system user (officer).
///
/// The image lives in private blob storage, never under the public media path. Deleting a saved
/// signature is a hard delete of the row and the image; documents already signed keep their own
/// copy (see <see cref="CaseSettlement"/>), so they are not affected.
/// </summary>
public class PersonSignature : TenantAwareEntity
{
    /// <summary>driver, vehicle_owner or user (see <see cref="SignatureOwnerTypes"/>).</summary>
    public string OwnerType { get; set; } = SignatureOwnerTypes.Driver;

    /// <summary>Id of the driver, vehicle owner or user.</summary>
    public Guid OwnerId { get; set; }

    /// <summary>Path of the PNG in private blob storage.</summary>
    public string BlobPath { get; set; } = string.Empty;

    /// <summary>SHA-256 of the stored image.</summary>
    public string Sha256 { get; set; } = string.Empty;

    public string MimeType { get; set; } = "image/png";

    /// <summary>User who captured or last replaced the signature.</summary>
    public Guid? CapturedByUserId { get; set; }
}

public static class SignatureOwnerTypes
{
    public const string Driver = "driver";
    public const string VehicleOwner = "vehicle_owner";
    public const string User = "user";

    public static bool IsValid(string? value) => value is Driver or VehicleOwner or User;
}
