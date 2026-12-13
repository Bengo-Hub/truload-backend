namespace TruLoad.Backend.Models.Identity;

/// <summary>
/// An extra station a user can work at, besides their primary station (ApplicationUser.StationId).
/// The user switches between their stations in the app (sent as X-Station-ID) without changing
/// accounts. HQ users, Superuser and System Admin can work at any station of their organisation
/// and need no rows here.
/// </summary>
public class UserStation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid StationId { get; set; }
    public Guid? OrganizationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public Guid? AssignedByUserId { get; set; }
}
