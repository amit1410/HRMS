using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;

namespace HRMS.Application.Abstractions;

public interface IEmployeeSupervisorService
{
    Task<Result<EmployeeSupervisorDto>> GetAsync(Guid employeeId, CancellationToken cancellationToken = default);
    Task<Result<EmployeeSupervisorDto>> UpsertAsync(Guid employeeId, EmployeeSupervisorRequest request, CancellationToken cancellationToken = default);
    Task<Result<EmployeeSupervisorDto>> UpsertAdditionalAsync(Guid employeeId, EmployeeSupervisorRequest request, CancellationToken cancellationToken = default);
    Task<Result<PagedResult<SupervisorOptionDto>>> GetSupervisorOptionsAsync(Guid employeeId, string supervisorType, PagedQuery query, CancellationToken cancellationToken = default);
}
