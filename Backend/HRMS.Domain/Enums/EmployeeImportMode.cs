namespace HRMS.Domain.Enums;

/// <summary>Requested semantics for an employee workbook operation.</summary>
public enum EmployeeImportMode
{
    CreateOnly = 0,
    UpdateOnly = 1,
    Upsert = 2
}
