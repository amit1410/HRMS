using System.Diagnostics;
using System.Globalization;
using ClosedXML.Excel;
using HRMS.Application.Common;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HRMS.Tests;

public sealed partial class EmployeeBulkImportExecutionTests
{
    [Fact]
    public async Task Phase6_create_only_saves_employment_details_previous_employment_and_supervisors()
    {
        using var f = await Fixture.CreateAsync();
        var manager = (await f.CreateUpdatePopulationAsync(1))[0];
        f.Clock.Advance(DateTimeOffset.UtcNow - f.Clock.GetUtcNow());
        var bytes = await f.CreateUpsertWorkbookAsync([], 1, edit: workbook =>
        {
            var sheet = workbook.Worksheet("Employees");
            SetCell(sheet, 2, "Manager Employee Code", manager.EmployeeCode!);
            SetCell(sheet, 2, "Referred By Employee Code", manager.EmployeeCode!);
            SetCell(sheet, 2, "Notice Period", "30");
            SetCell(sheet, 2, "Notice Period Unit", "Days");
            SetCell(sheet, 2, "Personal Phone", "001234567");
            SetCell(sheet, 2, "Contract ID", "0007");
            WritePrevious(workbook.Worksheet("EmployeePreviousEmployment"), 2, "NEW000000", "Previous company");
            var education = workbook.Worksheet("EmployeeEducation");
            SetCell(education, 2, "Employee Code", "NEW000000");
            SetCell(education, 2, "Qualification *", "Synthetic diploma");
            var supervisor = workbook.Worksheet("EmployeeSupervisors");
            SetCell(supervisor, 2, "Employee Code", "new000000");
            SetCell(supervisor, 2, "L2 Manager Code", manager.EmployeeCode!.ToLowerInvariant());
        });
        var prepared = await f.PrepareAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        var result = await f.ConfirmAsync(id, prepared.Value.ConfirmationToken, bytes);
        Assert.Equal(1, result.Value!.SucceededRows);

        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var employee = await db.Employees.SingleAsync(x => x.EmployeeCode == "NEW000000");
        Assert.Equal(new DateOnly(2026, 3, 4), employee.DateOfJoining);
        var file = await db.EmployeeEmployments.SingleAsync(x => x.EmployeeId == employee.Id);
        Assert.Equal((30, "Days", manager.Id), (file.NoticePeriod, file.NoticePeriodUnit, file.ReferredByEmployeeId));
        Assert.Equal("001234567", await db.EmployeeContacts.Where(x => x.EmployeeId == employee.Id).Select(x => x.PersonalPhone).SingleAsync());
        Assert.Equal("0007", await db.EmployeeAdditionalInfo.Where(x => x.EmployeeId == employee.Id).Select(x => x.ContractId).SingleAsync());
        Assert.Equal("Synthetic diploma", await db.EmployeeEducationRecords.Where(x => x.EmployeeId == employee.Id).Select(x => x.Qualification).SingleAsync());
        Assert.Equal("Previous company", await db.EmployeePreviousEmployments.Where(x => x.EmployeeId == employee.Id).Select(x => x.Company).SingleAsync());
        Assert.Equal(manager.Id, await db.EmployeeSupervisors.Where(x => x.EmployeeId == employee.Id).Select(x => x.L2ManagerId).SingleAsync());
        Assert.Equal(manager.Id, await db.EmployeeEmploymentHistory.Where(x => x.EmployeeId == employee.Id).Select(x => x.ManagerId).SingleAsync());
        Assert.Equal(3, await db.EmployeeAuditLogs.CountAsync(x => x.ImportBatchId == id &&
            (x.Section == "PreviousEmployment" || x.Section == "Supervisor" && x.FieldName == "L2 Manager Code" ||
             x.Section == "Employment" && x.FieldName == "Referred By Employee Code")));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
    }

