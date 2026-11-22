using HRMS.Application.Services;

namespace HRMS.Application.DTOs.Employees;

/// <summary>Application result shared by workbook preview and confirmed execution.</summary>
public sealed record EmployeeBulkUploadValidationResult(
    EmployeeBulkUploadPreviewDto Preview,
    IReadOnlyList<ValidatedEmployeeOnboardingRow> ValidatedRows,
    EmployeeBulkChildImportData? ChildData = null,
    IReadOnlyDictionary<int, EmployeeBulkUpdateRow>? UpdateRows = null)
{
    public int ExecutableRowCount => ValidatedRows.Count + (UpdateRows?.Count ?? 0);
}

/// <summary>Canonical onboarding request resolved from one validated workbook row.</summary>
public sealed record ValidatedEmployeeOnboardingRow(int ExcelRowNumber, EmployeeOnboardingRequest Request)
{
    public EmployeeBulkCreateSupplement? Supplement { get; init; }
}

public sealed record EmployeeBulkCreateSupplement(bool RequiresEmploymentChange,
    Func<Guid, string, Guid, Guid, CancellationToken, Task<HRMS.Application.Common.Result<bool>>> ApplyAsync);
