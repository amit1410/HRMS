using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Domain.Common;
using Microsoft.EntityFrameworkCore;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;

namespace HRMS.Application.Services;

internal sealed record LeaveApplicability(Guid Id, Gender? Gender, IReadOnlyDictionary<string, Guid[]> Values)
{
    internal static readonly Dimension[] Dimensions =
    [
        new("holdingCompanyId", r => r.HoldingCompanyId, s => s.HoldingCompanyId, (s, v) => s.HoldingCompanyId = v, e => e.HoldingCompanyId),
        new("lobId", r => r.LobId, s => s.LobId, (s, v) => s.LobId = v, e => e.LobId),
        new("organisationId", r => r.OrganisationId, s => s.OrganisationId, (s, v) => s.OrganisationId = v, e => e.OrganisationId),
        new("departmentId", r => r.DepartmentId, s => s.DepartmentId, (s, v) => s.DepartmentId = v, e => e.DepartmentId),
        new("subDepartmentId", r => r.SubDepartmentId, s => s.SubDepartmentId, (s, v) => s.SubDepartmentId = v, e => e.SubDepartmentId),
        new("sectionId", r => r.SectionId, s => s.SectionId, (s, v) => s.SectionId = v, e => e.SectionId),
        new("subSectionId", r => r.SubSectionId, s => s.SubSectionId, (s, v) => s.SubSectionId = v, e => e.SubSectionId),
        new("functionId", r => r.FunctionId, s => s.FunctionId, (s, v) => s.FunctionId = v, e => e.FunctionId),
        new("subFunctionId", r => r.SubFunctionId, s => s.SubFunctionId, (s, v) => s.SubFunctionId = v, e => e.SubFunctionId),
        new("gradeId", r => r.GradeId, s => s.GradeId, (s, v) => s.GradeId = v, e => e.GradeId),
        new("designationId", r => r.DesignationId, s => s.DesignationId, (s, v) => s.DesignationId = v, e => e.DesignationId),
        new("employeeTypeId", r => r.EmployeeTypeId, s => s.EmployeeTypeId, (s, v) => s.EmployeeTypeId = v, e => e.EmployeeTypeId),
        new("countryLocationId", r => r.CountryLocationId, s => s.CountryLocationId, (s, v) => s.CountryLocationId = v, e => e.CountryLocationId),
        new("workLocationId", r => r.WorkLocationId, s => s.WorkLocationId, (s, v) => s.WorkLocationId = v, e => e.WorkLocationId),
        new("costCenterId", r => r.CostCenterId, s => s.CostCenterId, (s, v) => s.CostCenterId = v, e => e.CostCenterId),
    ];

    internal sealed record Dimension(
        string Key,
        Func<LeaveApplicabilityGroupRequest, Guid?> ReadLegacyRequest,
        Func<LeavePolicyApplicabilitySet, Guid?> Read,
        Action<LeavePolicyApplicabilitySet, Guid> Write,
        Func<EffectiveEmploymentSnapshot, Guid?> ReadEmployment);

    internal static Guid GroupId(LeavePolicyApplicabilitySet row) => row.SelectionGroupId ?? row.Id;

    internal static IEnumerable<LeaveApplicability> ReadGroups(IEnumerable<LeavePolicyApplicabilitySet> rows) =>
        rows.GroupBy(GroupId).Select(group => new LeaveApplicability(group.Key, group.First().Gender,
            Dimensions.Select(field => (field.Key, Ids: group.Select(field.Read).OfType<Guid>().Distinct().Order().ToArray()))
                .Where(field => field.Ids.Length > 0).ToDictionary(field => field.Key, field => field.Ids)));

    internal static LeaveApplicability FromRequest(LeaveApplicabilityGroupRequest request)
    {
        var values = request.SelectedValues is { } supplied
            ? supplied.Where(field => field.Value is { Length: > 0 })
                .ToDictionary(field => field.Key, field => field.Value.Distinct().Order().ToArray())
            : Dimensions.Where(field => field.ReadLegacyRequest(request).HasValue)
                .ToDictionary(field => field.Key, field => new[] { field.ReadLegacyRequest(request)!.Value });
        return new(Guid.NewGuid(), request.Gender, values);
    }

    internal Guid[] For(string field) => Values.TryGetValue(field, out var ids) ? ids : [];

    internal Guid? Single(string field) => For(field) is [var id] ? id : null;

    internal int Specificity => Values.Count + (Gender.HasValue ? 1 : 0);

    internal bool Matches(EffectiveEmploymentSnapshot employment) =>
        (!Gender.HasValue || Gender == employment.Gender) && Dimensions.All(field =>
            !Values.TryGetValue(field.Key, out var ids) ||
            (field.ReadEmployment(employment) is Guid value && ids.Contains(value)));

