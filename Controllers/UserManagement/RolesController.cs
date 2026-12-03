using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Authorization.Attributes;
using TruLoad.Backend.DTOs.User;
using TruLoad.Backend.Models.Identity;
using TruLoad.Backend.Services.Background;
using TruLoad.Backend.Services.Interfaces;

namespace TruLoad.Controllers;

[ApiController]
[Route("api/v1/user-management/roles")]
[Authorize]
public class RolesController : ControllerBase
{
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<RolesController> _logger;
    private readonly IPermissionService _permissionService;
    private readonly IRoleSyncTrigger _roleSync;

    public RolesController(
        RoleManager<ApplicationRole> roleManager,
        UserManager<ApplicationUser> userManager,
        ILogger<RolesController> logger,
        IPermissionService permissionService,
        IRoleSyncTrigger roleSync)
    {
        _roleManager = roleManager;
        _userManager = userManager;
        _logger = logger;
        _permissionService = permissionService;
        _roleSync = roleSync;
    }

    /// <summary>
    /// Read-only clean-up report: active roles nobody holds that RoleSeeder did not create. System
    /// roles are left out. Nothing is deleted; a role is removed with DELETE {id} after review.
    /// </summary>
    [HttpGet("unused")]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(typeof(IEnumerable<RoleDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<RoleDto>>> GetUnused()
    {
        var roles = await _roleManager.Roles.Where(r => !r.IsSystemRole && r.DeletedAt == null).ToListAsync();
        var unused = new List<ApplicationRole>();
        foreach (var role in roles.Where(r => r.Name != null && !SsoRoleCatalogue.SeededRoleCodes.Contains(r.Code)).OrderBy(r => r.Name))
        {
            if ((await _userManager.GetUsersInRoleAsync(role.Name!)).Count == 0)
                unused.Add(role);
        }
        return Ok(unused.Select(MapToDto));
    }

    [HttpGet("{id:guid}")]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(typeof(RoleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RoleDto>> GetById(Guid id)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }
        if (!User.IsInRole("Superuser") && role.IsSystemRole)
            return NotFound(new { message = "Role not found" });

        return Ok(MapToDto(role));
    }

    [HttpGet]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(typeof(IEnumerable<RoleDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<RoleDto>>> GetAll(
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? useCase = null)
    {
        var query = _roleManager.Roles.AsQueryable();

        if (!User.IsInRole("Superuser"))
            query = query.Where(r => !r.IsSystemRole);
        
        if (!includeInactive)
        {
            query = query.Where(r => r.IsActive);
        }

        if (!string.IsNullOrWhiteSpace(useCase))
        {
            var uc = useCase.Trim().ToLower();
            query = query.Where(r => r.UseCase.ToLower() == "shared" || r.UseCase.ToLower() == uc);
        }
        
        var roles = await query.OrderBy(r => r.Name).ToListAsync();
        return Ok(roles.Select(MapToDto));
    }

    [HttpPost]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(typeof(RoleDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RoleDto>> Create([FromBody] CreateRoleRequest request)
    {
        // Check if name already exists
        var existing = await _roleManager.FindByNameAsync(request.Name);
        if (existing != null)
        {
            return BadRequest(new { message = "Role name already exists" });
        }

        var role = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            NormalizedName = request.Name.ToUpperInvariant(),
            Code = request.Code ?? request.Name.ToLowerInvariant().Replace(" ", "_"),
            Description = request.Description,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var result = await _roleManager.CreateAsync(role);
        if (!result.Succeeded)
        {
            return BadRequest(new { errors = result.Errors });
        }

        _logger.LogInformation("Role created: {RoleId}, Name: {Name}", role.Id, role.Name);
        _roleSync.Trigger();
        return CreatedAtAction(nameof(GetById), new { id = role.Id }, MapToDto(role));
    }

    [HttpPut("{id:guid}")]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(typeof(RoleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RoleDto>> Update(Guid id, [FromBody] UpdateRoleRequest request)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        // Check if new name conflicts
        if (!string.IsNullOrWhiteSpace(request.Name) && request.Name != role.Name)
        {
            var existing = await _roleManager.FindByNameAsync(request.Name);
            if (existing != null && existing.Id != role.Id)
            {
                return BadRequest(new { message = "Role name already exists" });
            }
            
            role.Name = request.Name;
            role.NormalizedName = request.Name.ToUpperInvariant();
        }

        if (!string.IsNullOrWhiteSpace(request.Code))
        {
            role.Code = request.Code;
        }

        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            role.Description = request.Description;
        }

        if (request.IsActive.HasValue)
        {
            role.IsActive = request.IsActive.Value;
        }

        role.UpdatedAt = DateTime.UtcNow;

        var result = await _roleManager.UpdateAsync(role);
        if (!result.Succeeded)
        {
            return BadRequest(new { errors = result.Errors });
        }

        _logger.LogInformation("Role updated: {RoleId}", role.Id);
        _roleSync.Trigger();
        return Ok(MapToDto(role));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission("system.manage_roles")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        var result = await _roleManager.DeleteAsync(role);
        if (!result.Succeeded)
        {
            return BadRequest(new { errors = result.Errors });
        }

        _logger.LogInformation("Role deleted: {RoleId}", id);
        _roleSync.Trigger();
        return NoContent();
    }

    [HttpGet("{id:guid}/permissions")]
    [HasPermission("user.manage_permissions")]
    [ProducesResponseType(typeof(RolePermissionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RolePermissionsDto>> GetRolePermissions(Guid id)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        var permissions = await _permissionService.GetPermissionsForRoleAsync(id);
        return Ok(new RolePermissionsDto
        {
            RoleId = id,
            RoleName = role.Name!,
            Permissions = permissions.Select(p => new PermissionDto
            {
                Id = p.Id,
                Code = p.Code,
                Name = p.Name,
                Category = p.Category,
                IsActive = p.IsActive
            }).ToList()
        });
    }

    [HttpPost("{id:guid}/permissions")]
    [HasPermission("user.manage_permissions")]
    [ProducesResponseType(typeof(RolePermissionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RolePermissionsDto>> AssignPermissionsToRole(Guid id, [FromBody] AssignPermissionsRequest request)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        // Replace (set) semantics: the request carries the COMPLETE desired permission set for
        // the role. We diff against current state so this single call both ADDS newly-checked and
        // REMOVES unchecked permissions. An empty list is valid — it clears all permissions.
        var desiredIds = (request.PermissionIds ?? new List<Guid>()).Distinct().ToList();

        if (!User.IsInRole("Superuser"))
        {
            var allPerms = await _permissionService.GetAllPermissionsAsync();
            var systemSensitiveIds = allPerms.Where(p => p.IsSystemSensitive).Select(p => p.Id).ToHashSet();

            // Non-superusers may not ADD a system-sensitive permission the role doesn't already have.
            var currentIds = (await _permissionService.GetPermissionsForRoleAsync(id)).Select(p => p.Id).ToHashSet();
            var attemptedToAdd = desiredIds.Where(pid => systemSensitiveIds.Contains(pid) && !currentIds.Contains(pid)).ToList();
            if (attemptedToAdd.Any())
                return BadRequest(new { message = "You cannot assign system-sensitive permissions." });

            // Preserve any system-sensitive permissions the role already has so a non-superuser's
            // save (whose UI may hide those rows) can't silently strip them under replace semantics.
            foreach (var keepId in currentIds.Where(systemSensitiveIds.Contains))
                if (!desiredIds.Contains(keepId)) desiredIds.Add(keepId);
        }

        try
        {
            await _permissionService.SetRolePermissionsAsync(id, desiredIds);
            _logger.LogInformation("Permissions set for role {RoleId}: {PermissionIds}", id, string.Join(", ", desiredIds));
            _roleSync.Trigger();

            // Return updated permissions
            var permissions = await _permissionService.GetPermissionsForRoleAsync(id);
            return Ok(new RolePermissionsDto
            {
                RoleId = id,
                RoleName = role.Name!,
                Permissions = permissions.Select(p => new PermissionDto
                {
                    Id = p.Id,
                    Code = p.Code,
                    Name = p.Name,
                    Category = p.Category,
                    IsActive = p.IsActive
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to assign permissions to role {RoleId}", id);
            return BadRequest(new { message = "Failed to assign permissions to role" });
        }
    }

    [HttpDelete("{id:guid}/permissions/{permissionId:guid}")]
    [HasPermission("user.manage_permissions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemovePermissionFromRole(Guid id, Guid permissionId)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        try
        {
            await _permissionService.RemovePermissionsFromRoleAsync(id, new[] { permissionId });
            _logger.LogInformation("Permission {PermissionId} removed from role {RoleId}", permissionId, id);
            _roleSync.Trigger();
            return NoContent();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove permission {PermissionId} from role {RoleId}", permissionId, id);
            return BadRequest(new { message = "Failed to remove permission from role" });
        }
    }

    [HttpGet("{id:guid}/users")]
    [HasPermission("user.manage_permissions")]
    [ProducesResponseType(typeof(RoleUsersDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RoleUsersDto>> GetRoleUsers(Guid id)
    {
        var role = await _roleManager.FindByIdAsync(id.ToString());
        if (role == null)
        {
            return NotFound(new { message = "Role not found" });
        }

        // Get users assigned to this role
        var usersInRole = await _userManager.GetUsersInRoleAsync(role.Name!);
        var userSummaries = usersInRole.Select(u => new UserSummaryDto
        {
            Id = u.Id,
            Email = u.Email!,
            FullName = u.FullName
        }).ToList();

        return Ok(new RoleUsersDto
        {
            RoleId = id,
            RoleName = role.Name!,
            Users = userSummaries
        });
    }

    private static RoleDto MapToDto(ApplicationRole role)
    {
        return new RoleDto
        {
            Id = role.Id,
            Name = role.Name!,
            Code = role.Code,
            Description = role.Description,
            IsActive = role.IsActive,
            IsSystemRole = role.IsSystemRole,
            CreatedAt = role.CreatedAt,
            UpdatedAt = role.UpdatedAt
        };
    }
}




