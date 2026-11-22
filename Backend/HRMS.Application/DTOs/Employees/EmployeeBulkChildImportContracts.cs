using HRMS.Domain.Enums;

namespace HRMS.Application.DTOs.Employees;

public sealed record EmployeeBulkChildParseIssue(
    string SheetName,
    int ExcelRowNumber,
    string EmployeeCode,
    string FieldName,
    int ColumnNumber,
    string ErrorCode,
    string Message,
    string Guidance);

public sealed record EmployeeBulkAddressImportRow(int ExcelRowNumber, EmployeeAddressRequest Request);
public sealed record EmployeeBulkFamilyImportRow(int ExcelRowNumber, EmployeeFamilyRequest Request);
public sealed record EmployeeBulkBankImportRow(int ExcelRowNumber, EmployeeBankDetailRequest Request);

public sealed record EmployeeBulkChildImportData(
    IReadOnlyDictionary<string, IReadOnlyList<EmployeeBulkAddressImportRow>> Addresses,
    IReadOnlyDictionary<string, IReadOnlyList<EmployeeBulkFamilyImportRow>> Family,
    IReadOnlyDictionary<string, IReadOnlyList<EmployeeBulkBankImportRow>> BankDetails)
{
    public static EmployeeBulkChildImportData Empty { get; } = new(
        new Dictionary<string, IReadOnlyList<EmployeeBulkAddressImportRow>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, IReadOnlyList<EmployeeBulkFamilyImportRow>>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, IReadOnlyList<EmployeeBulkBankImportRow>>(StringComparer.OrdinalIgnoreCase));
}

public sealed record EmployeeBulkChildParseResult(
    EmployeeBulkChildImportData Data,
    IReadOnlyList<EmployeeBulkChildParseIssue> Issues);
