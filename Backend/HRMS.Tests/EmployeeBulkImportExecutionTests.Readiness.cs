using System.Data.Common;
using System.Diagnostics;
using HRMS.Application.Common;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HRMS.Tests;

public sealed partial class EmployeeBulkImportExecutionTests
{
    [Fact]
    public async Task Transient_row_checkpoint_and_onboarding_failures_retry_without_duplicate_records()
    {
        var fault = new TransientRowWrites();
        using var f = await Fixture.CreateAsync(fault);
        await f.CreateUpdatePopulationAsync(1);
        var id = await f.Db.EmployeeImportOperations.Select(x => x.Id).SingleAsync();
        Assert.True(fault.CheckpointInterrupted);
        Assert.True(fault.OnboardingInterrupted);
        Assert.Equal(2, f.PreparationLogger.Entries.Count(x => x.Message.Contains("will retry a database failure")));
        await VerifyChildCountsAsync(f.Db, id, 1);
        var employeeId = await f.Db.Employees.Where(x => x.EmployeeCode == "EMP000000").Select(x => x.Id).SingleAsync();
        Assert.Equal(1, await f.Db.EmployeeEmploymentHistory.CountAsync(x => x.EmployeeId == employeeId));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
    }

    [Fact]
    public async Task Lost_commit_acknowledgement_checks_durable_row_before_retrying()
    {
        var fault = new LostCommitAcknowledgement();
        using var f = await Fixture.CreateAsync(fault);
        await f.CreateUpdatePopulationAsync(1);
        var id = await f.Db.EmployeeImportOperations.Select(x => x.Id).SingleAsync();
        Assert.True(fault.Interrupted);
        Assert.Single(f.PreparationLogger.Entries, x => x.Message.Contains("will retry a database failure"));
        await VerifyChildCountsAsync(f.Db, id, 1);
        var employeeId = await f.Db.Employees.Where(x => x.EmployeeCode == "EMP000000").Select(x => x.Id).SingleAsync();
        Assert.Equal(1, await f.Db.EmployeeEmploymentHistory.CountAsync(x => x.EmployeeId == employeeId));
        Assert.False(await f.Execution.ProcessQueuedOperationAsync(id));
    }

