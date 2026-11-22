using System.Globalization;
using ClosedXML.Excel;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Common;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed partial class EmployeeBulkUpdateService
{
    internal static readonly string[] EmploymentFields =
        ["Confirmation Date", "Referred By Employee Code", "Notice Period", "Notice Period Unit",
            "Notice Start Date", "Notice End Date", "Notice Status"];
    private static readonly string[] AdditionalInfoFields = ["Division", "PA/PSA", "Additional Employee Code", "Contract ID"];
    internal static readonly string[] SupplementalFields = [..EmploymentFields, ..AdditionalInfoFields];

    private static readonly string[] ContactFields =
        ["Official Email", "Personal Email", "Alternate Email", "Official Phone", "Personal Phone",
            "Emergency Number", "Same As Current Address"];

    internal async Task<IReadOnlyList<ValidatedEmployeeOnboardingRow>> PlanCreateSupplementsAsync(
        XLWorkbook workbook, IXLWorksheet sheet, IReadOnlyDictionary<string, int> columns, int[] rowNumbers,
        SortedDictionary<int, List<EmployeeBulkUploadIssue>> issues, IReadOnlyList<ValidatedEmployeeOnboardingRow> validRows,
        Guid tenantId, IReadOnlySet<string>? updateCodes, CancellationToken ct)
    {
        var parents = rowNumbers.Select(number => new PatchRow(sheet, number, columns, issues.GetValueOrDefault(number) ?? []))
            .ToArray();
        var byCode = parents.Where(x => x.Text("Manual Employee Code") is not null)
            .ToLookup(x => Key(x.Text("Manual Employee Code")!), StringComparer.Ordinal);
        var workbookIssues = new List<EmployeeBulkUploadIssue>();
        var previous = ReadChildren(workbook, "EmployeePreviousEmployment", PreviousFields, byCode, workbookIssues, updateCodes, creating: true);
        var supervisor = ReadChildren(workbook, "EmployeeSupervisors", SupervisorFields, byCode, workbookIssues, updateCodes, creating: true);
        var educationRows = ReadChildren(workbook, "EmployeeEducation", EducationFields, byCode, workbookIssues, updateCodes, creating: true);
        if (workbookIssues.Count > 0)
        {
            issues[1] = workbookIssues;
            return [];
        }

        var references = await LoadReferencesAsync(parents.Concat(supervisor.SelectMany(x => x)).ToArray(), tenantId, ct,
            includePositionAndBirth: false);
        var validByNumber = validRows.ToDictionary(x => x.ExcelRowNumber);
        var supplemented = new List<ValidatedEmployeeOnboardingRow>(validRows.Count);
        foreach (var parent in parents)
        {
            ct.ThrowIfCancellationRequested();
            if (validByNumber.TryGetValue(parent.Number, out var validated) && parent.Issues.Count == 0)
            {
                var code = Key(parent.Text("Manual Employee Code") ?? "");
                var operations = new List<Mutation>();
                AddEmploymentDetails(parent, null, references, operations, tenantId);
                AddPreviousEmployment(previous[code], null, operations, tenantId);
                AddSupervisors(supervisor[code], null, references, operations, tenantId);
                AddEducation(educationRows[code], null, operations, tenantId);
                AddAdditionalInfo(parent, null, operations, tenantId);
                if (parent.Issues.Count == 0)
                {
                    supplemented.Add(operations.Count == 0 ? validated : validated with
                    {
                        Supplement = new(operations.Any(x => x.RequiresEmploymentChange),
                            (id, employeeCode, batch, actor, token) =>
                                ApplyMutationsAsync(id, employeeCode, operations, batch, actor, DateTime.MaxValue, token))
                    });
                }
            }
            if (parent.Issues.Count > 0) issues[parent.Number] = parent.Issues;
        }
        return supplemented;
    }

    private void AddContact(PatchRow row, Employee employee, List<Mutation> operations)
    {
        if (!row.HasValues(ContactFields)) return;
        row.ResetChanges();
        var current = employee.Contact;
        var email = current?.OfficialEmail ?? (employee.Email.EndsWith("@placeholder.local", StringComparison.OrdinalIgnoreCase)
            ? null : employee.Email);
        var request = new EmployeeContactRequest
        {
            OfficialEmail = row.Required("Official Email", email ?? "", redact: true),
            PersonalEmail = row.Optional("Personal Email", current?.PersonalEmail, 256, redact: true),
            AlternateEmail = row.Optional("Alternate Email", current?.AlternateEmail, 256, redact: true),
            OfficialPhone = row.Identifier("Official Phone", current?.OfficialPhone ?? employee.Phone),
            PersonalPhone = row.Identifier("Personal Phone", current?.PersonalPhone),
            EmergencyNumber = row.Identifier("Emergency Number", current?.EmergencyNumber),
            SameAsCurrentAddress = row.YesNo("Same As Current Address", current?.SameAsCurrentAddress ?? false)
        };
        if (request.OfficialEmail?.Length > 256)
            row.Error("Official Email", "field.length", "Use 256 characters or fewer.");
        if (row.Changes.Count == 0) return;
        row.Validate(contactValidator, request);
        operations.Add(Mutation.Update("Contact", nameof(EmployeeContact), row,
            (cutoff, ct) => SameOptionalVersion(db.EmployeeContacts.Where(x => x.TenantId == employee.TenantId && x.EmployeeId == employee.Id),
                current, cutoff, ct),
            async ct => Reference(await contacts.UpsertAsync(employee.Id, request, ct, preserveLegacyPhone: false), x => x.Id)));
    }

    private static bool HasEmploymentDetails(PatchRow row) =>
        row.Text("Job Status *") is not null || row.HasValues(EmploymentFields);

    private void AddEmploymentDetails(PatchRow row, Employee? employee, ImportReferences references, List<Mutation> operations, Guid tenantId)
    {
        if (!row.HasValues(EmploymentFields) && (employee is null || row.Text("Job Status *") is null)) return;
        row.ResetChanges();
        var current = employee?.Employment;
        var status = employee?.JobStatus;
        var requestedStatus = employee is not null && row.Text("Job Status *") is { } requested &&
            !string.Equals(status, requested, StringComparison.OrdinalIgnoreCase)
            ? row.Required("Job Status *", status ?? "") : null;
        var request = new EmployeeEmploymentRequest
        {
            ConfirmationDate = row.Date("Confirmation Date", current?.ConfirmationDate),
            JobStatus = requestedStatus,
            ReferredByEmployeeId = references.Resolve(row, "Referred By Employee Code", current?.ReferredByEmployeeId),
            NoticePeriod = row.Integer("Notice Period", current?.NoticePeriod),
            NoticePeriodUnit = row.Optional("Notice Period Unit", current?.NoticePeriodUnit, 10),
            NoticeStartDate = row.Date("Notice Start Date", current?.NoticeStartDate),
            NoticeEndDate = row.Date("Notice End Date", current?.NoticeEndDate),
            NoticeStatus = row.Enum("Notice Status", current?.NoticeStatus ?? NoticePeriodStatus.NotServing)
        };
        if (row.Changes.Count == 0) return;
        if (!authorization.HasAnyPermission(Permissions.EmploymentHistory.Change))
            row.Error("Employment", "authorization.employment_denied", "Employment History Change permission is required.");
        if (request.ReferredByEmployeeId is not null && (request.ReferredByEmployeeId == employee?.Id ||
            row.Text("Referred By Employee Code") is { } referrerCode &&
            string.Equals(referrerCode, row.Text("Manual Employee Code"), StringComparison.OrdinalIgnoreCase)))
            row.Error("Referred By Employee Code", "employee.self_reference", "An employee cannot refer themselves.");
        row.Validate(employmentDetailsValidator, request);
        Func<DateTime, CancellationToken, Task<bool>>? version = employee is null ? null :
            (cutoff, ct) => SameOptionalVersion(db.EmployeeEmployments.Where(x => x.TenantId == tenantId && x.EmployeeId == employee.Id),
                current, cutoff, ct);
        operations.Add(new("Employment", nameof(EmployeeEmployment), employee is null, row.Changes.ToArray(), version,
            async (id, _, ct) => Reference(await employment.UpsertEmploymentAsync(id, request, ct), x => x.Id),
            RequiresEmploymentChange: true));
    }

    private static Task<bool> SameOptionalVersion<T>(IQueryable<T> query, T? current, DateTime cutoff, CancellationToken ct)
        where T : BaseEntity => current is null ? HasNoRecordAsync(query, ct) : SameVersion(query, current, cutoff, ct);

    private static async Task<bool> HasNoRecordAsync<T>(IQueryable<T> query, CancellationToken ct) where T : BaseEntity =>
        !await query.AsNoTracking().AnyAsync(ct);

    private void AddAdditionalInfo(PatchRow row, Employee? employee, List<Mutation> operations, Guid tenantId)
    {
        if (!row.HasValues(AdditionalInfoFields)) return;
        row.ResetChanges();
        var current = employee?.AdditionalInfo;
        var request = new EmployeeAdditionalInfoRequest
        {
            Division = row.Optional("Division", current?.Division, 200),
            PaPsa = row.Identifier("PA/PSA", current?.PaPsa, maxLength: 100),
            AdditionalEmployeeCode = row.Identifier("Additional Employee Code", current?.AdditionalEmployeeCode),
            ContractId = row.Identifier("Contract ID", current?.ContractId, maxLength: 100)
        };
        if (row.Changes.Count == 0) return;
        row.Validate(additionalInfoValidator, request);
        Func<DateTime, CancellationToken, Task<bool>>? version = employee is null ? null :
            (cutoff, ct) => SameOptionalVersion(db.EmployeeAdditionalInfo.Where(x => x.TenantId == tenantId && x.EmployeeId == employee.Id),
                current, cutoff, ct);
        operations.Add(new("AdditionalInfo", nameof(EmployeeAdditionalInfo), current is null, row.Changes.ToArray(), version,
            async (id, _, ct) => Reference(await additionalInfo.UpsertAsync(id, request, ct), x => x.Id)));
    }

    private sealed partial class PatchRow
    {
        public int? Integer(string field, int? current)
        {
            var text = Text(field);
            if (text is null) return current;
            if (text == "#CLEAR") return Record<int?>(field, current, null);
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                return Record<int?>(field, current, value);
            Error(field, "number.invalid", "Enter a whole number.");
            return current;
        }
    }
}
