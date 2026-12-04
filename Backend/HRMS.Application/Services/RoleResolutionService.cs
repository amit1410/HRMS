using HRMS.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed class RoleResolutionService(IHrmsDbContext db) : IRoleResolutionService
{
    public async Task<IReadOnlyList<int>> GetEffectiveRoleIdsAsync(
        Guid tenantId,
        Guid userId,
        DateOnly businessDate,
        CancellationToken cancellationToken = default)
    {
        var assignments = db.UserRoles
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.UserId == userId &&
                        x.EffectiveFrom <= businessDate &&
                        (x.EffectiveTo == null || x.EffectiveTo >= businessDate));
        if (db.SupportsTenantRoles)
            assignments = assignments.Where(x => x.Role!.TenantId == null || x.Role.TenantId == tenantId);
        return await assignments
            .Select(x => x.RoleId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }
}