    private sealed class LostCommitAcknowledgement : DbTransactionInterceptor
    {
        public bool Interrupted { get; private set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Interrupted && eventData.Context!.ChangeTracker.Entries<EmployeeImportRow>()
                .Any(x => x.Entity.Status == EmployeeImportRowStatus.Succeeded))
            {
                Interrupted = true;
                throw new CommitTransportException();
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    private sealed class CommitTransportException() : DbException("Synthetic transport failure after the commit.");

    private sealed class TransientRowWrites : SaveChangesInterceptor
    {
        public bool CheckpointInterrupted { get; private set; }
        public bool OnboardingInterrupted { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            if (!CheckpointInterrupted && tracker.Entries<EmployeeImportRow>()
                .Any(x => x.State == EntityState.Modified && x.Entity.Status == EmployeeImportRowStatus.Processing))
            {
                CheckpointInterrupted = true;
                throw new TimeoutException("Synthetic transient failure writing a row-start checkpoint.");
            }
            if (!OnboardingInterrupted && tracker.Entries<Employee>().Any(x => x.State == EntityState.Added))
            {
                OnboardingInterrupted = true;
                throw new TimeoutException("Synthetic transient failure saving onboarding.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task UpdateOnly_prepared_code_cannot_be_reassigned_to_a_different_employee()
    {
        using var f = await Fixture.CreateAsync();
        var population = await f.CreateUpdatePopulationAsync(2);
        var target = population[0];
        var replacement = population[1];
        var bytes = UpdateWorkbook([("Manual Employee Code", [target.EmployeeCode!]), ("First Name *", ["Wrong employee"])]);
        var prepared = await f.PrepareUpdateAsync(bytes);
        Assert.True(prepared.Succeeded, prepared.Message);
        var row = await f.Db.EmployeeImportRows.SingleAsync(x => x.OperationId == prepared.Value!.OperationId);
        Assert.Equal(target.Id, row.PreparedTargetEmployeeId);

        // Reassign the code without modifying the version columns, as an external data restore could.
        await f.Db.Employees.Where(x => x.Id == target.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EmployeeCode, "RENAMED"));
        await f.Db.Employees.Where(x => x.Id == replacement.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EmployeeCode, target.EmployeeCode));
        var id = await f.QueueAndProcessUpdateAsync(prepared);
        var status = (await f.Execution.GetStatusAsync(id)).Value!;
        Assert.Equal((0, 1), (status.SucceededRows, status.FailedRows));
        Assert.Equal("employee.concurrent_change", Assert.Single(status.Rows).ErrorCode);
        Assert.False(await f.Db.Employees.AnyAsync(x => x.FirstName == "Wrong employee"));
    }

    [Fact]
    [Trait("Category", "Phase7RuntimeScale")]
    public async Task Phase7_sqlite_create_update_and_upsert_each_process_ten_thousand_rows()
    {
        using var f = await Fixture.CreateAsync(new InterruptPreviousEmployment());
        await using var verify = f.Database.CreateIsolatedContext(f.Tenant);
        await VerifyPhase7ScaleAsync("SQLite", f, verify);
    }

    [Phase6NativeFact("MYSQL")]
    [Trait("Category", "Phase7RuntimeScale")]
    public Task Phase7_mysql_create_update_and_upsert_each_process_ten_thousand_rows() => VerifyPhase7NativeScaleAsync("MySql");

    [Phase6NativeFact("SQLSERVER")]
    [Trait("Category", "Phase7RuntimeScale")]
    public Task Phase7_sql_server_create_update_and_upsert_each_process_ten_thousand_rows() => VerifyPhase7NativeScaleAsync("SqlServer");

    private Task VerifyPhase7NativeScaleAsync(string provider)
    {
        var interceptor = new InterruptPreviousEmployment();
        return WithNativeImportDatabaseAsync(provider, phase5: true,
            (f, db) => VerifyPhase7ScaleAsync(provider, f, db, interceptor),
            phase6: true, importInterceptor: interceptor);
    }

    private async Task VerifyPhase7ScaleAsync(string provider, Fixture f, HrmsDbContext verify,
        InterruptPreviousEmployment? diagnostics = null)
    {
        const int total = 10_000;
        const int half = total / 2;
        var elapsed = Stopwatch.StartNew();
        var population = await f.CreateUpdatePopulationAsync(total, () =>
            $"Provider save failures: {diagnostics?.FailureSummary}. " +
            string.Join(" ", f.PreparationLogger.Entries.Where(x => x.Level == Microsoft.Extensions.Logging.LogLevel.Error)
                .Take(5).Select(x => x.Message)));
        var createId = await verify.EmployeeImportOperations.Select(x => x.Id).SingleAsync();
        await VerifyChildCountsAsync(verify, createId, total);
        Assert.False(await f.CreateExecution(verify).ProcessQueuedOperationAsync(createId));
        output.WriteLine($"{provider} Create Only: {total} committed; {elapsed.Elapsed.TotalSeconds:F2}s.");

        elapsed.Restart();
        var update = UpdateWorkbook(
        [
            ("Manual Employee Code", population.Select(x => x.EmployeeCode!.ToLowerInvariant()).ToArray()),
            ("Personal Phone", Enumerable.Repeat("002200", total).ToArray()),
            ("Citizenship", Enumerable.Repeat("India", total).ToArray()),
            ("PF Number", Enumerable.Repeat("000123", total).ToArray())
        ]);
        var updateId = await f.QueueAndProcessUpdateAsync(await f.PrepareUpdateAsync(update));
        var updated = (await f.Execution.GetStatusAsync(updateId)).Value!;
        Assert.Equal((total, 0, 0), (updated.SucceededRows, updated.FailedRows, updated.SkippedRows));
        Assert.Equal(total, await verify.EmployeeContacts.CountAsync(x => x.PersonalPhone == "002200"));
        Assert.Equal(total, await verify.Employees.CountAsync(x => x.PfNumber == "000123" && x.Citizenship == "India"));
        Assert.False(await f.CreateExecution(verify).ProcessQueuedOperationAsync(updateId));
        output.WriteLine($"{provider} Update Only: {total} committed; {update.Length} bytes; {elapsed.Elapsed.TotalSeconds:F2}s.");

        elapsed.Restart();
        var supervisorCode = population[^1].EmployeeCode!;
        var supervisorId = population[^1].Id;
        var mixed = await f.CreateUpsertWorkbookAsync(population.Take(half).ToArray(), half, edit: workbook =>
        {
            AddPhase6MixedFields(workbook);
            var supervisors = workbook.Worksheet("EmployeeSupervisors");
            SetCell(supervisors, 2, "Employee Code", "NEW000000");
            SetCell(supervisors, 2, "L2 Manager Code", supervisorCode);
            SetCell(supervisors, 3, "Employee Code", population[0].EmployeeCode!);
            SetCell(supervisors, 3, "Time Manager Code", supervisorCode);
        });
        var prepared = await f.PrepareUpdateAsync(mixed, EmployeeImportMode.Upsert);
        Assert.True(prepared.Succeeded, prepared.Message);
        var id = prepared.Value!.OperationId;
        Assert.True((await f.Execution.ConfirmAsync(id, prepared.Value.ConfirmationToken)).Succeeded);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Execution.ProcessQueuedOperationAsync(id));
        Assert.Equal(1, await verify.EmployeePreviousEmployments.CountAsync());
        Assert.Equal(1, await verify.EmployeeEmploymentHistory.CountAsync(x => x.EmployeeId == population[0].Id));
        Assert.Equal("002200", await verify.EmployeeContacts.Where(x => x.EmployeeId == population[0].Id)
            .Select(x => x.PersonalPhone).SingleAsync());
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var restarted = f.CreateExecution(verify);
        Assert.True(await restarted.ProcessQueuedOperationAsync(id));
        await VerifyMixedRowsAsync(verify, restarted, id, half, half, 0);
        await VerifyPhase6MixedFieldsAsync(verify, id, total, 500);
        Assert.Equal(2, await verify.EmployeeSupervisors.CountAsync(x =>
            x.L2ManagerId == supervisorId || x.TimeManagerId == supervisorId));
        Assert.Equal(ResultStatus.Conflict, (await f.PrepareUpdateAsync(mixed, EmployeeImportMode.Upsert)).Status);
        Assert.Equal(total + half, await verify.Employees.CountAsync(x => x.EmployeeCode!.StartsWith("EMP00") ||
            x.EmployeeCode!.StartsWith("NEW")));
        output.WriteLine($"{provider} Upsert: {half} creates and {half} updates committed after restart; {mixed.Length} bytes; {elapsed.Elapsed.TotalSeconds:F2}s.");
    }
}
