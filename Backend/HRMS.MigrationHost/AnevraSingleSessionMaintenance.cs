using System.Data;
using System.Data.Common;
using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using MySql.Data.MySqlClient;

internal static class AnevraSingleSessionMaintenance
{
    internal const string EmergencyUser = "anevra_maintenance_recovery";
    private const string BackupAccount = "'anevra_recovery_readonly'@'127.0.0.1'";
    private const string EmergencyAccount = "'" + EmergencyUser + "'@'127.0.0.1'";
    internal const string LockName = "tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e";
    internal static readonly string LockResource = MigrationLock.ResourceName(LockName);

    internal const string RollbackBody = """
        BEGIN
          DECLARE acquired BOOLEAN DEFAULT FALSE;
          DECLARE EXIT HANDLER FOR SQLEXCEPTION
          BEGIN
            IF acquired THEN DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e'); END IF;
            RESIGNAL;
          END;
          IF probe_only IS NULL OR IS_USED_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e') = CONNECTION_ID() THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Use a separate emergency session';
          END IF;
          IF NOT (GET_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e', 0) <=> 1) THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration lock is held';
          END IF;
          SET acquired = TRUE;
          IF NOT probe_only THEN
            ALTER USER 'root'@'localhost' WITH MAX_USER_CONNECTIONS 0;
          END IF;
          DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e');
          SET acquired = FALSE;
          SELECT IF(probe_only, 'PROBE_OK', 'QUOTA_RESTORED');
        END
        """;
    internal const string CreateRollbackProcedure =
        "CREATE DEFINER='root'@'localhost' PROCEDURE anevra_cutover_control.restore_root_quota(IN probe_only BOOLEAN) SQL SECURITY DEFINER\n" + RollbackBody;

    internal static void Configure(DbContextOptionsBuilder options)
    {
        options.ReplaceService<IRelationalDatabaseCreator, AnevraMaintenanceDatabaseCreator>();
        options.AddInterceptors(AnevraMaintenanceConnectionGuard.Instance);
    }

    internal static void ValidateConnection(string connectionString, uint expectedPort)
    {
        AnevraSeptemberRecovery.ValidateConnection(connectionString);
        var settings = new MySqlConnectionStringBuilder(connectionString);
        if (settings.UserID != "root" || settings.Pooling || settings.Port != expectedPort
            || settings.Database != AnevraWelcomeInvitationMigrationPlan.Database)
            throw new InvalidOperationException("ANEVRA01 single-session maintenance requires the approved root connection and disabled pooling.");
    }

