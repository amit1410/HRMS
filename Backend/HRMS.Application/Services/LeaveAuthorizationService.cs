using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;

namespace HRMS.Application.Services;

public sealed class LeaveAuthorizationService(
    IHrmsDbContext db,
    ITenantContext tenantContext,
    IEmployeeIdentityResolver identityResolver,
    IEmployeeAccessScopeService accessScope,
    IEmployeeManagerResolver managerResolver) : ILeaveAuthorizationService
{
    public async Task<Result<Expression<Func<Employee, bool>>>> BuildEmployeePredicateAsync(
        string permission,
        bool includeManager,
        bool includeRoleScope,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default,
        IQueryable<Guid>? managerCandidateEmployeeIds = null)
    {
        var context = await ResolveContextAsync(cancellationToken);
        if (!context.Succeeded || context.Value is null)
            return Result<Expression<Func<Employee, bool>>>.Failure(context.Status, context.Message, context.Errors);

        if (!await HasPermissionAsync(context.Value.TenantId, context.Value.UserId, permission, effectiveDate, cancellationToken))
            return Result<Expression<Func<Employee, bool>>>.Forbidden("The authenticated account lacks the required Leave permission.");

        var identity = includeManager ? await identityResolver.ResolveCurrentAsync(cancellationToken) : null;
        if (permission == Permissions.Leave.Approve && includeManager && identity?.Value is null)
            return Result<Expression<Func<Employee, bool>>>.Success(_ => false);

        var employee = Expression.Parameter(typeof(Employee), "employee");
        Expression? body = null;
        if (includeRoleScope)
            body = ReplaceParameter(await BuildRoleScopeAsync(permission, effectiveDate, cancellationToken), employee);

        if (identity?.Value is { } linked)
        {
            var candidate = Expression.Lambda<Func<Employee, bool>>(
                BuildCurrentManagerPredicate(employee, linked.EmployeeId, effectiveDate), employee);
            var candidates = db.Employees.AsNoTracking().Where(candidate);
            if (managerCandidateEmployeeIds is not null)
                candidates = candidates.Where(x => managerCandidateEmployeeIds.Contains(x.Id));

            var candidateIds = await candidates.Select(x => x.Id).ToListAsync(cancellationToken);
            var managedIds = new List<Guid>();
            foreach (var employeeId in candidateIds)
            {
                if (await IsCurrentManagerAsync(linked.EmployeeId, employeeId, effectiveDate, cancellationToken))
                    managedIds.Add(employeeId);
            }

            if (managedIds.Count > 0)
            {
                var ids = managedIds.ToArray();
                Expression<Func<Employee, bool>> managerPredicate = x => EF.Constant(ids).Contains(x.Id);
                var managerBody = ReplaceParameter(managerPredicate, employee);
                body = body is null ? managerBody : Expression.OrElse(body, managerBody);
            }

            if (permission == Permissions.Leave.Approve)
            {
                Expression<Func<Employee, bool>> otherEmployee = x => x.Id != linked.EmployeeId;
                if (body is not null)
                    body = Expression.AndAlso(body, ReplaceParameter(otherEmployee, employee));
            }
        }

        return Result<Expression<Func<Employee, bool>>>.Success(
            Expression.Lambda<Func<Employee, bool>>(body ?? Expression.Constant(false), employee));
    }

    public async Task<Result<bool>> CanAccessEmployeeAsync(
        Guid employeeId,
        string permission,
        bool includeSelf,
        bool includeManager,
        bool includeRoleScope,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveContextAsync(cancellationToken);
        if (!context.Succeeded || context.Value is null)
            return Result<bool>.Failure(context.Status, context.Message, context.Errors);

        if (!await HasPermissionAsync(context.Value.TenantId, context.Value.UserId, permission, effectiveDate, cancellationToken))
            return Result<bool>.Forbidden("The authenticated account lacks the required Leave permission.");

        RuntimeEmployeeIdentity? identity = null;
        if (includeSelf || includeManager)
        {
            var resolved = await identityResolver.ResolveCurrentAsync(cancellationToken);
            if (resolved.Succeeded)
                identity = resolved.Value;
        }

        if (includeSelf && identity is not null && employeeId == identity.EmployeeId)
            return Result<bool>.Success(true);

        if (permission == Permissions.Leave.Approve && includeManager && (identity is null || identity.EmployeeId == employeeId))
            return Result<bool>.Success(false);

        if (includeRoleScope)
        {
            var roleScopePredicate = await BuildRoleScopeAsync(permission, effectiveDate, cancellationToken);
            if (await db.Employees.AsNoTracking().Where(roleScopePredicate).AnyAsync(x => x.Id == employeeId, cancellationToken))
                return Result<bool>.Success(true);
        }

        return Result<bool>.Success(includeManager && identity is not null &&
            await IsCurrentManagerAsync(identity.EmployeeId, employeeId, effectiveDate, cancellationToken));
    }

    private Task<Expression<Func<Employee, bool>>> BuildRoleScopeAsync(
        string permission, DateOnly effectiveDate, CancellationToken cancellationToken) =>
        permission == Permissions.Leave.Approve
            ? accessScope.BuildLeaveApprovalRoleScopePredicateAsync(effectiveDate, cancellationToken)
            : accessScope.BuildRoleScopePredicateAsync(effectiveDate, cancellationToken);

    private async Task<bool> IsCurrentManagerAsync(
        Guid managerId, Guid employeeId, DateOnly effectiveDate, CancellationToken cancellationToken)
    {
        if (managerId == employeeId)
            return false;

        var manager = await managerResolver.ResolveAsync(employeeId, effectiveDate, cancellationToken);
        return manager.Succeeded && manager.Value?.Status == EmployeeManagerResolutionStatus.Resolved &&
               manager.Value.ManagerId == managerId;
    }

    private async Task<Result<AuthorizationContext>> ResolveContextAsync(CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantContext.UserId is not Guid userId)
            return Result<AuthorizationContext>.Unauthorized("An authenticated tenant and account are required.");

        var active = await db.Users.AsNoTracking().AnyAsync(
            x => x.TenantId == tenantId && x.Id == userId && x.IsActive, cancellationToken);
        return active
            ? Result<AuthorizationContext>.Success(new(tenantId, userId))
            : Result<AuthorizationContext>.Forbidden("The authenticated account is not active.");
    }

    private async Task<bool> HasPermissionAsync(
        Guid tenantId,
        Guid userId,
        string permission,
        DateOnly effectiveDate,
        CancellationToken cancellationToken) => await (
            from userRole in db.UserRoles.AsNoTracking()
            join rolePermission in db.RolePermissions.AsNoTracking() on userRole.RoleId equals rolePermission.RoleId
            join permissionRow in db.Permissions.AsNoTracking() on rolePermission.PermissionId equals permissionRow.Id
            where userRole.TenantId == tenantId && userRole.UserId == userId &&
                  userRole.EffectiveFrom <= effectiveDate &&
                  (userRole.EffectiveTo == null || userRole.EffectiveTo >= effectiveDate) &&
                  permissionRow.Name == permission
            select permissionRow.Id).AnyAsync(cancellationToken);

    private sealed record AuthorizationContext(Guid TenantId, Guid UserId);

    private static Expression BuildCurrentManagerPredicate(ParameterExpression employee, Guid managerId, DateOnly effectiveDate)
    {
        var history = Expression.Parameter(typeof(EmployeeEmploymentHistory), "history");
        var effective = Expression.AndAlso(
            Expression.Not(Expression.Property(history, nameof(EmployeeEmploymentHistory.IsSuperseded))),
            Expression.AndAlso(
                Expression.LessThanOrEqual(Expression.Property(history, nameof(EmployeeEmploymentHistory.EffectiveFrom)), Expression.Constant(effectiveDate)),
                Expression.OrElse(
                    Expression.Equal(Expression.Property(history, nameof(EmployeeEmploymentHistory.EffectiveTo)), Expression.Constant(null, typeof(DateOnly?))),
                    Expression.GreaterThanOrEqual(Expression.Property(history, nameof(EmployeeEmploymentHistory.EffectiveTo)), Expression.Convert(Expression.Constant(effectiveDate), typeof(DateOnly?))))));
        var manager = Expression.AndAlso(effective,
            Expression.Equal(Expression.Property(history, nameof(EmployeeEmploymentHistory.ManagerId)), Expression.Constant(managerId, typeof(Guid?))));
        return Expression.Call(
            typeof(Enumerable), nameof(Enumerable.Any), [typeof(EmployeeEmploymentHistory)],
            Expression.Property(employee, nameof(Employee.EmploymentHistory)),
            Expression.Lambda<Func<EmployeeEmploymentHistory, bool>>(manager, history));
    }

    private static Expression ReplaceParameter(Expression<Func<Employee, bool>> predicate, ParameterExpression parameter)
    {
        return new ParameterReplaceVisitor(predicate.Parameters[0], parameter).Visit(predicate.Body)!;
    }

    private sealed class ParameterReplaceVisitor(ParameterExpression source, ParameterExpression target) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == source ? target : base.VisitParameter(node);
    }
}
