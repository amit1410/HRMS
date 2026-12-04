namespace HRMS.Domain.Entities;

/// <summary>
/// Built-in roles are shared reference data. A custom role belongs to its creating tenant.
/// </summary>
public class Role
{
    public int Id { get; set; }
    public Guid? TenantId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    // Navigation
    public ICollection<UserRole> UserRoles { get; set; } = new List<UserRole>();
    public ICollection<RolePermission> RolePermissions { get; set; } = new List<RolePermission>();
}
