using MySql.Data.MySqlClient;
using System.Security.Cryptography;

namespace HRMSBackupPublisher;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class SnapshotTransportHarness
{
    internal static async Task<int> RunAsync(CommandLine options)
    {
        var dry = new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase) { ["dry-run"] = "true" };
        var plan = DisposableIntegrationHarness.ValidateDryRun(dry);
        var authPath = options.Required("owner-authorization-file");
        var record = OwnerAuthorization.Validate(authPath, plan, false);
        if (options.Required("dry-run") == "true") { Console.WriteLine("Snapshot transport plan: PASS; authorization unconsumed."); return 0; }
        _ = DisposableIntegrationHarness.ValidateExecutionGate(options);
        if (options.Required("synthetic-fixture") != "true") throw new UnauthorizedAccessException();
        record = OwnerAuthorization.Validate(authPath, plan, true);
        WindowsMySqlIsolatedTarget? target = null;
        try
        {
            target = await new WindowsMySqlIsolatedInstanceProvisioner(plan.Provisioning).ProvisionAsync();
            var identity = await target.InspectAsync(default);
            var data = plan.Provisioning.DataDirectory;
            var builder = new MySqlConnectionStringBuilder { Server = "127.0.0.1", Port = (uint)plan.Provisioning.Port,
                Database = plan.Provisioning.Database, UserID = "root", SslMode = MySqlSslMode.VerifyFull,
                SslCa = Path.Combine(data, "test-ca.pem"), Pooling = false, ConnectionTimeout = 5, DefaultCommandTimeout = 5 };
            // Root bootstrap is confined to the just-provisioned marker-owned instance.
            await using var root = new MySqlConnection(builder.ConnectionString); await root.OpenAsync();
            async Task Sql(string sql)
            { using var command = new MySqlCommand(sql, root) { CommandTimeout = 5 }; await command.ExecuteNonQueryAsync(); }
            using (var check = new MySqlCommand("SELECT @@server_uuid", root))
                if (Convert.ToString(await check.ExecuteScalarAsync()) != identity.ServerUuid) throw new UnauthorizedAccessException("Fixture root identity mismatch.");
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await Sql("CREATE TABLE transport_fixture(id INT PRIMARY KEY, value VARCHAR(40)) ENGINE=InnoDB");
            await Sql("INSERT INTO transport_fixture VALUES (1,'synthetic')");
            using (var create = new MySqlCommand("CREATE USER 'snapshot_fixture'@'127.0.0.1' IDENTIFIED BY @password REQUIRE SSL", root))
            { create.Parameters.AddWithValue("@password", password); await create.ExecuteNonQueryAsync(); }
            await Sql($"GRANT SELECT, SHOW VIEW, TRIGGER, EVENT ON `{plan.Provisioning.Database}`.* TO 'snapshot_fixture'@'127.0.0.1'");
            await Sql("GRANT BACKUP_ADMIN, SHOW_ROUTINE ON *.* TO 'snapshot_fixture'@'127.0.0.1'");
            builder.UserID = "snapshot_fixture"; builder.Password = password;
            await using var session = await ConnectorSnapshotSession.OpenAsync(builder.ConnectionString, identity.ServerUuid, record.AuthorizationId, default);
            await session.BeginFencedSnapshotAsync(default);
            try
            {
                var first = await session.ReadInventoryAsync("fixture", default);
                await Sql("UPDATE transport_fixture SET value='changed' WHERE id=1");
                var second = await session.ReadInventoryAsync("fixture", default);
                MySqlInventoryComparison.RequireExact(first, second, false);
                await Sql("SET SESSION lock_wait_timeout=1");
                var ddlBlocked = false;
                try { await Sql("ALTER TABLE transport_fixture ADD COLUMN ddl_probe INT"); }
                catch (MySqlException ex) when (ex.Number == 1205) { ddlBlocked = true; }
                if (!ddlBlocked) throw new Exception("Backup lock did not demonstrate DDL rejection.");
            }
            finally { await session.RollbackAndReleaseAsync(default); }
            await ExpectFailure(async () => { await using var wrong = await ConnectorSnapshotSession.OpenAsync(builder.ConnectionString, Guid.NewGuid().ToString(), record.AuthorizationId, default); }, "UUID mismatch");
            builder.Password = "deliberately-invalid-synthetic-password";
            await ExpectFailure(async () => { await using var wrong = await ConnectorSnapshotSession.OpenAsync(builder.ConnectionString, identity.ServerUuid, record.AuthorizationId, default); }, "authentication");
            Console.WriteLine("Snapshot transport selected scenarios: PASS; full integration matrix remains incomplete.");
        }
        finally { if (target is not null) await target.AbortAndCleanupAsync(default); }
        return 0;

        // Each failure must be observed, not inferred from a configured timeout.
        static async Task ExpectFailure(Func<Task> operation, string label)
        {
            try { await operation(); } catch (Exception ex) when (ex is MySqlException or InvalidOperationException or IOException) { return; }
            throw new Exception("Expected fixture rejection missing: " + label);
        }
    }
}
