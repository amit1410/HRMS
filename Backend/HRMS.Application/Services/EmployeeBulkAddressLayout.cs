using ClosedXML.Excel;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;

namespace HRMS.Application.Services;

internal static class EmployeeBulkAddressLayout
{
    public const string LegacySheet = "EmployeeAddresses";
    public const string SameAsCurrent = "Same As Current Address";
    public const string SameAsCurrentLabel = "Permanent Address same as Current Address";
    public const string City = "City / Town";
    public const string Postal = "Postal Code / Pincode";
    public static readonly (string Name, AddressType Type)[] Sheets =
        [("Current Address", AddressType.Current), ("Permanent Address", AddressType.Permanent)];
    public static readonly string[] Headers =
        ["Employee Code", "Address Record ID", "Address Line 1", "Address Line 2", "Country", "State", "District", City, Postal];
    public static readonly string[] LegacyEmployeeHeaders =
        ["Emergency Number", "Cost Center Code", "Change Reason Description", "Business Role", "Grade Level", "Career Group",
            "Employment Type *", "Employment Status", "Confirmation Date", "Referred By Employee Code", "Notice Period",
            "Notice Period Unit", "Notice Start Date", "Notice End Date", "Notice Status", "Division", "PA/PSA", "Additional Employee Code", "Contract ID"];

    public static string AddressHeader(string label) => label switch
    {
        "Country" => "Country Code",
        "State" => "State Code",
        Postal => "Zip Code",
        _ => label
    };

    public static string EmployeeHeader(string label) => label.ToUpperInvariant() switch
    {
        "TITLE" => "Salutation",
        "MOBILE NUMBER" => "Official Phone",
        "ALTERNATE MOBILE NUMBER" => "Personal Phone",
        "PERMANENT ADDRESS SAME AS CURRENT ADDRESS" => SameAsCurrent,
        "PAN NUMBER *" => "PAN *",
        "CITIZENSHIP COUNTRY" => "Citizenship",
        _ => label
    };

    public static string Version(XLWorkbook workbook) => workbook.Worksheets.TryGetWorksheet("Instructions", out var sheet)
        ? sheet.Cell("B1").GetString().Trim() : "";

    public static string ChildHeader(string sheet, string label) => (sheet, label.ToUpperInvariant()) switch
    {
        ("EmployeeFamily", "TITLE") => "Salutation",
        ("EmployeeFamily", "RELATIONSHIP *") => "Relationship",
        ("EmployeePreviousEmployment", "START DATE") => "Tenure From",
        ("EmployeePreviousEmployment", "END DATE") => "Tenure Till",
        _ => label
    };

    public static bool HasRows(XLWorkbook workbook, string name) =>
        workbook.Worksheets.TryGetWorksheet(name, out var sheet) &&
        sheet.LastRowUsed(XLCellsUsedOptions.Contents)?.RowNumber() > 1;

    public static bool UsesSeparateAddresses(XLWorkbook workbook) =>
        Sheets.Any(item => workbook.Worksheets.Contains(item.Name)) && !HasRows(workbook, LegacySheet);

    public static EmployeeAddressRequest ToRequest(EmployeeAddress address) => new()
    {
        AddressType = address.AddressType, Country = address.Country, State = address.State, City = address.City,
        District = address.District, ZipCode = address.ZipCode, AddressLine1 = address.AddressLine1,
        AddressLine2 = address.AddressLine2, HouseNumber = address.HouseNumber
    };

    public static EmployeeAddressRequest Mirror(EmployeeAddressRequest current, string? existingHouseNumber) => new()
    {
        AddressType = AddressType.Permanent, Country = current.Country, State = current.State, City = current.City,
        District = current.District, ZipCode = current.ZipCode, AddressLine1 = current.AddressLine1,
        AddressLine2 = current.AddressLine2, HouseNumber = existingHouseNumber
    };
}
