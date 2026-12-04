using System.Data.Common;
using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;

internal static class SingleSessionRehearsal
{
    private const string Data = @"C:\AnevraSecureRestore\anevra-restore-e37aa71df2cb4f27b0dee2084ebead71\data";
    private const uint Port = 53774;
    private const string Uuid = "5380cc87-eb11-11f1-8519-a82bdd4e8222";
    private const string Database = "hrms_anevra01";

    internal static async Task<int> RunAsync(string[] args)
    {
        var stage = "disposable target validation";
        try
        {
            if (args.Length != 1 || !Console.IsInputRedirected
                || (File.GetAttributes(Data) & FileAttributes.ReparsePoint) != 0
                || !File.ReadLines(Path.Combine(Data, "auto.cnf")).Contains("server-uuid=" + Uuid, StringComparer.Ordinal))
                throw new InvalidOperationException("The retained disposable clone identity is required.");
            var rootPassword = await Console.In.ReadLineAsync();
            if (string.IsNullOrEmpty(rootPassword))
                throw new InvalidOperationException("Disposable password must be supplied on standard input.");
            var rescuePassword = "Ab1!" + Guid.NewGuid().ToString("N");
            var backupPassword = "Ba2!" + Guid.NewGuid().ToString("N");
            var root = Settings("root", rootPassword, Database);
            var rescue = Settings(AnevraSingleSessionMaintenance.EmergencyUser, rescuePassword);
            var backup = Settings("anevra_recovery_readonly", backupPassword);
            var recovery = AnevraSeptemberRecovery.Load(args[0]);
            List<string> originalEmployees;

            await using (var admin = await OpenAsync(root))
            {
                var endpoint = (string?)await ScalarAsync(admin, "SELECT CONCAT(@@server_uuid,'|',@@port,'|',@@datadir)");
                var identity = endpoint?.Split('|') ?? [];
                if (identity.Length != 3 || identity[0] != Uuid || identity[1] != Port.ToString()
                    || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(identity[2])), Data, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Disposable listener identity or directory did not match.");
                if (await NumberAsync(admin, "SELECT COUNT(*) FROM __EFMigrationsHistory") != 22)
                    throw new InvalidOperationException("The disposable clone does not have its original 22 migrations.");
                originalEmployees = await EmployeesAsync(admin);
                if (originalEmployees.Count != 5)
                    throw new InvalidOperationException("The disposable clone does not have its original five employees.");

                stage = "disposable isolation setup";
                await ExecuteAsync(admin, """
                    DROP USER IF EXISTS 'anevra_restore'@'127.0.0.1','anevra_cutover_migrator'@'127.0.0.1',
                      'anevra_cutover_emergency'@'127.0.0.1','anevra_recovery_readonly'@'127.0.0.1','anevra_maintenance_recovery'@'127.0.0.1';
                    DROP DATABASE IF EXISTS anevra_cutover_control;
                    CREATE DATABASE anevra_cutover_control;
                    """);
                await CreateUserAsync(admin, "anevra_recovery_readonly", backupPassword);
                await CreateUserAsync(admin, AnevraSingleSessionMaintenance.EmergencyUser, rescuePassword);
                await ExecuteAsync(admin, AnevraSingleSessionMaintenance.CreateRollbackProcedure);
                await ExecuteAsync(admin, """
                    GRANT SELECT ON `hrms\_anevra01`.* TO 'anevra_recovery_readonly'@'127.0.0.1';
                    GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.* TO 'anevra_recovery_readonly'@'127.0.0.1';
                    GRANT EXECUTE ON PROCEDURE anevra_cutover_control.restore_root_quota TO 'anevra_maintenance_recovery'@'127.0.0.1';
                    """);
            }
            await using (var emergency = await OpenAsync(rescue))
                if (!Equals(await ScalarAsync(emergency, "CALL anevra_cutover_control.restore_root_quota(TRUE)"), "PROBE_OK"))
                    throw new InvalidOperationException("Emergency probe did not succeed.");
            await using (var reader = await OpenAsync(backup))
                await ExpectDeniedAsync(async () => await ExecuteAsync(reader, "UPDATE hrms_anevra01.Employees SET Id=Id WHERE 0"), 1142);

            stage = "injected first migration failure";
            await ApplyQuotaAsync();
            var injection = new FirstMigrationFailure();
            try
            {
                await RunMigrationAsync(injection);
                throw new InvalidOperationException("The failure rehearsal completed without the expected MySQL error.");
            }
            catch (MySqlException ex) when (injection.Fired && ex.Number == 1644)
            {
                Console.WriteLine("Observed the injected MySQL error during the first migration.");
            }
            stage = "emergency rollback after failed migration";
            await RestoreAdmissionAsync(expectHistory: 22);
            Console.WriteLine("PASS: independent emergency rollback after a failed migration.");

            stage = "complete 70-migration disposable run";
            await ApplyQuotaAsync();
            await RunMigrationAsync(interceptor: null);
            stage = "disposable final verification and rollback";
            await RestoreAdmissionAsync(expectHistory: 92);
            Console.WriteLine("PASS: full disposable rehearsal and normal rollback.");
            return 0;

            async Task ApplyQuotaAsync()
            {
                await using var connection = await OpenAsync(root);
                await ExecuteAsync(connection, "ALTER USER 'root'@'localhost' WITH MAX_USER_CONNECTIONS 1");
            }

            async Task RunMigrationAsync(FirstMigrationFailure? interceptor)
            {
                var options = new DbContextOptionsBuilder<HrmsDbContext>()
                    .UseMySQL(root, x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"))
                    .ReplaceService<IMigrationsAssembly, AnevraSeptemberRecovery.RecoveryMigrationsAssembly>();
                AnevraSingleSessionMaintenance.Configure(options);
                if (interceptor is not null)
                    options.AddInterceptors(interceptor);
                await using var tenant = new HrmsDbContext(options.Options, new MigrationTenantContext(AnevraWelcomeInvitationMigrationPlan.TenantId));
                var phase = 0;
                await AnevraSingleSessionMaintenance.RunAsync(tenant, recovery, Environment.MachineName, Port, Uuid, () =>
                {
                    // The second window check occurs while the workflow owns the named lock.
                    if (++phase != 2)
                        return;
                    ExpectDeniedAsync(async () => { await using var blocked = await OpenAsync(root); }, 1226).GetAwaiter().GetResult();
                    ExpectDeniedAsync(async () =>
                    {
                        await using var emergency = await OpenAsync(rescue);
                        await ScalarAsync(emergency, "CALL anevra_cutover_control.restore_root_quota(FALSE)");
                    }, 1644).GetAwaiter().GetResult();
                    Console.WriteLine("PASS: second root authentication and concurrent emergency rollback were denied under the lock.");
                }, execute: true, CancellationToken.None);
            }

            async Task RestoreAdmissionAsync(int expectHistory)
            {
                // An independent identity must restore the quota while the root slot is occupied.
                await using var occupied = await OpenAsync(root);
                if (await NumberAsync(occupied, "SELECT @@session.max_user_connections") != 1
                    || await NumberAsync(occupied, $"SELECT IS_FREE_LOCK('{AnevraSingleSessionMaintenance.LockResource}')") != 1
                    || await NumberAsync(occupied, "SELECT COUNT(*) FROM __EFMigrationsHistory") != expectHistory
                    || !originalEmployees.SequenceEqual(await EmployeesAsync(occupied)))
                    throw new InvalidOperationException("Disposable history, employee identities, lock or quota did not match.");
                await using (var emergency = await OpenAsync(rescue))
                    if (!Equals(await ScalarAsync(emergency, "CALL anevra_cutover_control.restore_root_quota(FALSE)"), "QUOTA_RESTORED"))
                        throw new InvalidOperationException("Emergency procedure did not restore admission.");
                await using var restored = await OpenAsync(root);
                if (await NumberAsync(restored, "SELECT max_user_connections FROM mysql.user WHERE User='root' AND Host='localhost'") != 0)
                    throw new InvalidOperationException("Original administrator quota was not restored.");
            }
        }
        catch (Exception ex)
        {
            var root = ex.GetBaseException();
            var detail = root is MySqlException mysql ? $"MySQL {mysql.Number}" : root.GetType().Name;
            for (var current = ex; current is not null; current = current.InnerException)
                if (current.Message.StartsWith("ANEVRA01 ", StringComparison.Ordinal) || current.Message.StartsWith("EF cannot ", StringComparison.Ordinal))
                    detail = current.Message;
            Console.Error.WriteLine($"FAIL: {stage} ({detail}).");
            if (root is MySqlException { Number: 1226 })
            {
                var methods = new System.Diagnostics.StackTrace(ex).GetFrames()
                    .Select(frame => frame.GetMethod()?.DeclaringType?.FullName)
                    .Where(name => name is not null && (name.StartsWith("MySql.EntityFrameworkCore", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.EntityFrameworkCore.Migrations", StringComparison.Ordinal)
                        || name.StartsWith("Anevra", StringComparison.Ordinal)))
                    .Distinct();
                Console.Error.WriteLine(string.Join(" -> ", methods));
            }
            return 1;
        }
    }

    private static string Settings(string user, string password, string database = "") => new MySqlConnectionStringBuilder
    {
        Server = "127.0.0.1", Port = Port, Database = database, UserID = user, Password = password,
        Pooling = false, SslMode = MySqlSslMode.VerifyCA, SslCa = Path.Combine(Data, "ca.pem"),
        ConnectionTimeout = 5, DefaultCommandTimeout = 120
    }.ConnectionString;

    private static async Task<MySqlConnection> OpenAsync(string settings)
    {
        var connection = new MySqlConnection(settings);
        try { await connection.OpenAsync(); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task CreateUserAsync(MySqlConnection connection, string user, string password)
    {
        await using var command = new MySqlCommand($"CREATE USER '{user}'@'127.0.0.1' IDENTIFIED BY @password REQUIRE SSL", connection);
        command.Parameters.AddWithValue("@password", password);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task<int> NumberAsync(MySqlConnection connection, string sql)
        => Convert.ToInt32(await ScalarAsync(connection, sql));

    private static async Task<List<string>> EmployeesAsync(MySqlConnection connection)
    {
        await using var command = new MySqlCommand("SELECT Id FROM Employees ORDER BY Id", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var employees = new List<string>();
        while (await reader.ReadAsync())
            employees.Add(Convert.ToString(reader.GetValue(0)) ?? "");
        return employees;
    }

    private static async Task ExpectDeniedAsync(Func<Task> attempt, int error)
    {
        try { await attempt(); }
        catch (MySqlException ex) when (ex.Number == error) { return; }
        throw new InvalidOperationException($"Expected the disposable MySQL operation to be denied with error {error}.");
    }

    private sealed class FirstMigrationFailure : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("IX_EmployeeEmploymentHistory_EffectiveRevision", StringComparison.OrdinalIgnoreCase))
            {
                Fired = true;
                command.CommandText = "SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Injected disposable first migration failure'";
            }
            return ValueTask.FromResult(result);
        }
    }
}
