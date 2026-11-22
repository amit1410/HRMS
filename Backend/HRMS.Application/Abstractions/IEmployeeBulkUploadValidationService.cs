using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Enums;

namespace HRMS.Application.Abstractions;

public interface IEmployeeBulkUploadValidationService
{
    const int MaximumFileBytes = 10 * 1024 * 1024;
    Task<Result<EmployeeBulkUploadPreviewDto>> ValidateAsync(Stream workbook, CancellationToken cancellationToken = default);
    Task<Result<EmployeeBulkUploadValidationResult>> ValidateForExecutionAsync(Stream workbook, CancellationToken cancellationToken = default);
    Task<Result<EmployeeBulkUploadPreviewDto>> ValidateAsync(Stream workbook, EmployeeImportMode mode, CancellationToken cancellationToken = default) =>
        mode == EmployeeImportMode.CreateOnly ? ValidateAsync(workbook, cancellationToken)
            : Task.FromResult(Result<EmployeeBulkUploadPreviewDto>.Invalid("importMode", "The import mode is disabled."));
    Task<Result<EmployeeBulkUploadValidationResult>> ValidateForExecutionAsync(Stream workbook, EmployeeImportMode mode, CancellationToken cancellationToken = default) =>
        mode == EmployeeImportMode.CreateOnly ? ValidateForExecutionAsync(workbook, cancellationToken)
            : Task.FromResult(Result<EmployeeBulkUploadValidationResult>.Invalid("importMode", "The import mode is disabled."));
    Task<Result<EmployeeBulkUploadValidationResult>> RevalidateUpsertAsync(Stream workbook,
        IReadOnlyDictionary<int, Guid> expectedTargets, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<EmployeeBulkUploadValidationResult>.Invalid("importMode", "The import mode is disabled."));
}
