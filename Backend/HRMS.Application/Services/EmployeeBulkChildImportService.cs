using ClosedXML.Excel;
using FluentValidation;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Application.Validators.Employees;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

/// <summary>
/// Parses and persists the create-only child sheets. Parsing is read-only; writes are delegated to the
/// existing child services so their tenant, validation, audit and uniqueness rules remain authoritative.
/// </summary>
public sealed class EmployeeBulkChildImportService(
    IHrmsDbContext db,
    ITenantContext tenant,
    IEmployeeAddressService addresses,
    IEmployeeFamilyService family,
    IEmployeeBankDetailService banks,
    IEmployeeAuditService audit) : IEmployeeBulkChildImportService
{
    private static readonly EmployeeAddressRequestValidator AddressValidator = new();
    private static readonly EmployeeFamilyRequestValidator FamilyValidator = new();
    private static readonly EmployeeBankDetailRequestValidator BankValidator = new();

    public async Task<EmployeeBulkChildParseResult> ParseCreateOnlyAsync(
        XLWorkbook workbook, IReadOnlyDictionary<string, int> employeeRowsByCode, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? updateCodes = null)
    {
        var issues = new List<EmployeeBulkChildParseIssue>();
        var addressRows = new Dictionary<string, List<EmployeeBulkAddressImportRow>>(StringComparer.OrdinalIgnoreCase);
        var familyRows = new Dictionary<string, List<EmployeeBulkFamilyImportRow>>(StringComparer.OrdinalIgnoreCase);
        var bankRows = new Dictionary<string, List<EmployeeBulkBankImportRow>>(StringComparer.OrdinalIgnoreCase);

        var hasAddresses = HasRows(workbook, EmployeeBulkAddressLayout.LegacySheet) ||
            EmployeeBulkAddressLayout.Sheets.Any(item => HasRows(workbook, item.Name));
        var countries = hasAddresses ? await db.Countries.AsNoTracking().Where(x => x.IsActive)
            .ToDictionaryAsync(x => x.Code, x => x.Name, StringComparer.OrdinalIgnoreCase, cancellationToken) : new(StringComparer.OrdinalIgnoreCase);
        var states = countries.Count == 0 ? [] : await (
            from state in db.States.AsNoTracking()
            join country in db.Countries.AsNoTracking() on state.CountryId equals country.Id
            where state.IsActive && country.IsActive
            select new { state.Code, state.Name, Country = country.Code })
            .ToDictionaryAsync(x => (Key(x.Country), Key(x.Code)), x => x.Name, cancellationToken);
        var cities = states.Count == 0 ? [] : await (
            from city in db.Cities.AsNoTracking()
            join state in db.States.AsNoTracking() on city.StateId equals state.Id
            join country in db.Countries.AsNoTracking() on state.CountryId equals country.Id
            where city.IsActive && state.IsActive && country.IsActive
            select new { city.Code, city.Name, State = state.Code, Country = country.Code })
            .ToDictionaryAsync(x => (Key(x.Country), Key(x.State), Key(x.Code)), x => x.Name, cancellationToken);
        var bankCodes = HasRows(workbook, "EmployeeBankDetails") ? await db.Banks.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && x.IsActive)
            .ToDictionaryAsync(x => x.Code, x => x.Id, StringComparer.OrdinalIgnoreCase, cancellationToken) : new(StringComparer.OrdinalIgnoreCase);

        ParseAddresses(workbook, employeeRowsByCode, countries, states, cities, addressRows, issues, cancellationToken, updateCodes);
        if (EmployeeBulkAddressLayout.UsesSeparateAddresses(workbook))
            MirrorCreateAddresses(workbook.Worksheet("Employees"), employeeRowsByCode, addressRows, issues);
        ParseFamily(workbook, employeeRowsByCode, familyRows, issues, cancellationToken, updateCodes);
        ParseBanks(workbook, employeeRowsByCode, bankCodes, bankRows, issues, cancellationToken, updateCodes);

        return new(new(addressRows.ToDictionary(x => x.Key, x => (IReadOnlyList<EmployeeBulkAddressImportRow>)x.Value, StringComparer.OrdinalIgnoreCase),
            familyRows.ToDictionary(x => x.Key, x => (IReadOnlyList<EmployeeBulkFamilyImportRow>)x.Value, StringComparer.OrdinalIgnoreCase),
            bankRows.ToDictionary(x => x.Key, x => (IReadOnlyList<EmployeeBulkBankImportRow>)x.Value, StringComparer.OrdinalIgnoreCase)), issues);
    }

    public async Task<Result<bool>> PersistCreateOnlyAsync(Guid employeeId, string employeeCode,
        EmployeeBulkChildImportData data, CancellationToken cancellationToken = default, Guid? importBatchId = null)
    {
        if (employeeId == Guid.Empty || string.IsNullOrWhiteSpace(employeeCode))
            return Result<bool>.Invalid("employeeCode", "A persisted employee code is required for child-sheet rows.");
        var actor = tenant.UserId;
        if (importBatchId.HasValue && (!actor.HasValue || db.CurrentTransaction is null))
            return Result<bool>.Conflict("An authenticated import transaction is required to record creation history.");

        await LogCreationAsync("Personal", nameof(Employee), employeeId);
        if (data.Addresses.TryGetValue(employeeCode, out var addressRows))
            foreach (var row in addressRows)
            {
                var result = await addresses.UpsertAsync(employeeId, row.Request, cancellationToken);
                if (!result.Succeeded) return Result<bool>.Failure(result.Status, result.Message, result.Errors);
                await LogCreationAsync("Address", nameof(EmployeeAddress), result.Value!.Id);
            }
        if (data.Family.TryGetValue(employeeCode, out var familyRows))
            foreach (var row in familyRows)
            {
                var result = await family.CreateAsync(employeeId, row.Request, cancellationToken);
                if (!result.Succeeded) return Result<bool>.Failure(result.Status, result.Message, result.Errors);
                await LogCreationAsync("Family", nameof(EmployeeFamily), result.Value!.Id);
            }
        if (data.BankDetails.TryGetValue(employeeCode, out var bankRows))
            foreach (var row in bankRows)
            {
                var result = await banks.CreateAsync(employeeId, row.Request, cancellationToken);
                if (!result.Succeeded) return Result<bool>.Failure(result.Status, result.Message, result.Errors);
                await LogCreationAsync("BankDetail", nameof(EmployeeBankDetail), result.Value!.Id);
            }
        return Result<bool>.Success(true);

        Task LogCreationAsync(string section, string entity, Guid recordId) => importBatchId.HasValue
            ? audit.LogChangeAsync(employeeId, employeeCode, "Employee", section, entity, recordId, null, null, null,
                AuditChangeType.Create, actor!.Value.ToString("D"), source: "Import", importBatchId: importBatchId,
                cancellationToken: cancellationToken)
            : Task.CompletedTask;
    }

    private static void ParseAddresses(XLWorkbook workbook, IReadOnlyDictionary<string, int> employeeRows,
        IReadOnlyDictionary<string, string> countries,
        IReadOnlyDictionary<(string Country, string State), string> states,
        IReadOnlyDictionary<(string Country, string State, string City), string> cities,
        Dictionary<string, List<EmployeeBulkAddressImportRow>> output, List<EmployeeBulkChildParseIssue> issues, CancellationToken cancellationToken,
        IReadOnlySet<string>? updateCodes)
    {
        ParseSheet(EmployeeBulkAddressLayout.LegacySheet, null);
        foreach (var (name, type) in EmployeeBulkAddressLayout.Sheets) ParseSheet(name, type);

        void ParseSheet(string name, AddressType? fixedType)
        {
            if (!workbook.Worksheets.TryGetWorksheet(name, out var sheet)) return;
            var rows = DataRows(sheet, updateCodes).ToArray();
            if (rows.Length == 0) return;
            var c = Headers(sheet, fixedType.HasValue ? ["Employee Code"] :
                ["Employee Code", "Address Record ID", "Address Type", "Country Code", "State Code", "City Code", "District", "Zip Code", "Address Line 1", "Address Line 2", "House Number", "Clear Optional Fields"], issues,
                fixedType.HasValue ? EmployeeBulkAddressLayout.AddressHeader : null);
            if (c is null) return;
            var cityHeader = fixedType.HasValue ? EmployeeBulkAddressLayout.City : "City Code";
            var knownCityCodes = fixedType.HasValue ? cities.Keys.Select(key => key.City).ToHashSet(StringComparer.Ordinal) : null;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var code = V(sheet, row, c, "Employee Code");
                if (!Parent(code, sheet.Name, row, c["Employee Code"], employeeRows, issues)) continue;
                RejectMutation(sheet, row, c, "Address Record ID", issues);
                if (fixedType.HasValue)
                    foreach (var cell in sheet.Row(row).CellsUsed(XLCellsUsedOptions.Contents))
                    {
                        var label = sheet.Cell(1, cell.Address.ColumnNumber).GetString().Trim();
                        if (!EmployeeBulkAddressLayout.Headers.Contains(label, StringComparer.OrdinalIgnoreCase))
                            Issue(name, row, code, label, cell.Address.ColumnNumber, "address.field_unsupported", "This column is not part of the separate address worksheet.", "Use a column from the current template.", issues);
                    }
                var addressType = fixedType ?? ParseEnum<AddressType>(sheet, row, c, "Address Type", name, issues);
                var country = V(sheet, row, c, "Country Code"); var state = V(sheet, row, c, "State Code"); var city = V(sheet, row, c, cityHeader);
                var countryName = countries.GetValueOrDefault(country);
                var stateName = states.GetValueOrDefault((Key(country), Key(state)));
                var cityName = cities.GetValueOrDefault((Key(country), Key(state), Key(city)));
                if (country.Length > 0 && countryName is null) Issue(name, row, code, fixedType.HasValue ? "Country" : "Country Code", c["Country Code"], "master.invalid", "Country code is not active.", "Choose a code from Countries.", issues);
                if (state.Length > 0 && stateName is null) Issue(name, row, code, fixedType.HasValue ? "State" : "State Code", c["State Code"], "master.parent_mismatch", "State code is invalid for the selected country.", "Choose a state from the selected country.", issues);
                if (city.Length > 0 && cityName is null)
                {
                    if (knownCityCodes is not null && !knownCityCodes.Contains(Key(city))) cityName = city;
                    else Issue(name, row, code, cityHeader, c[cityHeader], "master.parent_mismatch", "City code is invalid for the selected state.", "Choose a city from the selected state.", issues);
                }
                var request = new EmployeeAddressRequest
                {
                    AddressType = addressType, Country = countryName, State = stateName, City = cityName,
                    District = V(sheet, row, c, "District"), ZipCode = V(sheet, row, c, "Zip Code"),
                    AddressLine1 = V(sheet, row, c, "Address Line 1"), AddressLine2 = V(sheet, row, c, "Address Line 2"),
                    HouseNumber = V(sheet, row, c, "House Number")
                };
                ValidateRequest(AddressValidator, request, sheet, row, code, c, issues);
                if (addressType == AddressType.Current || addressType == AddressType.Permanent)
                {
                    var list = output.GetValueOrDefault(code) ?? (output[code] = []);
                    if (list.Any(x => x.Request.AddressType == addressType)) Issue(name, row, code, fixedType.HasValue ? "Employee Code" : "Address Type", c[fixedType.HasValue ? "Employee Code" : "Address Type"], "child.duplicate", "Only one address of each type is allowed.", "Keep one row per employee and address type.", issues);
                    else list.Add(new(row, request));
                }
            }
        }
    }

    private static void MirrorCreateAddresses(IXLWorksheet employees, IReadOnlyDictionary<string, int> parents,
        Dictionary<string, List<EmployeeBulkAddressImportRow>> output, List<EmployeeBulkChildParseIssue> issues)
    {
        var flag = employees.Row(1).CellsUsed(XLCellsUsedOptions.Contents).FirstOrDefault(cell =>
            !cell.HasFormula && EmployeeBulkAddressLayout.EmployeeHeader(cell.GetString().Trim())
                .Equals(EmployeeBulkAddressLayout.SameAsCurrent, StringComparison.OrdinalIgnoreCase));
        if (flag is null) return;
        foreach (var (code, row) in parents)
        {
            var cell = employees.Cell(row, flag.Address.ColumnNumber);
            if (cell.HasFormula || cell.GetString().Trim().ToUpperInvariant() is not ("YES" or "TRUE")) continue;
            if (!output.TryGetValue(code, out var addresses)) continue;
            var permanent = addresses.FirstOrDefault(address => address.Request.AddressType == AddressType.Permanent);
            if (permanent is not null)
            {
                Issue("Permanent Address", permanent.ExcelRowNumber, code, "Employee Code", 1, "address.same_as_current_conflict",
                    "Leave Permanent Address empty when it mirrors Current Address.", "Remove this row or choose No on Employees.", issues);
                continue;
            }
            var current = addresses.FirstOrDefault(address => address.Request.AddressType == AddressType.Current);
            if (current is not null) addresses.Add(new(current.ExcelRowNumber, EmployeeBulkAddressLayout.Mirror(current.Request, null)));
        }
    }

    private static void ParseFamily(XLWorkbook workbook, IReadOnlyDictionary<string, int> employeeRows,
        Dictionary<string, List<EmployeeBulkFamilyImportRow>> output, List<EmployeeBulkChildParseIssue> issues, CancellationToken cancellationToken,
        IReadOnlySet<string>? updateCodes)
    {
        if (!workbook.Worksheets.TryGetWorksheet("EmployeeFamily", out var sheet)) return;
        var rows = DataRows(sheet, updateCodes).ToArray();
        if (updateCodes is not null && rows.Length == 0) return;
        var c = Headers(sheet, ["Employee Code", "Family Record ID", "Salutation", "First Name *", "Middle Name", "Last Name *", "Relationship", "Gender", "Date of Birth", "Blood Group", "Occupation", "Is Nominee", "Is Dependent", "Nominee Percentage", "Clear Optional Fields"], issues,
            label => EmployeeBulkAddressLayout.ChildHeader(sheet.Name, label));
        if (c is null) return;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = V(sheet, row, c, "Employee Code");
            if (!Parent(code, sheet.Name, row, c["Employee Code"], employeeRows, issues)) continue;
            RejectMutation(sheet, row, c, "Family Record ID", issues);
            var request = new EmployeeFamilyRequest
            {
                Salutation = V(sheet, row, c, "Salutation"),
                FirstName = V(sheet, row, c, "First Name *"), MiddleName = V(sheet, row, c, "Middle Name"),
                LastName = V(sheet, row, c, "Last Name *"), Relationship = V(sheet, row, c, "Relationship"),
                Gender = ParseEnum<Gender>(sheet, row, c, "Gender", sheet.Name, issues),
                DateOfBirth = Date(sheet, row, c, "Date of Birth", issues),
                BloodGroup = ParseEnum<BloodGroup>(sheet, row, c, "Blood Group", sheet.Name, issues),
                Nationality = V(sheet, row, c, "Nationality"), Occupation = V(sheet, row, c, "Occupation"),
                IsNominee = YesNo(sheet, row, c, "Is Nominee", sheet.Name, issues),
                IsDependent = YesNo(sheet, row, c, "Is Dependent", sheet.Name, issues),
                NomineePercentage = Decimal(sheet, row, c, "Nominee Percentage", sheet.Name, issues)
            };
            ValidateRequest(FamilyValidator, request, sheet, row, code, c, issues);
            var list = output.GetValueOrDefault(code) ?? (output[code] = []);
            if (list.Any(x => Key(x.Request.FirstName) == Key(request.FirstName) &&
                              Key(x.Request.LastName) == Key(request.LastName) &&
                              Key(x.Request.Relationship) == Key(request.Relationship)))
                Issue(sheet.Name, row, code, "Relationship", c["Relationship"], "child.duplicate", "The same family member appears more than once.", "Keep one row per family member.", issues);
            else list.Add(new(row, request));
        }
    }

    private static void ParseBanks(XLWorkbook workbook, IReadOnlyDictionary<string, int> employeeRows,
        IReadOnlyDictionary<string, Guid> bankCodes, Dictionary<string, List<EmployeeBulkBankImportRow>> output, List<EmployeeBulkChildParseIssue> issues, CancellationToken cancellationToken,
        IReadOnlySet<string>? updateCodes)
    {
        if (!workbook.Worksheets.TryGetWorksheet("EmployeeBankDetails", out var sheet)) return;
        var rows = DataRows(sheet, updateCodes).ToArray();
        if (updateCodes is not null && rows.Length == 0) return;
        var c = Headers(sheet, ["Employee Code", "Bank Detail ID", "Bank Code *", "Account Holder Name *", "Account Number *", "Account Type", "Account Purpose", "Status", "IFSC Code", "Branch Name", "Effective From", "Clear Optional Fields"], issues);
        if (c is null) return;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = V(sheet, row, c, "Employee Code");
            if (!Parent(code, sheet.Name, row, c["Employee Code"], employeeRows, issues)) continue;
            RejectMutation(sheet, row, c, "Bank Detail ID", issues);
            var bankCode = V(sheet, row, c, "Bank Code *");
            if (!bankCodes.TryGetValue(bankCode, out var bankId)) Issue("EmployeeBankDetails", row, code, "Bank Code *", c["Bank Code *"], "master.invalid", "Bank code is not active for this tenant.", "Choose a code from Banks.", issues);
            var request = new EmployeeBankDetailRequest
            {
                BankId = bankId,
                AccountHolderName = V(sheet, row, c, "Account Holder Name *"), AccountNumber = V(sheet, row, c, "Account Number *"),
                AccountType = ParseEnum(sheet, row, c, "Account Type", sheet.Name, issues, AccountType.Savings),
                AccountPurpose = ParseEnum(sheet, row, c, "Account Purpose", sheet.Name, issues, AccountPurpose.Salary),
                Status = ParseEnum<BankAccountStatus>(sheet, row, c, "Status", sheet.Name, issues),
                IfscCode = V(sheet, row, c, "IFSC Code"), BranchName = V(sheet, row, c, "Branch Name"),
                EffectiveFrom = Date(sheet, row, c, "Effective From", issues)
            };
            ValidateRequest(BankValidator, request, sheet, row, code, c, issues);
            if (!sheet.Cell(row, c["Account Number *"]).IsEmpty() && sheet.Cell(row, c["Account Number *"]).DataType != XLDataType.Text)
                Issue(sheet.Name, row, code, "Account Number *", c["Account Number *"], "cell.type", "Account numbers must be stored as text.", "Format the cell as Text and enter the account number again.", issues);
            var list = output.GetValueOrDefault(code) ?? (output[code] = []);
            if (list.Any(x => x.Request.AccountPurpose == request.AccountPurpose)) Issue("EmployeeBankDetails", row, code, "Account Purpose", c["Account Purpose"], "child.duplicate", "Only one account per purpose can be created.", "Keep one row per employee and account purpose.", issues);
            else if (bankId != Guid.Empty) list.Add(new(row, request));
        }
    }

    private static Dictionary<string, int>? Headers(IXLWorksheet sheet, IReadOnlyList<string> required, List<EmployeeBulkChildParseIssue> issues,
        Func<string, string>? alias = null)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in sheet.Row(1).CellsUsed())
        {
            var column = cell.Address.ColumnNumber;
            if (cell.HasFormula)
            {
                Issue(sheet.Name, 1, string.Empty, "Header", column, "cell.formula", "Formula headers are not accepted.", "Download a current template.", issues);
                continue;
            }
            var header = cell.GetString().Trim();
            if (alias is not null) header = alias(header);
            if (!map.TryAdd(header, column))
                Issue(sheet.Name, 1, string.Empty, "Header", column, "header.duplicate", "A child-sheet header is duplicated.", "Download a current template.", issues);
        }
        foreach (var header in required)
            if (!map.ContainsKey(header)) Issue(sheet.Name, 1, string.Empty, header, 0, "header.missing", "Required child-sheet header is missing.", "Download a current template.", issues);
        return required.All(map.ContainsKey) ? map : null;
    }

    private static IEnumerable<int> DataRows(IXLWorksheet sheet, IReadOnlySet<string>? updateCodes)
    {
        var rows = sheet.RowsUsed(XLCellsUsedOptions.Contents).Where(row => row.RowNumber() > 1);
        var codeColumn = updateCodes is null ? null : sheet.Row(1).CellsUsed(XLCellsUsedOptions.Contents)
            .FirstOrDefault(cell => !cell.HasFormula && cell.GetString().Trim().Equals("Employee Code", StringComparison.OrdinalIgnoreCase));
        if (codeColumn is not null)
        {
            var column = codeColumn.Address.ColumnNumber;
            rows = rows.Where(row => row.Cell(column).HasFormula || !updateCodes!.Contains(row.Cell(column).GetString().Trim()));
        }
        return rows.Select(row => row.RowNumber());
    }

    private static bool Parent(string code, string sheet, int row, int column, IReadOnlyDictionary<string, int> employeeRows, List<EmployeeBulkChildParseIssue> issues)
    {
        if (code.Length > 0 && employeeRows.ContainsKey(code)) return true;
        Issue(sheet, row, code, "Employee Code", column, "employee.parent_missing", "Child row must reference an Employee Code in Employees.", "Use the same manual Employee Code as the parent employee row.", issues);
        return false;
    }

    private static void RejectMutation(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string recordIdHeader,
        List<EmployeeBulkChildParseIssue> issues)
    {
        var code = V(sheet, row, c, "Employee Code");
        foreach (var cell in sheet.Row(row).CellsUsed().Where(cell => cell.HasFormula))
            Issue(sheet.Name, row, code, "Formula", cell.Address.ColumnNumber, "cell.formula", "Formula cells are not accepted.", "Replace the formula with a plain value.", issues);
        if (sheet.Cell(row, c["Employee Code"]).DataType != XLDataType.Text)
            Issue(sheet.Name, row, code, "Employee Code", c["Employee Code"], "cell.type", "Employee codes must be stored as text.", "Format the employee code as text.", issues);
        foreach (var (header, column) in c)
            if (V(sheet, row, c, header) == "#CLEAR")
                Issue(sheet.Name, row, code, header, column, "field.clear_unsupported", "#CLEAR is only supported when updating an existing employee.", "Leave optional create fields blank.", issues);
        if (V(sheet, row, c, recordIdHeader).Length > 0)
            Issue(sheet.Name, row, code, recordIdHeader, c[recordIdHeader], "child.update_not_enabled", "Child record updates are not enabled for Create Only imports.", "Leave the stable record ID blank until Update Only or Upsert is enabled.", issues);
        var clear = V(sheet, row, c, "Clear Optional Fields");
        if (clear.Length > 0 && !clear.Equals("No", StringComparison.OrdinalIgnoreCase) && !clear.Equals("False", StringComparison.OrdinalIgnoreCase))
            Issue(sheet.Name, row, code, "Clear Optional Fields", c["Clear Optional Fields"], "child.clear_not_enabled", "Explicit clear operations are not enabled for Create Only imports.", "Remove the clear marker.", issues);
    }

    private static string Key(string value) => value.ToUpperInvariant();
    private static bool HasRows(XLWorkbook workbook, string name) =>
        workbook.Worksheets.TryGetWorksheet(name, out var sheet) && sheet.LastRowUsed(XLCellsUsedOptions.Contents)?.RowNumber() > 1;

    private static string V(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string header) =>
        c.TryGetValue(header, out var column) && !sheet.Cell(row, column).HasFormula
            ? sheet.Cell(row, column).GetString().Trim() : string.Empty;

    private static T ParseEnum<T>(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string header, string sheetName, List<EmployeeBulkChildParseIssue> issues, T fallback = default) where T : struct, Enum
    {
        var value = V(sheet, row, c, header);
        if (value.Length == 0) return fallback;
        if (Enum.TryParse<T>(value, true, out var parsed) && Enum.IsDefined(parsed)) return parsed;
        Issue(sheetName, row, V(sheet, row, c, "Employee Code"), header, c[header], "enum.invalid", "The value is not supported.", "Choose a value from the dropdown.", issues);
        return fallback;
    }
    private static bool YesNo(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string header, string sheetName, List<EmployeeBulkChildParseIssue> issues) { var value = V(sheet, row, c, header); if (value.Length == 0 || value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("False", StringComparison.OrdinalIgnoreCase)) return false; if (value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("True", StringComparison.OrdinalIgnoreCase)) return true; Issue(sheetName, row, V(sheet, row, c, "Employee Code"), header, c.GetValueOrDefault(header), "boolean.invalid", "Enter Yes or No.", "Choose Yes or No from the dropdown.", issues); return false; }
    private static DateOnly? Date(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string header, List<EmployeeBulkChildParseIssue> issues)
    {
        if (V(sheet, row, c, header).Length == 0) return null;
        var cell = sheet.Cell(row, c[header]);
        if (cell.TryGetValue<DateTime>(out var date)) return DateOnly.FromDateTime(date);
        Issue(sheet.Name, row, V(sheet, row, c, "Employee Code"), header, c[header], "date.invalid", "Enter a valid date.", "Use an Excel date.", issues);
        return null;
    }

    private static void ValidateRequest<T>(IValidator<T> validator, T request, IXLWorksheet sheet, int row, string code,
        IReadOnlyDictionary<string, int> columns, List<EmployeeBulkChildParseIssue> issues)
    {
        foreach (var error in validator.Validate(request).Errors)
        {
            var header = columns.Keys.FirstOrDefault(x => x.Replace(" ", "").TrimEnd('*')
                .Equals(error.PropertyName, StringComparison.OrdinalIgnoreCase)) ?? error.PropertyName;
            Issue(sheet.Name, row, code, header, columns.GetValueOrDefault(header), "field.invalid", error.ErrorMessage,
                "Correct the value and validate the workbook again.", issues);
        }
    }
    private static decimal? Decimal(IXLWorksheet sheet, int row, IReadOnlyDictionary<string, int> c, string header, string sheetName, List<EmployeeBulkChildParseIssue> issues) { var value = V(sheet, row, c, header); if (value.Length == 0) return null; if (decimal.TryParse(value, out var parsed)) return parsed; Issue(sheetName, row, V(sheet, row, c, "Employee Code"), header, c.GetValueOrDefault(header), "number.invalid", "The number is invalid.", "Enter a decimal value.", issues); return null; }
    private static void Issue(string sheet, int row, string employeeCode, string field, int column, string code, string message, string guidance, List<EmployeeBulkChildParseIssue> issues) => issues.Add(new(sheet, row, employeeCode, field, column, code, message, guidance));
}
