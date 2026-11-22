using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed partial class EmployeeBulkUpdateService
{
    private static readonly string[] PositionFields =
        ["Employment Effective From *", "Holding Company Code", "LOB Code", "Organization Code", "Department Code *",
            "Sub Department Code", "Section Code", "Sub Section Code", "Function Code", "Sub Function Code", "Grade Code",
            "Designation Code *", "Employee Type Code", "Country Location Code", "Work Location Code", "Cost Center Code",
            "Manager Employee Code", "Position Change Reason Code", "Employment Change Reason *", "Change Reason Description",
            "Business Role", "Grade Level", "Career Group", "Employment Type *", "Employment Status"];

    private void AddPosition(PatchRow row, Employee employee, ImportReferences references, List<Mutation> operations)
    {
        const string dateField = "Employment Effective From *";
        const string reasonField = "Employment Change Reason *";
        if (!row.HasValues(PositionFields)) return;
        row.ResetChanges();
        var effectiveFrom = row.Date(dateField, null);
        var reason = row.Enum(reasonField, EmploymentChangeReason.Unspecified);
        if (effectiveFrom is null || reason is EmploymentChangeReason.Unspecified or EmploymentChangeReason.NewJoining)
        {
            if (effectiveFrom is null)
                row.Error(dateField, "field.required", "Enter the position change's effective date.");
            if (reason is EmploymentChangeReason.Unspecified or EmploymentChangeReason.NewJoining)
                row.Error(reasonField, "employment.reason", "Choose a reason for an existing employee.");
            return;
        }
        var history = employee.EmploymentHistory;
        var snapshots = history.Where(h => h.EffectiveFrom <= effectiveFrom &&
            (h.EffectiveTo is null || h.EffectiveTo >= effectiveFrom)).ToArray();
        var canChangeHistory = authorization.HasAnyPermission(Permissions.EmploymentHistory.Change);
        if (snapshots.Length != 1)
        {
            if (!canChangeHistory)
                row.Error(reasonField, "authorization.employment_denied", "Employment History Change permission is required.");
            else if (history.Count == 0)
                row.Error(dateField, "employment.history_missing", "This employee has no position history. Record the initial position in Employment History before importing a transfer.");
            else if (snapshots.Length == 0)
            {
                var previous = history.Where(h => h.EffectiveTo < effectiveFrom).MaxBy(h => h.EffectiveTo);
                var next = history.Where(h => h.EffectiveFrom > effectiveFrom).MinBy(h => h.EffectiveFrom);
                var ranges = new[] { previous, next }.OfType<EmployeeEmploymentHistory>().Select(PositionRange);
                row.Error(dateField, "employment.date_uncovered", $"No position covers {PositionDate(effectiveFrom.Value)}. " +
                    $"Nearest position range(s): {string.Join(", ", ranges)}. Choose a covered date or review Employment History.");
            }
            else
            {
                var ranges = snapshots.OrderBy(h => h.EffectiveFrom).ThenBy(h => h.EffectiveTo).Take(2).Select(PositionRange);
                row.Error(dateField, "employment.history_overlap", $"Multiple positions cover {PositionDate(effectiveFrom.Value)}. " +
                    $"Conflicting ranges include {string.Join(", ", ranges)}. Resolve the overlap in Employment History before importing.");
            }
            return;
        }

        var current = snapshots[0];
        row.ResetChanges();
        var holdingCompanyId = references.Resolve(row, "Holding Company Code", current.HoldingCompanyId);
        var lobId = references.Resolve(row, "LOB Code", current.LobId);
        var organisationId = references.Resolve(row, "Organization Code", current.OrganisationId);
        var departmentId = references.Resolve(row, "Department Code *", current.DepartmentId, canClear: false);
        var subDepartmentId = references.ResolveDependent(row, "Sub Department Code", current.SubDepartmentId, departmentId);
        var sectionId = references.ResolveDependent(row, "Section Code", current.SectionId, subDepartmentId);
        var subSectionId = references.ResolveDependent(row, "Sub Section Code", current.SubSectionId, sectionId);
        var functionId = references.Resolve(row, "Function Code", current.FunctionId);
        var subFunctionId = references.ResolveDependent(row, "Sub Function Code", current.SubFunctionId, functionId);
        var request = new EmploymentChangeRequest
        {
            EffectiveFrom = effectiveFrom.Value,
            ChangeReason = reason,
            HoldingCompanyId = holdingCompanyId,
            LobId = lobId,
            OrganisationId = organisationId,
            DepartmentId = departmentId,
            SubDepartmentId = subDepartmentId,
            SectionId = sectionId,
            SubSectionId = subSectionId,
            FunctionId = functionId,
            SubFunctionId = subFunctionId,
            GradeId = references.Resolve(row, "Grade Code", current.GradeId),
            DesignationId = references.Resolve(row, "Designation Code *", current.DesignationId, canClear: false),
            EmployeeTypeId = references.Resolve(row, "Employee Type Code", current.EmployeeTypeId),
            CountryLocationId = references.Resolve(row, "Country Location Code", current.CountryLocationId),
            WorkLocationId = references.Resolve(row, "Work Location Code", current.WorkLocationId),
            CostCenterId = references.Resolve(row, "Cost Center Code", current.CostCenterId),
            ManagerId = references.Resolve(row, "Manager Employee Code", current.ManagerId, canClear: reason == EmploymentChangeReason.ManagerChange),
            PositionChangeReasonId = references.Resolve(row, "Position Change Reason Code", current.PositionChangeReasonId),
            ChangeReasonDescription = row.Optional("Change Reason Description", current.ChangeReasonDescription, 500),
            BusinessRole = row.Optional("Business Role", current.BusinessRole, 200),
            GradeLevel = row.Optional("Grade Level", current.GradeLevel, 50),
            CareerGroup = row.Optional("Career Group", current.CareerGroup),
            EmploymentType = row.Enum("Employment Type *", current.EmploymentType),
            EmploymentStatus = row.Enum("Employment Status", current.EmploymentStatus)
        };
        if (row.Changes.Count == 0) return;
        if (!canChangeHistory)
        {
            row.Error(reasonField, "authorization.employment_denied", "Employment History Change permission is required.");
            return;
        }
        if (effectiveFrom < DateOnly.FromDateTime(clock.GetUtcNow().DateTime))
            row.Error(dateField, "employment.past_date", "Employment changes may not be effective-dated in the past.");
        if (current.EffectiveFrom == effectiveFrom && reason != EmploymentChangeReason.Correction)
            row.Error(dateField, "employment.date_conflict", $"A position already starts on this date ({PositionRange(current)}). Use Correction only to correct that record, or choose a later covered date.");
        if (request.ManagerId == employee.Id)
            row.Error("Manager Employee Code", "employee.self_reference", "An employee cannot be their own manager.");
        if (row.Text("Grade Level") == "#CLEAR" && request.GradeId.HasValue)
            row.Error("Grade Level", "field.clear_unsupported", "Grade level defaults to the assigned grade. Clear the grade to leave it blank.");
        if (request.WorkLocationId.HasValue && !request.CountryLocationId.HasValue)
            row.Error("Country Location Code", "master.required", "A country is required when a work location is selected.");
        references.CheckParent(row, "LOB Code", request.LobId, request.HoldingCompanyId);
        references.CheckParent(row, "Sub Department Code", request.SubDepartmentId, request.DepartmentId);
        references.CheckParent(row, "Section Code", request.SectionId, request.SubDepartmentId);
        references.CheckParent(row, "Sub Section Code", request.SubSectionId, request.SectionId);
        references.CheckParent(row, "Sub Function Code", request.SubFunctionId, request.FunctionId);
        row.Validate(positionValidator, request);

        var versions = employee.EmploymentHistory.ToDictionary(h => h.Id, Version);
        operations.Add(new("EmploymentHistory", nameof(EmployeeEmploymentHistory), true, row.Changes.ToArray(),
            async (cutoff, ct) =>
            {
                var actual = await db.EmployeeEmploymentHistory.AsNoTracking()
                    .Where(h => h.TenantId == employee.TenantId && h.EmployeeId == employee.Id && !h.IsSuperseded)
                    .Select(h => new { h.Id, Version = h.ModifiedDate ?? h.CreatedDate }).ToListAsync(ct);
                return actual.Count == versions.Count && actual.All(h =>
                    h.Version <= cutoff && versions.TryGetValue(h.Id, out var version) && version == h.Version);
            },
            async (id, actor, ct) => Reference(await employment.CreateChangeAsync(id, request, actor.ToString("D"), ct), x => x.Id),
            RequiresEmploymentChange: true, EffectiveDate: effectiveFrom));
    }

    private static string PositionDate(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string PositionRange(EmployeeEmploymentHistory history) =>
        $"{PositionDate(history.EffectiveFrom)} through {(history.EffectiveTo is { } end ? PositionDate(end) : "open-ended")}";
}
