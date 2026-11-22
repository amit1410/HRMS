using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed partial class EmployeeBulkUpdateService
{
    private static readonly string[] PreviousFields =
        ["Previous Employment ID", "Company *", "Designation", "Location", "Employment Type", "Tenure From", "Tenure Till", "Document Of Proof"];

    private static readonly string[] SupervisorCodeFields =
        ["L2 Manager Code", "L3 Manager Code", "L4 Manager Code", "L5 Manager Code", "Time Manager Code", "ERO Code", "CHRO Manager Code"];
    private static readonly string[] SupervisorFields = ["Supervisor Record ID", ..SupervisorCodeFields];

    private static readonly string[] EducationFields =
        ["Education Record ID", "Education Level", "Qualification *", "University", "Institute", "Education Type",
            "Area Of Specialization", "Year Of Passing", "Score", "Document Of Proof"];

    private void AddEducation(IEnumerable<PatchRow> rows, Employee? employee, List<Mutation> operations, Guid tenantId)
    {
        var ids = new HashSet<Guid>();
        var identities = new HashSet<(string Level, string Qualification, string? Institute, int? Year)>();
        foreach (var row in rows)
        {
            var id = row.RecordId("Education Record ID");
            var current = id.HasValue ? employee?.EducationRecords.SingleOrDefault(x => x.Id == id) : null;
            if (id.HasValue && (current is null || !ids.Add(id.Value)))
            {
                row.Error("Education Record ID", "child.invalid_id", "Use an ID belonging to this employee, at most once per workbook. Leave it blank to insert.");
                continue;
            }
            var request = new EmployeeEducationRequest
            {
                EducationLevel = row.Required("Education Level", current?.EducationLevel ?? ""),
                Qualification = row.Required("Qualification *", current?.Qualification ?? ""),
                University = row.Optional("University", current?.University, 200),
                Institute = row.Optional("Institute", current?.Institute, 200),
                EducationType = row.Enum("Education Type", current?.EducationType ?? EducationType.FullTime),
                AreaOfSpecialization = row.Optional("Area Of Specialization", current?.AreaOfSpecialization, 200),
                YearOfPassing = row.Integer("Year Of Passing", current?.YearOfPassing),
                Score = row.Optional("Score", current?.Score, 50),
                DocumentOfProof = row.Optional("Document Of Proof", current?.DocumentOfProof, 500, redact: true)
            };
            var level = Key(request.EducationLevel);
            var qualification = Key(request.Qualification);
            var institute = request.Institute?.ToUpperInvariant();
            var excludedId = id.GetValueOrDefault();
            if (!identities.Add((level, qualification, institute, request.YearOfPassing)) ||
                employee?.EducationRecords.Any(x => x.Id != id && Key(x.EducationLevel) == level &&
                    Key(x.Qualification) == qualification && x.Institute?.ToUpperInvariant() == institute &&
                    x.YearOfPassing == request.YearOfPassing) == true)
                row.Error("Qualification *", "child.duplicate", "This education record already exists. Use its record ID to update it.");
            if (current is not null && row.Changes.Count == 0) continue;
            if (request.EducationLevel.Length > 100)
                row.Error("Education Level", "field.length", "Use 100 characters or fewer.");
            row.Validate(educationValidator, request);
            Func<DateTime, CancellationToken, Task<bool>>? version = current is null ? null :
                (cutoff, ct) => SameVersion(db.EmployeeEducationRecords.Where(x => x.TenantId == tenantId && x.EmployeeId == employee!.Id),
                    current, cutoff, ct);
            operations.Add(new("Education", nameof(EmployeeEducation), current is null,
                current is null ? [new(null, null, null)] : row.Changes.ToArray(), version,
                async (employeeId, _, ct) =>
                {
                    if (await db.EmployeeEducationRecords.AnyAsync(x => x.TenantId == tenantId && x.EmployeeId == employeeId &&
                        x.Id != excludedId && x.EducationLevel.ToUpper() == level && x.Qualification.ToUpper() == qualification &&
                        (x.Institute == null ? null : x.Institute.ToUpper()) == institute && x.YearOfPassing == request.YearOfPassing, ct))
                        return Result<Guid>.Conflict("This education record already exists. Use its record ID to update it.");
                    var result = id is Guid recordId
                        ? await education.UpdateAsync(employeeId, recordId, request, ct)
                        : await education.CreateAsync(employeeId, request, ct);
                    return Reference(result, x => x.Id);
                }));
        }
    }

    private void AddPreviousEmployment(IEnumerable<PatchRow> rows, Employee? employee, List<Mutation> operations, Guid tenantId)
    {
        var ids = new HashSet<Guid>();
        var identities = new HashSet<(string, DateOnly?, DateOnly?)>();
        foreach (var row in rows)
        {
            var id = row.RecordId("Previous Employment ID");
            var current = id.HasValue ? employee?.PreviousEmployments.SingleOrDefault(x => x.Id == id) : null;
            if (id.HasValue && (current is null || !ids.Add(id.Value)))
            {
                row.Error("Previous Employment ID", "child.invalid_id", "Use an ID belonging to this employee, at most once per workbook. Leave it blank to insert.");
                continue;
            }
            var request = new EmployeePreviousEmploymentRequest
            {
                Company = row.Required("Company *", current?.Company ?? ""),
                Designation = row.Optional("Designation", current?.Designation, 200),
                Location = row.Optional("Location", current?.Location, 200),
                EmploymentType = row.Enum("Employment Type", current?.EmploymentType ?? EmploymentType.FullTime),
                TenureFrom = row.Date("Tenure From", current?.TenureFrom),
                TenureTill = row.Date("Tenure Till", current?.TenureTill),
                DocumentOfProof = row.Optional("Document Of Proof", current?.DocumentOfProof, 500, redact: true)
            };
            var company = Key(request.Company);
            var excludedId = id.GetValueOrDefault();
            if (!identities.Add((company, request.TenureFrom, request.TenureTill)) ||
                employee?.PreviousEmployments.Any(x => x.Id != id && Key(x.Company) == company &&
                    x.TenureFrom == request.TenureFrom && x.TenureTill == request.TenureTill) == true)
                row.Error("Company *", "child.duplicate", "This company and tenure already identify a record. Use its record ID to update it.");
            if (current is not null && row.Changes.Count == 0) continue;
            if (request.TenureFrom > request.TenureTill)
                row.Error("Tenure Till", "date.order", "Tenure Till must be on or after Tenure From.");
            row.Validate(previousEmploymentValidator, request);

            Func<DateTime, CancellationToken, Task<bool>>? version = current is null ? null :
                (cutoff, ct) => SameVersion(db.EmployeePreviousEmployments.Where(x => x.TenantId == tenantId && x.EmployeeId == employee!.Id),
                    current, cutoff, ct);
            operations.Add(new("PreviousEmployment", nameof(EmployeePreviousEmployment), current is null,
                current is null ? [new(null, null, null)] : row.Changes.ToArray(), version,
                async (employeeId, _, ct) =>
                {
                    if (await db.EmployeePreviousEmployments.AnyAsync(x => x.TenantId == tenantId && x.EmployeeId == employeeId &&
                        x.Id != excludedId && x.Company.ToUpper() == company &&
                        x.TenureFrom == request.TenureFrom && x.TenureTill == request.TenureTill, ct))
                        return Result<Guid>.Conflict("This previous employment already exists. Use its record ID to update it.");
                    var result = id is Guid recordId
                        ? await previousEmployment.UpdateAsync(employeeId, recordId, request, ct)
                        : await previousEmployment.CreateAsync(employeeId, request, ct);
                    return Reference(result, x => x.Id);
                }));
        }
    }

    private void AddSupervisors(IEnumerable<PatchRow> rows, Employee? employee, ImportReferences references, List<Mutation> operations, Guid tenantId)
    {
        var candidates = rows.Take(2).ToArray();
        if (candidates.Length == 0) return;
        var row = candidates[0];
        if (candidates.Length > 1)
        {
            candidates[1].Error("Employee Code", "child.duplicate", "Use one supervisor assignment row per employee.");
            return;
        }
        var current = employee?.Supervisor;
        var id = row.RecordId("Supervisor Record ID");
        if (id.HasValue && id != current?.Id)
        {
            row.Error("Supervisor Record ID", "child.invalid_id", "Use the ID of this employee's supervisor record or leave it blank.");
            return;
        }

        var request = new EmployeeSupervisorRequest
        {
            L2ManagerId = Resolve("L2 Manager Code", current?.L2ManagerId),
            L3ManagerId = Resolve("L3 Manager Code", current?.L3ManagerId),
            L4ManagerId = Resolve("L4 Manager Code", current?.L4ManagerId),
            L5ManagerId = Resolve("L5 Manager Code", current?.L5ManagerId),
            TimeManagerId = Resolve("Time Manager Code", current?.TimeManagerId),
            EroId = Resolve("ERO Code", current?.EroId),
            ChroManagerId = Resolve("CHRO Manager Code", current?.ChroManagerId),
            L2ManagerCode = Keep("L2 Manager Code", current?.L2ManagerCode), L2ManagerName = Keep("L2 Manager Code", current?.L2ManagerName),
            L3ManagerCode = Keep("L3 Manager Code", current?.L3ManagerCode), L3ManagerName = Keep("L3 Manager Code", current?.L3ManagerName),
            L4ManagerCode = Keep("L4 Manager Code", current?.L4ManagerCode), L4ManagerName = Keep("L4 Manager Code", current?.L4ManagerName),
            L5ManagerCode = Keep("L5 Manager Code", current?.L5ManagerCode), L5ManagerName = Keep("L5 Manager Code", current?.L5ManagerName),
            TimeManagerCode = Keep("Time Manager Code", current?.TimeManagerCode), TimeManagerName = Keep("Time Manager Code", current?.TimeManagerName),
            EroCode = Keep("ERO Code", current?.EroCode), EroName = Keep("ERO Code", current?.EroName),
            ChroManagerCode = Keep("CHRO Manager Code", current?.ChroManagerCode), ChroManagerName = Keep("CHRO Manager Code", current?.ChroManagerName)
        };
        if (row.Changes.Count == 0) return;
        row.Validate(supervisorValidator, request);
        Func<DateTime, CancellationToken, Task<bool>>? version = employee is null ? null :
            (cutoff, ct) => SameOptionalVersion(db.EmployeeSupervisors.Where(x => x.TenantId == tenantId && x.EmployeeId == employee.Id),
                current, cutoff, ct);
        operations.Add(new("Supervisor", nameof(EmployeeSupervisor), current is null, row.Changes.ToArray(), version,
            async (employeeId, _, ct) => Reference(await supervisors.UpsertAdditionalAsync(employeeId, request, ct), x => x.Id)));

        Guid? Resolve(string field, Guid? value)
        {
            var resolved = references.Resolve(row, field, value);
            if (resolved is not null && resolved == employee?.Id)
                row.Error(field, "employee.self_reference", "An employee cannot be assigned as their own supervisor.");
            return resolved;
        }

        string? Keep(string field, string? value) => row.Text(field) is null ? value :
            row.Text(field) == "#CLEAR" && value is not null && row.Changes.All(change => change.Field != field)
                ? row.Record<string?>(field, value, null, redact: true) : null;
    }
}
