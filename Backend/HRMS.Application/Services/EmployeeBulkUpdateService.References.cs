using HRMS.Application.DTOs.Employees;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed partial class EmployeeBulkUpdateService
{
    private sealed record CodeReference(Guid Id, string Code, Guid? ParentId = null);

    private async Task<ImportReferences> LoadReferencesAsync(PatchRow[] rows, Guid tenantId, CancellationToken ct,
        bool includePositionAndBirth = true)
    {
        var result = new ImportReferences();
        var hasPosition = includePositionAndBirth && rows.Any(row => row.HasValues(PositionFields));
        var hasBirth = includePositionAndBirth && rows.Any(row => row.HasValues(["Birth Country Code", "Birth State Code", "Birth City Code"]));
        var employeeFields = new[] { "Referred By Employee Code" }.Concat(SupervisorCodeFields)
            .Concat(hasPosition ? ["Manager Employee Code"] : []).ToArray();
        var codes = rows.SelectMany(row => employeeFields.Select(row.Text)).OfType<string>()
            .Where(x => x != "#CLEAR").Select(Key).Distinct().ToArray();
        if (codes.Length > 0)
        {
            var employees = new List<CodeReference>();
            foreach (var batch in codes.Chunk(400))
                employees.AddRange(await db.Employees.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.EmployeeCode != null && batch.Contains(x.EmployeeCode.ToUpper()))
                    .Select(x => new CodeReference(x.Id, x.EmployeeCode!, null)).ToListAsync(ct));
            var entries = employees.ToLookup(x => x.Code, StringComparer.OrdinalIgnoreCase);
            foreach (var field in employeeFields)
                result.Add(field, entries);
        }

        if (hasPosition || hasBirth)
        {
            var countries = await db.Countries.AsNoTracking().Where(x => x.IsActive)
                .Select(x => new CodeReference(x.Id, x.Code, null)).ToListAsync(ct);
            var entries = countries.ToLookup(x => x.Code, StringComparer.OrdinalIgnoreCase);
            result.Add("Birth Country Code", entries);
            result.Add("Country Location Code", entries);
        }
        if (hasBirth)
        {
            await AddAsync("Birth State Code", db.States.Where(x => x.IsActive)
                .Select(x => new CodeReference(x.Id, x.Code, x.CountryId)));
            await AddAsync("Birth City Code", db.Cities.Where(x => x.IsActive)
                .Select(x => new CodeReference(x.Id, x.Code, x.StateId)));
        }
        if (!hasPosition) return result;

        await AddAsync("Holding Company Code", db.HoldingCompanies.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("LOB Code", db.LinesOfBusiness.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, x.HoldingCompanyId)));
        await AddAsync("Organization Code", db.Organisations.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Department Code *", db.Departments.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Sub Department Code", db.SubDepartments.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, x.DepartmentId)));
        await AddAsync("Section Code", db.Sections.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, x.SubDepartmentId)));
        await AddAsync("Sub Section Code", db.SubSections.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, x.SectionId)));
        await AddAsync("Function Code", db.Functions.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Sub Function Code", db.SubFunctions.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, x.FunctionId)));
        await AddAsync("Grade Code", db.Grades.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Designation Code *", db.Designations.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Employee Type Code", db.EmployeeTypes.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Work Location Code", db.WorkLocations.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Cost Center Code", db.CostCenters.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        await AddAsync("Position Change Reason Code", db.PositionChangeReasons.Where(x => x.TenantId == tenantId && x.IsActive)
            .Select(x => new CodeReference(x.Id, x.Code, null)));
        return result;

        async Task AddAsync(string field, IQueryable<CodeReference> query) =>
            result.Add(field, (await query.ToListAsync(ct)).ToLookup(x => x.Code, StringComparer.OrdinalIgnoreCase));
    }

    private static void ResolveBirthLocation(PatchRow row, EmployeePersonalDetailsRequest request, ImportReferences references)
    {
        if (!row.HasValues(["Birth Country Code", "Birth State Code", "Birth City Code"])) return;
        request.BirthCountryId = references.Resolve(row, "Birth Country Code", request.BirthCountryId);
        request.BirthStateId = references.Resolve(row, "Birth State Code", request.BirthStateId,
            matchParent: true, parent: request.BirthCountryId);
        request.BirthCityId = references.Resolve(row, "Birth City Code", request.BirthCityId,
            matchParent: true, parent: request.BirthStateId);
        references.CheckParent(row, "Birth State Code", request.BirthStateId, request.BirthCountryId);
        references.CheckParent(row, "Birth City Code", request.BirthCityId, request.BirthStateId);
    }

    private sealed class ImportReferences
    {
        private readonly Dictionary<string, ILookup<string, CodeReference>> byCode = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<Guid, Guid?>> parents = new(StringComparer.Ordinal);

        public void Add(string field, ILookup<string, CodeReference> entries)
        {
            byCode.Add(field, entries);
            if (entries.SelectMany(x => x).Any(x => x.ParentId.HasValue))
                parents.Add(field, entries.SelectMany(x => x).ToDictionary(x => x.Id, x => x.ParentId));
        }

        public Guid? Resolve(PatchRow row, string field, Guid? current, bool canClear = true, bool matchParent = false, Guid? parent = null)
        {
            var code = row.Text(field);
            if (code is null) return current;
            if (code == "#CLEAR")
            {
                if (canClear) return row.Record<Guid?>(field, current, null);
                row.Error(field, "field.clear_unsupported", "This field cannot be cleared with this change.");
                return current;
            }
            if (!row.IsText(field))
                row.Error(field, "cell.type", "Store reference codes as text.");
            var matches = byCode.GetValueOrDefault(field)?[code].Where(x => !matchParent || x.ParentId == parent).Take(2).ToArray();
            if (matches is { Length: 1 }) return row.Record<Guid?>(field, current, matches[0].Id);
            row.Error(field, "master.invalid", "Enter a valid and unambiguous reference code for this tenant and parent.");
            return current;
        }

        public Guid? ResolveDependent(PatchRow row, string field, Guid? current, Guid? parent)
        {
            if (row.Text(field) is not null)
                return Resolve(row, field, current, matchParent: true, parent: parent);
            if (!parent.HasValue)
                return row.AutoRecord(field, current, null);
            if (current is Guid existing && parents.TryGetValue(field, out var parentMap) &&
                parentMap.TryGetValue(existing, out var actualParent) && actualParent == parent)
                return current;

            var candidates = byCode.GetValueOrDefault(field)?.SelectMany(group => group)
                .Where(x => x.ParentId == parent).Take(2).ToArray() ?? [];
            return candidates.Length == 1
                ? row.AutoRecord(field, current, candidates[0].Id)
                : row.AutoRecord(field, current, null);
        }

        public void CheckParent(PatchRow row, string field, Guid? child, Guid? parent)
        {
            if (child is Guid id && (!parent.HasValue ||
                parents.TryGetValue(field, out var lookup) && lookup.TryGetValue(id, out var actual) && actual != parent))
                row.Error(field, "master.parent_mismatch", "The retained or selected code does not belong to the selected parent. Supply a matching code or clear the child.");
        }
    }
}
