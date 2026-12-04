using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;

internal static class AnevraRecoveryWriteIsolation
{
    private const string MigrationUser = "anevra_cutover_migrator";

    // Account locks survive a restart. A lock does not evict sessions that authenticated earlier.
    // Inspect all foreground sessions and transactions as well as the admission rules.
    internal const string InspectSql = """
        SELECT 'migration login' WHERE BINARY CURRENT_USER() <> 'anevra_cutover_migrator@127.0.0.1'
            OR CURRENT_ROLE() <> 'NONE'
            OR NOT EXISTS (SELECT 1 FROM mysql.user
                WHERE BINARY User = 'anevra_cutover_migrator' AND BINARY Host = '127.0.0.1'
                  AND account_locked = 'N' AND ssl_type = 'SPECIFIED'
                  AND BINARY x509_issuer = '/CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate'
                  AND BINARY x509_subject = '/CN=ANEVRA01 Cutover Migration')
        UNION ALL
        SELECT 'other login enabled' WHERE EXISTS (
            SELECT 1 FROM mysql.user WHERE account_locked <> 'Y'
                AND (BINARY Host <> '127.0.0.1'
                    OR BINARY User NOT IN ('anevra_cutover_migrator', 'anevra_cutover_emergency')))
        UNION ALL
        SELECT 'emergency rollback policy' WHERE
            (SELECT COUNT(*) FROM anevra_cutover_control.emergency_isolation WHERE Verified = 1) <> 1
        UNION ALL
        SELECT 'worker or administrator session' WHERE EXISTS (
            SELECT 1 FROM performance_schema.threads
            WHERE TYPE = 'FOREGROUND' AND PROCESSLIST_ID IS NOT NULL
                AND PROCESSLIST_ID <> CONNECTION_ID() AND PROCESSLIST_USER IS NOT NULL)
        UNION ALL
        SELECT 'other uncommitted writes' WHERE EXISTS (
            SELECT 1 FROM information_schema.innodb_trx
            WHERE trx_mysql_thread_id <> CONNECTION_ID() AND trx_rows_modified > 0)
        UNION ALL
        SELECT 'server writer configuration' WHERE @@GLOBAL.performance_schema <> 1
            OR @@GLOBAL.require_secure_transport <> 1
            OR @@GLOBAL.bind_address <> '127.0.0.1' OR COALESCE(@@GLOBAL.admin_address, '') <> ''
            OR @@GLOBAL.named_pipe <> 0 OR @@GLOBAL.shared_memory <> 0
            OR @@GLOBAL.event_scheduler NOT IN ('OFF', 'DISABLED')
            OR @@GLOBAL.mandatory_roles <> '' OR @@GLOBAL.activate_all_roles_on_login <> 0
            OR @@GLOBAL.read_only <> 0 OR @@GLOBAL.super_read_only <> 0 OR @@GLOBAL.offline_mode <> 0
            OR EXISTS (SELECT 1 FROM performance_schema.replication_connection_status)
            OR EXISTS (SELECT 1 FROM performance_schema.replication_applier_status)
            OR EXISTS (SELECT 1 FROM information_schema.PLUGINS
                WHERE PLUGIN_NAME IN ('group_replication', 'mysqlx') AND PLUGIN_STATUS = 'ACTIVE')
        UNION ALL
        SELECT 'migration lock' WHERE @lock IS NOT NULL
            AND NOT (IS_USED_LOCK(@lock) <=> CONNECTION_ID())
        """;

    internal static void ValidateConnection(string connectionString)
    {
        var connection = new MySqlConnectionStringBuilder(connectionString);
        if (connection.UserID != MigrationUser || connection.Pooling)
            throw new InvalidOperationException("ANEVRA01 writer isolation requires the dedicated migration login and disabled connection pooling.");
    }

    internal static async Task VerifyAsync(DbContext tenant, string? requiredLock, CancellationToken token)
    {
        var connection = tenant.Database.GetDbConnection();
        var openHere = connection.State != ConnectionState.Open;
        if (requiredLock is not null && openHere)
            throw new InvalidOperationException("ANEVRA01 migration lost the session holding its lock.");
        if (openHere)
            await tenant.Database.OpenConnectionAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = InspectSql;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@lock";
            parameter.DbType = DbType.String;
            parameter.Value = (object?)requiredLock ?? DBNull.Value;
            command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException($"ANEVRA01 database write isolation failed: {reader.GetString(0)}.");
        }
        finally
        {
            if (openHere)
                await tenant.Database.CloseConnectionAsync();
        }
    }
}
