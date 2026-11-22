using System.Globalization;
using HRMS.Application.DTOs.Employees;
using HRMS.Application.Services;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Tests;

public sealed partial class EmployeeBulkImportExecutionTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task Department_transfer_uses_effective_history_and_updates_current_summary_only_when_effective_today(
        int daysFromToday, bool staleSummary)
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        if (staleSummary)
        {
            var stored = await f.Db.Employees.SingleAsync(e => e.Id == employee.Id);
            stored.DepartmentId = department.Id;
            await f.Db.SaveChangesAsync();
        }
        var effective = today.AddDays(daysFromToday);
        var bytes = DepartmentTransferWorkbook(employee, department, effective);
        var preview = await PreviewDepartmentTransferAsync(f, bytes);
        Assert.Equal("Update", preview.Status);
        Assert.Empty(preview.Issues);

        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        Assert.Equal(1, (await f.Execution.GetStatusAsync(id)).Value!.SucceededRows);
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));

        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var positions = await db.EmployeeEmploymentHistory.Where(h => h.EmployeeId == employee.Id)
            .OrderBy(h => h.EffectiveFrom).ToArrayAsync();
        Assert.Equal(2, positions.Length);
        Assert.Equal((original.Id, original.EffectiveFrom, effective.AddDays(-1), original.DepartmentId),
            (positions[0].Id, positions[0].EffectiveFrom, positions[0].EffectiveTo, positions[0].DepartmentId));
        Assert.Equal((effective, department.Id, original.DesignationId, original.ManagerId),
            (positions[1].EffectiveFrom, positions[1].DepartmentId, positions[1].DesignationId, positions[1].ManagerId));
        Assert.Null(positions[1].EffectiveTo);
        Assert.Equal(daysFromToday == 0 || staleSummary ? department.Id : original.DepartmentId,
            await db.Employees.Where(e => e.Id == employee.Id).Select(e => e.DepartmentId).SingleAsync());
        var resolver = new EffectiveEmploymentResolver(db, f.Tenant);
        Assert.Equal(original.DepartmentId, (await resolver.ResolveAsync(TenantId, employee.Id, effective.AddDays(-1))).Employment!.DepartmentId);
        Assert.Equal(department.Id, (await resolver.ResolveAsync(TenantId, employee.Id, effective)).Employment!.DepartmentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Department_transfer_requires_active_history_even_when_employee_has_a_department_summary(bool retainSuperseded)
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        if (retainSuperseded) original.IsSuperseded = true;
        else f.Db.EmployeeEmploymentHistory.Remove(original);
        await f.Db.SaveChangesAsync();
        Assert.NotNull(employee.DepartmentId);
        var bytes = DepartmentTransferWorkbook(employee, department, today);
        var issue = Assert.Single((await PreviewDepartmentTransferAsync(f, bytes)).Issues);
        Assert.Equal("employment.history_missing", issue.ErrorCode);
        Assert.Contains("initial position", issue.Message);
        Assert.False((await f.PrepareUpdateAsync(bytes)).Succeeded);
        Assert.Equal(retainSuperseded ? 1 : 0, await f.Db.EmployeeEmploymentHistory.CountAsync(h => h.EmployeeId == employee.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Department_transfer_reports_inclusive_overlap_and_hides_ranges_without_employment_permission(bool duplicateStart)
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        var boundary = today.AddDays(2);
        original.EffectiveTo = boundary;
        var conflicting = AddScheduledPosition(f, original, duplicateStart ? original.EffectiveFrom : boundary);
        if (duplicateStart) conflicting.RevisionNumber = original.RevisionNumber + 1;
        await f.Db.SaveChangesAsync();

        var bytes = DepartmentTransferWorkbook(employee, department, boundary);
        var issue = Assert.Single((await PreviewDepartmentTransferAsync(f, bytes)).Issues);
        Assert.Equal("employment.history_overlap", issue.ErrorCode);
        Assert.Contains($"{DateText(original.EffectiveFrom)} through {DateText(boundary)}", issue.Message);
        Assert.Contains($"{DateText(conflicting.EffectiveFrom)} through open-ended", issue.Message);
        Assert.False((await f.PrepareUpdateAsync(bytes)).Succeeded);

        f.SetPermission(Permissions.EmploymentHistory.Change, false);
        issue = Assert.Single((await PreviewDepartmentTransferAsync(f, bytes)).Issues);
        Assert.Equal("authorization.employment_denied", issue.ErrorCode);
        Assert.DoesNotContain(DateText(boundary), issue.Message);
    }

    [Fact]
    public async Task Department_transfer_diagnoses_gaps_same_day_conflicts_and_past_dates()
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        original.EffectiveTo = today;
        var nextStart = today.AddDays(3);
        AddScheduledPosition(f, original, nextStart);
        await f.Db.SaveChangesAsync();

        var gap = Assert.Single((await PreviewDepartmentTransferAsync(f,
            DepartmentTransferWorkbook(employee, department, today.AddDays(1)))).Issues);
        Assert.Equal("employment.date_uncovered", gap.ErrorCode);
        Assert.Contains($"through {DateText(today)}", gap.Message);
        Assert.Contains($"{DateText(nextStart)} through open-ended", gap.Message);

        var sameDay = Assert.Single((await PreviewDepartmentTransferAsync(f,
            DepartmentTransferWorkbook(employee, department, nextStart))).Issues);
        Assert.Equal("employment.date_conflict", sameDay.ErrorCode);
        Assert.Contains("Correction", sameDay.Message);

        var past = Assert.Single((await PreviewDepartmentTransferAsync(f,
            DepartmentTransferWorkbook(employee, department, today.AddDays(-1)))).Issues);
        Assert.Equal("employment.past_date", past.ErrorCode);

        var omitted = Assert.Single((await PreviewDepartmentTransferAsync(f,
            DepartmentTransferWorkbook(employee, department, null))).Issues);
        Assert.Equal("field.required", omitted.ErrorCode);
    }

    [Fact]
    public async Task Department_transfer_reports_the_closest_range_before_first_or_after_last_position()
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        original.EffectiveFrom = today.AddDays(1);
        original.EffectiveTo = today.AddDays(2);
        await f.Db.SaveChangesAsync();

        foreach (var date in new[] { today, today.AddDays(3) })
        {
            var issue = Assert.Single((await PreviewDepartmentTransferAsync(f,
                DepartmentTransferWorkbook(employee, department, date))).Issues);
            Assert.Equal("employment.date_uncovered", issue.ErrorCode);
            Assert.Contains($"{DateText(original.EffectiveFrom)} through {DateText(original.EffectiveTo.Value)}", issue.Message);
        }
    }

    [Theory]
    [InlineData("Transfer", true)]
    [InlineData("Correction", false)]
    public async Task Department_transfer_and_correction_keep_the_original_end_and_any_later_gap(string reason, bool hasLaterPosition)
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        var start = today.AddDays(1);
        var end = today.AddDays(4);
        original.EffectiveFrom = start;
        original.EffectiveTo = end;
        var next = hasLaterPosition ? AddScheduledPosition(f, original, end.AddDays(2)) : null;
        await f.Db.SaveChangesAsync();
        var effective = reason == "Correction" ? start : end;
        var bytes = DepartmentTransferWorkbook(employee, department, effective, reason);

        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        Assert.Equal(1, (await f.Execution.GetStatusAsync(id)).Value!.SucceededRows);
        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var old = await db.EmployeeEmploymentHistory.SingleAsync(h => h.Id == original.Id);
        var changed = await db.EmployeeEmploymentHistory.SingleAsync(h => h.EmployeeId == employee.Id &&
            h.EffectiveFrom == effective && h.Id != old.Id);
        Assert.Equal(end, changed.EffectiveTo);
        Assert.Equal(department.Id, changed.DepartmentId);
        Assert.Equal(reason == "Correction", old.IsSuperseded);
        Assert.Equal(reason == "Correction" ? end : end.AddDays(-1), old.EffectiveTo);
        var resolver = new EffectiveEmploymentResolver(db, f.Tenant);
        Assert.Null((await resolver.ResolveAsync(TenantId, employee.Id, end.AddDays(1))).Employment);
        if (next is not null)
            Assert.Equal(next.Id, (await resolver.ResolveAsync(TenantId, employee.Id, next.EffectiveFrom)).Employment!.HistoryId);
    }

    [Fact]
    public async Task Department_only_change_resolves_a_unique_active_dependent_chain_and_reports_automatic_fields()
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        var subDepartment = NewSubDepartment(department.Id, "AUTO-SUB");
        var section = new Section { Id = Guid.NewGuid(), TenantId = TenantId, Code = "AUTO-SEC", Name = "Automatic section", SubDepartmentId = subDepartment.Id };
        var subSection = new SubSection { Id = Guid.NewGuid(), TenantId = TenantId, Code = "AUTO-SS", Name = "Automatic subsection", SectionId = section.Id };
        f.Db.AddRange(subDepartment, section, subSection);
        await f.Db.SaveChangesAsync();

        var bytes = DepartmentTransferWorkbook(employee, department, today.AddDays(1));
        var row = await PreviewDepartmentTransferAsync(f, bytes);
        Assert.Empty(row.Issues);
        Assert.Contains(row.Changes!, x => x.Contains("Sub Department Code", StringComparison.Ordinal));
        Assert.Contains(row.Changes!, x => x.Contains("Section Code", StringComparison.Ordinal));
        Assert.Contains(row.Changes!, x => x.Contains("Sub Section Code", StringComparison.Ordinal));

        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        Assert.Equal(1, (await f.Execution.GetStatusAsync(id)).Value!.SucceededRows);
        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var position = await db.EmployeeEmploymentHistory.SingleAsync(h => h.EmployeeId == employee.Id && h.EffectiveFrom == today.AddDays(1));
        Assert.Equal((department.Id, subDepartment.Id, section.Id, subSection.Id),
            (position.DepartmentId, position.SubDepartmentId, position.SectionId, position.SubSectionId));
        Assert.Equal(original.DepartmentId, await db.EmployeeEmploymentHistory.Where(h => h.Id == original.Id).Select(h => h.DepartmentId).SingleAsync());
    }

    [Fact]
    public async Task Department_only_change_clears_incompatible_optional_dependents_and_rejects_explicit_invalid_codes()
    {
        using var f = await Fixture.CreateAsync();
        var (employee, original, department, today) = await DepartmentTransferTargetAsync(f);
        var oldSub = NewSubDepartment(original.DepartmentId!.Value, "OLD-SUB");
        var newSub = NewSubDepartment(department.Id, "NEW-SUB");
        f.Db.AddRange(oldSub, newSub);
        original.SubDepartmentId = oldSub.Id;
        await f.Db.SaveChangesAsync();

        var sparse = DepartmentTransferWorkbook(employee, department, today.AddDays(1));
        var sparseRow = await PreviewDepartmentTransferAsync(f, sparse);
        Assert.Empty(sparseRow.Issues);
        var sparseId = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(sparse));
        Assert.Equal(1, (await f.Execution.GetStatusAsync(sparseId)).Value!.SucceededRows);
        await using (var db = f.Database.CreateIsolatedContext(f.Tenant))
        {
            var position = await db.EmployeeEmploymentHistory.SingleAsync(h => h.EmployeeId == employee.Id && h.EffectiveFrom == today.AddDays(1));
            Assert.Equal(newSub.Id, position.SubDepartmentId);
            Assert.Null(position.SectionId);
            Assert.Null(position.SubSectionId);
        }

        var invalid = DepartmentTransferWorkbook(employee, department, today.AddDays(2), subDepartmentCode: "OLD-SUB");
        var invalidRow = await PreviewDepartmentTransferAsync(f, invalid);
        Assert.Contains(invalidRow.Issues, x => x.ErrorCode == "master.invalid" && x.FieldName.Contains("Sub Department", StringComparison.Ordinal));
    }

    private static SubDepartment NewSubDepartment(Guid departmentId, string code) => new()
    {
        Id = Guid.NewGuid(), TenantId = TenantId, Code = code, Name = code, DepartmentId = departmentId, IsActive = true
    };

    private static async Task<(Employee Employee, EmployeeEmploymentHistory Position, Department Department, DateOnly Today)>
        DepartmentTransferTargetAsync(Fixture f)
    {
        var employee = Assert.Single(await f.CreateUpdatePopulationAsync(1));
        var position = await f.Db.EmployeeEmploymentHistory.SingleAsync(h => h.EmployeeId == employee.Id);
        var department = await f.Db.Departments.FirstAsync(d => d.IsActive && d.Id != position.DepartmentId);
        f.Clock.Advance(DateTimeOffset.UtcNow - f.Clock.GetUtcNow());
        return (employee, position, department, DateOnly.FromDateTime(f.Clock.GetUtcNow().UtcDateTime));
    }

    private static EmployeeEmploymentHistory AddScheduledPosition(Fixture f, EmployeeEmploymentHistory original, DateOnly start)
    {
        var position = new EmployeeEmploymentHistory
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = original.EmployeeId, EffectiveFrom = start,
            DepartmentId = original.DepartmentId, DesignationId = original.DesignationId,
            ChangeReason = EmploymentChangeReason.Transfer, EmploymentStatus = original.EmploymentStatus
        };
        f.Db.EmployeeEmploymentHistory.Add(position);
        return position;
    }

    private static byte[] DepartmentTransferWorkbook(Employee employee, Department department, DateOnly? date,
        string reason = "Transfer", string? subDepartmentCode = null)
    {
        var columns = new List<(string Header, string[] Values)>
        {
            ("Manual Employee Code", [$" {employee.EmployeeCode!.ToLowerInvariant()} "]),
            ("Department Code *", [department.Code]),
            ("Employment Effective From *", [date is { } value ? DateText(value) : ""]),
            ("Employment Change Reason *", [reason])
        };
        if (subDepartmentCode is not null) columns.Add(("Sub Department Code", [subDepartmentCode]));
        return UpdateWorkbook([.. columns]);
    }

    private static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<EmployeeBulkUploadPreviewRow> PreviewDepartmentTransferAsync(Fixture f, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(stream, EmployeeImportMode.UpdateOnly);
        Assert.True(preview.Succeeded, preview.Message);
        return Assert.Single(preview.Value!.Rows);
    }
}
