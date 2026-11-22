using Xunit;

public sealed class EmployeeImportRecoveryMigrationPlanTests
{
    [Fact]
    public void Schema_plan_requires_the_exact_ordered_three_migration_chain()
    {
        EmployeeImportMigrationGuard.ValidatePlanSelection(true, EmployeeImportSchemaMigrationPlan.Name,
            EmployeeImportSchemaMigrationPlan.OrderedMigrationIds);
        EmployeeImportSchemaMigrationGuard.ValidateTarget(EmployeeImportSchemaMigrationPlan.TenantId,
            "hrms_catalog", "WEB1", "web1", "hrms_web1", "MySql");
        EmployeeImportSchemaMigrationGuard.ValidatePending(EmployeeImportSchemaMigrationPlan.OrderedMigrationIds);
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            false, EmployeeImportSchemaMigrationPlan.Name, EmployeeImportSchemaMigrationPlan.OrderedMigrationIds));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaMigrationGuard.ValidatePending(
            EmployeeImportSchemaMigrationPlan.OrderedMigrationIds.Skip(1).ToArray()));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            true, null, EmployeeImportSchemaMigrationPlan.OrderedMigrationIds));
    }

    [Fact]
    public void Schema_plan_rejects_an_existing_recovery_audit_table()
        => Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaMigrationGuard.ValidateRecoveryAuditAbsent(true));

    [Fact]
    public void Development_schema_plan_requires_exact_selection_and_rejects_wrong_context()
    {
        EmployeeImportMigrationGuard.ValidatePlanSelection(true, EmployeeImportSchemaDevelopmentMigrationPlan.Name,
            EmployeeImportSchemaDevelopmentMigrationPlan.OrderedMigrationIds);
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
            true, true, "Production", "Development", "machine", "machine", "127.0.0.1", 3306, 3306,
            "server", "server", EmployeeImportSchemaDevelopmentMigrationPlan.TenantId, "WEB1", "web1", "hrms_catalog", "hrms_web1", "MySql"));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
            true, true, "Development", "Development", "machine", "machine", "10.0.0.1", 3306, 3306,
            "server", "server", EmployeeImportSchemaDevelopmentMigrationPlan.TenantId, "WEB1", "web1", "hrms_catalog", "hrms_web1", "MySql"));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
            true, true, "Development", "Development", "machine", "machine", "127.0.0.1", 3306, 3306,
            "server", "other", EmployeeImportSchemaDevelopmentMigrationPlan.TenantId, "WEB1", "web1", "hrms_catalog", "hrms_web1", "MySql"));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
            true, true, "Development", "Development", "machine", "machine", "127.0.0.1", 3306, 3306,
            "server", "server", Guid.NewGuid(), "WEB1", "web1", "hrms_catalog", "hrms_web1", "MySql"));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidatePending(
            ["unexpected"]));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            false, EmployeeImportSchemaDevelopmentMigrationPlan.Name,
            EmployeeImportSchemaDevelopmentMigrationPlan.OrderedMigrationIds));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            true, EmployeeImportRecoveryAuditMigrationPlan.Name,
            EmployeeImportSchemaDevelopmentMigrationPlan.OrderedMigrationIds));
    }

    [Fact]
    public void Development_schema_plan_rejects_wrong_database_and_missing_backup()
    {
        MigrationHost.ValidateMigratePrerequisites(true, false, false, true);
        Assert.Throws<InvalidOperationException>(() => MigrationHost.ValidateMigratePrerequisites(false, false, false, true));
        Assert.Throws<InvalidOperationException>(() => MigrationHost.ValidateMigratePrerequisites(true, false, false, false));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
            true, true, "Development", "Development", "machine", "machine", "127.0.0.1", 3306, 3306,
            "server", "server", EmployeeImportSchemaDevelopmentMigrationPlan.TenantId, "WEB1", "web1", "hrms_catalog", "other_db", "MySql"));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportSchemaDevelopmentMigrationGuard.ValidateBackup(
            "C:\\does-not-exist\\backup.sql", new string('0', 64), "C:\\does-not-exist"));
    }

    [Fact]
    public void Recovery_audit_plan_is_tenant_only_and_has_one_exact_migration()
    {
        EmployeeImportMigrationGuard.ValidatePlanSelection(true, EmployeeImportRecoveryAuditMigrationPlan.Name,
            [EmployeeImportRecoveryAuditMigrationPlan.MigrationId]);
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            false, EmployeeImportRecoveryAuditMigrationPlan.Name, [EmployeeImportRecoveryAuditMigrationPlan.MigrationId]));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            true, EmployeeImportRecoveryAuditMigrationPlan.Name, [EmployeeImportRecoveryAuditMigrationPlan.MigrationId, "other"]));
    }

    [Fact]
    public void Recovery_audit_migration_is_bound_to_the_exact_WEB1_target()
    {
        EmployeeImportRecoveryAuditMigrationGuard.ValidateTarget(EmployeeImportRecoveryAuditMigrationPlan.TenantId,
            "hrms_catalog", "WEB1", "web1", "hrms_web1", "MySql");
        Assert.Throws<InvalidOperationException>(() => EmployeeImportRecoveryAuditMigrationGuard.ValidateTarget(
            Guid.NewGuid(), "hrms_catalog", "WEB1", "web1", "hrms_web1", "MySql"));
    }

    [Fact]
    public void Audit_table_presence_is_a_hard_migration_guard()
    {
        EmployeeImportRecoveryAuditMigrationGuard.ValidateAuditTableAbsent(false);
        Assert.Throws<InvalidOperationException>(() => EmployeeImportRecoveryAuditMigrationGuard.ValidateAuditTableAbsent(true));
    }
    [Fact]
    public void Pending_migration_set_and_approval_evidence_are_exact_and_repeat_safe()
    {
        var migration = EmployeeImportRecoveryAuditMigrationPlan.MigrationId;
        EmployeeImportRecoveryAuditMigrationGuard.ValidatePending([migration]);
        Assert.False(EmployeeImportRecoveryAuditMigrationGuard.ValidatePendingOrApplied([], [migration]));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportRecoveryAuditMigrationGuard.ValidatePending([migration, "other"]));
        EmployeeImportRecoveryAuditMigrationGuard.ValidateApproval(true, true, true, true, true, true,
            "APP-42", true, "backup-ref", "restore-ref");
        Assert.Throws<InvalidOperationException>(() => EmployeeImportRecoveryAuditMigrationGuard.ValidateApproval(
            true, false, true, true, true, true, "APP-42", true, "backup-ref", "restore-ref"));
    }
}