    internal static async Task RunAsync(HrmsDbContext tenant, AnevraSeptemberRecovery recovery,
        string hostname, uint port, string uuid, Action checkWindow, bool execute, CancellationToken token)
    {
        if (tenant.Database.ProviderName != "MySql.EntityFrameworkCore")
            throw new InvalidOperationException("ANEVRA01 maintenance requires the approved MySQL EF provider.");
        var connection = tenant.Database.GetDbConnection();
        ValidateConnection(connection.ConnectionString, port);
        if (connection.State != ConnectionState.Closed)
            throw new InvalidOperationException("ANEVRA01 maintenance must open a new session under the active account quota.");

        await connection.OpenAsync(token);
        try
        {
            var session = await ReadSessionIdAsync(connection, token);
            await ValidateTargetAsync();
            await VerifyFenceAsync(connection, session, locked: false, token);
            await ValidateBaselineAsync();
            if (!execute)
                return;

            checkWindow();
            if (!await GetLockAsync(connection, token))
                throw new InvalidOperationException("Could not acquire the ANEVRA01 migration lock.");
            // Closing this owned connection releases the named lock, including on failure.
            // EF is prohibited from opening or closing a physical connection during the run.
            await ValidateTargetAsync();
            await VerifyFenceAsync(connection, session, locked: true, token);
            await ValidateBaselineAsync();
            var employees = await ReadStringsAsync(connection, "SELECT Id FROM Employees ORDER BY Id", token);
            checkWindow();
            await VerifyFenceAsync(connection, session, locked: true, token);
            await AnevraSeptemberRecovery.ApplyPrerequisitesAsync(tenant, token);

            var known = tenant.Database.GetMigrations().ToArray();
            var canonical = recovery.ValidateCompletedHistory((await tenant.Database.GetAppliedMigrationsAsync(token)).ToArray(), welcomeApplied: false);
            AnevraWelcomeInvitationMigrationGuard.ValidatePending((await tenant.Database.GetPendingMigrationsAsync(token)).ToArray(), canonical, known);
            AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(await MigrationHost.ReadWelcomeInvitationTablesAsync(tenant, token, requireOpenConnection: true));
            checkWindow();
            await VerifyFenceAsync(connection, session, locked: true, token);
            await AnevraWelcomeInvitationMigrationExecutor.ExecuteToTargetAsync(tenant, AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[^1], token);

            await VerifyFenceAsync(connection, session, locked: true, token);
            await ValidateTargetAsync();
            var applied = (await tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
            recovery.ValidateCompletedHistory(applied, welcomeApplied: true);
            var tables = await MigrationHost.ReadWelcomeInvitationTablesAsync(tenant, token, requireOpenConnection: true);
            if (applied.Length != 92 || applied[^1] != AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[^1]
                || (await tenant.Database.GetPendingMigrationsAsync(token)).Count() != 6
                || !tables.Contains("WelcomeInvitationBatches", StringComparer.OrdinalIgnoreCase)
                || !tables.Contains("WelcomeInvitationAttempts", StringComparer.OrdinalIgnoreCase)
                || employees.Count != 5
                || !employees.SequenceEqual(await ReadStringsAsync(connection, "SELECT Id FROM Employees ORDER BY Id", token)))
                throw new InvalidOperationException("ANEVRA01 final history, Welcome Invitation schema, or employee identities differ from the approved cutover.");
            Console.WriteLine("ANEVRA01 single-session cutover verified: 92 migrations, 5 original employees, 6 later migrations excluded.");
        }
        finally
        {
            await connection.CloseAsync();
        }

        async Task ValidateTargetAsync()
        {
            var identity = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(tenant, token, requireOpenConnection: true);
            var catalog = (await ReadStringsAsync(connection,
                "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE BINARY SCHEMA_NAME='hrms_catalog_anevra01_recovery'", token)).Single();
            AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(identity with { Database = catalog }, identity, hostname, port, uuid, recoveryMode: true);
            await MigrationHost.VerifyAnevraTenantHostAsync(connection, AnevraWelcomeInvitationMigrationPlan.TenantId, qualifiedRecoveryCatalog: true, token);
        }

        async Task ValidateBaselineAsync()
        {
            var applied = (await tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
            var pending = (await tenant.Database.GetPendingMigrationsAsync(token)).ToArray();
            recovery.ValidateStartingHistory(applied, pending, tenant.Database.GetMigrations().ToArray());
            await AnevraSeptemberRecovery.ValidateStartingSchemaAsync(tenant, token, requireOpenConnection: true);
            AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(await MigrationHost.ReadWelcomeInvitationTablesAsync(tenant, token, requireOpenConnection: true));
        }
    }

    internal static async Task VerifyFenceAsync(DbConnection connection, ulong session, bool locked, CancellationToken token)
    {
        if (await ReadSessionIdAsync(connection, token) != session)
            throw new InvalidOperationException("ANEVRA01 maintenance connection was replaced.");
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 'administrator quota' WHERE BINARY CURRENT_USER() <> 'root@localhost'
              OR @@SESSION.max_user_connections <> 1 OR CURRENT_ROLE() <> 'NONE'
              OR NOT EXISTS (SELECT 1 FROM mysql.user WHERE BINARY User='root' AND BINARY Host='localhost'
                AND account_locked='N' AND max_user_connections=1)
            UNION ALL
            SELECT 'unexpected login' WHERE (SELECT COUNT(*) FROM mysql.user WHERE account_locked='N') <> 3
              OR NOT EXISTS (SELECT 1 FROM mysql.user WHERE BINARY User='anevra_recovery_readonly'
                AND BINARY Host='127.0.0.1' AND account_locked='N')
              OR NOT EXISTS (SELECT 1 FROM mysql.user WHERE BINARY User='anevra_maintenance_recovery'
                AND BINARY Host='127.0.0.1' AND account_locked='N' AND ssl_type='ANY')
            UNION ALL
            SELECT 'other authenticated session' WHERE EXISTS (
              SELECT 1 FROM performance_schema.threads WHERE TYPE='FOREGROUND'
                AND PROCESSLIST_ID <> CONNECTION_ID() AND PROCESSLIST_USER IS NOT NULL)
            UNION ALL
            SELECT 'other uncommitted writes' WHERE EXISTS (
              SELECT 1 FROM information_schema.innodb_trx
                WHERE trx_mysql_thread_id <> CONNECTION_ID() AND trx_rows_modified > 0)
            UNION ALL
            SELECT 'server writer configuration' WHERE @@GLOBAL.performance_schema <> 1
              OR @@GLOBAL.require_secure_transport <> 1 OR @@GLOBAL.bind_address <> '127.0.0.1'
              OR COALESCE(@@GLOBAL.admin_address,'') <> '' OR @@GLOBAL.named_pipe <> 0 OR @@GLOBAL.shared_memory <> 0
              OR @@GLOBAL.event_scheduler NOT IN ('OFF','DISABLED') OR @@GLOBAL.mandatory_roles <> ''
              OR @@GLOBAL.activate_all_roles_on_login <> 0 OR @@GLOBAL.max_user_connections <> 0
              OR @@GLOBAL.read_only <> 0 OR @@GLOBAL.super_read_only <> 0 OR @@GLOBAL.offline_mode <> 0
              OR EXISTS (SELECT 1 FROM performance_schema.replication_connection_status)
              OR EXISTS (SELECT 1 FROM performance_schema.replication_applier_status)
              OR EXISTS (SELECT 1 FROM information_schema.PLUGINS
                WHERE PLUGIN_NAME IN ('group_replication','mysqlx') AND PLUGIN_STATUS='ACTIVE')
            UNION ALL
            SELECT 'migration lock' WHERE @locked AND NOT (IS_USED_LOCK(@resource) <=> CONNECTION_ID())
            """;
        AddParameter(command, "@locked", locked);
        AddParameter(command, "@resource", LockResource);
        if (await command.ExecuteScalarAsync(token) is string failure)
            throw new InvalidOperationException($"ANEVRA01 single-session isolation failed: {failure}.");

        var backupGrants = await ReadStringsAsync(connection, "SHOW GRANTS FOR " + BackupAccount, token);
        var emergencyGrants = await ReadStringsAsync(connection, "SHOW GRANTS FOR " + EmergencyAccount, token);
        if (!backupGrants.ToHashSet(StringComparer.Ordinal).SetEquals([
                "GRANT USAGE ON *.* TO `anevra_recovery_readonly`@`127.0.0.1`",
                @"GRANT SELECT ON `hrms\_anevra01`.* TO `anevra_recovery_readonly`@`127.0.0.1`",
                @"GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.* TO `anevra_recovery_readonly`@`127.0.0.1`"])
            || !emergencyGrants.ToHashSet(StringComparer.Ordinal).SetEquals([
                "GRANT USAGE ON *.* TO `anevra_maintenance_recovery`@`127.0.0.1`",
                "GRANT EXECUTE ON PROCEDURE `anevra_cutover_control`.`restore_root_quota` TO `anevra_maintenance_recovery`@`127.0.0.1`"]))
            throw new InvalidOperationException("ANEVRA01 backup or emergency account grants differ from the reviewed policy.");

        var bodies = await ReadStringsAsync(connection, """
            SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES
              WHERE ROUTINE_SCHEMA='anevra_cutover_control' AND ROUTINE_NAME='restore_root_quota'
                AND ROUTINE_TYPE='PROCEDURE' AND SECURITY_TYPE='DEFINER' AND DEFINER='root@localhost'
            """, token);
        if (bodies.Count != 1 || bodies[0].Replace("\r\n", "\n").Trim() != RollbackBody.Replace("\r\n", "\n"))
            throw new InvalidOperationException("ANEVRA01 emergency rollback procedure differs from the reviewed policy.");

        await using var xa = connection.CreateCommand();
        xa.CommandText = "XA RECOVER";
        await using var reader = await xa.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token))
            throw new InvalidOperationException("ANEVRA01 has a prepared XA transaction.");
    }

    private static async Task<ulong> ReadSessionIdAsync(DbConnection connection, CancellationToken token)
    {
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("ANEVRA01 lost its original maintenance connection.");
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONNECTION_ID()";
        return Convert.ToUInt64(await command.ExecuteScalarAsync(token));
    }

    private static async Task<bool> GetLockAsync(DbConnection connection, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT GET_LOCK(@name, 0)";
        AddParameter(command, "@name", LockResource);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token)) == 1;
    }

    private static async Task<List<string>> ReadStringsAsync(DbConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(token);
        var values = new List<string>();
        while (await reader.ReadAsync(token))
            values.Add(Convert.ToString(reader.GetValue(0)) ?? "");
        return values;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

internal sealed class AnevraMaintenanceConnectionGuard : DbConnectionInterceptor
{
    internal static readonly AnevraMaintenanceConnectionGuard Instance = new();

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        => throw Reopening();
    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default) => throw Reopening();

    public override InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        => throw Closing();
    public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        => throw Closing();

    private static InvalidOperationException Reopening() => new("EF cannot open or replace the ANEVRA01 maintenance connection.");
    private static InvalidOperationException Closing() => new("EF cannot release the ANEVRA01 maintenance connection.");
}

// Oracle's database-existence probe opens its own connection. Limit the replacement to this
// pre-existing maintenance database and perform EF's existence checks on the held session.
internal sealed class AnevraMaintenanceDatabaseCreator(RelationalDatabaseCreatorDependencies dependencies)
    : RelationalDatabaseCreator(dependencies)
{
    private const string ExistsSql =
        "SELECT EXISTS (SELECT 1 FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=DATABASE())";
    private const string HasTablesSql =
        "SELECT EXISTS (SELECT 1 FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE')";

    public override bool Exists() => Check(ExistsSql);
    public override Task<bool> ExistsAsync(CancellationToken cancellationToken = default) => CheckAsync(ExistsSql, cancellationToken);
    public override bool HasTables() => Check(HasTablesSql);
    public override Task<bool> HasTablesAsync(CancellationToken cancellationToken = default) => CheckAsync(HasTablesSql, cancellationToken);
    public override void Create() => throw DatabaseMutation();
    public override void Delete() => throw DatabaseMutation();
    public override void CreateTables() => throw DatabaseMutation();
    public override Task CreateTablesAsync(CancellationToken cancellationToken = default) => throw DatabaseMutation();

    private bool Check(string sql)
    {
        using var command = Command(sql);
        return Convert.ToBoolean(command.ExecuteScalar());
    }

    private async Task<bool> CheckAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = Command(sql);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
    }

    private DbCommand Command(string sql)
    {
        var connection = Dependencies.Connection.DbConnection;
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("ANEVRA01 database validation requires the original open maintenance connection.");
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (Dependencies.Connection.CurrentTransaction is { } transaction)
            command.Transaction = transaction.GetDbTransaction();
        return command;
    }

    private static InvalidOperationException DatabaseMutation()
        => new("ANEVRA01 maintenance requires a previously restored database and baseline.");
}
