using HRMS.Application.Abstractions;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed class LeaveWorkflowRoleResolver(
    IHrmsDbContext db, IEffectiveEmploymentResolver employment, IEmployeeManagerResolver managers, TimeProvider clock)
{
    public async Task<IReadOnlyList<LeaveWorkflowRoleDto>> CatalogAsync(Guid tenantId, CancellationToken ct)
    {
        var date = Today;
        var roles = await db.Roles.AsNoTracking().Where(x => x.TenantId == null || x.TenantId == tenantId)
            .OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync(ct);
        var assignments = await ActiveAssignments(tenantId, date)
            .Select(x => new { x.RoleId, x.UserId, Name = x.User!.FirstName + " " + x.User.LastName })
            .ToListAsync(ct);
        var grantedUsers = (await ApprovalAssignments(tenantId, date).Select(x => x.UserId).Distinct().ToListAsync(ct)).ToHashSet();
        var byRole = assignments.Where(x => grantedUsers.Contains(x.UserId)).ToLookup(x => x.RoleId);
        return roles.Select(role => new LeaveWorkflowRoleDto(role.Id, role.Name,
            byRole[role.Id].OrderBy(x => x.Name).ThenBy(x => x.UserId).DistinctBy(x => x.UserId)
                .Select(x => new LeaveWorkflowCandidate(x.UserId, x.Name)).ToArray())).ToArray();
    }

    internal async Task<IReadOnlyList<WorkflowCandidate>> ResolveAsync(LeaveRequest request, int roleId, CancellationToken ct)
    {
        var date = Today;
        var effective = await employment.ResolveAsync(request.TenantId, request.EmployeeId, date, ct);
        if (effective.Employment is null) return [];

        var selected = await ActiveAssignments(request.TenantId, date).Where(x => x.RoleId == roleId)
            .Include(x => x.Scopes).Include(x => x.Role).Include(x => x.User).ToListAsync(ct);
        var scoped = selected.Where(x => ConfirmationHrbpResolver.ScopesCover(x.Scopes, effective.Employment)).ToList();
        if (scoped.Count == 0) return [];

        var userIds = scoped.Select(x => x.UserId).Distinct().ToArray();
        var grants = await ApprovalAssignments(request.TenantId, date).Where(x => EF.Constant(userIds).Contains(x.UserId))
            .Include(x => x.Scopes).Include(x => x.Role).ToListAsync(ct);
        var links = await db.AccountEmployeeCurrentLinks.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && EF.Constant(userIds).Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => x.EmployeeId, ct);

        Guid? directManager = null;
        if (scoped.Any(x => x.Role!.Name == RoleNames.Manager) || grants.Any(x => x.Role!.Name == RoleNames.Manager))
        {
            var relationship = await managers.ResolveAsync(request.EmployeeId, date, ct);
            if (relationship.Value?.Status == EmployeeManagerResolutionStatus.Resolved)
                directManager = relationship.Value.ManagerId;
        }

        var authorized = grants.Where(Covers).Select(x => x.UserId).ToHashSet();
        return scoped.Where(Covers).Where(x => authorized.Contains(x.UserId) && links.GetValueOrDefault(x.UserId) != request.EmployeeId)
            .DistinctBy(x => x.UserId).Select(x => new WorkflowCandidate(x.UserId,
                links.TryGetValue(x.UserId, out var employeeId) ? employeeId : null,
                x.User!.FirstName + " " + x.User.LastName)).ToArray();

        bool Covers(UserRole assignment) =>
            ConfirmationHrbpResolver.ScopesCover(assignment.Scopes, effective.Employment) &&
            (assignment.Role!.Name != RoleNames.Manager ||
                directManager.HasValue && links.GetValueOrDefault(assignment.UserId) == directManager.Value);
    }

    private IQueryable<UserRole> ActiveAssignments(Guid tenantId, DateOnly date) =>
        db.UserRoles.AsNoTracking().Where(x => x.TenantId == tenantId && x.User!.IsActive &&
            (x.Role!.TenantId == null || x.Role.TenantId == tenantId) &&
            x.EffectiveFrom <= date && (x.EffectiveTo == null || x.EffectiveTo >= date) &&
            !x.Events.Any(e => e.EventType == UserRoleAssignmentEventType.Revoked && e.EffectiveTo <= date));

    private IQueryable<UserRole> ApprovalAssignments(Guid tenantId, DateOnly date) =>
        ActiveAssignments(tenantId, date)
            .Where(x => x.Role!.RolePermissions.Any(grant => grant.Permission!.Name == Permissions.Leave.Approve));

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}

internal sealed record WorkflowCandidate(Guid UserId, Guid? EmployeeId, string Name);
