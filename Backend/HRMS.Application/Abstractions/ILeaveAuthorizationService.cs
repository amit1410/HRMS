using HRMS.Application.Common;
using HRMS.Domain.Entities;
using System.Linq.Expressions;

namespace HRMS.Application.Abstractions;

/// <summary>Combines Leave permissions with self, manager, and existing employment-scope access paths.</summary>
public interface ILeaveAuthorizationService
{
    Task<Result<Expression<Func<Employee, bool>>>> BuildEmployeePredicateAsync(
        string permission,
        bool includeManager,
        bool includeRoleScope,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default,
        IQueryable<Guid>? managerCandidateEmployeeIds = null);

    Task<Result<bool>> CanAccessEmployeeAsync(
        Guid employeeId,
        string permission,
        bool includeSelf,
        bool includeManager,
        bool includeRoleScope,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default);
}
