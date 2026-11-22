using Microsoft.Extensions.Logging;
using ClosedXML.Excel;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Application.EmployeeCodes;
using HRMS.Application.Services;
using HRMS.Application.Validators.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Infrastructure.Storage;
using HRMS.Infrastructure.Security;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using MySql.Data.MySqlClient;
using System.Security.Cryptography;
using System.Diagnostics;

namespace HRMS.Tests;

public sealed partial class EmployeeBulkImportExecutionTests(ITestOutputHelper output)
{
    private static readonly Guid TenantId = SeedData.TenantIds.Demo01;

    [Fact]
    public async Task Upsert_commits_mixed_rows_with_children_audit_and_no_replay()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(2);
        using (var foreign = f.Database.CreateIsolatedContext(new TestTenantContext(SeedData.TenantIds.Demo02)))
        {
            foreign.Employees.Add(new Employee { EmployeeCode = "NEW000000", FirstName = "Foreign", LastName = "Employee",
                DateOfJoining = new DateOnly(2026, 3, 4), Email = "foreign-phase5@example.test" });
            await foreign.SaveChangesAsync();
        }
        var bytes = await f.CreateUpsertWorkbookAsync(employees, 1, unchangedLast: true);
        using var workbook = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(workbook, EmployeeImportMode.Upsert);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal((1, 1, 1, 0), (preview.Value!.CreateRows, preview.Value.UpdateRows, preview.Value.UnchangedRows, preview.Value.InvalidRows));
        Assert.Equal(new[] { "Create", "Update", "Unchanged" }, preview.Value.Rows.Select(x => x.Status));

