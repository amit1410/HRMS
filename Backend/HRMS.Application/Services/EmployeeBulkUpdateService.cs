using System.Globalization;
using ClosedXML.Excel;
using FluentValidation;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Common;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed record EmployeeBulkUpdateRow(Guid EmployeeId, string EmployeeCode,
    Func<Guid, Guid, DateTime, CancellationToken, Task<Result<bool>>> ApplyAsync, bool RequiresEmploymentChange = false);

/// <summary>Builds sparse Update Only plans. Each plan may only be applied inside the import row transaction.</summary>
public sealed partial class EmployeeBulkUpdateService(
    IHrmsDbContext db, ITenantContext tenant, ICurrentAuthorizationContext authorization,
    IRoleResolutionService roles, TimeProvider clock, IEmployeeService employees,
    IEmployeeAddressService addresses, IEmployeeFamilyService family, IEmployeeBankDetailService banks,
    IEmployeeAuditService audit, IValidator<EmployeePersonalDetailsRequest> personalValidator,
    IValidator<EmployeeAddressRequest> addressValidator, IValidator<EmployeeFamilyRequest> familyValidator,
    IValidator<EmployeeBankDetailRequest> bankValidator, IEmployeeContactService contacts,
    IEmployeeEmploymentService employment, IEmployeePreviousEmploymentService previousEmployment,
    IEmployeeSupervisorService supervisors, IValidator<EmployeeContactRequest> contactValidator,
    IValidator<EmployeeEmploymentRequest> employmentDetailsValidator, IValidator<EmploymentChangeRequest> positionValidator,
    IValidator<EmployeePreviousEmploymentRequest> previousEmploymentValidator, IValidator<EmployeeSupervisorRequest> supervisorValidator,
    IEmployeeAdditionalInfoService additionalInfo, IEmployeeEducationService education,
    IValidator<EmployeeAdditionalInfoRequest> additionalInfoValidator, IValidator<EmployeeEducationRequest> educationValidator)
{
    internal static readonly string[] RequiredPermissions =
        [Permissions.Employee.Import, Permissions.Employee.Edit, Permissions.EmployeeSensitive.Edit];
    private static readonly string[] UpsertPermissions = [..RequiredPermissions, Permissions.Employee.Create];

    private static readonly string[] PersonalFields =
        ["Salutation", "First Name *", "Middle Name", "Last Name *", "Date of Birth", "Gender", "Blood Group", "Marital Status", "Religion", "Caste",
            "Birth Country Code", "Birth State Code", "Birth City Code", "Citizenship", "ESIC Applicable", "ESIC Number", "PF Number",
            "Mediclaim Number", "UAN Number", "Gratuity", "Pension", "Aadhaar Number *", "PAN *"];

    public bool CanRequestUpdate => RequiredPermissions.All(permission => authorization.HasAnyPermission(permission));
    public bool CanRequestUpsert => UpsertPermissions.All(permission => authorization.HasAnyPermission(permission));

    public async Task<bool> CanExecuteEmploymentAsync(Guid tenantId, Guid userId, CancellationToken ct)
        => (await GetPermissionsAsync(tenantId, userId, [Permissions.EmploymentHistory.Change], ct))
            .Contains(Permissions.EmploymentHistory.Change);

    public async Task<bool> CanExecuteUpdateAsync(Guid tenantId, Guid userId, EmployeeImportMode mode, CancellationToken ct)
    {
        var required = mode == EmployeeImportMode.Upsert ? UpsertPermissions : RequiredPermissions;
        var granted = await GetPermissionsAsync(tenantId, userId, required, ct);
        return required.All(granted.Contains);
    }

    private async Task<List<string>> GetPermissionsAsync(Guid tenantId, Guid userId, string[] required, CancellationToken ct)
    {
        if (tenant.TenantId != tenantId || !await db.Users.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && x.Id == userId && x.IsActive, ct))
            return [];

        var roleIds = await roles.GetEffectiveRoleIdsAsync(tenantId, userId, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct);
        return await (
            from grant in db.RolePermissions
            join permission in db.Permissions on grant.PermissionId equals permission.Id
            where roleIds.Contains(grant.RoleId) && required.Contains(permission.Name)
            select permission.Name).Distinct().ToListAsync(ct);
    }

    public async Task<EmployeeBulkUploadValidationResult> PlanAsync(XLWorkbook workbook, IXLWorksheet sheet,
        IReadOnlyDictionary<string, int> columns, IEnumerable<int> rowNumbers, Guid tenantId, bool includeUnchanged, CancellationToken ct,
        IReadOnlySet<string>? createCodes = null, IReadOnlyDictionary<int, Guid>? expectedTargets = null)
    {
        var workbookIssues = new List<EmployeeBulkUploadIssue>();
        var rows = rowNumbers.Select(number => new PatchRow(sheet, number, columns, [])).ToArray();
        var byCode = rows.Where(x => x.Text("Manual Employee Code") is not null)
            .ToLookup(x => Key(x.Text("Manual Employee Code")!), StringComparer.Ordinal);
        var legacyAddresses = ReadChildren(workbook, EmployeeBulkAddressLayout.LegacySheet, AddressFields, byCode, workbookIssues, createCodes);
        var separateAddresses = EmployeeBulkAddressLayout.UsesSeparateAddresses(workbook);
        var addressRows = legacyAddresses.SelectMany(group => group).Concat(EmployeeBulkAddressLayout.Sheets.SelectMany(item =>
            ReadChildren(workbook, item.Name, ["Address Record ID", "Country Code", "State Code", EmployeeBulkAddressLayout.City,
                "District", "Zip Code", "Address Line 1", "Address Line 2"], byCode, workbookIssues, createCodes,
                fixedAddressType: item.Type).SelectMany(group => group)))
            .ToLookup(child => Key(child.Text("Employee Code")!));
        var familyRows = ReadChildren(workbook, "EmployeeFamily", FamilyFields, byCode, workbookIssues, createCodes);
        var bankRows = ReadChildren(workbook, "EmployeeBankDetails", BankFields, byCode, workbookIssues, createCodes);
        var previousRows = ReadChildren(workbook, "EmployeePreviousEmployment", PreviousFields, byCode, workbookIssues, createCodes);
        var supervisorRows = ReadChildren(workbook, "EmployeeSupervisors", SupervisorFields, byCode, workbookIssues, createCodes);
        var educationRows = ReadChildren(workbook, "EmployeeEducation", EducationFields, byCode, workbookIssues, createCodes);
        if (workbookIssues.Count > 0)
            return new(new(0, 0, 0, 0, [new(1, "Invalid", workbookIssues)]), []);

        var existing = new List<Employee>();
        var hasSeparateAddressIntent = separateAddresses && (addressRows.Count > 0 ||
            rows.Any(row => row.Text(EmployeeBulkAddressLayout.SameAsCurrent) is not null));
        var hasContact = hasSeparateAddressIntent || rows.Any(x => x.HasValues(ContactFields));
        var hasEmployment = rows.Any(HasEmploymentDetails);
        var hasPosition = rows.Any(x => x.HasValues(PositionFields));
        var hasAdditionalInfo = rows.Any(x => x.HasValues(AdditionalInfoFields));
        var keys = byCode.Select(x => x.Key);
        foreach (var batch in keys.Chunk(400))
        {
            var query = db.Employees.AsNoTracking().Where(x => x.TenantId == tenantId && x.EmployeeCode != null &&
                batch.Contains(x.EmployeeCode.ToUpper()));
            if (addressRows.Count > 0 || hasSeparateAddressIntent) query = query.Include(x => x.Addresses);
            if (familyRows.Count > 0) query = query.Include(x => x.FamilyMembers);
            if (bankRows.Count > 0) query = query.Include(x => x.BankDetails);
            if (hasContact) query = query.Include(x => x.Contact);
            if (hasEmployment) query = query.Include(x => x.Employment);
            if (hasPosition) query = query.Include(x => x.EmploymentHistory.Where(h => !h.IsSuperseded));
            if (previousRows.Count > 0) query = query.Include(x => x.PreviousEmployments);
            if (supervisorRows.Count > 0) query = query.Include(x => x.Supervisor);
            if (educationRows.Count > 0) query = query.Include(x => x.EducationRecords);
            if (hasAdditionalInfo) query = query.Include(x => x.AdditionalInfo);
            existing.AddRange(await query.AsSplitQuery().ToListAsync(ct));
        }
        var byExistingCode = existing.ToLookup(x => Key(x.EmployeeCode!), StringComparer.Ordinal);
        var geography = addressRows.Count > 0 ? await LoadGeographyAsync(ct) : null;
        var bankIds = bankRows.Count > 0 ? await db.Banks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IsActive)
            .ToDictionaryAsync(x => x.Code, x => x.Id, StringComparer.OrdinalIgnoreCase, ct) : null;
        var referenceRows = rows.Concat(supervisorRows.SelectMany(x => x)).ToArray();
        var references = await LoadReferencesAsync(referenceRows, tenantId, ct);

        var plans = new Dictionary<int, EmployeeBulkUpdateRow>(rows.Length);
        var previewRows = new List<EmployeeBulkUploadPreviewRow>();
        var changed = 0;
        var unchanged = 0;
        var invalid = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            row.CheckColumns([..PersonalFields, ..ContactFields, ..SupplementalFields, ..PositionFields, "Manual Employee Code", "Job Status *"]);
            var code = row.Text("Manual Employee Code");
            var matches = code is null ? [] : byExistingCode[Key(code)].ToArray();
            if (code is null)
                row.Error("Manual Employee Code", "employee_code.required", "Enter the code of an existing employee.");
            else if (byCode[Key(code)].Count() != 1 || matches.Length > 1)
                row.Error("Manual Employee Code", "employee_code.duplicate", "The employee code does not identify a unique row.");
            else if (matches.Length == 0)
                row.Error("Manual Employee Code", "employee.not_found", "No employee with this code was found in this tenant.");
            else if (expectedTargets is not null && expectedTargets[row.Number] != matches[0].Id)
                row.Error("Manual Employee Code", "employee.concurrent_change", "This code identifies a different employee since preparation. Prepare a fresh workbook.");

            var status = "Invalid";
            string[]? changes = null;
            if (row.Issues.Count == 0)
            {
                var employee = matches[0];
                var operations = new List<Mutation>();
                AddPersonal(row, employee, references, operations);
                AddContact(row, employee, operations);
                AddAddresses(row, addressRows[Key(code!)], employee, geography, operations, separateAddresses);
                AddFamily(familyRows[Key(code!)], employee, operations);
                AddBanks(bankRows[Key(code!)], employee, bankIds, operations);
                AddPosition(row, employee, references, operations);
                AddEmploymentDetails(row, employee, references, operations, tenantId);
                AddPreviousEmployment(previousRows[Key(code!)], employee, operations, tenantId);
                AddSupervisors(supervisorRows[Key(code!)], employee, references, operations, tenantId);
                AddEducation(educationRows[Key(code!)], employee, operations, tenantId);
                AddAdditionalInfo(row, employee, operations, tenantId);
                if (row.Issues.Count == 0)
                {
                    plans.Add(row.Number, new(employee.Id, employee.EmployeeCode!,
                        (batch, actor, preparedAt, token) => ApplyAsync(employee, operations, batch, actor, preparedAt, token),
                        operations.Any(x => x.RequiresEmploymentChange)));
                    if (operations.Count == 0) { unchanged++; status = "Unchanged"; }
                    else
                    {
                        changed++;
                        status = "Update";
                        if (includeUnchanged)
                            changes = operations.SelectMany(x => x.Changes.Select(change => change.Field is null
                                ? $"{x.Section}: insert record"
                                : $"{x.Section}: {change.Field}{(change.Field is string field && row.AutomaticChanges.Contains(field) ? " (automatic)" : "")}")).ToArray();
                    }
                }
            }
            if (status == "Invalid") invalid++;
            if (includeUnchanged || status == "Invalid")
                previewRows.Add(new(row.Number, status, row.Issues, changes));
        }

        return new(new(rows.Length, plans.Count, invalid, 0, previewRows, 0, changed, unchanged), [], UpdateRows: plans);
    }

    private void AddPersonal(PatchRow row, Employee employee, ImportReferences references, List<Mutation> operations)
    {
        var request = new EmployeePersonalDetailsRequest
        {
            Salutation = row.Optional("Salutation", employee.Salutation),
            FirstName = row.Required("First Name *", employee.FirstName),
            MiddleName = row.Optional("Middle Name", employee.MiddleName),
            LastName = row.Required("Last Name *", employee.LastName),
            DateOfBirth = row.Date("Date of Birth", employee.DateOfBirth),
            Gender = row.Enum("Gender", employee.Gender),
            BloodGroup = row.Enum("Blood Group", employee.BloodGroup),
            MaritalStatus = row.Enum("Marital Status", employee.MaritalStatus),
            BirthCountryId = employee.BirthCountryId, BirthStateId = employee.BirthStateId, BirthCityId = employee.BirthCityId,
            Religion = row.Optional("Religion", employee.Religion),
            Caste = row.Optional("Caste", employee.Caste),
            Citizenship = row.Optional("Citizenship", employee.Citizenship), DateOfJoining = employee.DateOfJoining, JobStatus = employee.JobStatus,
            EsicApplicable = row.YesNo("ESIC Applicable", employee.EsicApplicable),
            EsicNumber = row.Identifier("ESIC Number", employee.EsicNumber),
            PfNumber = row.Identifier("PF Number", employee.PfNumber),
            MediclaimNumber = row.Identifier("Mediclaim Number", employee.MediclaimNumber),
            UanNumber = row.Identifier("UAN Number", employee.UanNumber),
            AadhaarNumber = row.Identifier("Aadhaar Number *", employee.AadhaarNumber, canClear: false),
            PanNumber = row.Identifier("PAN *", employee.PanNumber, canClear: false),
            Gratuity = row.YesNo("Gratuity", employee.Gratuity), Pension = row.YesNo("Pension", employee.Pension)
        };
        ResolveBirthLocation(row, request, references);
        if (row.Changes.Count == 0) return;
        var editIdentifiers = row.Changes.Any(x => x.Field is "ESIC Applicable" or "ESIC Number" or "PF Number"
            or "Mediclaim Number" or "UAN Number" or "Aadhaar Number *" or "PAN *");
        if (row.Text("Aadhaar Number *") is null) request.AadhaarNumber = null;
        if (row.Text("PAN *") is null) request.PanNumber = null;
        if (row.Text("UAN Number") is null && !editIdentifiers) request.UanNumber = null;
        row.Validate(personalValidator, request);
        operations.Add(Mutation.Update("Personal", nameof(Employee), row, null,
            async ct => Reference(await employees.UpdatePersonalDetailsAsync(employee.Id, request, ct,
                canEditSensitive: editIdentifiers, replaceOptionalIdentifiers: editIdentifiers),
                x => x.Id)));
    }

    private async Task<Result<bool>> ApplyAsync(Employee employee, List<Mutation> mutations,
        Guid batchId, Guid actorId, DateTime preparedAt, CancellationToken ct)
    {
        if (db.CurrentTransaction is null || tenant.TenantId != employee.TenantId)
            return Result<bool>.Conflict("An active tenant import transaction is required.");
        var actual = await db.Employees.AsNoTracking()
            .Where(x => x.TenantId == employee.TenantId && x.Id == employee.Id && x.EmployeeCode == employee.EmployeeCode)
            .Select(x => (DateTime?)(x.ModifiedDate ?? x.CreatedDate)).SingleOrDefaultAsync(ct);
        if (actual != Version(employee) || actual > preparedAt)
            return Result<bool>.Invalid("Employee Code", "This employee changed since preparation. Prepare a fresh workbook.");

        return await ApplyMutationsAsync(employee.Id, employee.EmployeeCode!, mutations, batchId, actorId, preparedAt, ct);
    }

    private async Task<Result<bool>> ApplyMutationsAsync(Guid employeeId, string employeeCode, List<Mutation> mutations,
        Guid batchId, Guid actorId, DateTime preparedAt, CancellationToken ct)
    {
        foreach (var mutation in mutations)
            if (mutation.CheckVersion is not null && !await mutation.CheckVersion(preparedAt, ct))
                return Result<bool>.Invalid(mutation.Section, "The child record changed since preparation. Prepare a fresh workbook.");

        foreach (var mutation in mutations)
        {
            var result = await mutation.Write(employeeId, actorId, ct);
            if (!result.Succeeded)
                return Result<bool>.Failure(result.Status, result.Message,
                    result.Errors ?? [new ValidationError(mutation.Section, result.Message)]);
            foreach (var change in mutation.Changes)
                await audit.LogChangeAsync(employeeId, employeeCode, "Employee", mutation.Section,
                    mutation.EntityName, result.Value, change.Field, change.Before, change.After,
                    mutation.IsInsert ? AuditChangeType.Create : AuditChangeType.Update, actorId.ToString("D"),
                    effectiveDate: mutation.EffectiveDate, source: "Import", importBatchId: batchId, cancellationToken: ct);
        }
        return Result<bool>.Success(true);
    }

    private static async Task<bool> SameVersion<T>(IQueryable<T> query, T expected, DateTime preparedAt, CancellationToken ct)
        where T : BaseEntity
    {
        var actual = await query.AsNoTracking().Where(x => x.Id == expected.Id)
            .Select(x => (DateTime?)(x.ModifiedDate ?? x.CreatedDate)).SingleOrDefaultAsync(ct);
        return actual == Version(expected) && actual <= preparedAt;
    }

    private static DateTime Version(BaseEntity row) => row.ModifiedDate ?? row.CreatedDate;
    private static string Key(string value) => value.ToUpperInvariant();

    private static Result<Guid> Reference<T>(Result<T> result, Func<T, Guid> key) =>
        result.Succeeded ? Result<Guid>.Success(key(result.Value!)) : Result<Guid>.Failure(result.Status, result.Message, result.Errors);

    private sealed record Change(string? Field, string? Before, string? After);

    private sealed record Mutation(string Section, string EntityName, bool IsInsert, IReadOnlyList<Change> Changes,
        Func<DateTime, CancellationToken, Task<bool>>? CheckVersion, Func<Guid, Guid, CancellationToken, Task<Result<Guid>>> Write,
        bool RequiresEmploymentChange = false, DateOnly? EffectiveDate = null)
    {
        public static Mutation Update(string section, string entity, PatchRow row,
            Func<DateTime, CancellationToken, Task<bool>>? check, Func<CancellationToken, Task<Result<Guid>>> write) =>
            new(section, entity, false, row.Changes.ToArray(), check, (_, _, ct) => write(ct));

        public static Mutation Insert(string section, string entity, Func<CancellationToken, Task<Result<Guid>>> write) =>
            new(section, entity, true, [new(null, null, "Child record created")], null, (_, _, ct) => write(ct));
    }

    private static ILookup<string, PatchRow> ReadChildren(XLWorkbook workbook, string name, string[] allowed,
        ILookup<string, PatchRow> parents, List<EmployeeBulkUploadIssue> errors, IReadOnlySet<string>? otherRouteCodes, bool creating = false,
        AddressType? fixedAddressType = null)
    {
        var children = new List<PatchRow>();
        if (!workbook.Worksheets.TryGetWorksheet(name, out var sheet)) return children.ToLookup(x => "");
        var numbers = sheet.RowsUsed(XLCellsUsedOptions.Contents).Where(x => x.RowNumber() > 1).Select(x => x.RowNumber());
        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in sheet.Row(1).CellsUsed(XLCellsUsedOptions.Contents))
        {
            var label = cell.GetString().Trim();
            label = fixedAddressType.HasValue ? EmployeeBulkAddressLayout.AddressHeader(label) : EmployeeBulkAddressLayout.ChildHeader(name, label);
            if (cell.HasFormula || !headers.TryAdd(label, cell.Address.ColumnNumber))
                errors.Add(new(name, name, cell.Address.ColumnNumber, "child.header_invalid",
                    $"Sheet {name} has a formula or duplicate header.", "Download a current workbook."));
        }
        if (!headers.ContainsKey("Employee Code"))
        {
            if (numbers.Any()) errors.Add(new(name, name, 0, "child.header_missing",
                $"Sheet {name} requires Employee Code.", "Download a current workbook."));
            return children.ToLookup(x => "");
        }
        foreach (var number in numbers)
        {
            var row = new PatchRow(sheet, number, headers, []);
            var code = row.Text("Employee Code");
            if (code is not null && otherRouteCodes?.Contains(code) == true) continue;
            var parent = code is not null ? parents[Key(code)].FirstOrDefault() : null;
            if (parent is null)
            {
                errors.Add(new(name, "Employee Code", headers["Employee Code"], "employee.parent_missing",
                    $"Sheet {name}, row {number}: enter an Employee Code from Employees.", "Use the same Employee Code on both sheets."));
                continue;
            }
            row = new PatchRow(sheet, number, headers, parent.Issues) { FixedAddressType = fixedAddressType };
            row.CheckColumns([..allowed, "Employee Code", "Clear Optional Fields"]);
            if (creating)
                foreach (var field in allowed.Where(field => row.Text(field) == "#CLEAR"))
                    row.Error(field, "field.clear_unsupported", "Leave optional fields blank when creating an employee.");
            children.Add(row);
        }
        return children.ToLookup(x => Key(x.Text("Employee Code")!), StringComparer.Ordinal);
    }

    private sealed partial class PatchRow(IXLWorksheet sheet, int number, IReadOnlyDictionary<string, int> columns, List<EmployeeBulkUploadIssue> issues)
    {
        public int Number => number;
        public AddressType? FixedAddressType { get; init; }
        public List<EmployeeBulkUploadIssue> Issues => issues;
        public List<Change> Changes { get; } = [];
        public HashSet<string> AutomaticChanges { get; } = new(StringComparer.OrdinalIgnoreCase);
        private IXLCell? Cell(string field) => columns.TryGetValue(field, out var column) ? sheet.Cell(number, column) : null;
        public bool IsText(string field) => Cell(field)?.DataType == XLDataType.Text;
        public bool HasValues(IEnumerable<string> fields) => fields.Any(field => Text(field) is not null);
        public void ResetChanges() => Changes.Clear();

        public string? Text(string field)
        {
            var cell = Cell(field);
            if (cell is null || cell.HasFormula) return null;
            var value = cell.GetString().Trim();
            return value.Length == 0 ? null : value;
        }

        public void CheckColumns(string[] allowed)
        {
            var names = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var headersByColumn = columns.ToDictionary(x => x.Value, x => x.Key);
            foreach (var cell in sheet.Row(number).CellsUsed(XLCellsUsedOptions.Contents))
            {
                var header = headersByColumn.GetValueOrDefault(cell.Address.ColumnNumber, $"Column {cell.Address.ColumnNumber}");
                if (cell.HasFormula || cell.DataType is XLDataType.Error or XLDataType.TimeSpan)
                    Error(header, "cell.type", "Use a plain value. Formulas and Excel errors are not accepted.");
                else if ((header.Equals("Employee Code", StringComparison.OrdinalIgnoreCase) ||
                    header.Equals("Manual Employee Code", StringComparison.OrdinalIgnoreCase)) && cell.DataType != XLDataType.Text)
                    Error(header, "cell.type", "Employee codes must be stored as text.");
                else if (Text(header) is not null && !names.Contains(header))
                    Error(header, "field.update_unsupported", "This column cannot be changed with Update Only.");
            }
            if (Text("Clear Optional Fields") is not (null or "No" or "False"))
                Error("Clear Optional Fields", "child.clear_marker", "Enter #CLEAR in each supported optional cell to clear it.");
        }

        public void Error(string field, string code, string message)
        {
            var column = columns.GetValueOrDefault(field);
            var label = column > 0 ? sheet.Cell(1, column).GetString().Trim() : field;
            issues.Add(new($"{sheet.Name}.{field}", $"{sheet.Name}!{label}", column, code,
                $"Sheet {sheet.Name}, row {number}: {message}", "Correct the workbook and validate again."));
        }

        public string? Optional(string field, string? current, int maxLength = 100, bool redact = false)
        {
            var text = Text(field);
            if (text is null) return current;
            if (text.Length > maxLength) Error(field, "field.length", $"Use {maxLength} characters or fewer.");
            return Record(field, current, text == "#CLEAR" ? null : text, redact);
        }

        public string Required(string field, string current, bool redact = false)
        {
            var text = Text(field);
            if (text == "#CLEAR") Error(field, "field.clear_unsupported", "This field cannot be cleared.");
            return text is null or "#CLEAR" ? current : Record(field, current, text, redact);
        }

        public string? Identifier(string field, string? current, bool canClear = true, int maxLength = 50)
        {
            if (Text(field) is null) return current;
            if (!IsText(field)) Error(field, "cell.type", "Store identifiers as text to preserve leading zeroes.");
            var value = canClear ? Optional(field, current, maxLength, redact: true) : Required(field, current ?? "", redact: true);
            return value?.Length == 0 ? null : value;
        }

        public T Enum<T>(string field, T current) where T : struct, Enum
        {
            var text = Text(field);
            if (text is null) return current;
            if (System.Enum.TryParse<T>(text, true, out var parsed) && System.Enum.IsDefined(parsed))
                return Record(field, current, parsed);
            Error(field, "enum.invalid", "Choose a value from the dropdown.");
            return current;
        }

        public DateOnly? Date(string field, DateOnly? current)
        {
            var text = Text(field);
            if (text is null) return current;
            if (text == "#CLEAR") return Record<DateOnly?>(field, current, null);
            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Record<DateOnly?>(field, current, date);
            if (Cell(field) is { DataType: XLDataType.DateTime } cell && cell.TryGetValue<DateTime>(out var excelDate))
                return Record<DateOnly?>(field, current, DateOnly.FromDateTime(excelDate));
            Error(field, "date.invalid", "Use an Excel date or yyyy-MM-dd.");
            return current;
        }

        public bool YesNo(string field, bool current)
        {
            var text = Text(field)?.ToUpperInvariant();
            if (text is null) return current;
            if (text is "YES" or "TRUE" or "NO" or "FALSE") return Record(field, current, text is "YES" or "TRUE");
            Error(field, "boolean.invalid", "Enter Yes or No.");
            return current;
        }

        public decimal? Decimal(string field, decimal? current)
        {
            var text = Text(field);
            if (text is null) return current;
            if (text == "#CLEAR") return Record<decimal?>(field, current, null);
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                return Record<decimal?>(field, current, value);
            Error(field, "number.invalid", "Enter a decimal number.");
            return current;
        }

        public Guid? RecordId(string field)
        {
            var text = Text(field);
            if (text is null) return null;
            if (Guid.TryParse(text, out var id) && id != Guid.Empty) return id;
            Error(field, "child.invalid_id", "Enter the stable record ID of a child of this employee, or leave it blank to insert.");
            return null;
        }

        public T Record<T>(string field, T before, T after, bool redact = false)
        {
            if (!EqualityComparer<T>.Default.Equals(before, after))
                Changes.Add(new(field, redact ? null : Convert.ToString(before, CultureInfo.InvariantCulture),
                    redact ? null : Convert.ToString(after, CultureInfo.InvariantCulture)));
            return after;
        }

        public T AutoRecord<T>(string field, T before, T after)
        {
            AutomaticChanges.Add(field);
            return Record(field, before, after);
        }

        public void Validate<T>(IValidator<T> validator, T request)
        {
            foreach (var failure in validator.Validate(request).Errors)
            {
                var header = columns.Keys.FirstOrDefault(x => x.Replace(" ", "").TrimEnd('*')
                    .Equals(failure.PropertyName, StringComparison.OrdinalIgnoreCase)) ?? failure.PropertyName;
                Error(header, "field.invalid", failure.ErrorMessage);
            }
        }
    }
}
