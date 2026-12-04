using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;

namespace HRMS.Tests;

public sealed class AnevraSingleSessionMaintenanceTests
{
    private const string Approved = "Server=127.0.0.1;Port=54198;Database=hrms_anevra01;User ID=root;Pooling=false;SslMode=VerifyCA;SslCa=recovery.pem";

    [Fact]
    public void SingleSessionApprovalUsesOnlyTheNewIstWindow()
    {
        var start = new DateTimeOffset(2026, 11, 28, 21, 5, 0, TimeSpan.FromMinutes(330));
        AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(start, singleSession: true);
        AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(start.AddMinutes(59), singleSession: true);
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(start.AddSeconds(-1), singleSession: true));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(start.AddHours(1), singleSession: true));
        Assert.Throws<InvalidOperationException>(() => AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(start));
    }

    [Theory]
    [InlineData("ANEVRA01-SEPTEMBER-CUTOVER-20261128-04-EAE943", true)]
    [InlineData("ANEVRA01-SEPTEMBER-CUTOVER-20261128-03-C8427B", false)]
    public void SingleSessionTargetRequiresTheNewApproval(string approval, bool accepted)
    {
        void Validate() => AnevraWelcomeInvitationMigrationGuard.ValidateTarget(
            AnevraWelcomeInvitationMigrationPlan.TenantId, AnevraWelcomeInvitationMigrationGuard.RecoveryCatalog,
            "ANEVRA01", "anevra01", "hrms_anevra01", "MySql", recoveryMode: true, approval: approval,
            serverUuid: AnevraWelcomeInvitationMigrationGuard.RecoveryServerUuid, endpointHost: "127.0.0.1",
            endpointPort: 54198, singleSession: true);

        if (accepted)
            Validate();
        else
            Assert.Throws<InvalidOperationException>(Validate);
    }

    [Fact]
    public void AcceptsTheApprovedNonpooledAdministratorConnection()
        => AnevraSingleSessionMaintenance.ValidateConnection(Approved, 54198);

    [Theory]
    [InlineData("Pooling=false", "Pooling=true")]
    [InlineData("User ID=root", "User ID=anevra_recovery_readonly")]
    [InlineData("Port=54198", "Port=3306")]
    [InlineData("Server=127.0.0.1", "Server=192.0.2.1")]
    [InlineData("Database=hrms_anevra01", "Database=hrms_catalog_anevra01_recovery")]
    [InlineData("SslMode=VerifyCA", "SslMode=Required")]
    public void RejectsChangesToTheApprovedConnectionPolicy(string from, string to)
        => Assert.Throws<InvalidOperationException>(() =>
            AnevraSingleSessionMaintenance.ValidateConnection(Approved.Replace(from, to), 54198));

    [Fact]
    public async Task ADisconnectedFenceIsRejectedWithoutAnOpenAttempt()
    {
        await using var connection = new MySqlConnection(Approved);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AnevraSingleSessionMaintenance.VerifyFenceAsync(connection, 1, locked: true, TestContext.Current.CancellationToken));
        Assert.Contains("lost its original maintenance connection", error.Message);
    }

    [Fact]
    public async Task QualifiedCatalogVerificationRequiresTheExistingOpenSession()
    {
        await using var connection = new MySqlConnection(Approved);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MigrationHost.VerifyAnevraTenantHostAsync(connection, AnevraWelcomeInvitationMigrationPlan.TenantId,
                qualifiedRecoveryCatalog: true, TestContext.Current.CancellationToken));
        Assert.Contains("must already be open", error.Message);
    }

    [Fact]
    public async Task MaintenanceMetadataChecksNeverReopenAClosedConnection()
    {
        var options = new DbContextOptionsBuilder<HrmsDbContext>().UseMySQL(Approved).Options;
        await using var tenant = new HrmsDbContext(options, new MigrationTenantContext(AnevraWelcomeInvitationMigrationPlan.TenantId));
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(tenant, token, requireOpenConnection: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AnevraSeptemberRecovery.ValidateStartingSchemaAsync(tenant, token, requireOpenConnection: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MigrationHost.ReadWelcomeInvitationTablesAsync(tenant, token, requireOpenConnection: true));
        Assert.Equal(System.Data.ConnectionState.Closed, tenant.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task MaintenanceSwitchCannotEnterTheOrdinaryMigrationPath()
    {
        Assert.Equal(2, await MigrationHost.RunAsync(["migrate", "--anevra-single-session-maintenance"]));
    }
}