        var prepared = await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert);
        var operationId = await f.QueueAndProcessUpdateAsync(prepared, EmployeeImportMode.Upsert);
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyMixedRowsAsync(verify, f.Execution, operationId, 1, 1, 1);
        var changed = await verify.Employees.Include(x => x.Addresses).Include(x => x.FamilyMembers)
            .Include(x => x.BankDetails).AsSplitQuery().SingleAsync(x => x.Id == employees[0].Id);
        Assert.Equal("Mixed update", changed.FirstName);
        Assert.Equal(employees[0].LastName, changed.LastName);
        Assert.Null(changed.MiddleName);
        Assert.Null(Assert.Single(changed.Addresses).AddressLine2);
        Assert.Equal("Student", Assert.Single(changed.FamilyMembers).Occupation);
        Assert.Null(Assert.Single(changed.BankDetails).IfscCode);
        Assert.Equal(employees[0].BankDetails.Single().AccountNumber, changed.BankDetails.Single().AccountNumber);
        Assert.Equal("Foreign", await verify.Employees.IgnoreQueryFilters().Where(x => x.TenantId == SeedData.TenantIds.Demo02 &&
            x.EmployeeCode == "NEW000000").Select(x => x.FirstName).SingleAsync());
        var audit = await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == operationId).ToListAsync();
        Assert.Contains(audit, x => x.EmployeeId == changed.Id && x.FieldName == "First Name *" && x.ChangeType == AuditChangeType.Update);
        var createdAudit = audit.Where(x => x.EmployeeCode == "NEW000000" && x.ChangeType == AuditChangeType.Create).ToArray();
        Assert.Equal(new[] { "Address", "BankDetail", "Family", "Personal" }, createdAudit.Select(x => x.Section).OrderBy(x => x));
        Assert.All(createdAudit, x => Assert.Null(x.NewValue));
        Assert.DoesNotContain(audit, x => x.EmployeeId == employees[1].Id);
        Assert.Equal(ResultStatus.Conflict, (await f.Execution.ConfirmAsync(operationId, prepared.Value!.ConfirmationToken)).Status);
        Assert.Equal(ResultStatus.Conflict, (await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert)).Status);
    }

    [Theory]
    [InlineData("Employees", "Manual Employee Code", "", "employee_code.required")]
    [InlineData("Employees", "Manual Employee Code", "nEw000000", "employee_code.duplicate")]
    [InlineData("Employees", "Middle Name", "#CLEAR", "field.clear_unsupported")]
    [InlineData("EmployeeFamily", "Family Record ID", "unowned", "child.update_not_enabled")]
    [InlineData("EmployeeAddresses", "Address Line 2", "#CLEAR", "field.clear_unsupported")]
    [InlineData("EmployeeBankDetails", "Bank Code *", "BOB", "master.invalid")]
    public async Task Upsert_rejects_invalid_create_rows_in_a_mixed_workbook(string sheet, string header, string value, string code)
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(1);
        var bytes = await f.CreateUpsertWorkbookAsync(employees, 1, edit: workbook =>
            SetCell(workbook.Worksheet(sheet), code == "employee_code.duplicate" ? 3 : 2, header, value));
        using var input = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(input, EmployeeImportMode.Upsert);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Contains(preview.Value!.Rows.SelectMany(x => x.Issues), x => x.ErrorCode == code);
        Assert.False((await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert)).Succeeded);
    }

    [Fact]
    public async Task Upsert_preserves_prepared_targets_and_rejects_stale_children_without_discarding_other_rows()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(3);
        var bytes = await f.CreateUpsertWorkbookAsync(employees, 2);
        var prepared = await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert);
        Assert.True(prepared.Succeeded, prepared.Message);
        using (var other = f.Database.CreateIsolatedContext(f.Tenant))
        {
            var renamed = await other.Employees.SingleAsync(x => x.Id == employees[0].Id);
            renamed.EmployeeCode = "RENAMED";
            var bank = await other.EmployeeBankDetails.SingleAsync(x => x.EmployeeId == employees[1].Id);
            bank.BranchName = "Concurrent bank edit";
            other.Employees.Add(new Employee { EmployeeCode = "new000000", FirstName = "Concurrent",
                LastName = "Hire", DateOfJoining = new DateOnly(2026, 3, 4) });
            await other.SaveChangesAsync();
        }

        var id = await f.QueueAndProcessUpdateAsync(prepared, EmployeeImportMode.Upsert);
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal((2, 3, 0), (status.SucceededRows, status.FailedRows, status.SkippedRows));
        Assert.Contains(status.Rows, x => x.ErrorCode == "employee.not_found");
        Assert.Contains(status.Rows, x => x.Message?.Contains("changed since preparation") == true);
        Assert.Equal(3, (await f.Execution.ExportFailedRowsAsync(id)).Value!.RowCount);
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        Assert.False(await verify.Employees.AnyAsync(x => x.EmployeeCode == employees[0].EmployeeCode));
        Assert.Equal(employees[1].FirstName, await verify.Employees.Where(x => x.Id == employees[1].Id).Select(x => x.FirstName).SingleAsync());
        Assert.Equal("Concurrent bank edit", await verify.EmployeeBankDetails.Where(x => x.EmployeeId == employees[1].Id).Select(x => x.BranchName).SingleAsync());
        Assert.Equal("Concurrent", await verify.Employees.Where(x => x.EmployeeCode == "new000000").Select(x => x.FirstName).SingleAsync());
        Assert.False(await verify.EmployeeAuditLogs.AnyAsync(x => x.ImportBatchId == id && x.EmployeeId == employees[1].Id));
    }

    [Fact]
    public async Task Upsert_requires_all_permissions_and_rechecks_the_initiator_at_claim()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(1);
        var bytes = await f.CreateUpsertWorkbookAsync(employees, 1);
        foreach (var permission in new[] { Permissions.Employee.Import, Permissions.Employee.Create, Permissions.Employee.Edit, Permissions.EmployeeSensitive.Edit })
        {
            f.SetPermission(permission, false);
            using var input = new MemoryStream(bytes);
            Assert.Equal(ResultStatus.Forbidden, (await f.Validation.ValidateAsync(input, EmployeeImportMode.Upsert)).Status);
            Assert.Equal(ResultStatus.Forbidden, (await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert)).Status);
            f.SetPermission(permission, true);
        }
        var prepared = (await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert)).Value!;
        f.SetPermission(Permissions.Employee.Create, false);
        Assert.Equal(ResultStatus.Forbidden, (await f.Execution.ConfirmAsync(prepared.OperationId, prepared.ConfirmationToken)).Status);
        f.SetPermission(Permissions.Employee.Create, true);
        Assert.True((await f.Execution.ConfirmAsync(prepared.OperationId, prepared.ConfirmationToken)).Succeeded);
        var roleIds = await new RoleResolutionService(f.Db).GetEffectiveRoleIdsAsync(TenantId, f.Tenant.UserId!.Value,
            DateOnly.FromDateTime(f.Clock.GetUtcNow().UtcDateTime));
        var createGrants = await f.Db.RolePermissions.Where(x => roleIds.Contains(x.RoleId) &&
            x.Permission!.Name == Permissions.Employee.Create).ToListAsync();
        Assert.NotEmpty(createGrants);
        f.Db.RolePermissions.RemoveRange(createGrants);
        await f.Db.SaveChangesAsync();
        Assert.True(await f.Execution.ProcessQueuedOperationAsync(prepared.OperationId));
        var status = (await f.Execution.GetStatusAsync(prepared.OperationId)).Value!;
        Assert.Equal((0, 2), (status.SucceededRows, status.SkippedRows));
        Assert.All(status.Rows, x => Assert.Equal("authorization.update_denied", x.ErrorCode));
    }

    [Fact]
    public async Task Upsert_rolls_back_a_failed_create_and_continues_to_the_update()
    {
        using var f = await Fixture.CreateAsync();
        var population = await f.CreateUpdatePopulationAsync(1);
        var bytes = await f.CreateUpsertWorkbookAsync(population, 1, edit: workbook =>
            SetCell(workbook.Worksheet("EmployeeBankDetails"), 2, "Status", "Closed"));
        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert), EmployeeImportMode.Upsert);
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal(("PartiallyCompleted", 1, 1), (status.State, status.SucceededRows, status.FailedRows));
        Assert.Equal("Update", status.Rows.Single(x => x.Status == "Succeeded").Action);
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        Assert.False(await verify.Employees.AnyAsync(x => x.EmployeeCode == "NEW000000"));
        Assert.False(await verify.EmployeeAuditLogs.AnyAsync(x => x.ImportBatchId == id && x.EmployeeId != population[0].Id));
        await VerifyChildCountsAsync(verify, id, 1);
    }

    [Fact]
    [Trait("Category", "Phase5LargeWorkbook")]
    public async Task Upsert_single_ten_thousand_row_workbook_resumes_without_duplicate_employees_or_children()
    {
        const int each = 5000;
        using var f = await Fixture.CreateAsync(new UpdateBankFault("Interrupt mixed bank", cancel: true));
        var population = await f.CreateUpdatePopulationAsync(each);
        using var process = Process.GetCurrentProcess();
        var stopwatch = Stopwatch.StartNew();
        var bytes = await f.CreateUpsertWorkbookAsync(population, each, branch: "Interrupt mixed bank");
        var prepared = await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        var preparedAt = stopwatch.Elapsed;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(id));

        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        var firstCreate = await verify.Employees.SingleAsync(x => x.EmployeeCode == "NEW000000");
        var auditIds = await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id && x.EmployeeId == firstCreate.Id)
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync();
        Assert.NotEmpty(auditIds);
        Assert.False(await verify.EmployeeAuditLogs.AnyAsync(x => x.ImportBatchId == id && x.EmployeeId == population[0].Id));
        Assert.Equal(population[0].FirstName, await verify.Employees.Where(x => x.Id == population[0].Id).Select(x => x.FirstName).SingleAsync());
        Assert.Equal(population[0].Addresses.Single().AddressLine2,
            await verify.EmployeeAddresses.Where(x => x.EmployeeId == population[0].Id).Select(x => x.AddressLine2).SingleAsync());
        Assert.Equal(population[0].FamilyMembers.Single().Occupation,
            await verify.EmployeeFamilyMembers.Where(x => x.EmployeeId == population[0].Id).Select(x => x.Occupation).SingleAsync());
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var restarted = f.CreateExecution(verify);
        Assert.True(await restarted.ProcessQueuedOperationAsync(id));
        await VerifyMixedRowsAsync(verify, restarted, id, each, each, 0);
        Assert.Equal(auditIds, await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id && x.EmployeeId == firstCreate.Id)
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
        process.Refresh();
        output.WriteLine($"SQLite: one {bytes.Length:N0}-byte workbook, 5,000 creates and 5,000 updates. Generation and preparation {preparedAt.TotalSeconds:F2}s. " +
            $"Total with interruption, restart and verification {stopwatch.Elapsed.TotalSeconds:F2}s. Peak test-host working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }

    private static async Task VerifyMixedRowsAsync(HrmsDbContext db, IEmployeeBulkImportExecutionService execution,
        Guid operationId, int created, int updated, int unchanged)
    {
        var status = (await execution.GetStatusAsync(operationId)).Value!;
        var total = created + updated + unchanged;
        Assert.Equal(("Upsert", "Completed", total, 0, 0),
            (status.ImportMode, status.State, status.SucceededRows, status.FailedRows, status.SkippedRows));
        Assert.Equal(created, status.Rows.Count(x => x.Action == "Create"));
        Assert.Equal(updated, status.Rows.Count(x => x.Action == "Update"));
        Assert.Equal(unchanged, status.Rows.Count(x => x.Action == "Unchanged"));
        var ids = db.EmployeeImportRows.Where(x => x.OperationId == operationId && x.Status == EmployeeImportRowStatus.Succeeded)
            .Select(x => x.EmployeeId!.Value);
        Assert.Equal(total, await ids.Distinct().CountAsync());
        Assert.Equal(created, await db.Employees.CountAsync(x => x.EmployeeCode!.StartsWith("NEW")));
        var owners = new[]
        {
            db.EmployeeAddresses.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId),
            db.EmployeeFamilyMembers.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId),
            db.EmployeeBankDetails.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId)
        };
        foreach (var childOwners in owners)
        {
            Assert.Equal(total, await childOwners.CountAsync());
            Assert.Equal(total, await childOwners.Distinct().CountAsync());
        }
        Assert.False(await execution.ProcessQueuedOperationAsync(operationId));
    }

    [Fact]
    public async Task UpdateOnly_updates_existing_employee_and_children_and_preserves_blank_values()
    {
        using var f = await Fixture.CreateAsync();
        var baseline = await f.CreateUpdatePopulationAsync(2);
        var employee = baseline[0];
        var address = Assert.Single(employee.Addresses);
        var member = Assert.Single(employee.FamilyMembers);
        var bank = Assert.Single(employee.BankDetails);
        var bytes = UpdateWorkbook(
            [("Manual Employee Code", new[] { employee.EmployeeCode!, baseline[1].EmployeeCode! }),
             ("First Name *", new[] { "Updated", "" }), ("Middle Name", new[] { "#CLEAR", "" })],
            workbook =>
            {
                AppendUpdateSheet(workbook, "EmployeeAddresses",
                    ["Employee Code", "Address Record ID", "Address Type", "Address Line 1", "Address Line 2"],
                    [employee.EmployeeCode!, address.Id.ToString(), "", "", "#CLEAR"],
                    [employee.EmployeeCode!, "", "Permanent", "Permanent updated", ""]);
                AppendUpdateSheet(workbook, "EmployeeFamily",
                    ["Employee Code", "Family Record ID", "First Name *", "Last Name *", "Relationship", "Occupation"],
                    [employee.EmployeeCode!, member.Id.ToString(), "", "", "", "Student"],
                    [employee.EmployeeCode!, "", "Second child", "Test", "Child", ""]);
                AppendUpdateSheet(workbook, "EmployeeBankDetails",
                    ["Employee Code", "Bank Detail ID", "Bank Code *", "Account Holder Name *", "Account Number *", "Account Purpose", "IFSC Code", "Branch Name"],
                    [employee.EmployeeCode!, bank.Id.ToString(), "", "", "", "", "#CLEAR", "New branch"],
                    [employee.EmployeeCode!, "", "SBI", "Sample Holder", "0000100", "Pension", "", ""]);
            });
        using var stream = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(stream, EmployeeImportMode.UpdateOnly);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal((0, 1, 1, 0), (preview.Value!.CreateRows, preview.Value.UpdateRows, preview.Value.UnchangedRows, preview.Value.InvalidRows));
        var prepared = await f.PrepareUpdateAsync(bytes);
        var id = await f.QueueAndProcessUpdateAsync(prepared);

        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        var changed = await verify.Employees.Include(x => x.Addresses).Include(x => x.FamilyMembers)
            .Include(x => x.BankDetails).AsSplitQuery().SingleAsync(x => x.Id == employee.Id);
        Assert.Equal("Updated", changed.FirstName);
        Assert.Null(changed.MiddleName);
        Assert.Equal(employee.LastName, changed.LastName);
        Assert.Equal(employee.PanNumber, changed.PanNumber);
        Assert.Equal(2, changed.Addresses.Count);
        Assert.Equal(address.AddressLine1, changed.Addresses.Single(x => x.Id == address.Id).AddressLine1);
        Assert.Null(changed.Addresses.Single(x => x.Id == address.Id).AddressLine2);
        Assert.Equal(2, changed.FamilyMembers.Count);
        Assert.Equal("Student", changed.FamilyMembers.Single(x => x.Id == member.Id).Occupation);
        Assert.Equal(2, changed.BankDetails.Count);
        var changedBank = changed.BankDetails.Single(x => x.Id == bank.Id);
        Assert.Equal(bank.AccountNumber, changedBank.AccountNumber);
        Assert.Null(changedBank.IfscCode);
        Assert.Equal("New branch", changedBank.BranchName);
        Assert.Equal(2, await verify.Employees.CountAsync(x => x.EmployeeCode!.StartsWith("EMP000")));
        var audit = await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id).ToListAsync();
        Assert.Contains(audit, x => x.FieldName == "First Name *" && x.OldValue == employee.FirstName && x.NewValue == "Updated");
        Assert.Contains(audit, x => x.Section == "BankDetail" && x.ChangeType == AuditChangeType.Create);
        Assert.DoesNotContain(audit, x => x.OldValue == bank.AccountNumber || x.NewValue == bank.AccountNumber);
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal(new[] { "Update", "Unchanged" }, status.Rows.Select(x => x.Action));
        Assert.Equal((2, 0), (status.SucceededRows, status.FailedRows));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
    }

    [Fact]
    public async Task UpdateOnly_reports_child_only_changes_and_rejects_invalid_codes_and_ownership()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(2);
        var code = employees[0].EmployeeCode!;
        var second = employees[1];
        var childOnly = UpdateWorkbook([("Manual Employee Code", new[] { code })], x =>
            AppendUpdateSheet(x, "EmployeeAddresses", ["Employee Code", "Address Record ID", "District"],
                [code, employees[0].Addresses.Single().Id.ToString(), "New district"]));
        using (var workbook = new MemoryStream(childOnly))
        {
            var preview = (await f.Validation.ValidateAsync(workbook, EmployeeImportMode.UpdateOnly)).Value!;
            Assert.Equal((1, 0), (preview.UpdateRows, preview.UnchangedRows));
        }
        var invalid = UpdateWorkbook(
            [("Manual Employee Code", new[] { code, second.EmployeeCode!, "FOREIGN", "absent", "ABSENT", "" }),
             ("First Name *", new[] { "", "", "", "", "", "Missing code" })],
            x =>
            {
                AppendUpdateSheet(x, "EmployeeAddresses", ["Employee Code", "Address Record ID", "District"],
                    [code, second.Addresses.Single().Id.ToString(), "Wrong owner"]);
                AppendUpdateSheet(x, "EmployeeBankDetails", ["Employee Code", "Bank Detail ID", "Bank Code *"],
                    [second.EmployeeCode!, second.BankDetails.Single().Id.ToString(), "BOB"]);
            });
        using (var foreign = f.Database.CreateIsolatedContext(new TestTenantContext(SeedData.TenantIds.Demo02)))
        {
            foreign.Employees.Add(new Employee { Id = Guid.NewGuid(), EmployeeCode = "FOREIGN", FirstName = "Foreign",
                LastName = "Employee", DateOfJoining = new DateOnly(2026, 3, 4), Email = "foreign-phase4@example.test" });
            await foreign.SaveChangesAsync();
        }
        using var input = new MemoryStream(invalid);
        var result = await f.Validation.ValidateAsync(input, EmployeeImportMode.UpdateOnly);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(6, result.Value!.InvalidRows);
        var codes = result.Value.Rows.SelectMany(x => x.Issues).Select(x => x.ErrorCode);
        Assert.Contains("child.not_found", codes);
        Assert.Contains("master.invalid", codes);
        Assert.Contains("employee.not_found", codes);
        Assert.Contains("employee_code.duplicate", codes);
        Assert.Contains("employee_code.required", codes);
        Assert.False((await f.PrepareUpdateAsync(invalid)).Succeeded);
    }

    [Fact]
    public async Task UpdateOnly_child_write_failure_rolls_back_parent_and_siblings_and_continues()
    {
        using var f = await Fixture.CreateAsync(new UpdateBankFault("Reject bank", cancel: false));
        var employees = await f.CreateUpdatePopulationAsync(2);
        var bytes = UpdateParentsAndBank(employees, "Reject bank", "Accept bank");
        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        Assert.Equal(employees[0].FirstName, await verify.Employees.Where(x => x.Id == employees[0].Id).Select(x => x.FirstName).SingleAsync());
        Assert.Equal(employees[0].Addresses.Single().District,
            await verify.EmployeeAddresses.Where(x => x.EmployeeId == employees[0].Id).Select(x => x.District).SingleAsync());
        Assert.Equal("Updated1", await verify.Employees.Where(x => x.Id == employees[1].Id).Select(x => x.FirstName).SingleAsync());
        Assert.False(await verify.EmployeeAuditLogs.AnyAsync(x => x.ImportBatchId == id && x.EmployeeId == employees[0].Id));
        Assert.Equal(1, (await f.Execution.ExportFailedRowsAsync(id)).Value!.RowCount);
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal((1, 1, "PartiallyCompleted"), (status.SucceededRows, status.FailedRows, status.State));
    }

    [Fact]
    public async Task UpdateOnly_lease_restart_does_not_reapply_successful_updates()
    {
        using var f = await Fixture.CreateAsync(new UpdateBankFault("Interrupt bank", cancel: true));
        var employees = await f.CreateUpdatePopulationAsync(2);
        var bytes = UpdateParentsAndBank(employees, "First bank", "Interrupt bank");
        var prepared = await f.PrepareUpdateAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(id));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        var firstAuditIds = await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id && x.EmployeeId == employees[0].Id)
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync();
        Assert.NotEmpty(firstAuditIds);
        Assert.Equal(employees[1].FirstName, await verify.Employees.Where(x => x.Id == employees[1].Id).Select(x => x.FirstName).SingleAsync());
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var restarted = f.CreateExecution(verify);
        Assert.True(await restarted.ProcessQueuedOperationAsync(id));
        Assert.Equal(2, (await restarted.GetStatusAsync(id)).Value!.SucceededRows);
        Assert.Equal(firstAuditIds, await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id && x.EmployeeId == employees[0].Id)
            .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
        Assert.False(await restarted.ProcessQueuedOperationAsync(id));
    }

    [Fact]
    public async Task UpdateOnly_rejects_concurrent_edits_after_preparation()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(2);
        var prepared = await f.PrepareUpdateAsync(UpdateParentsAndBank(employees, "First bank", "Second bank"));
        Assert.True(prepared.Succeeded, prepared.Message);
        using (var other = f.Database.CreateIsolatedContext(f.Tenant))
        {
            var record = await other.EmployeeBankDetails.SingleAsync(x => x.EmployeeId == employees[0].Id);
            record.BranchName = "Manual edit";
            await other.SaveChangesAsync();
        }
        var id = await f.QueueAndProcessUpdateAsync(prepared);
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        Assert.Equal("Manual edit", await verify.EmployeeBankDetails.Where(x => x.EmployeeId == employees[0].Id).Select(x => x.BranchName).SingleAsync());
        Assert.Equal(employees[0].FirstName, await verify.Employees.Where(x => x.Id == employees[0].Id).Select(x => x.FirstName).SingleAsync());
        var failed = (await f.Execution.GetStatusAsync(id)).Value!.Rows[0];
        Assert.Contains("changed since preparation", failed.Message);
    }

    [Fact]
    public async Task UpdateOnly_requires_edit_permission_and_rechecks_actor_on_worker_claim()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(2);
        var bytes = UpdateParentsAndBank(employees, "First bank", "Second bank");
        f.SetEditPermission(false);
        using var workbook = new MemoryStream(bytes);
        Assert.Equal(ResultStatus.Forbidden, (await f.Validation.ValidateAsync(workbook, EmployeeImportMode.UpdateOnly)).Status);
        Assert.Equal(ResultStatus.Forbidden, (await f.PrepareUpdateAsync(bytes)).Status);
        f.SetEditPermission(true);
        var prepared = await f.PrepareUpdateAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        f.SetEditPermission(false);
        Assert.Equal(ResultStatus.Forbidden, (await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Status);
        f.SetEditPermission(true);
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        var user = await f.Db.Users.SingleAsync(x => x.Id == f.Tenant.UserId);
        user.IsActive = false;
        await f.Db.SaveChangesAsync();
        Assert.True(await f.Execution.ProcessQueuedOperationAsync(id));
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal((0, 2), (status.SucceededRows, status.SkippedRows));
        Assert.All(status.Rows, x => Assert.Equal("authorization.update_denied", x.ErrorCode));
    }

    [Fact]
    [Trait("Category", "Phase4LargeWorkbook")]
    public async Task Five_thousand_creates_then_five_thousand_updates_commit_without_duplicates()
    {
        const int count = 5000;
        using var f = await Fixture.CreateAsync();
        using var process = Process.GetCurrentProcess();
        var stopwatch = Stopwatch.StartNew();
        var population = await f.CreateUpdatePopulationAsync(count);
        var createElapsed = stopwatch.Elapsed;
        var bytes = UpdateParentsAndBank(population, Enumerable.Repeat("Phase 4 branch", count).ToArray());
        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        var updateElapsed = stopwatch.Elapsed - createElapsed;
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal((count, 0, 0), (status.SucceededRows, status.FailedRows, status.SkippedRows));
        Assert.All(status.Rows, row => Assert.Equal("Update", row.Action));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyChildCountsAsync(verify, id, count);
        Assert.Equal(count, await verify.Employees.CountAsync(x => x.EmployeeCode!.StartsWith("EMP00")));
        Assert.Equal(count, await verify.EmployeeBankDetails.CountAsync(x => x.BranchName == "Phase 4 branch"));
        process.Refresh();
        output.WriteLine($"SQLite: 5,000 Create Only rows in {createElapsed.TotalSeconds:F2}s, 5,000 Update Only rows in {updateElapsed.TotalSeconds:F2}s including workbook generation and preparation. Peak test-host working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }

    [Phase4NativeRuntimeFact]
    [Trait("Category", "Phase4NativeRuntime")]
    public async Task UpdateOnly_native_runtime_round_trip()
    {
        await WithNativeImportDatabaseAsync(Environment.GetEnvironmentVariable("HRMS_PHASE4_TEST_PROVIDER"), phase5: false,
            async (f, verify) =>
            {
                var population = await f.CreateUpdatePopulationAsync(1);
                var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(UpdateParentsAndBank(population, "Native update")));
                var status = (await f.Execution.GetStatusAsync(id)).Value!;
                Assert.Equal((1, 0, "Completed"), (status.SucceededRows, status.FailedRows, status.State));
                Assert.Equal("Update", Assert.Single(status.Rows).Action);
                Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
                await VerifyChildCountsAsync(verify, id, 1);
                Assert.Equal("Updated0", await verify.Employees.Where(x => x.Id == population[0].Id).Select(x => x.FirstName).SingleAsync());
                Assert.Equal("Native update", await verify.EmployeeBankDetails.Where(x => x.EmployeeId == population[0].Id)
                    .Select(x => x.BranchName).SingleAsync());
            });
    }

    [Phase5MySqlFact]
    [Trait("Category", "Phase5NativeRuntime")]
    public Task Upsert_mysql_mixed_workbook() => VerifyNativeUpsertAsync("MySql");

    [Phase5SqlServerFact]
    [Trait("Category", "Phase5NativeRuntime")]
    public Task Upsert_sql_server_mixed_workbook() => VerifyNativeUpsertAsync("SqlServer");

    private async Task VerifyNativeUpsertAsync(string provider)
    {
        await WithNativeImportDatabaseAsync(provider, phase5: true, async (f, verify) =>
        {
            var population = await f.CreateUpdatePopulationAsync(2);
            var bytes = await f.CreateUpsertWorkbookAsync(population, 2, unchangedLast: true);
            var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert), EmployeeImportMode.Upsert);
            await VerifyMixedRowsAsync(verify, f.Execution, id, 2, 1, 1);
            Assert.Equal("Mixed branch", await verify.EmployeeBankDetails.Where(x => x.EmployeeId == population[0].Id)
                .Select(x => x.BranchName).SingleAsync());
            Assert.Equal("Student", await verify.EmployeeFamilyMembers.Where(x => x.EmployeeId == population[0].Id)
                .Select(x => x.Occupation).SingleAsync());
        });
        output.WriteLine($"{provider}: 2 creates, 1 update, 1 unchanged, all three child tables verified; terminal replay acquired no lease.");
    }

    private static async Task WithNativeImportDatabaseAsync(string? provider, bool phase5, Func<Fixture, HrmsDbContext, Task> test,
        bool phase6 = false, IInterceptor? importInterceptor = null)
    {
        var phase = phase6 ? "Phase6" : phase5 ? "Phase5" : "Phase4";
        var databaseName = $"HRMS_{phase}_Test_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<HrmsDbContext>();
        if (provider == "SqlServer")
            options.UseSqlServer($@"Server=(localdb)\{(phase6 ? "HRMS_Phase6_Master_Test" : phase5 ? "HRMS_Phase5_Upsert_Test" : "HRMS_Phase4_Update_Test")};Database={databaseName};Integrated Security=True;TrustServerCertificate=True;Connect Timeout=15");
        else if (provider == "MySql")
            options.UseMySQL(new MySqlConnectionStringBuilder
            {
                Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
                PipeName = phase6 ? "hrms_phase6_master_test" : phase5 ? "hrms_phase5_upsert_test" : "hrms_phase4_update_test",
                Database = databaseName, UserID = "root", SslMode = MySqlSslMode.Disabled, ConnectionTimeout = 10
            }.ConnectionString, providerOptions => providerOptions.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"));
        else throw new InvalidOperationException("A dedicated employee-import test provider must be selected.");

        var actor = new TestTenantContext(TenantId, SeedData.Users.First(x => x.TenantId == TenantId).Id);
        await using var db = new HrmsDbContext(options.Options, actor);
        if (importInterceptor is not null) db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        var creator = db.GetService<IRelationalDatabaseCreator>();
        Assert.False(await creator.ExistsAsync());
        await creator.CreateAsync();
        try
        {
            await creator.CreateTablesAsync();
            if (phase5)
            {
                // Exercise the additive migration against the scratch schema used by the real import.
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE EmployeeImportRows DROP COLUMN PreparedTargetEmployeeId");
                var assembly = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsAssembly>();
                var migration = assembly.CreateMigration(assembly.Migrations["20261119120000_AddEmployeeImportPreparedTarget"], db.Database.ProviderName!);
                var generator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsSqlGenerator>();
                foreach (var command in generator.Generate(migration.UpOperations))
                    await db.Database.ExecuteSqlRawAsync(command.CommandText);
            }
            await using (var seed = new HrmsDbContext(options.Options, new TestTenantContext()))
                await DatabaseSeeder.SeedShardAsync(seed, new IdentityPasswordHasher(), new Tenant
                {
                    Id = TenantId, TenantCode = "DEMO01", TenantName = $"{phase} synthetic import",
                    Host = $"{phase.ToLowerInvariant()}.example.test", ShardKey = databaseName, Status = TenantStatus.Active
                });
            await using var intercepted = importInterceptor is null ? null : new HrmsDbContext(
                new DbContextOptionsBuilder<HrmsDbContext>(options.Options).AddInterceptors(importInterceptor).Options, actor);
            using var f = Fixture.ForNativeContext(intercepted ?? db, actor);
            await using var verify = new HrmsDbContext(options.Options, actor);
            if (importInterceptor is not null)
            {
                f.Db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
                verify.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            }
            await test(f, verify);
        }
        finally
        {
            await using var teardown = new HrmsDbContext(options.Options, actor);
            await teardown.Database.EnsureDeletedAsync();
        }
    }

    private sealed class Phase4NativeRuntimeFactAttribute : FactAttribute
    {
        public Phase4NativeRuntimeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HRMS_PHASE4_TEST_PROVIDER") is not ("SqlServer" or "MySql"))
                Skip = "Requires a dedicated Phase 4 SQL Server or MySQL scratch instance.";
        }
    }

    private sealed class Phase5MySqlFactAttribute : FactAttribute
    {
        public Phase5MySqlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HRMS_PHASE5_TEST_MYSQL") != "1")
                Skip = "Requires the isolated hrms_phase5_upsert_test MySQL named-pipe instance.";
        }
    }

    private sealed class Phase5SqlServerFactAttribute : FactAttribute
    {
        public Phase5SqlServerFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HRMS_PHASE5_TEST_SQLSERVER") != "1")
                Skip = "Requires the isolated HRMS_Phase5_Upsert_Test SQL Server LocalDB instance.";
        }
    }

    private static byte[] UpdateParentsAndBank(Employee[] employees, params string[] branches) => UpdateWorkbook(
        [("Manual Employee Code", employees.Select(x => x.EmployeeCode!).ToArray()),
         ("First Name *", employees.Select((_, i) => $"Updated{i}").ToArray())],
        workbook =>
        {
            AppendUpdateSheet(workbook, "EmployeeAddresses", ["Employee Code", "Address Record ID", "District"],
                employees.Select(x => new[] { x.EmployeeCode!, x.Addresses.Single().Id.ToString(), "Updated district" }).ToArray());
            AppendUpdateSheet(workbook, "EmployeeBankDetails", ["Employee Code", "Bank Detail ID", "Branch Name"],
                employees.Select((x, i) => new[] { x.EmployeeCode!, x.BankDetails.Single().Id.ToString(), branches[i] }).ToArray());
        });

    private static byte[] UpdateWorkbook((string Header, string[] Values)[] columns, Action<XLWorkbook>? edit = null)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Employees");
        for (var index = 0; index < columns.Length; index++)
        {
            sheet.Cell(1, index + 1).Value = columns[index].Header;
            for (var row = 0; row < columns[index].Values.Length; row++)
                sheet.Cell(row + 2, index + 1).Value = columns[index].Values[row];
        }
        edit?.Invoke(workbook);
        return Save(workbook);
    }

    private static void AppendUpdateSheet(XLWorkbook workbook, string name, string[] headers, params string[][] records)
    {
        var sheet = workbook.AddWorksheet(name);
        for (var i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        for (var row = 0; row < records.Length; row++)
            for (var col = 0; col < headers.Length; col++)
                sheet.Cell(row + 2, col + 1).Value = records[row][col];
    }

    private sealed class UpdateBankFault(string marker, bool cancel) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<EmployeeBankDetail>()
                .Any(x => x.State == EntityState.Modified && x.Entity.BranchName == marker))
            {
                if (cancel) throw new OperationCanceledException("Synthetic interruption during bank update.");
                throw new DbUpdateException("Synthetic bank write failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData("EmployeeBankDetails", "Bank Code *", "BOB", "master.invalid", 2)]
    [InlineData("EmployeeBankDetails", "Bank Code *", "AXIS", "master.invalid", 2)]
    [InlineData("EmployeeAddresses", "State Code", "CA", "master.parent_mismatch", 2)]
    [InlineData("EmployeeAddresses", "Address Line 2", "#CLEAR", "field.clear_unsupported", 2)]
    [InlineData("EmployeeFamily", "Relationship", "", "field.invalid", 2)]
    [InlineData("EmployeeFamily", "Date of Birth", "not a date", "date.invalid", 2)]
    [InlineData("EmployeeBankDetails", "IFSC Code", "invalid!", "field.invalid", 2)]
    [InlineData("EmployeeFamily", "Employee Code", "ABSENT", "employee.parent_missing", 3)]
    [InlineData("EmployeeFamily", "Family Record ID", "existing", "child.update_not_enabled", 2)]
    [InlineData("EmployeeFamily", "Clear Optional Fields", "Relationship", "child.clear_not_enabled", 2)]
    [InlineData("EmployeePreviousEmployment", "Company *", "#CLEAR", "field.clear_unsupported", 2)]
    [InlineData("EmployeeSupervisors", "L2 Manager Code", "MISSING", "master.invalid", 2)]
    [InlineData("EmployeeJobStatusHistory", "Employee Code", "EMP000000", "workbook.child_sheet_not_supported", 2)]
    public async Task Invalid_child_values_block_preparation(string sheet, string header, string value, string errorCode, int row)
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1, includeChildren: true, editWorkbook: workbook =>
        {
            if (sheet == "EmployeeJobStatusHistory")
                workbook.Worksheets.Add(sheet).Cell(1, 1).Value = "Employee Code";
            if (sheet is "EmployeePreviousEmployment" or "EmployeeSupervisors")
                SetCell(workbook.Worksheet(sheet), row, "Employee Code", "EMP000000");
            SetCell(workbook.Worksheet(sheet), row, header, value);
        });
        using var stream = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(stream);
        if (errorCode.StartsWith("workbook.", StringComparison.Ordinal))
        {
            Assert.False(preview.Succeeded);
            Assert.Contains(sheet, preview.Message);
            Assert.Contains("does not support", preview.Message);
            Assert.Contains(preview.Errors!, x => x.Field == sheet);
            using var executionStream = new MemoryStream(bytes);
            Assert.Equal(errorCode, (await f.Validation.ValidateForExecutionAsync(executionStream)).DiagnosticCode);
        }
        else
        {
            Assert.True(preview.Succeeded, preview.Message);
            var issue = Assert.Single(preview.Value!.Rows.SelectMany(x => x.Issues),
                x => x.ErrorCode == errorCode && x.FieldName == $"{sheet}.{header}");
            Assert.Contains($"Sheet {sheet}, row {row}:", issue.Message);
        }
        var prepared = await f.PrepareAsync(bytes);
        Assert.False(prepared.Succeeded);
        Assert.Empty(await f.Db.EmployeeImportOperations.ToListAsync());
    }

    [Theory]
    [InlineData("EmployeeAddresses")]
    [InlineData("EmployeeFamily")]
    [InlineData("EmployeeBankDetails")]
    public async Task Duplicate_child_rows_are_rejected(string sheetName)
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1, includeChildren: true, editWorkbook: workbook =>
        {
            var sheet = workbook.Worksheet(sheetName);
            sheet.Row(2).CopyTo(sheet.Row(3));
        });
        using var stream = new MemoryStream(bytes);
        var preview = await f.Validation.ValidateAsync(stream);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Contains(preview.Value!.Rows.Single().Issues, x => x.ErrorCode == "child.duplicate" && x.Message.Contains("row 3"));
        Assert.False((await f.PrepareAsync(bytes)).Succeeded);
    }

    [Fact]
    public async Task Child_rows_persist_under_the_correct_employee_and_terminal_replay_is_idempotent()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var bytes = await f.CreateWorkbookAsync(2, includeChildren: true);
        var prepared = await f.PrepareAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        Assert.Equal("CreateOnly", prepared.Value!.ImportMode);
        var result = await f.ConfirmAsync(prepared.Value.OperationId, prepared.Value.ConfirmationToken, bytes);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((2, 0, 0), (result.Value!.SucceededRows, result.Value.FailedRows, result.Value.SkippedRows));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyChildCountsAsync(verify, prepared.Value.OperationId, 2);
        var ids = await verify.EmployeeImportRows.Where(x => x.OperationId == prepared.Value.OperationId)
            .OrderBy(x => x.ExcelRowNumber).Select(x => x.EmployeeId!.Value).ToListAsync();
        var address = await verify.EmployeeAddresses.SingleAsync(x => x.EmployeeId == ids[0]);
        Assert.Equal(("India", "Maharashtra", "Mumbai", "Address 0"), (address.Country, address.State, address.City, address.AddressLine1));
        var family = await verify.EmployeeFamilyMembers.SingleAsync(x => x.EmployeeId == ids[0]);
        Assert.Equal(new DateOnly(1994, 3, 4), family.DateOfBirth);
        Assert.Equal("Child0", family.FirstName);
        var bank = await verify.EmployeeBankDetails.SingleAsync(x => x.EmployeeId == ids[0]);
        Assert.Equal("0000000000", bank.AccountNumber);
        Assert.Equal(AccountPurpose.Salary, bank.AccountPurpose);
        Assert.Equal(SeedData.Banks.Single(x => x.TenantId == TenantId && x.Code == "SBI").Id, bank.BankId);
    }

    [Fact]
    public async Task Bank_service_rejection_rolls_back_parent_and_earlier_children_and_reports_the_failed_row()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var bytes = await f.CreateWorkbookAsync(2, includeChildren: true, editWorkbook: workbook =>
            SetCell(workbook.Worksheet("EmployeeBankDetails"), 2, "Status", "Closed"));
        var prepared = await f.PrepareAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var result = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, bytes);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("PartiallyCompleted", result.Value!.State);
        Assert.Equal((1, 1, 0), (result.Value.SucceededRows, result.Value.FailedRows, result.Value.SkippedRows));
        var csv = await f.Execution.ExportFailedRowsAsync(prepared.Value.OperationId);
        Assert.True(csv.Succeeded, csv.Message);
        Assert.Equal(1, csv.Value!.RowCount);
        Assert.Contains("2,Failed,", System.Text.Encoding.UTF8.GetString(csv.Value.Content));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyChildCountsAsync(verify, prepared.Value.OperationId, 1);
        Assert.False(await verify.Employees.AnyAsync(x => x.EmployeeCode == "EMP000000"));
        Assert.False(await verify.EmployeeAddresses.AnyAsync(x => x.AddressLine1 == "Address 0"));
        Assert.False(await verify.EmployeeFamilyMembers.AnyAsync(x => x.FirstName == "Child0"));
    }

    [Fact]
    [Trait("Category", "LargeWorkbook")]
    public async Task Ten_thousand_employees_with_children_resume_after_interruption_and_commit_once()
    {
        const int rows = 10_000;
        using var f = await Fixture.CreateAsync(new InterruptSecondBankWrite());
        await f.ConfigureManualHistoricalCodeAsync();
        using var process = Process.GetCurrentProcess();
        var stopwatch = Stopwatch.StartNew();
        var bytes = await f.CreateWorkbookAsync(rows, includeChildren: true);
        var prepared = await f.PrepareAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        var preparedAt = stopwatch.Elapsed;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(id));
        using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyChildCountsAsync(verify, id, 1);
        Assert.False(await verify.Employees.AnyAsync(x => x.EmployeeCode == "EMP000001"));
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var restarted = f.CreateExecution(verify);
        Assert.True(await restarted.ProcessQueuedOperationAsync(id));
        var processedAt = stopwatch.Elapsed;
        var status = await restarted.GetStatusAsync(id);
        Assert.True(status.Succeeded, status.Message);
        Assert.Equal("Completed", status.Value!.State);
        Assert.Equal((rows, 0, 0), (status.Value.SucceededRows, status.Value.FailedRows, status.Value.SkippedRows));
        Assert.False(await restarted.ProcessQueuedOperationAsync(id));
        await VerifyChildCountsAsync(verify, id, rows);
        Assert.Equal(rows, await verify.Employees.Where(x => x.FirstName.StartsWith("Asha")).Select(x => x.EmployeeCode).Distinct().CountAsync());
        process.Refresh();
        output.WriteLine($"Workbook {bytes.Length:N0} bytes. Generation, preparation and queueing {preparedAt.TotalSeconds:F2}s. " +
            $"Processing with interruption and restart {(processedAt - preparedAt).TotalSeconds:F2}s. " +
            $"Total with consistency checks {stopwatch.Elapsed.TotalSeconds:F2}s. Test-host peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }

    private static async Task VerifyChildCountsAsync(HrmsDbContext db, Guid operationId, int expected)
    {
        var ids = db.EmployeeImportRows.Where(x => x.OperationId == operationId && x.Status == EmployeeImportRowStatus.Succeeded)
            .Select(x => x.EmployeeId!.Value);
        Assert.Equal(expected, await ids.Distinct().CountAsync());
        Assert.Equal(expected, await db.Employees.CountAsync(x => ids.Contains(x.Id)));
        Assert.Equal(expected, await db.EmployeeAddresses.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId).Distinct().CountAsync());
        Assert.Equal(expected, await db.EmployeeFamilyMembers.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId).Distinct().CountAsync());
        Assert.Equal(expected, await db.EmployeeBankDetails.Where(x => ids.Contains(x.EmployeeId)).Select(x => x.EmployeeId).Distinct().CountAsync());
        Assert.Equal(expected, await db.EmployeeAddresses.CountAsync(x => x.AddressLine1!.StartsWith("Address ")));
        Assert.Equal(expected, await db.EmployeeFamilyMembers.CountAsync(x => x.FirstName.StartsWith("Child")));
        Assert.Equal(expected, await db.EmployeeBankDetails.CountAsync(x => x.AccountHolderName.StartsWith("Synthetic Holder ")));
    }

    private static void SetCell(IXLWorksheet sheet, int row, string header, string value) =>
        sheet.Cell(row, sheet.Row(1).CellsUsed().Single(x => x.GetString() == header).Address.ColumnNumber).Value = value;

    private sealed class InterruptSecondBankWrite : SaveChangesInterceptor
    {
        private int writes;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<EmployeeBankDetail>().Any(x => x.State == EntityState.Added) && ++writes == 2)
                throw new OperationCanceledException("Simulated worker interruption during the second bank write.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Status_results_support_bounded_paging_without_changing_operation_counters()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(3));
        Assert.True(prepared.Succeeded, prepared.Message);

        var status = await f.Execution.GetStatusAsync(prepared.Value!.OperationId, resultPage: 2, resultPageSize: 1);

        Assert.True(status.Succeeded, status.Message);
        Assert.Equal(2, status.Value!.ResultPage);
        Assert.Equal(1, status.Value.ResultPageSize);
        Assert.Equal(3, status.Value.ResultTotalRows);
        Assert.Equal(3, status.Value.ResultTotalPages);
        Assert.Single(status.Value.Rows);
        Assert.Equal(3, status.Value.Rows[0].ExcelRowNumber);
        Assert.Equal((0, 0, 0), (status.Value.SucceededRows, status.Value.FailedRows, status.Value.SkippedRows));
    }

    [Fact]
    public async Task Preparation_is_read_only_and_confirmation_imports_multiple_rows_with_audit_and_codes()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(2);
        var before = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var beforeContacts = await f.Db.EmployeeContacts.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var beforeHistory = await f.Db.EmployeeEmploymentHistory.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId && !x.IsSuperseded);
        var beforeSequences = await f.Db.EmployeeCodeSequences.IgnoreQueryFilters().CountAsync();

        var prepared = await f.PrepareAsync(workbook);
        Assert.True(prepared.Succeeded, prepared.Message);
        Assert.Equal(before, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(beforeSequences, await f.Db.EmployeeCodeSequences.IgnoreQueryFilters().CountAsync());
        Assert.NotEmpty(prepared.Value!.ConfirmationToken);
        Assert.DoesNotContain("999988887777", System.Text.Json.JsonSerializer.Serialize(prepared.Value));
        var encryptedArtifact = Assert.Single(Directory.GetFiles(f.StorageRoot, "*.hrw", SearchOption.AllDirectories));
        var encryptedBytes = await File.ReadAllBytesAsync(encryptedArtifact);
        Assert.DoesNotContain(System.Text.Encoding.UTF8.GetBytes("999988887777"), encryptedBytes);

        var imported = await f.ConfirmAsync(prepared.Value.OperationId, prepared.Value.ConfirmationToken, workbook);
        Assert.True(imported.Succeeded, imported.Message);
        Assert.Equal((2, 2, 0, 0), (imported.Value!.TotalRows, imported.Value.SucceededRows, imported.Value.FailedRows, imported.Value.SkippedRows));
        Assert.Equal("Completed", imported.Value.State);
        Assert.Equal(before + 2, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(beforeContacts + 2, await f.Db.EmployeeContacts.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(beforeHistory + 2, await f.Db.EmployeeEmploymentHistory.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId && !x.IsSuperseded));
        Assert.All(imported.Value.Rows, row => Assert.Equal("Succeeded", row.Status));
        Assert.Equal(2, imported.Value.Rows.Select(x => x.EmployeeCode).Distinct().Count());
        var publicResult = System.Text.Json.JsonSerializer.Serialize(imported.Value);
        Assert.DoesNotContain("999988880000", publicResult);
        Assert.DoesNotContain("ABCDE0000F", publicResult);
        Assert.DoesNotContain("Asha0", publicResult);
        var persistedOperation = System.Text.Json.JsonSerializer.Serialize(
            await f.Db.EmployeeImportOperations.IgnoreQueryFilters().Where(x => x.Id == prepared.Value.OperationId)
                .Select(x => new { x.WorkbookSha256, x.ConfirmationTokenHash, x.SanitizedSummary }).SingleAsync());
        Assert.DoesNotContain("999988880000", persistedOperation);
        Assert.DoesNotContain("ABCDE0000F", persistedOperation);
        var employeeCodes = imported.Value.Rows.Select(x => x.EmployeeCode).ToArray();
        var employeeIds = await f.Db.Employees.IgnoreQueryFilters().Where(x => x.TenantId == TenantId && employeeCodes.Contains(x.EmployeeCode)).Select(x => x.Id).ToListAsync();
        var audits = await f.Db.EmployeeAuditLogs.IgnoreQueryFilters().Where(x => employeeIds.Contains(x.EmployeeId)).ToListAsync();
        Assert.True(audits.Count >= 2);
        Assert.All(audits, audit => Assert.Equal(prepared.Value.OperationId, audit.ImportBatchId));
    }

    [Fact]
    public async Task Completed_workbook_repeated_preparation_returns_conflict_with_existing_operation_id()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);

        var prepared = await f.PrepareAsync(workbook);
        Assert.True(prepared.Succeeded, prepared.Message);
        var imported = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, workbook);
        Assert.True(imported.Succeeded, imported.Message);
        Assert.Equal("Completed", imported.Value!.State);

        var repeated = await f.PrepareAsync(workbook);

        Assert.Equal(ResultStatus.Conflict, repeated.Status);
        var existing = Assert.Single(repeated.Errors ?? []);
        Assert.Equal("existingOperationId", existing.Field);
        Assert.Equal(prepared.Value.OperationId.ToString("D"), existing.Message);
        Assert.Equal(1, await f.Db.EmployeeImportOperations.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
    }

    [Theory]
    [InlineData(2018, 1, 20)]
    [InlineData(2027, 1, 20)]
    public async Task Bulk_import_preserves_historical_and_future_initial_employment_dates(int year, int month, int day)
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureManualHistoricalCodeAsync();
        var effectiveDate = new DateOnly(year, month, day);
        var workbook = await f.CreateWorkbookAsync(1, effectiveDate, "EMP000001");

        var prepared = await f.PrepareAsync(workbook);
        Assert.True(prepared.Succeeded, prepared.Message);
        var imported = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, workbook);

        Assert.True(imported.Succeeded, imported.Message);
        Assert.Equal((1, 0, 0), (imported.Value!.SucceededRows, imported.Value.FailedRows, imported.Value.SkippedRows));
        Assert.Equal("EMP000001", imported.Value.Rows.Single().EmployeeCode);
        var employee = await f.Db.Employees.IgnoreQueryFilters().SingleAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0");
        var history = await f.Db.EmployeeEmploymentHistory.IgnoreQueryFilters().SingleAsync(x => x.TenantId == TenantId && x.EmployeeId == employee.Id);
        Assert.Equal(effectiveDate, employee.DateOfJoining);
        Assert.Equal(effectiveDate, history.EffectiveFrom);
    }

    [Fact]
    public async Task Confirmation_is_durable_and_returns_before_employee_creation()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(1)); Assert.True(prepared.Succeeded, prepared.Message);
        var before = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var accepted = await f.Execution.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken);
        Assert.True(accepted.Succeeded, accepted.Message);
        Assert.Equal("Queued", accepted.Value!.State);
        Assert.Equal($"/api/employees/bulk-upload/{prepared.Value.OperationId:D}", accepted.Value.StatusUrl);
        Assert.Equal(before, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(EmployeeImportOperationState.Queued,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId)).State);
        f.Db.ClearChangeTracker(); // Accepted work is discovered from durable state in a fresh processing scope.
        Assert.True(await f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));
        var status = await f.Execution.GetStatusAsync(prepared.Value.OperationId);
        Assert.True(status.Succeeded);
        Assert.Equal((1, 1, "Completed"), (status.Value!.TotalRows, status.Value.SucceededRows, status.Value.State));
    }

    [Fact]
    public async Task Targeted_processing_executes_only_the_requested_operation_in_the_current_tenant()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var beforeEmployees = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var target = await f.PrepareAsync(await f.CreateWorkbookAsync(1));
        var sibling = await f.PrepareAsync(await f.CreateWorkbookAsync(2));
        Assert.True(target.Succeeded, target.Message);
        Assert.True(sibling.Succeeded, sibling.Message);
        Assert.True((await f.Execution.ConfirmAsync(target.Value!.OperationId, target.Value.ConfirmationToken)).Succeeded);
        Assert.True((await f.Execution.ConfirmAsync(sibling.Value!.OperationId, sibling.Value.ConfirmationToken)).Succeeded);

        Assert.True(await f.Execution.ProcessQueuedOperationAsync(target.Value.OperationId));

        var completed = await f.Execution.GetStatusAsync(target.Value.OperationId);
        var untouched = await f.Execution.GetStatusAsync(sibling.Value.OperationId);
        Assert.Equal("Completed", completed.Value!.State);
        Assert.Equal(1, completed.Value.SucceededRows);
        Assert.Equal("Queued", untouched.Value!.State);
        Assert.Equal(0, untouched.Value.SucceededRows);
        Assert.All(untouched.Value.Rows, row => Assert.Equal("Pending", row.Status));
        Assert.Equal(beforeEmployees + 1,
            await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
    }

    [Fact]
    public async Task Worker_restart_after_row_commit_skips_successful_row_instead_of_recreating_employee()
    {
        using var f = await Fixture.CreateAsync(new FailCompletedTransitionOnceInterceptor()); await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(1)); Assert.True(prepared.Succeeded, prepared.Message);
        var accepted = await f.Execution.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken);
        Assert.True(accepted.Succeeded, accepted.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));
        Assert.Equal(1, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
        Assert.Equal(EmployeeImportRowStatus.Succeeded,
            (await f.Db.EmployeeImportRows.IgnoreQueryFilters().SingleAsync(x => x.OperationId == prepared.Value.OperationId)).Status);

        f.Clock.Advance(TimeSpan.FromMinutes(11));
        f.Db.ClearChangeTracker();
        Assert.True(await f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));
        var final = await f.Execution.GetStatusAsync(prepared.Value.OperationId);
        Assert.Equal("Completed", final.Value!.State);
        Assert.Equal(1, final.Value.SucceededRows);
        Assert.Equal(1, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Repeated_preparation_of_same_workbook_resumes_same_tenant_operation_without_creating_employees()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);
        var first = await f.PrepareAsync(workbook); Assert.True(first.Succeeded, first.Message);
        var second = await f.PrepareAsync(workbook); Assert.True(second.Succeeded, second.Message);
        Assert.Equal(first.Value!.OperationId, second.Value!.OperationId);
        Assert.NotEqual(first.Value.ConfirmationToken, second.Value.ConfirmationToken);
        Assert.Single(await f.Db.EmployeeImportOperations.IgnoreQueryFilters().ToListAsync());
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));

        f.Tenant.UserId = SeedData.Users.First(x => x.TenantId == TenantId && x.Id != SeedData.Users.First(y => y.TenantId == TenantId).Id).Id;
        var takeover = await f.PrepareAsync(workbook);
        Assert.Equal(ResultStatus.Conflict, takeover.Status);
        Assert.Equal(EmployeeImportOperationState.Prepared,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync()).State);
    }

    [Fact]
    public async Task Preparing_a_queued_workbook_returns_its_existing_operation_id_without_creating_a_duplicate()
    {
        using var f = await Fixture.CreateAsync();
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);
        var prepared = await f.PrepareAsync(workbook);
        Assert.True(prepared.Succeeded, prepared.Message);
        var accepted = await f.Execution.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken);
        Assert.True(accepted.Succeeded, accepted.Message);

        var retry = await f.PrepareAsync(workbook);

        Assert.Equal(ResultStatus.Conflict, retry.Status);
        Assert.Equal("This workbook already has an active or accepted import operation.", retry.Message);
        Assert.Contains(retry.Errors!, error => error.Field == "existingOperationId" &&
            error.Message == prepared.Value.OperationId.ToString("D"));
        Assert.Single(await f.Db.EmployeeImportOperations.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(EmployeeImportOperationState.Queued,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync()).State);
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Storage_upload_failure_leaves_recoverable_reservation_and_creates_no_employee()
    {
        using var f = await Fixture.CreateWithStoreAsync(new FailingUploadStore());
        await f.ConfigureCodeAsync();
        var result = await f.PrepareAsync(await f.CreateWorkbookAsync(1));
        Assert.Equal(ResultStatus.Conflict, result.Status);
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(EmployeeImportOperationState.ArtifactPending, operation.State);
        Assert.Null(operation.ClaimLeaseId);
        Assert.Equal(1, await f.Db.EmployeeImportOperations.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await f.Db.EmployeeImportRows.IgnoreQueryFilters().CountAsync(x => x.OperationId == operation.Id));
        var storageFailure = Assert.Single(f.PreparationLogger.Entries);
        Assert.Equal(LogLevel.Error, storageFailure.Level);
        Assert.Contains("artifact-write", storageFailure.Message);
        Assert.IsType<IOException>(storageFailure.Exception);
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Retry_after_transient_storage_failure_resumes_same_operation_for_same_workbook()
    {
        var store = new RecoveringUploadStore();
        using var f = await Fixture.CreateWithStoreAsync(store);
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);

        var first = await f.PrepareAsync(workbook);
        Assert.Equal(ResultStatus.Conflict, first.Status);
        var reserved = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(EmployeeImportOperationState.ArtifactPending, reserved.State);
        Assert.Null(reserved.ClaimLeaseId);

        store.Recover();
        var retry = await f.PrepareAsync(workbook);
        Assert.True(retry.Succeeded, retry.Message);
        Assert.Equal(reserved.Id, retry.Value!.OperationId);
        Assert.Equal(EmployeeImportOperationState.Prepared,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync()).State);
        Assert.Single(await f.Db.EmployeeImportRows.IgnoreQueryFilters().Where(x => x.OperationId == reserved.Id).ToListAsync());
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Retry_with_an_active_artifact_pending_lease_returns_early_conflict_without_storage_error_log()
    {
        using var f = await Fixture.CreateWithStoreAsync(new FailingUploadStore());
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);

        var first = await f.PrepareAsync(workbook);
        Assert.Equal(ResultStatus.Conflict, first.Status);
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(EmployeeImportOperationState.ArtifactPending, operation.State);

        // Represent another request currently owning this pending operation. This exercises
        // ResumePreparationAsync's early conflict, before the artifact phase logging try/catch.
        Assert.True(operation.AcquireArtifactPreparationLease(Guid.NewGuid(), new string('A', 64),
            DateTime.UtcNow, TimeSpan.FromMinutes(10)));
        await f.Db.SaveChangesAsync();
        f.PreparationLogger.Entries.Clear();

        var retry = await f.PrepareAsync(workbook);

        Assert.Equal(ResultStatus.Conflict, retry.Status);
        Assert.Contains("active or accepted", retry.Message);
        Assert.Empty(f.PreparationLogger.Entries);
    }

    [Fact]
    public async Task Retry_recovers_verified_artifact_after_prepared_state_save_failure()
    {
        using var f = await Fixture.CreateAsync(new FailPreparedTransitionOnceInterceptor());
        await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);
        var first = await f.PrepareAsync(workbook);
        Assert.False(first.Succeeded);
        f.Db.ClearChangeTracker(); // Simulate the failed request scope ending before recovery.
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(EmployeeImportOperationState.ArtifactPending, operation.State);
        Assert.NotNull(operation.ClaimLeaseId);
        Assert.True(File.Exists(Path.Combine(f.StorageRoot, TenantId.ToString("N"), operation.Id.ToString("N") + ".hrw")));
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));

        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var recovered = await f.PrepareAsync(workbook);
        Assert.True(recovered.Succeeded, recovered.Message);
        Assert.Equal(operation.Id, recovered.Value!.OperationId);
        Assert.Equal(EmployeeImportOperationState.Prepared,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync()).State);
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Invalid_workbook_is_rejected_without_preparing_or_creating_employees()
    {
        using var f = await Fixture.CreateAsync();
        var bytes = await f.CreateWorkbookAsync(1);
        var beforeEmployees = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        workbook.Worksheet("Employees").Cell(2, 2).Value = string.Empty;
        var invalid = Save(workbook);
        var result = await f.PrepareAsync(invalid);
        Assert.Equal(ResultStatus.ValidationFailed, result.Status);
        Assert.Empty(await f.Db.EmployeeImportOperations.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(beforeEmployees, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
    }

    [Fact]
    public async Task Confirmation_is_one_use_and_replay_does_not_duplicate_creation()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var workbook = await f.CreateWorkbookAsync(1);
        var baseline = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var prepared = await f.PrepareAsync(workbook); Assert.True(prepared.Succeeded, prepared.Message);
        var first = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, workbook);
        Assert.True(first.Succeeded, first.Message);
        var replay = await f.ConfirmAsync(prepared.Value.OperationId, prepared.Value.ConfirmationToken, workbook);
        Assert.Equal(ResultStatus.Conflict, replay.Status);
        Assert.Equal(baseline + 1, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
    }

    [Fact]
    public async Task Confirmation_rejects_corrupted_stored_workbook()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(1)); Assert.True(prepared.Succeeded, prepared.Message);
        Assert.Equal(ResultStatus.ValidationFailed,
            (await f.Execution.ConfirmAsync(prepared.Value!.OperationId, string.Empty)).Status);
        await f.TamperArtifactAsync(prepared.Value!.OperationId);
        var result = await f.Execution.ConfirmAsync(prepared.Value.OperationId, prepared.Value.ConfirmationToken);
        Assert.Equal(ResultStatus.Conflict, result.Status);
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Stored_artifact_hash_mismatch_is_rejected_without_overwriting_the_artifact()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(1)); Assert.True(prepared.Succeeded, prepared.Message);
        var path = Path.Combine(f.StorageRoot, TenantId.ToString("N"), prepared.Value!.OperationId.ToString("N") + ".hrw");
        var originalArtifact = await File.ReadAllBytesAsync(path);
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId);
        operation.WorkbookSha256 = new string('f', 64);
        await f.Db.SaveChangesAsync();

        var result = await f.Execution.ConfirmAsync(prepared.Value.OperationId, prepared.Value.ConfirmationToken);
        Assert.Equal(ResultStatus.Conflict, result.Status);
        Assert.Equal(originalArtifact, await File.ReadAllBytesAsync(path));
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
    }

    [Fact]
    public async Task Master_deactivation_between_prepare_and_confirm_prevents_employee_creation()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1);
        var baseline = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var prepared = await f.PrepareAsync(bytes); Assert.True(prepared.Succeeded, prepared.Message);
        var department = await f.Db.Departments.IgnoreQueryFilters().SingleAsync(x => x.TenantId == TenantId && x.Code == "ENG");
        department.IsActive = false; await f.Db.SaveChangesAsync();
        var result = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, bytes);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("Failed", result.Value!.State);
        Assert.Equal(baseline, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(EmployeeImportOperationState.Failed,
            (await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId)).State);
    }

    [Fact]
    public async Task Runtime_employee_persistence_failure_rolls_back_row_and_employee()
    {
        using var f = await Fixture.CreateAsync(new FailEmployeeInterceptor()); await f.ConfigureCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1);
        var baseline = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var prepared = await f.PrepareAsync(bytes); Assert.True(prepared.Succeeded, prepared.Message);
        var result = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, bytes);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((0, 1), (result.Value!.SucceededRows, result.Value.FailedRows));
        Assert.Equal(baseline, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(EmployeeImportRowStatus.Failed,
            (await f.Db.EmployeeImportRows.IgnoreQueryFilters().SingleAsync(x => x.OperationId == prepared.Value.OperationId)).Status);
        var diagnostic = Assert.Single(f.PreparationLogger.Entries, x => x.Message.Contains("Employee import row onboarding failed."));
        Assert.Equal(LogLevel.Error, diagnostic.Level);
        Assert.Contains(prepared.Value.OperationId.ToString(), diagnostic.Message);
        Assert.Contains("Excel row 2", diagnostic.Message);
        Assert.Contains("stage employee_onboarding", diagnostic.Message);
        Assert.Contains("exception type InvalidOperationException", diagnostic.Message);
        Assert.Contains("error category invalid_operation", diagnostic.Message);
        Assert.DoesNotContain("sensitive-marker", diagnostic.Message);
        Assert.Null(diagnostic.Exception);
    }

    [Fact]
    public async Task Client_cancellation_rolls_back_inflight_row_and_leaves_it_for_lease_recovery()
    {
        using var f = await Fixture.CreateAsync(new CancelEmployeeInterceptor()); await f.ConfigureCodeAsync();
        var bytes = await f.CreateWorkbookAsync(1);
        var baseline = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var prepared = await f.PrepareAsync(bytes); Assert.True(prepared.Succeeded, prepared.Message);

        var accepted = await f.Execution.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken);
        Assert.True(accepted.Succeeded, accepted.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));

        Assert.Equal(baseline, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        var row = await f.Db.EmployeeImportRows.IgnoreQueryFilters().SingleAsync(x => x.OperationId == prepared.Value.OperationId);
        Assert.Equal(EmployeeImportRowStatus.Processing, row.Status);
        Assert.Null(row.EmployeeId);
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId);
        Assert.Equal(EmployeeImportOperationState.Processing, operation.State);
        Assert.NotNull(operation.ClaimLeaseExpiresAtUtc);
    }

    [Fact]
    public async Task Row_two_failure_rolls_back_that_employee_and_later_valid_rows_continue_once()
    {
        using var f = await Fixture.CreateAsync(new FailEmployeeNameInterceptor("Asha0")); await f.ConfigureCodeAsync();
        var bytes = await f.CreateWorkbookAsync(4);
        var employeeBaseline = await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var historyBaseline = await f.Db.EmployeeEmploymentHistory.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId);
        var prepared = await f.PrepareAsync(bytes); Assert.True(prepared.Succeeded, prepared.Message);
        var result = await f.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, bytes);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((3, 1, 0), (result.Value!.SucceededRows, result.Value.FailedRows, result.Value.SkippedRows));
        Assert.Equal("PartiallyCompleted", result.Value.State);
        Assert.Equal(new[] { "Failed", "Succeeded", "Succeeded", "Succeeded" }, result.Value.Rows.Select(x => x.Status));
        Assert.Equal(employeeBaseline + 3, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.Equal(historyBaseline + 3, await f.Db.EmployeeEmploymentHistory.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
        Assert.False(await f.Db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.FirstName == "Asha0"));
        Assert.All(new[] { "Asha1", "Asha2", "Asha3" }, name =>
            Assert.True(f.Db.Employees.IgnoreQueryFilters().Any(x => x.TenantId == TenantId && x.FirstName == name)));
        Assert.Equal(3, result.Value.Rows.Where(x => x.Status == "Succeeded").Select(x => x.EmployeeCode).Distinct().Count());
        Assert.Equal(3, result.Value.Rows.Where(x => x.Status == "Succeeded").Select(x => x.EmployeeCode).Count());

        var failedExport = await f.Execution.ExportFailedRowsAsync(prepared.Value.OperationId);
        Assert.True(failedExport.Succeeded, failedExport.Message);
        Assert.Equal(1, failedExport.Value!.RowCount);
        var failedCsv = System.Text.Encoding.UTF8.GetString(failedExport.Value.Content);
        Assert.Contains("Excel Row,Status,Employee Code,Error Code,Message", failedCsv);
        Assert.Contains("2,Failed,,employee.create_failed,", failedCsv);
        Assert.DoesNotContain("Asha0", failedCsv);

        var diagnostic = Assert.Single(f.PreparationLogger.Entries, x => x.Message.Contains("Employee import row onboarding failed."));
        Assert.Contains("Excel row 2", diagnostic.Message);
        Assert.Contains("failure status Exception", diagnostic.Message);
        Assert.Contains("failure fields none", diagnostic.Message);
        Assert.DoesNotContain("Asha0", diagnostic.Message);
        Assert.DoesNotContain("sensitive-marker", diagnostic.Message);

        f.Db.ClearChangeTracker();
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(prepared.Value.OperationId));
        Assert.Equal(employeeBaseline + 3, await f.Db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId));
    }

    [Fact]
    public async Task Cross_tenant_operation_access_is_not_found_and_required_permissions_are_declared()
    {
        using var f = await Fixture.CreateAsync(); await f.ConfigureCodeAsync();
        var prepared = await f.PrepareAsync(await f.CreateWorkbookAsync(1)); Assert.True(prepared.Succeeded, prepared.Message);
        f.Tenant.TenantId = SeedData.TenantIds.Demo02;
        var result = await f.Execution.ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken);
        Assert.Equal(ResultStatus.NotFound, result.Status);
        var operation = await f.Db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId);
        var recovery = await new EmployeeImportPersistenceService(f.Db, f.Tenant, TimeProvider.System)
            .ResumePreparationAsync(operation.WorkbookSha256, new string('b', 64), Guid.NewGuid());
        Assert.Equal(ResultStatus.NotFound, recovery.Status);
        foreach (var actionName in new[] { "Prepare", "Confirm" })
        {
            var action = typeof(HRMS.API.Controllers.EmployeeBulkImportExecutionController).GetMethod(actionName)!;
            var permissions = action.GetCustomAttributes(typeof(HRMS.API.Security.HasPermissionAttribute), true)
                .Cast<HRMS.API.Security.HasPermissionAttribute>().Select(x => x.Permission).ToArray();
            Assert.Contains(Permissions.Employee.Import, permissions);
            // The HTTP tests verify Create versus Edit against the persisted mode.
            Assert.Contains(Permissions.EmployeeSensitive.Edit, permissions);
        }

        foreach (var actionName in new[] { "Status", "History" })
        {
            var action = typeof(HRMS.API.Controllers.EmployeeBulkImportExecutionController).GetMethod(actionName)!;
            var permissions = action.GetCustomAttributes(typeof(HRMS.API.Security.HasPermissionAttribute), true)
                .Cast<HRMS.API.Security.HasPermissionAttribute>().Select(x => x.Permission).ToArray();
            Assert.Contains(Permissions.Employee.Import, permissions);
        }
    }

    [Fact]
    public async Task Expired_claim_recovers_processing_row_without_recreating_employee()
    {
        using var database = new SqliteInMemoryDatabase(); await database.SeedAsync();
        var tenant = new TestTenantContext(TenantId, SeedData.Users.First(x => x.TenantId == TenantId).Id);
        using var db = database.CreateContext(tenant);
        var clock = new AdjustableClock(DateTimeOffset.Parse("2026-10-28T00:00:00Z"));
        var persistence = new EmployeeImportPersistenceService(db, tenant, clock);
        var preparationLease = Guid.NewGuid();
        var prepared = await persistence.BeginPreparationAsync(new string('a', 64), new string('b', 64), 1, preparationLease);
        Assert.True(prepared.Succeeded, prepared.Message);
        Assert.True((await persistence.CompletePreparationAsync(prepared.Value!.Id, preparationLease)).Succeeded);
        var oldLease = Guid.NewGuid();
        Assert.True((await persistence.ClaimAsync(prepared.Value!.Id, new string('b', 64), oldLease)).Succeeded);
        Assert.True((await persistence.TransitionAsync(prepared.Value.Id, EmployeeImportOperationState.Processing)).Succeeded);
        Assert.True((await persistence.StartRowAsync(prepared.Value.Id, 2)).Succeeded);

        clock.Advance(TimeSpan.FromMinutes(11));
        var newLease = Guid.NewGuid();
        Assert.True((await persistence.ClaimAsync(prepared.Value.Id, new string('b', 64), newLease)).Succeeded);
        var recovered = await persistence.RecoverAbandonedRowAsync(prepared.Value.Id, 2);
        Assert.True(recovered.Succeeded, recovered.Message);
        Assert.Equal(EmployeeImportRowStatus.Pending, recovered.Value!.Status);
        Assert.False(await db.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == TenantId && x.Id == recovered.Value.EmployeeId));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestAuthorization authorization;
        private readonly EmployeeCodeConfigurationService codeConfiguration;
        private readonly IEmployeeImportWorkbookStore store;

        private readonly SqliteInMemoryDatabase? database;

        private Fixture(SqliteInMemoryDatabase? database, HrmsDbContext db, TestTenantContext tenant, TestAuthorization authorization,
            IEmployeeImportWorkbookStore? storeOverride = null)
        {
            this.database = database; Db = db; Tenant = tenant; this.authorization = authorization;
            var clock = new AdjustableClock(new DateTimeOffset(2026, 3, 4, 9, 0, 0, TimeSpan.Zero));
            Clock = clock;
            codeConfiguration = new EmployeeCodeConfigurationService(db, tenant, new EmployeeCodeConfigurationRequestValidator());
            var storageRoot = Path.Combine(Path.GetTempPath(), "hrms-import-execution-tests", Guid.NewGuid().ToString("N"));
            StorageRoot = storageRoot;
            var settings = new Dictionary<string, string?>
            {
                ["EmployeeImportStorage:RootPath"] = storageRoot,
                ["EmployeeImportStorage:RetentionDays"] = "30",
                ["EmployeeImportStorage:Encryption:ActiveKeyId"] = "test-v1",
                ["EmployeeImportStorage:Encryption:Keys:test-v1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            store = storeOverride ?? new EncryptedFileEmployeeImportWorkbookStore(configuration,
                new TestHostEnvironment(Path.GetTempPath()), tenant, clock, new EmployeeImportWorkbookCipher(configuration));
            PreparationLogger = new RecordingPreparationLogger();
            (Execution, Validation) = CreateComponents(db);
        }

        private EmployeeBulkChildImportService CreateChildService(HrmsDbContext db) => new(db, Tenant,
            new EmployeeAddressService(db, Tenant, NullLogger<EmployeeAddressService>.Instance),
            new EmployeeFamilyService(db, Tenant, NullLogger<EmployeeFamilyService>.Instance),
            new EmployeeBankDetailService(db, Tenant, NullLogger<EmployeeBankDetailService>.Instance),
            new EmployeeAuditService(db, Tenant, NullLogger<EmployeeAuditService>.Instance));

        public IEmployeeBulkImportExecutionService CreateExecution(HrmsDbContext db) => CreateComponents(db).Execution;

        private (IEmployeeBulkImportExecutionService Execution, EmployeeBulkUploadValidationService Validation) CreateComponents(HrmsDbContext db)
        {
            var sequence = new EmployeeCodeSequenceService(db, Tenant);
            var jobStatus = new JobStatusService(db, Tenant, authorization, Clock);
            var employment = new EmployeeEmploymentService(db, Tenant, authorization, NullLogger<EmployeeEmploymentService>.Instance,
                new EmployeeCodeRuleMatcher(), new EmployeeCodeRenderer(), sequence, Clock, jobStatusService: jobStatus);
            var employeeService = new EmployeeService(db, Tenant, Clock, NullLogger<EmployeeService>.Instance,
                jobStatusService: jobStatus, employmentService: employment, authorization: authorization);
            var children = CreateChildService(db);
            var update = new EmployeeBulkUpdateService(db, Tenant, authorization, new RoleResolutionService(db), Clock, employeeService,
                new EmployeeAddressService(db, Tenant, NullLogger<EmployeeAddressService>.Instance),
                new EmployeeFamilyService(db, Tenant, NullLogger<EmployeeFamilyService>.Instance),
                new EmployeeBankDetailService(db, Tenant, NullLogger<EmployeeBankDetailService>.Instance),
                new EmployeeAuditService(db, Tenant, NullLogger<EmployeeAuditService>.Instance), new EmployeePersonalDetailsRequestValidator(),
                new EmployeeAddressRequestValidator(), new EmployeeFamilyRequestValidator(), new EmployeeBankDetailRequestValidator(),
                new EmployeeContactService(db, Tenant, NullLogger<EmployeeContactService>.Instance), employment,
                new EmployeePreviousEmploymentService(db, Tenant, NullLogger<EmployeePreviousEmploymentService>.Instance),
                new EmployeeSupervisorService(db, Tenant, NullLogger<EmployeeSupervisorService>.Instance, timeProvider: Clock),
                new EmployeeContactRequestValidator(), new EmployeeEmploymentRequestValidator(), new EmploymentChangeRequestValidator(),
                new EmployeePreviousEmploymentRequestValidator(), new EmployeeSupervisorRequestValidator(),
                new EmployeeAdditionalInfoService(db, Tenant, NullLogger<EmployeeAdditionalInfoService>.Instance),
                new EmployeeEducationService(db, Tenant, NullLogger<EmployeeEducationService>.Instance),
                new EmployeeAdditionalInfoRequestValidator(), new EmployeeEducationRequestValidator());
            var validation = new EmployeeBulkUploadValidationService(db, Tenant, new EmployeePersonalDetailsRequestValidator(),
                new EmployeeContactRequestValidator(), new EmploymentChangeRequestValidator(), childImport: children, update: update);
            return (new EmployeeBulkImportExecutionService(db, Tenant, validation, new EmployeeImportPersistenceService(db, Tenant, Clock),
                store, employeeService, new EmployeeImportWorkerExecutionContext(), PreparationLogger, childImport: children, update: update,
                authorization: authorization, clock: Clock, databaseErrors: db.Database.ProviderName switch
                {
                    "MySql.EntityFrameworkCore" => new MySqlTransientErrorClassifier(),
                    "Microsoft.EntityFrameworkCore.SqlServer" => new SqlServerLeaveRequestSubmissionDeadlockClassifier(),
                    _ => null
                }), validation);
        }

        public EmployeeBulkUploadValidationService Validation { get; }
        public SqliteInMemoryDatabase Database => database ?? throw new InvalidOperationException("This fixture uses a native database.");
        public HrmsDbContext Db { get; }
        public TestTenantContext Tenant { get; }
        public IEmployeeBulkImportExecutionService Execution { get; }
        public string StorageRoot { get; }
        public AdjustableClock Clock { get; }
        public RecordingPreparationLogger PreparationLogger { get; }

        public void SetEditPermission(bool allowed) => SetPermission(Permissions.Employee.Edit, allowed);
        public void SetPermission(string permission, bool allowed) => authorization.Set(permission, allowed);

        public async Task<Employee[]> CreateUpdatePopulationAsync(int count, Func<string>? extraDiagnostics = null)
        {
            await ConfigureManualHistoricalCodeAsync();
            var bytes = await CreateWorkbookAsync(count, includeChildren: true);
            var prepared = await PrepareAsync(bytes);
            Assert.True(prepared.Succeeded, prepared.Message);
            var applied = await ConfirmAsync(prepared.Value!.OperationId, prepared.Value.ConfirmationToken, bytes);
            Assert.True(applied.Succeeded, applied.Message);
            if (applied.Value!.SucceededRows != count)
            {
                var failures = applied.Value.Rows.Where(x => x.ErrorCode is not null)
                    .GroupBy(x => (x.ErrorCode, x.Message))
                    .OrderByDescending(x => x.Count())
                    .Take(10)
                    .Select(x => $"{x.Count()} {x.Key.ErrorCode} ({x.Key.Message})");
                Assert.Fail($"Expected {count} committed employees and found {applied.Value.SucceededRows}. " +
                    $"State={applied.Value.State}; failed={applied.Value.FailedRows}; skipped={applied.Value.SkippedRows}. " +
                    $"Row outcomes: {string.Join("; ", failures)}. {extraDiagnostics?.Invoke()}");
            }
            Db.ClearChangeTracker();
            var employees = await Db.Employees.Where(x => x.EmployeeCode!.StartsWith("EMP00"))
                .OrderBy(x => x.EmployeeCode).Include(x => x.Addresses).Include(x => x.FamilyMembers)
                .Include(x => x.BankDetails).AsSplitQuery().ToArrayAsync();
            Assert.Equal(count, employees.Length);
            employees[0].MiddleName = "Preserved until cleared";
            employees[0].Addresses.Single().AddressLine2 = "Apartment";
            employees[0].BankDetails.Single().IfscCode = "SBI0001";
            await Db.SaveChangesAsync();
            Db.ClearChangeTracker();
            return employees;
        }

        public async Task<Result<EmployeeBulkImportPreparationDto>> PrepareUpdateAsync(byte[] bytes, EmployeeImportMode mode = EmployeeImportMode.UpdateOnly)
        {
            Clock.Advance(DateTimeOffset.UtcNow - Clock.GetUtcNow());
            using var stream = new MemoryStream(bytes);
            return await Execution.PrepareAsync(stream, "updates.xlsx", mode);
        }

        public async Task<Guid> QueueAndProcessUpdateAsync(Result<EmployeeBulkImportPreparationDto> prepared,
            EmployeeImportMode mode = EmployeeImportMode.UpdateOnly)
        {
            Assert.True(prepared.Succeeded, prepared.Message);
            var id = prepared.Value!.OperationId;
            Assert.Equal(mode.ToString(), prepared.Value.ImportMode);
            Assert.True((await Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
            Assert.True(await Execution.ProcessQueuedOperationAsync(id));
            return id;
        }

        public async Task TamperArtifactAsync(Guid operationId)
        {
            var path = Path.Combine(StorageRoot, TenantId.ToString("N"), operationId.ToString("N") + ".hrw");
            var encrypted = await File.ReadAllBytesAsync(path); encrypted[^1] ^= 1; await File.WriteAllBytesAsync(path, encrypted);
        }

        public static async Task<Fixture> CreateAsync(params IInterceptor[] interceptors)
        {
            var database = new SqliteInMemoryDatabase(); await database.SeedAsync();
            var tenant = new TestTenantContext(TenantId, SeedData.Users.First(x => x.TenantId == TenantId).Id);
            var authorization = new TestAuthorization(Permissions.Employee.Import, Permissions.Employee.Create, Permissions.Employee.Edit,
                Permissions.EmployeeSensitive.Edit, Permissions.EmploymentHistory.Change);
            return new Fixture(database, database.CreateContext(tenant, interceptors), tenant, authorization);
        }

        public static Fixture ForNativeContext(HrmsDbContext db, TestTenantContext tenant) => new(null, db, tenant,
            new TestAuthorization(Permissions.Employee.Import, Permissions.Employee.Create, Permissions.Employee.Edit,
                Permissions.EmployeeSensitive.Edit, Permissions.EmploymentHistory.Change));

        public static async Task<Fixture> CreateWithStoreAsync(IEmployeeImportWorkbookStore store)
        {
            var database = new SqliteInMemoryDatabase(); await database.SeedAsync();
            var tenant = new TestTenantContext(TenantId, SeedData.Users.First(x => x.TenantId == TenantId).Id);
            var authorization = new TestAuthorization(Permissions.Employee.Import, Permissions.Employee.Create, Permissions.Employee.Edit,
                Permissions.EmployeeSensitive.Edit, Permissions.EmploymentHistory.Change);
            return new Fixture(database, database.CreateContext(tenant), tenant, authorization, store);
        }

        public async Task ConfigureCodeAsync()
        {
            var result = await codeConfiguration.SaveAsync(new EmployeeCodeConfigurationRequest
            {
                AutoGenerate = true, AssignmentMode = EmployeeCodeAssignmentMode.Auto, GenerationMethod = EmployeeCodeGenerationMethod.Simple,
                Prefix = "EMP", Separator = "-", NextNumber = 1, Padding = 5, EffectiveFrom = new DateOnly(2026, 3, 4)
            });
            Assert.True(result.Succeeded, result.Message);
        }

        public async Task ConfigureManualHistoricalCodeAsync()
        {
            var result = await codeConfiguration.SaveAsync(new EmployeeCodeConfigurationRequest
            {
                AutoGenerate = false, AssignmentMode = EmployeeCodeAssignmentMode.Manual, GenerationMethod = null,
                Prefix = "EMP", Separator = "-", NextNumber = 1, Padding = 6,
                EffectiveFrom = new DateOnly(2017, 1, 2), EffectiveTo = new DateOnly(2031, 9, 30)
            });
            Assert.True(result.Succeeded, result.Message);
        }

        public async Task<byte[]> CreateWorkbookAsync(int rows, DateOnly? effectiveDate = null, string? manualEmployeeCode = null,
            bool includeChildren = false, Action<XLWorkbook>? editWorkbook = null, bool currentTemplate = false)
        {
            var template = await new EmployeeBulkUploadTemplateService(Db, Tenant).GenerateAsync();
            Assert.True(template.Succeeded, template.Message);
            using var workbook = new XLWorkbook(new MemoryStream(template.Value!));
            if (!currentTemplate) LegacyEmployeeImportWorkbook.RestoreInputHeaders(workbook);
            var sheet = workbook.Worksheet("Employees");
            var columns = sheet.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
            var children = new[] { "EmployeeAddresses", "EmployeeFamily", "EmployeeBankDetails" }.ToDictionary(
                name => name, name => includeChildren ? workbook.Worksheet(name).Row(1).CellsUsed()
                    .ToDictionary(cell => cell.GetString(), cell => cell.Address.ColumnNumber) : null);
            var designation = await Db.Designations.IgnoreQueryFilters().Where(x => x.TenantId == TenantId && x.IsActive).Select(x => x.Code).FirstAsync();
            var rowDate = (effectiveDate ?? new DateOnly(2026, 3, 4)).ToDateTime(TimeOnly.MinValue);
            for (var index = 0; index < rows; index++)
            {
                var row = index + 2;
                void Set(string header, object value) => sheet.Cell(row, columns[header]).Value = XLCellValue.FromObject(value);
                Set("First Name *", $"Asha{index}"); Set("Last Name *", "Rao"); Set("Aadhaar Number *", $"99998888{index:0000}");
                Set(currentTemplate ? "PAN Number *" : "PAN *", $"ABCDE{index:0000}F"); Set("Date of Joining *", rowDate); Set("Job Status *", "On Probation");
                Set("Employment Effective From *", rowDate); Set("Department Code *", "ENG"); Set("Designation Code *", designation);
                Set("Employment Change Reason *", "NewJoining");
                if (!currentTemplate) Set("Employment Type *", "FullTime");
                Set("Official Email", $"asha{index}@example.test");
                if (!string.IsNullOrWhiteSpace(manualEmployeeCode)) Set("Manual Employee Code", manualEmployeeCode);
                if (!includeChildren) continue;
                var employeeCode = $"EMP{index:000000}";
                Set("Manual Employee Code", employeeCode);
                SetChild("EmployeeAddresses", ("Employee Code", employeeCode.ToLowerInvariant()), ("Address Type", "Current"),
                    ("Country Code", "IN"), ("State Code", "MH"), ("City Code", "MUM"), ("Address Line 1", $"Address {index}"));
                SetChild("EmployeeFamily", ("Employee Code", employeeCode), ("First Name *", $"Child{index}"),
                    ("Last Name *", "Test"), ("Relationship", "Child"), ("Date of Birth", new DateTime(1994, 3, 4)));
                SetChild("EmployeeBankDetails", ("Employee Code", employeeCode), ("Bank Code *", "SBI"),
                    ("Account Holder Name *", $"Synthetic Holder {index}"), ("Account Number *", $"{index:0000000000}"));

                void SetChild(string name, params (string Header, object Value)[] values)
                {
                    var childSheet = workbook.Worksheet(name);
                    foreach (var (header, value) in values)
                        childSheet.Cell(row, children[name]![header]).Value = XLCellValue.FromObject(value);
                }
            }
            editWorkbook?.Invoke(workbook);
            return Save(workbook);
        }

        public Task<byte[]> CreateUpsertWorkbookAsync(Employee[] existing, int creates, bool unchangedLast = false,
            string branch = "Mixed branch", Action<XLWorkbook>? edit = null)
        {
            return CreateWorkbookAsync(creates + existing.Length, includeChildren: true, editWorkbook: workbook =>
            {
                var employeeSheet = workbook.Worksheet("Employees");
                var addressSheet = workbook.Worksheet("EmployeeAddresses");
                var familySheet = workbook.Worksheet("EmployeeFamily");
                var bankSheet = workbook.Worksheet("EmployeeBankDetails");
                var createIndex = 0;
                var updateIndex = 0;
                for (var index = 0; index < creates + existing.Length; index++)
                {
                    var row = index + 2;
                    if (createIndex < creates && (index % 2 == 0 || updateIndex == existing.Length))
                    {
                        var code = $"NEW{createIndex:000000}";
                        SetCell(employeeSheet, row, "Manual Employee Code", code);
                        SetCell(employeeSheet, row, "Aadhaar Number *", $"77778888{createIndex:0000}");
                        SetCell(employeeSheet, row, "PAN *", $"ZYXWE{createIndex:0000}F");
                        SetCell(employeeSheet, row, "Official Email", $"mixed-new-{createIndex}@example.test");
                        foreach (var child in new[] { addressSheet, familySheet, bankSheet })
                            SetCell(child, row, "Employee Code", code.ToLowerInvariant());
                        createIndex++;
                        continue;
                    }
                    var employee = existing[updateIndex++];
                    bool unchanged = unchangedLast && updateIndex == existing.Length;
                    foreach (var sheet in new[] { employeeSheet, addressSheet, familySheet, bankSheet })
                        sheet.Row(row).Clear(XLClearOptions.Contents);
                    var updateCode = employee.EmployeeCode!.ToLowerInvariant();
                    SetCell(employeeSheet, row, "Manual Employee Code", updateCode);
                    if (unchanged) continue;
                    SetCell(employeeSheet, row, "First Name *", "Mixed update");
                    SetCell(employeeSheet, row, "Middle Name", "#CLEAR");
                    SetCell(addressSheet, row, "Employee Code", updateCode);
                    SetCell(addressSheet, row, "Address Record ID", employee.Addresses.Single().Id.ToString("D"));
                    SetCell(addressSheet, row, "Address Line 2", "#CLEAR");
                    SetCell(familySheet, row, "Employee Code", updateCode);
                    SetCell(familySheet, row, "Family Record ID", employee.FamilyMembers.Single().Id.ToString("D"));
                    SetCell(familySheet, row, "Occupation", "Student");
                    SetCell(bankSheet, row, "Employee Code", updateCode);
                    SetCell(bankSheet, row, "Bank Detail ID", employee.BankDetails.Single().Id.ToString("D"));
                    SetCell(bankSheet, row, "IFSC Code", "#CLEAR");
                    SetCell(bankSheet, row, "Branch Name", branch);
                }
                edit?.Invoke(workbook);
            });
        }

        public async Task<Result<EmployeeBulkImportPreparationDto>> PrepareAsync(byte[] bytes)
        { using var stream = new MemoryStream(bytes); return await Execution.PrepareAsync(stream, "employees.xlsx"); }

        public async Task<Result<EmployeeBulkImportExecutionDto>> ConfirmAsync(Guid operationId, string token, byte[] bytes)
        {
            var accepted = await Execution.ConfirmAsync(operationId, token);
            if (!accepted.Succeeded)
                return Result<EmployeeBulkImportExecutionDto>.Failure(accepted.Status, accepted.Message, accepted.Errors);
            await Execution.ProcessQueuedOperationAsync(operationId);
            var status = await Execution.GetStatusAsync(operationId);
            return status.Succeeded
                ? Result<EmployeeBulkImportExecutionDto>.Success(new(status.Value!.OperationId, status.Value.TotalRows,
                    status.Value.SucceededRows, status.Value.FailedRows, status.Value.SkippedRows, status.Value.State, status.Value.Rows))
                : Result<EmployeeBulkImportExecutionDto>.Failure(status.Status, status.Message, status.Errors);
        }

        public void Dispose() { Db.Dispose(); database?.Dispose(); if (Directory.Exists(StorageRoot)) Directory.Delete(StorageRoot, true); }
    }

    private sealed class TestHostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "HRMS.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestAuthorization(params string[] permissions) : ICurrentAuthorizationContext
    {
        private readonly HashSet<string> granted = permissions.ToHashSet(StringComparer.Ordinal);
        public bool HasAnyPermission(params string[] requested) => requested.Any(granted.Contains);
        public void Set(string permission, bool allowed)
        {
            if (allowed) granted.Add(permission);
            else granted.Remove(permission);
        }
    }

    private sealed class FailEmployeeInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(x => x.State == EntityState.Added && x.Entity is Employee))
                throw new InvalidOperationException("Deliberate employee persistence failure; sensitive-marker=do-not-log.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailEmployeeNameInterceptor(string employeeName) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(x => x.State == EntityState.Added && x.Entity is Employee { FirstName: var name } && name == employeeName))
                throw new InvalidOperationException("Deliberate row persistence failure.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CancelEmployeeInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries().Any(x => x.State == EntityState.Added && x.Entity is Employee))
                throw new OperationCanceledException("Simulated client cancellation.", cancellationToken);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailPreparedTransitionOnceInterceptor : SaveChangesInterceptor
    {
        private bool failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!failed && eventData.Context!.ChangeTracker.Entries().Any(x => x.Entity is EmployeeImportOperation
                    { State: EmployeeImportOperationState.Prepared } && x.State == EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("Simulated database transition interruption.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailCompletedTransitionOnceInterceptor : SaveChangesInterceptor
    {
        private bool failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!failed && eventData.Context!.ChangeTracker.Entries().Any(x => x.Entity is EmployeeImportOperation
                    { State: EmployeeImportOperationState.Completed } && x.State == EntityState.Modified))
            {
                failed = true;
                throw new InvalidOperationException("Simulated process interruption after employee commit.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailingUploadStore : IEmployeeImportWorkbookStore
    {
        public Task SaveAsync(Guid operationId, Stream workbook, string expectedSha256, CancellationToken cancellationToken = default)
            => throw new IOException("Simulated isolated artifact storage failure.");
        public Task<Stream?> OpenReadAsync(Guid operationId, string expectedSha256, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(null);
        public Task<bool> IsAvailableAsync(Guid operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
        public Task<bool> DeleteExpiredAsync(Guid operationId, DateTime completedAtUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class RecoveringUploadStore : IEmployeeImportWorkbookStore
    {
        private readonly Dictionary<Guid, byte[]> artifacts = [];
        private bool recovered;
        public void Recover() => recovered = true;
        public Task SaveAsync(Guid operationId, Stream workbook, string expectedSha256, CancellationToken cancellationToken = default)
        {
            if (!recovered) throw new IOException("Simulated temporary storage outage.");
            using var content = new MemoryStream();
            workbook.CopyTo(content);
            artifacts.Add(operationId, content.ToArray());
            return Task.CompletedTask;
        }
        public Task<Stream?> OpenReadAsync(Guid operationId, string expectedSha256, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream?>(artifacts.TryGetValue(operationId, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
        public Task<bool> IsAvailableAsync(Guid operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(artifacts.ContainsKey(operationId));
        public Task<bool> DeleteExpiredAsync(Guid operationId, DateTime completedAtUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class RecordingPreparationLogger : ILogger<EmployeeBulkImportExecutionService>
    {
        public List<(LogLevel Level, EventId EventId, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId, formatter(state, exception), exception));
    }

    private sealed class AdjustableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan amount) => current += amount;
    }

    private static byte[] Save(XLWorkbook workbook)
    { using var stream = new MemoryStream(); workbook.SaveAs(stream); return stream.ToArray(); }
}