    internal static List<ValidationError> ValidateRequests(IEnumerable<LeaveApplicabilityGroupRequest> groups)
    {
        var errors = new List<ValidationError>();
        foreach (var group in groups)
        {
            if (group is null)
            {
                errors.Add(new("groups", "Every applicability group must be an object."));
                continue;
            }
            if (group.SelectedValues is not { } fields) continue;
            foreach (var (key, ids) in fields)
                if (ids is null || !LeaveApplicability.Dimensions.Any(field => field.Key == key))
                    errors.Add(new("selectedValues", "Every selected field must be a supported applicability field with a list of IDs."));
            foreach (var field in LeaveApplicability.Dimensions)
                if (field.ReadLegacyRequest(group) is Guid legacy &&
                    (!fields.TryGetValue(field.Key, out var ids) || ids is not [var selected] || selected != legacy))
                    errors.Add(new(field.Key, "Legacy and multi-select values must agree when both are supplied."));
        }
        return errors;
    }

    internal static async Task<List<ValidationError>> ValidateGroupsAsync(IHrmsDbContext db, IEnumerable<LeaveApplicability> groups, Guid tenantId, CancellationToken ct)
    {
        var errors = new List<ValidationError>();
        IQueryable<T> TenantMaster<T>(IQueryable<T> source) where T : BaseEntity, ITenantEntity =>
            source.Where(row => row.TenantId == tenantId && EF.Property<bool>(row, "IsActive"));

        foreach (var group in groups)
        {
            async Task Check<T>(string field, IQueryable<T> source, string? parentLabel = null) where T : BaseEntity
            {
                var ids = group.For(field);
                if (ids.Length > 0 && await source.CountAsync(row => ids.Contains(row.Id), ct) != ids.Length)
                    errors.Add(new(field, parentLabel is null ? "Every selected master must belong to this tenant and be active."
                        : $"Every selected master must be active, belong to this tenant, and belong to a selected {parentLabel}."));
            }

            if (group.Gender is Gender gender && !Enum.IsDefined(gender)) errors.Add(new("gender", "Gender is invalid."));
            var holding = group.For("holdingCompanyId").Select(id => (Guid?)id).ToArray();
            var departments = group.For("departmentId");
            var subDepartments = group.For("subDepartmentId").Select(id => (Guid?)id).ToArray();
            var sections = group.For("sectionId").Select(id => (Guid?)id).ToArray();
            var functions = group.For("functionId").Select(id => (Guid?)id).ToArray();
            await Check("holdingCompanyId", TenantMaster(db.HoldingCompanies));
            await Check("lobId", TenantMaster(db.LinesOfBusiness).Where(row => holding.Length == 0 || holding.Contains(row.HoldingCompanyId)), holding.Length == 0 ? null : "Holding Company");
            await Check("organisationId", TenantMaster(db.Organisations));
            await Check("departmentId", TenantMaster(db.Departments));
            await Check("subDepartmentId", TenantMaster(db.SubDepartments).Where(row => departments.Length == 0 || departments.Contains(row.DepartmentId)), departments.Length == 0 ? null : "Department");
            await Check("sectionId", TenantMaster(db.Sections).Where(row => subDepartments.Length == 0 || subDepartments.Contains(row.SubDepartmentId)), subDepartments.Length == 0 ? null : "Sub Department");
            await Check("subSectionId", TenantMaster(db.SubSections).Where(row => sections.Length == 0 || sections.Contains(row.SectionId)), sections.Length == 0 ? null : "Section");
            await Check("functionId", TenantMaster(db.Functions));
            await Check("subFunctionId", TenantMaster(db.SubFunctions).Where(row => functions.Length == 0 || functions.Contains(row.FunctionId)), functions.Length == 0 ? null : "Function");
            await Check("gradeId", TenantMaster(db.Grades));
            await Check("designationId", TenantMaster(db.Designations));
            await Check("employeeTypeId", TenantMaster(db.EmployeeTypes));
            await Check("countryLocationId", db.Countries);
            await Check("workLocationId", TenantMaster(db.WorkLocations));
            await Check("costCenterId", TenantMaster(db.CostCenters));
        }
        return errors;
    }

    internal IEnumerable<LeavePolicyApplicabilitySet> WriteRows(Guid tenantId, Guid versionId)
    {
        var rowCount = Values.Values.Select(values => values.Length).DefaultIfEmpty(1).Max();
        for (var index = 0; index < rowCount; index++)
        {
            var row = new LeavePolicyApplicabilitySet
            {
                Id = index == 0 ? Id : Guid.NewGuid(),
                SelectionGroupId = rowCount > 1 ? Id : null,
                TenantId = tenantId,
                LeavePolicyVersionId = versionId,
                Gender = Gender
            };
            foreach (var dimension in Dimensions)
                if (Values.TryGetValue(dimension.Key, out var ids) && index < ids.Length)
                    dimension.Write(row, ids[index]);
            yield return row;
        }
    }
}
