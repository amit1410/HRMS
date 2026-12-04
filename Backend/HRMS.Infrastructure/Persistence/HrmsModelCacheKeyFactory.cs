using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace HRMS.Infrastructure.Persistence;

internal sealed class HrmsModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), ((HrmsDbContext)context).SupportsTenantRoles, designTime);
}
