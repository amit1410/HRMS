using HRMS.Domain.Entities;
using HRMS.Infrastructure.Persistence;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace HRMS.Tests;

public sealed class WelcomeInvitationForeignKeyTests
{
    private const string Constraint = "FK_WelcomeInvitationAttempts_WelcomeInvitationBatches_BatchId";
    private const string OutboxMigration = "20261120190000_ReconcileWelcomeInvitationOutboxSql";

    [Theory]
    [InlineData(false, DeleteBehavior.ClientSetNull)]
    [InlineData(true, DeleteBehavior.SetNull)]
    public void Migration_and_current_model_preserve_invitation_attempts(bool mysql, DeleteBehavior deleteBehavior)
    {
        var options = new DbContextOptionsBuilder<HrmsDbContext>();
        if (mysql)
            options.UseMySQL("Server=not-opened;Database=not-opened;", p => p.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"));
        else
            options.UseSqlServer("Server=not-opened;Database=not-opened;");

        using var db = new HrmsDbContext(options.Options, new TestTenantContext());
        var migrations = db.Database.GetMigrations().ToArray();
        if (mysql)
            Assert.DoesNotContain(OutboxMigration, migrations);
        else
            Assert.True(Array.IndexOf(migrations, OutboxMigration)
                > Array.IndexOf(migrations, "20261119120000_AddEmployeeImportPreparedTarget"));
        var index = Array.FindIndex(migrations, id => id.EndsWith("_AddWelcomeInvitationCenter", StringComparison.Ordinal));
        var assembly = db.GetService<IMigrationsAssembly>();
        var historical = assembly.CreateMigration(assembly.Migrations[migrations[index]], db.Database.ProviderName!);
        var original = historical.UpOperations.OfType<CreateTableOperation>()
            .Single(table => table.Name == "WelcomeInvitationAttempts").ForeignKeys.Single(fk => fk.Name == Constraint);

        var script = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        Assert.Equal(ReferentialAction.SetNull, original.OnDelete);
        AssertSqlDeleteAction(script, mysql);
        AssertSqlDeleteAction(db.Database.GenerateCreateScript(), mysql);

        var relationship = db.Model.FindEntityType(typeof(WelcomeInvitationAttempt))!
            .GetForeignKeys().Single(fk => fk.GetConstraintName() == Constraint);
        Assert.False(relationship.IsRequired);
        Assert.Equal(deleteBehavior, relationship.DeleteBehavior);
        Assert.Equal(deleteBehavior, assembly.ModelSnapshot!.Model.FindEntityType(typeof(WelcomeInvitationAttempt).FullName!)!
            .GetForeignKeys().Single(fk => fk.Properties.Single().Name == nameof(WelcomeInvitationAttempt.BatchId))
            .DeleteBehavior);
        Assert.Equal(DeleteBehavior.SetNull, db.Model.FindEntityType(typeof(WelcomeInvitationAttempt))!
            .GetForeignKeys().Single(fk => fk.Properties.Single().Name == nameof(WelcomeInvitationAttempt.PortalUserId))
            .DeleteBehavior);
    }

    [Fact]
    public void SqlServer_tracked_batch_deletion_detaches_and_retains_the_attempt()
    {
        var options = new DbContextOptionsBuilder<HrmsDbContext>()
            .UseSqlServer("Server=not-opened;Database=not-opened;").Options;
        using var db = new HrmsDbContext(options, new TestTenantContext());
        var tenantId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var portalUserId = Guid.NewGuid();
        var batch = new WelcomeInvitationBatch { Id = Guid.NewGuid(), TenantId = tenantId };
        var attempt = new WelcomeInvitationAttempt
        {
            Id = Guid.NewGuid(), BatchId = batch.Id, TenantId = tenantId,
            EmployeeId = employeeId, PortalUserId = portalUserId
        };
        batch.Attempts.Add(attempt);
        db.Attach(batch);

        db.Remove(batch);

        Assert.Equal(EntityState.Deleted, db.Entry(batch).State);
        Assert.Equal(EntityState.Modified, db.Entry(attempt).State);
        Assert.Null(attempt.BatchId);
        Assert.Equal((tenantId, employeeId, (Guid?)portalUserId), (attempt.TenantId, attempt.EmployeeId, attempt.PortalUserId));
    }

    private static void AssertSqlDeleteAction(string script, bool mysql)
    {
        var clause = Assert.Single(script.Split('\n').Where(line => line.Contains(Constraint, StringComparison.Ordinal)));
        Assert.Contains("FOREIGN KEY", clause);
        Assert.Contains("BatchId", clause);
        Assert.Contains("WelcomeInvitationBatches", clause);
        if (mysql)
            Assert.Contains("ON DELETE SET NULL", clause);
        else
        {
            Assert.DoesNotContain("ON DELETE SET NULL", clause);
            Assert.DoesNotContain("ON DELETE CASCADE", clause);
        }
    }
}
