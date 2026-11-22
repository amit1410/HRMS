namespace HRMS.Application.DTOs.Employees;

public sealed record EmployeeBulkUploadPreviewDto(
    int TotalRows,
    int ValidRows,
    int InvalidRows,
    int WarningRows,
    IReadOnlyList<EmployeeBulkUploadPreviewRow> Rows,
    int CreateRows = 0,
    int UpdateRows = 0,
    int UnchangedRows = 0);
public sealed record EmployeeBulkUploadPreviewRow(int RowNumber, string Status, IReadOnlyList<EmployeeBulkUploadIssue> Issues,
    IReadOnlyList<string>? Changes = null);
public sealed record EmployeeBulkUploadIssue(string FieldName, string ColumnName, int ColumnNumber, string ErrorCode, string Message, string Guidance);
