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
    public void Anevra_welcome_invitation_plan_requires_exact_target_and_order()
    {
        var known = new[]
        {
            AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId,
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[0],
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1],
            "20261028043743_AddEmployeeImportPersistence",
            "20261028052420_AddEmployeeImportClaimLease",
            "20261030034652_AddEmployeeCodeConfigurationAudit",
            "20261104173339_AddEmployeeImportRecoveryAudit",
            "20261118120000_AddEmployeeImportMode",
            "20261119120000_AddEmployeeImportPreparedTarget"
        };
        var applied = new[] { AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId };
        AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            AnevraWelcomeInvitationMigrationPlan.TenantId,
            "hrms_catalog", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql");
        AnevraWelcomeInvitationMigrationGuard.ValidatePending(
            known.Skip(applied.Length).ToArray(), applied, known);
        EmployeeImportMigrationGuard.ValidatePlanSelection(
            true, AnevraWelcomeInvitationMigrationPlan.Name,
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds);
    }

    [Fact]
    public void Anevra_welcome_invitation_plan_rejects_wrong_route_or_extra_migration()
    {
        var applied = new[] { AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId };
        var known = new[]
        {
            AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId,
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[0],
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1]
        };
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            AnevraWelcomeInvitationMigrationPlan.TenantId,
            "hrms_catalog", "ANEVRA01", "web1", "hrms_anevra01", "MySql"));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidatePending(
            new[] { "unexpected", AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[0], AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1] },
            applied, new[] { known[0], "unexpected", known[1], known[2] }));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            false, AnevraWelcomeInvitationMigrationPlan.Name,
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMigrationGuard.ValidatePlanSelection(
            true, null, AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds));
    }

    [Fact]
    public void Anevra_welcome_invitation_plan_requires_active_catalog_route_and_absent_tables()
    {
        AnevraWelcomeInvitationMigrationGuard.ValidateCatalogRoute(
            AnevraWelcomeInvitationMigrationPlan.TenantId, "ANEVRA01", "anevra01.localhost",
            "anevra01", 1, "MySql");
        AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(["tenants", "employees", "users"]);
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateCatalogRoute(
            AnevraWelcomeInvitationMigrationPlan.TenantId, "ANEVRA01", "wrong.localhost",
            "anevra01", 1, "MySql"));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(["Tenants", "Employees", "Users", "WelcomeInvitationBatches"]));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(["Tenants", "Users"]));
    }
    [Fact]
    public void Anevra_plan_requires_all_production_approval_evidence()
    {
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateApproval(
            true, false, true, true, true, true, "APP-42", true, "backup-ref", "restore-ref"));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateApproval(
            true, true, true, true, true, true, null, false, "backup-ref", "restore-ref"));
        AnevraWelcomeInvitationMigrationGuard.ValidateApproval(
            true, true, true, true, true, true, "APP-42", true, "backup-ref", "restore-ref");
    }

    [Fact]
    public void Anevra_executor_targets_only_the_second_welcome_migration()
    {
        var invoked = new List<string>();
        AnevraWelcomeInvitationMigrationExecutor.ExecuteToTargetAsync(
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1],
            (target, _) => { invoked.Add(target); return Task.CompletedTask; }, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1], Assert.Single(invoked));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationExecutor.ExecuteToTargetAsync(
            "20261119120000_AddEmployeeImportPreparedTarget",
            (_, _) => Task.CompletedTask, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public void Anevra_plan_rejects_an_unexpected_migration_before_the_target()
    {
        var applied = new[] { AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId };
        var known = new[]
        {
            AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId,
            "20261013130000_UnexpectedMigration",
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[0],
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[1]
        };
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidatePending(
            known.Skip(applied.Length).ToArray(), applied, known));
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
