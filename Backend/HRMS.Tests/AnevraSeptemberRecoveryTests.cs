using Xunit;

namespace HRMS.Tests;

public sealed class AnevraSeptemberRecoveryTests
{
    private const string First = "20260905172008_InitialMySqlTenantSchema";
    private const string Baseline = AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId;

    [Fact]
    public void RecoveryValidatesStartingHistoryAndRemovesOnlyTheExpectedLegacyIdAfterCompletion()
    {
        var recovery = new AnevraSeptemberRecovery([First, AnevraSeptemberRecovery.LegacyId], [Baseline]);
        var applied = new[] { First, AnevraSeptemberRecovery.LegacyId };
        var pending = new[] { Baseline }.Concat(AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds).ToArray();
        var known = new[] { First }.Concat(pending).ToArray();

        recovery.ValidateStartingHistory(applied, pending, known);
        Assert.Equal(new[] { First, Baseline }, recovery.ValidateCompletedHistory([.. applied, Baseline], welcomeApplied: false));
        Assert.Throws<InvalidOperationException>(() => recovery.ValidateStartingHistory([First, "unexpected"], pending, known));
        Assert.Throws<InvalidOperationException>(() => recovery.ValidateStartingHistory(applied, pending, pending));
        Assert.Throws<InvalidOperationException>(() => recovery.ValidateCompletedHistory([.. applied, Baseline, "unexpected"], welcomeApplied: false));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidatePending(
            AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds, [.. applied, Baseline], known));
    }

    [Fact]
    public void RecoveryRejectsOriginalOrUnapprovedEndpointsAndUnverifiedTransport()
    {
        var approved = Guid.NewGuid().ToString();
        AnevraSeptemberRecovery.ValidateEndpoint(approved, approved, 55000);
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateEndpoint(null, approved, 55000));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateEndpoint(approved, Guid.NewGuid().ToString(), 55000));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateEndpoint(
            AnevraSeptemberRecovery.OriginalUuid, AnevraSeptemberRecovery.OriginalUuid, 55000));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateEndpoint(approved, approved, 3306));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateConnection("Server=127.0.0.1;SslMode=Required"));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateConnection("Server=192.0.2.1;SslMode=VerifyCA;SslCa=test.pem"));
    }

    [Fact]
    public void RecoveryRejectsUnapprovedEvidence()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"sourceHashesReverified":true,"isolatedServerStopped":true}""");
            Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecoveryValidateRequiresExactRecoveryServerUuid()
    {
        AnevraSeptemberRecovery.ValidateRecoveryServerUuid("b67ecfdc-ea69-11f1-883e-a82bdd4e8222");
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateRecoveryServerUuid("00000000-0000-0000-0000-000000000000"));
        Assert.Throws<InvalidOperationException>(() => AnevraSeptemberRecovery.ValidateRecoveryServerUuid(null));
    }

    [Fact]
    public void WelcomeMigrationCatalogExceptionIsLimitedToExactApprovedRecoveryTarget()
    {
        var id = AnevraWelcomeInvitationMigrationPlan.TenantId;
        AnevraWelcomeInvitationMigrationGuard.ValidateTarget(id, "hrms_catalog", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql");
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "other_catalog", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql"));

        AnevraWelcomeInvitationMigrationGuard.ValidateTarget(id, "hrms_catalog_anevra01_recovery", "ANEVRA01",
            "anevra01", "hrms_anevra01", "MySql", true, "ANEVRA01-SEPTEMBER-CUTOVER-20261128-02-7CF4E8",
            "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198);
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "hrms_catalog_anevra01_recovery", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", true,
            "ANEVRA01-SEPTEMBER-CUTOVER-20261127-01", "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "hrms_catalog_anevra01_recovery", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", true,
            "ANEVRA01-SEPTEMBER-CUTOVER-20261128-01", "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "other_catalog", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", true,
            "ANEVRA01-SEPTEMBER-CUTOVER-20261128-02-7CF4E8", "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "hrms_catalog_anevra01_recovery", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", true,
            "wrong-approval", "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "hrms_catalog_anevra01_recovery", "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", true,
            "ANEVRA01-SEPTEMBER-CUTOVER-20261128-02-7CF4E8", "00000000-0000-0000-0000-000000000000", "127.0.0.1", 54198));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            id, "hrms_catalog_anevra01_recovery", "OTHER", "anevra01", "hrms_anevra01", "MySql", true,
            "ANEVRA01-SEPTEMBER-CUTOVER-20261128-02-7CF4E8", "b67ecfdc-ea69-11f1-883e-a82bdd4e8222", "127.0.0.1", 54198));
    }

    [Theory]
    [InlineData(4, 45, false)]
    [InlineData(4, 46, true)]
    [InlineData(5, 45, true)]
    [InlineData(5, 46, false)]
    [InlineData(16, 30, false)]
    public void RecoveryWindowIncludesStartAndExcludesEnd(int hourUtc, int minuteUtc, bool allowed)
    {
        var now = new DateTimeOffset(2026, 11, 28, hourUtc, minuteUtc, 0, TimeSpan.Zero);
        if (allowed)
            AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(now);
        else
            Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(now));
    }

    [Fact]
    public void RuntimeIdentityAllowsRecoveryCatalogOnlyInRecoveryModeAndChecksEndpointAndUuid()
    {
        const string uuid = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222";
        var recoveryCatalog = new MySqlRuntimeIdentity("hrms_catalog_anevra01_recovery", "8.0", "127.0.0.1", 54198, uuid);
        var tenant = new MySqlRuntimeIdentity("hrms_anevra01", "8.0", "127.0.0.1", 54198, uuid);
        AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog, tenant, "127.0.0.1", 54198, uuid, recoveryMode: true);
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog, tenant, "127.0.0.1", 54198, uuid));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog with { Database = "other_catalog" }, tenant, "127.0.0.1", 54198, uuid, true));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog, tenant with { Hostname = "other" }, "127.0.0.1", 54198, uuid, true));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog, tenant with { ServerUuid = "wrong" }, "127.0.0.1", 54198, uuid, true));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(recoveryCatalog, tenant, "127.0.0.1", 54197, uuid, true));
        var normalCatalog = recoveryCatalog with { Database = "hrms_catalog" };
        AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(normalCatalog, tenant, "127.0.0.1", 54198, uuid);
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(normalCatalog with { Database = "other_catalog" }, tenant, "127.0.0.1", 54198, uuid));
    }
}
