using ClosedXML.Excel;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;

namespace HRMS.Application.Abstractions;

public interface IEmployeeBulkChildImportService
{
    Task<EmployeeBulkChildParseResult> ParseCreateOnlyAsync(
        XLWorkbook workbook,
        IReadOnlyDictionary<string, int> employeeRowsByCode,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? updateCodes = null);

    Task<Result<bool>> PersistCreateOnlyAsync(
        Guid employeeId,
        string employeeCode,
        EmployeeBulkChildImportData data,
        CancellationToken cancellationToken = default,
        Guid? importBatchId = null);
}