    [Fact]
    public async Task Phase6_update_only_patches_master_data_and_preserves_blank_fields_on_replay()
    {
        using var f = await Fixture.CreateAsync();
        var employees = await f.CreateUpdatePopulationAsync(2);
        var employee = employees[0];
        var editable = await f.Db.Employees.SingleAsync(x => x.Id == employee.Id);
        f.Db.EmployeePreviousEmployments.Add(new()
        {
            Id = Guid.NewGuid(), TenantId = TenantId, EmployeeId = employee.Id,
            Company = "Previous company", Designation = "Keep me", Location = "Clear me"
        });
        editable.Phone = "000111";
        editable.PfNumber = "SYNTHETIC";
        await f.Db.SaveChangesAsync();
        var previousId = await f.Db.EmployeePreviousEmployments.Where(x => x.EmployeeId == employee.Id).Select(x => x.Id).SingleAsync();
        f.Db.ClearChangeTracker();
        var effective = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        var date = effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var bytes = UpdateWorkbook(
            [("Manual Employee Code", [employee.EmployeeCode!.ToLowerInvariant()]),
             ("Official Phone", ["#CLEAR"]), ("Personal Phone", ["0012000"]), ("PF Number", ["#CLEAR"]),
             ("Birth Country Code", ["IN"]), ("Birth State Code", ["MH"]), ("Birth City Code", ["MUM"]),
             ("Notice Period", ["2"]), ("Notice Period Unit", ["Months"]), ("Job Status *", ["Confirmed"]),
             ("Employment Effective From *", [date]), ("Employment Change Reason *", ["ManagerChange"]),
             ("Manager Employee Code", [employees[1].EmployeeCode!]), ("Business Role", ["New role"])],
            workbook =>
            {
                AppendUpdateSheet(workbook, "EmployeePreviousEmployment", ["Employee Code", "Previous Employment ID", "Location"],
                    [employee.EmployeeCode!, previousId.ToString("D"), "#CLEAR"]);
                AppendUpdateSheet(workbook, "EmployeeSupervisors", ["Employee Code", "Time Manager Code"],
                    [employee.EmployeeCode!, employees[1].EmployeeCode!]);
            });
        var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes));
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal("Update", Assert.Single(status.Rows).Action);
        Assert.Equal(1, status.SucceededRows);

        await using var db = f.Database.CreateIsolatedContext(f.Tenant);
        var saved = await db.Employees.SingleAsync(x => x.Id == employee.Id);
        Assert.Equal(employee.Email, saved.Email);
        Assert.Equal(employee.DateOfJoining, saved.DateOfJoining);
        Assert.Equal("Preserved until cleared", saved.MiddleName);
        Assert.Null(saved.Phone);
        Assert.Null(saved.PfNumber);
        Assert.NotNull(saved.BirthCityId);
        Assert.Equal("Confirmed", saved.JobStatus);
        Assert.Null(saved.ReportingManagerId);
        var position = await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == employee.Id && x.EffectiveFrom == effective);
        Assert.Equal((employee.DepartmentId, employees[1].Id, "New role"), (position.DepartmentId, position.ManagerId, position.BusinessRole));
        Assert.Equal(effective.AddDays(-1), await db.EmployeeEmploymentHistory
            .Where(x => x.EmployeeId == employee.Id && x.Id != position.Id).Select(x => x.EffectiveTo).SingleAsync());
        var previous = await db.EmployeePreviousEmployments.SingleAsync(x => x.Id == previousId);
        Assert.Equal("Keep me", previous.Designation);
        Assert.Null(previous.Location);
        Assert.Equal(employees[1].Id, await db.EmployeeSupervisors.Where(x => x.EmployeeId == employee.Id).Select(x => x.TimeManagerId).SingleAsync());
        Assert.DoesNotContain(await db.EmployeeAuditLogs.Where(x => x.ImportBatchId == id).ToListAsync(),
            x => x.FieldName is "PF Number" or "Personal Phone" && (x.OldValue is not null || x.NewValue is not null));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
        Assert.Equal(ResultStatus.Conflict, (await f.PrepareUpdateAsync(bytes)).Status);
    }

    [Fact]
    public async Task Phase6_preview_rejects_missing_employment_permission_and_duplicate_previous_employment()
    {
        using var f = await Fixture.CreateAsync();
        var employee = (await f.CreateUpdatePopulationAsync(1))[0];
        var code = employee.EmployeeCode!;
        f.SetPermission(Permissions.EmploymentHistory.Change, false);
        var bytes = UpdateWorkbook([("Manual Employee Code", [code]), ("Notice Period", ["30"]), ("Notice Period Unit", ["Days"])],
            x =>
            {
                AppendUpdateSheet(x, "EmployeePreviousEmployment", ["Employee Code", "Company *"], [code, "Same company"]);
                var previous = x.Worksheet("EmployeePreviousEmployment");
                SetCell(previous, 3, "Employee Code", code);
                SetCell(previous, 3, "Company *", "same company");
            });
        using var stream = new MemoryStream(bytes);
        var result = await f.Validation.ValidateAsync(stream, EmployeeImportMode.UpdateOnly);
        var issues = Assert.Single(result.Value!.Rows).Issues;
        Assert.Contains(issues, x => x.ErrorCode == "authorization.employment_denied");
        Assert.Contains(issues, x => x.ErrorCode == "child.duplicate");
    }

    [Fact]
    [Trait("Category", "Phase6LargeWorkbook")]
    public async Task Phase6_upsert_ten_thousand_rows_restarts_and_replays_without_duplicate_history_or_children()
    {
        const int each = 5000;
        using var f = await Fixture.CreateAsync(new InterruptPreviousEmployment());
        var population = await f.CreateUpdatePopulationAsync(each);
        using var process = Process.GetCurrentProcess();
        var timer = Stopwatch.StartNew();
        var bytes = await f.CreateUpsertWorkbookAsync(population, each, edit: AddPhase6MixedFields);
        var prepared = await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        var preparation = timer.Elapsed;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(id));

        await using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        Assert.Equal(1, await verify.EmployeePreviousEmployments.CountAsync());
        Assert.Equal(1, await verify.EmployeeEmploymentHistory.CountAsync(x => x.EmployeeId == population[0].Id));
        Assert.False(await verify.EmployeeEmployments.AnyAsync(x => x.EmployeeId == population[0].Id && x.NoticePeriod == 14));
        Assert.False(await verify.EmployeeContacts.AnyAsync(x => x.EmployeeId == population[0].Id && x.PersonalPhone == "001100"));
        var committed = await verify.EmployeeAuditLogs.Where(x => x.ImportBatchId == id).OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync();
        Assert.NotEmpty(committed);
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var restarted = f.CreateExecution(verify);
        Assert.True(await restarted.ProcessQueuedOperationAsync(id));
        await VerifyMixedRowsAsync(verify, restarted, id, each, each, 0);
        await VerifyPhase6MixedFieldsAsync(verify, id, each * 2, 500);
        Assert.Equal(committed.Length, await verify.EmployeeAuditLogs.CountAsync(x => committed.Contains(x.Id)));
        Assert.Equal(ResultStatus.Conflict, (await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert)).Status);
        process.Refresh();
        output.WriteLine($"Phase 6 SQLite: {bytes.Length:N0} bytes; preparation {preparation.TotalSeconds:F2}s; restart and verification {timer.Elapsed.TotalSeconds:F2}s total; peak {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }

    [Phase6NativeFact("MYSQL")]
    [Trait("Category", "Phase6NativeRuntime")]
    public Task Phase6_mysql_upsert_persists_master_data() => VerifyPhase6NativeAsync("MySql");

    [Phase6NativeFact("SQLSERVER")]
    [Trait("Category", "Phase6NativeRuntime")]
    public Task Phase6_sql_server_upsert_persists_master_data() => VerifyPhase6NativeAsync("SqlServer");

    private Task VerifyPhase6NativeAsync(string provider) =>
        WithNativeImportDatabaseAsync(provider, phase5: false, async (f, db) =>
        {
            var population = await f.CreateUpdatePopulationAsync(2);
            var bytes = await f.CreateUpsertWorkbookAsync(population, 2, edit: AddPhase6MixedFields);
            var id = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(bytes, EmployeeImportMode.Upsert), EmployeeImportMode.Upsert);
            await VerifyMixedRowsAsync(db, f.Execution, id, 2, 2, 0);
            await VerifyPhase6MixedFieldsAsync(db, id, 4, 1);
        }, phase6: true);

    private static void AddPhase6MixedFields(XLWorkbook workbook)
    {
        var sheet = workbook.Worksheet("Employees");
        var previous = workbook.Worksheet("EmployeePreviousEmployment");
        var education = workbook.Worksheet("EmployeeEducation");
        var headers = sheet.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
        var childHeaders = previous.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
        var educationHeaders = education.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
        var effective = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var updateIndex = 0;
        foreach (var row in sheet.RowsUsed(XLCellsUsedOptions.Contents).Skip(1))
        {
            var code = row.Cell(headers["Manual Employee Code"]).GetString();
            row.Cell(headers["Personal Phone"]).Value = "001100";
            row.Cell(headers["Notice Period"]).Value = 14;
            row.Cell(headers["Notice Period Unit"]).Value = "Days";
            row.Cell(headers["Contract ID"]).Value = "001";
            previous.Cell(row.RowNumber(), childHeaders["Employee Code"]).Value = code;
            previous.Cell(row.RowNumber(), childHeaders["Company *"]).Value = code.Equals("emp000000", StringComparison.OrdinalIgnoreCase)
                ? InterruptPreviousEmployment.Company : "Phase6 previous";
            if ((row.RowNumber() - 2) % 1000 == 0)
            {
                education.Cell(row.RowNumber(), educationHeaders["Employee Code"]).Value = code;
                education.Cell(row.RowNumber(), educationHeaders["Qualification *"]).Value = "Synthetic qualification";
            }
            if (code.StartsWith("EMP", StringComparison.OrdinalIgnoreCase) && updateIndex++ % 10 == 0)
            {
                row.Cell(headers["Employment Effective From *"]).Value = effective;
                row.Cell(headers["Employment Change Reason *"]).Value = "RoleChange";
                row.Cell(headers["Business Role"]).Value = "Phase6 position";
            }
        }
    }

    private static void WritePrevious(IXLWorksheet sheet, int row, string code, string company)
    {
        SetCell(sheet, row, "Employee Code", code);
        SetCell(sheet, row, "Company *", company);
    }

    private static async Task VerifyPhase6MixedFieldsAsync(HrmsDbContext db, Guid batchId, int total, int positionChanges)
    {
        var ids = db.EmployeeImportRows.Where(x => x.OperationId == batchId).Select(x => x.EmployeeId!.Value);
        Assert.Equal(total, await db.EmployeeContacts.CountAsync(x => ids.Contains(x.EmployeeId) && x.PersonalPhone == "001100"));
        Assert.Equal(total, await db.EmployeeEmployments.CountAsync(x => ids.Contains(x.EmployeeId) && x.NoticePeriod == 14));
        Assert.Equal(total, await db.EmployeeAdditionalInfo.CountAsync(x => ids.Contains(x.EmployeeId) && x.ContractId == "001"));
        Assert.Equal((total + 999) / 1000, await db.EmployeeEducationRecords.CountAsync(x => ids.Contains(x.EmployeeId)));
        var previous = db.EmployeePreviousEmployments.Where(x => ids.Contains(x.EmployeeId));
        Assert.Equal(total, await previous.CountAsync());
        Assert.Equal(total, await previous.Select(x => x.EmployeeId).Distinct().CountAsync());
        Assert.Equal(total + positionChanges, await db.EmployeeEmploymentHistory.CountAsync(x => ids.Contains(x.EmployeeId)));
        Assert.Equal(positionChanges, await db.EmployeeAuditLogs.Where(x => x.ImportBatchId == batchId &&
            x.Section == "EmploymentHistory").Select(x => x.RecordId).Distinct().CountAsync());
    }

    private sealed class InterruptPreviousEmployment : SaveChangesInterceptor
    {
        public const string Company = "Phase6 interrupted previous";
        private readonly Dictionary<string, int> failureCounts = [];

        public string FailureSummary => string.Join(", ", failureCounts.Select(x => $"{x.Key}={x.Value}"));

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            var error = eventData.Exception is DbUpdateException { InnerException: { } providerError }
                ? providerError : eventData.Exception;
            var outcome = error switch
            {
                MySql.Data.MySqlClient.MySqlException mysql => $"MySQL/{mysql.Number}",
                Microsoft.Data.SqlClient.SqlException sqlServer => $"SQL Server/{sqlServer.Number}",
                _ => error.GetType().Name
            };
            failureCounts[outcome] = failureCounts.GetValueOrDefault(outcome) + 1;
            return base.SaveChangesFailedAsync(eventData, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<EmployeePreviousEmployment>()
                .Any(x => x.State == EntityState.Added && x.Entity.Company == Company))
                throw new OperationCanceledException("Synthetic interruption after Phase 6 position and employment writes.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class Phase6NativeFactAttribute : FactAttribute
    {
        public Phase6NativeFactAttribute(string provider)
        {
            if (Environment.GetEnvironmentVariable($"HRMS_PHASE6_TEST_{provider}") != "1")
                Skip = $"Requires the dedicated Phase 6 {provider} scratch instance.";
        }
    }
}
