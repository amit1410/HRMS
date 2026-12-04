using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

if (args.Length != 0 && args[0] == "--single-session")
    return await SingleSessionRehearsal.RunAsync(args[1..]);

const string TenantDatabase = "hrms_anevra01";
const string Migrator = "anevra_cutover_migrator";
const string Emergency = "anevra_cutover_emergency";
const string Backup = "anevra_recovery_readonly";
const string Issuer = "/CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate";
const string MigrationSubject = "/CN=ANEVRA01 Cutover Migration";
const string EmergencySubject = "/CN=ANEVRA01 Emergency Rollback";
const string Rollback = "CALL anevra_cutover_control.restore_access";
var lockName = $"tenant-{AnevraWelcomeInvitationMigrationPlan.TenantId}";
var resource = MigrationLock.ResourceName(lockName);
var stage = "disposable endpoint verification";
try
{
    var fixtureOnly = args.Length == 5 && args[4] == "--authentication-fixture";
    if (!(args.Length == 4 || fixtureOnly) || !uint.TryParse(args[0], out var port) || port is < 49152 or 54198 or 62530 or > 65535
        || !Guid.TryParse(args[1], out var uuid) || uuid == Guid.Empty
        || uuid == Guid.Parse(AnevraSeptemberRecovery.RecoveryUuid) || uuid == Guid.Parse(AnevraSeptemberRecovery.OriginalUuid))
        throw new InvalidOperationException("Use a new disposable port and server UUID.");
    var data = Path.GetFullPath(args[2]);
    var name = Path.GetFileName(Path.GetDirectoryName(data));
    if (Path.GetFileName(data) != "data" || name is null || !name.StartsWith("anevra-restore-", StringComparison.Ordinal)
        || !string.Equals(Path.GetPathRoot(data), @"C:\", StringComparison.OrdinalIgnoreCase)
        || !data.StartsWith(@"C:\AnevraSecureRestore\", StringComparison.OrdinalIgnoreCase)
        || NameIsReparsePoint(data) || NameIsReparsePoint(Path.GetDirectoryName(data)!))
        throw new InvalidOperationException("Unexpected disposable MySQL data directory.");
    var work = Path.GetDirectoryName(data)!;
    var auditSql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "emergency-policy.sql"));
    var secrets = JsonSerializer.Deserialize<Secrets>(await Console.In.ReadToEndAsync())
        ?? throw new InvalidOperationException("Disposable credentials are required on standard input.");
    var recovery = fixtureOnly ? null : AnevraSeptemberRecovery.Load(args[3]);
    using var roleCertificates = new DisposableClientCertificates(work);
    roleCertificates.Activate("migration");
    var root = Connection("root", secrets.Root);
    var migration = Connection(Migrator, secrets.Migration, TenantDatabase, "migration");
    var emergency = Connection(Emergency, secrets.Emergency, cert: "emergency");
    var backup = Connection(Backup, secrets.Backup, TenantDatabase);
    var rootLocked = false;
    var normalizedData = Path.TrimEndingDirectorySeparator(data);

    using var administrator = await OpenVerifiedAsync(root);
    if (Convert.ToInt64(await ScalarAsync(administrator, "SELECT COUNT(*) FROM mysql.user WHERE User LIKE 'anevra_cutover_%'")) != 0)
        throw new InvalidOperationException("Run the rehearsal against a fresh restore.");
    stage = "clone setup";
    if (fixtureOnly)
    {
        await ExecuteAsync(administrator, """
            CREATE DATABASE hrms_anevra01;
            CREATE DATABASE hrms_catalog_anevra01_recovery;
            CREATE TABLE hrms_anevra01.Employees(Id INT PRIMARY KEY);
            INSERT INTO hrms_anevra01.Employees VALUES (1),(2),(3),(4),(5);
            CREATE TABLE hrms_catalog_anevra01_recovery.Tenants(Id CHAR(36), TenantCode VARCHAR(12), Host VARCHAR(80), ShardKey VARCHAR(30), Status INT, DatabaseProvider VARCHAR(12));
            INSERT INTO hrms_catalog_anevra01_recovery.Tenants VALUES ('f92b6b9a-512a-42b2-b653-907cc2c1f70e','ANEVRA01','anevra01.localhost','anevra01',1,'MySql');
            """);
    }
    else
    {
        await ExecuteAsync(administrator, "DROP USER 'anevra_restore'@'127.0.0.1'");
    }
    // The verified restore uses partial-revokes=ON. Match the observed source's grant semantics.
    await ExecuteAsync(administrator, "SET GLOBAL partial_revokes=OFF");
    await ExecuteAsync(administrator, "CREATE DATABASE anevra_cutover_control");
    await ExecuteAsync(administrator, """
        CREATE DEFINER='root'@'localhost' PROCEDURE anevra_cutover_control.restore_access(IN probe_only BOOLEAN)
        SQL SECURITY DEFINER
        BEGIN
            DECLARE acquired BOOLEAN DEFAULT FALSE;
            DECLARE EXIT HANDLER FOR SQLEXCEPTION
            BEGIN
                IF acquired THEN
                    DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e');
                END IF;
                RESIGNAL;
            END;
            IF probe_only IS NULL OR IS_USED_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e') = CONNECTION_ID() THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Emergency operator must use a fresh session';
            END IF;
            IF NOT (GET_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e', 0) <=> 1) THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration lock is still held';
            END IF;
            SET acquired = TRUE;
            IF NOT probe_only THEN
                ALTER USER 'root'@'localhost', 'anevra_recovery_readonly'@'127.0.0.1' ACCOUNT UNLOCK;
            END IF;
            DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e');
            SET acquired = FALSE;
            SELECT IF(probe_only, 'PROBE_OK', 'ACCESS_RESTORED');
        END
        """);
    await ExecuteAsync(administrator, auditSql);
    await AddLoginAsync(administrator, Migrator, secrets.Migration, MigrationSubject);
    await AddLoginAsync(administrator, Emergency, secrets.Emergency, EmergencySubject);
    await AddLoginAsync(administrator, Backup, secrets.Backup, subject: null);
    await ExecuteAsync(administrator, """
        GRANT SELECT, INSERT, UPDATE, CREATE, ALTER, INDEX, REFERENCES, CREATE ROUTINE, ALTER ROUTINE, EXECUTE
          ON `hrms\_anevra01`.* TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.* TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT PROCESS ON *.* TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT (User, Host, account_locked, ssl_type, x509_issuer, x509_subject)
          ON mysql.user TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT ON performance_schema.threads TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT ON performance_schema.replication_connection_status TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT ON performance_schema.replication_applier_status TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT SELECT ON anevra_cutover_control.emergency_isolation TO 'anevra_cutover_migrator'@'127.0.0.1';
        GRANT EXECUTE ON PROCEDURE anevra_cutover_control.restore_access TO 'anevra_cutover_emergency'@'127.0.0.1';
        GRANT SELECT ON `hrms\_anevra01`.* TO 'anevra_recovery_readonly'@'127.0.0.1';
        GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.* TO 'anevra_recovery_readonly'@'127.0.0.1';
        """);
    try
    {
        stage = "migration credential authentication";
        using (var session = await OpenVerifiedAsync(migration))
        {
            await ExpectAsync(session, "SELECT CURRENT_USER()", Migrator + "@127.0.0.1");
            await ExpectAsync(session, "SELECT Verified FROM anevra_cutover_control.emergency_isolation", "1");
            await CheckCatalogAsync(session);
        }
        stage = "emergency credential authentication";
        using (var session = await OpenVerifiedAsync(emergency, emergencyCertificate: true))
        {
            await ExpectAsync(session, "SELECT CURRENT_USER()", Emergency + "@127.0.0.1");
            await ExpectAsync(session, Rollback + "(TRUE)", "PROBE_OK");
            await DeniedAsync(() => ExecuteAsync(session, "ALTER USER 'root'@'localhost' ACCOUNT LOCK"), 1227);
            await DeniedAsync(() => ExecuteAsync(session, "UPDATE hrms_anevra01.Employees SET Id=Id WHERE 0"), 1142, 1044);
            await DeniedAsync(() => ExecuteAsync(session, "UPDATE hrms_catalog_anevra01_recovery.Tenants SET Id=Id WHERE 0"), 1142, 1044);
        }
        await DeniedAsync(async () => { using var unused = await OpenVerifiedAsync(Connection(Migrator, secrets.Migration)); }, 1045);
        await DeniedAsync(async () => { using var unused = await OpenVerifiedAsync(Connection(Emergency, secrets.Emergency, cert: "migration")); }, 1045);
        Console.WriteLine("PASS independent Connector/NET migration and emergency authentication, denied direct emergency writes and account changes");

        stage = "account fence and session drain";
        await ExecuteAsync(administrator, "ALTER USER 'root'@'localhost', 'anevra_recovery_readonly'@'127.0.0.1' ACCOUNT LOCK");
        rootLocked = true;
        var options = new DbContextOptionsBuilder<HrmsDbContext>()
            .UseMySQL(migration, x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"))
            .ReplaceService<IMigrationsAssembly, AnevraSeptemberRecovery.RecoveryMigrationsAssembly>().Options;
        await using var tenant = new HrmsDbContext(options, new MigrationTenantContext(AnevraWelcomeInvitationMigrationPlan.TenantId));
        try
        {
            await AnevraRecoveryWriteIsolation.VerifyAsync(tenant, null, default);
            throw new Exception("Expected the guard to reject the already authenticated root session.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("worker or administrator session", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS account locks preserve an already authenticated session and the guard refuses to proceed");
        }
        await administrator.CloseAsync();
        await DeniedAsync(async () => { using var unused = await OpenVerifiedAsync(root); }, 3118);
        await DeniedAsync(async () => { using var unused = await OpenVerifiedAsync(backup); }, 3118);
        await AnevraRecoveryWriteIsolation.VerifyAsync(tenant, null, default);
        AnevraRecoveryWriteIsolation.ValidateConnection(migration);
        if (recovery is null)
        {
            await using var fence = await MigrationLock.AcquireAsync(tenant, lockName, default);
            using (var rescue = await OpenVerifiedAsync(emergency, emergencyCertificate: true))
                await DeniedAsync(() => ExecuteAsync(rescue, Rollback + "(FALSE)"), 1644);
            await AnevraRecoveryWriteIsolation.VerifyAsync(tenant, resource, default);
            Console.WriteLine("PASS fixture-only guard and named-lock exclusion of rollback");
            return 0;
        }
        stage = "rehearsed baseline verification";
        await AnevraSeptemberRecovery.ValidateStartingSchemaAsync(tenant, default);
        var initial = (await tenant.Database.GetAppliedMigrationsAsync()).ToArray();
        var known = tenant.Database.GetMigrations().ToArray();
        recovery.ValidateStartingHistory(initial, (await tenant.Database.GetPendingMigrationsAsync()).ToArray(), known);

        await using (await MigrationLock.AcquireAsync(tenant, lockName, default))
        {
            var lockedSession = (MySqlConnection)tenant.Database.GetDbConnection();
            using (var rescue = await OpenVerifiedAsync(emergency, emergencyCertificate: true))
                await DeniedAsync(() => ExecuteAsync(rescue, Rollback + "(FALSE)"), 1644);
            await CheckCatalogAsync(lockedSession);
            AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(await ReadTableNamesAsync(lockedSession));
            await AnevraRecoveryWriteIsolation.VerifyAsync(tenant, resource, default);
            stage = "68 prerequisite migrations";
            await AnevraSeptemberRecovery.ApplyPrerequisitesAsync(tenant, default);
            var applied = (await tenant.Database.GetAppliedMigrationsAsync()).ToArray();
            var canonical = recovery.ValidateCompletedHistory(applied, welcomeApplied: false);
            AnevraWelcomeInvitationMigrationGuard.ValidatePending((await tenant.Database.GetPendingMigrationsAsync()).ToArray(), canonical, known);
            AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(await ReadTableNamesAsync(lockedSession));
            await AnevraRecoveryWriteIsolation.VerifyAsync(tenant, resource, default);
            stage = "two Welcome Invitation migrations";
            await AnevraWelcomeInvitationMigrationExecutor.ExecuteToTargetAsync(tenant,
                AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[^1], default);
            recovery.ValidateCompletedHistory((await tenant.Database.GetAppliedMigrationsAsync()).ToArray(), welcomeApplied: true);
            var remaining = (await tenant.Database.GetPendingMigrationsAsync()).ToArray();
            if (remaining.Length != 6)
                throw new InvalidOperationException("Expected exactly six unapplied later migrations.");
            await ExpectAsync(lockedSession, "SELECT COUNT(*) FROM hrms_anevra01.Employees", "5");
            await ExpectAsync(lockedSession, """
                SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'hrms_anevra01'
                AND TABLE_NAME IN ('welcomeinvitationbatches','welcomeinvitationattempts')
                """, "2");
            await CheckCatalogAsync(lockedSession);
            Console.WriteLine($"PASS 70 approved migrations; applied={initial.Length + 70}, employees=5, later migrations excluded={remaining.Length}");
        }
    }
    finally
    {
        if (rootLocked)
        {
            var previousStage = stage;
            stage = "emergency rollback";
            using var session = await OpenVerifiedAsync(emergency, emergencyCertificate: true);
            await ExpectAsync(session, Rollback + "(FALSE)", "ACCESS_RESTORED");
            await session.CloseAsync();
            using var restoredRoot = await OpenVerifiedAsync(root);
            using var restoredBackup = await OpenVerifiedAsync(backup);
            await ExpectAsync(restoredBackup, "SELECT COUNT(*) FROM hrms_anevra01.Employees", "5");
            await DeniedAsync(() => ExecuteAsync(restoredBackup, "UPDATE hrms_anevra01.Employees SET Id=Id WHERE 0"), 1142);
            Console.WriteLine("PASS independently authenticated emergency login restored root and scoped backup access");
            stage = previousStage;
        }
    }
    return 0;

    string Connection(string user, string password, string? database = null, string? cert = null)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = port, Database = database ?? "", UserID = user, Password = password,
            Pooling = false, SslMode = MySqlSslMode.VerifyCA, SslCa = Path.Combine(data, "ca.pem"),
            ConnectionTimeout = 5, DefaultCommandTimeout = 120
        };
        if (cert is not null)
        {
            builder.CertificateStoreLocation = MySqlCertificateStoreLocation.CurrentUser;
        }
        return builder.ConnectionString;
    }

    async Task<MySqlConnection> OpenVerifiedAsync(string connectionString, bool emergencyCertificate = false)
    {
        var connection = new MySqlConnection(connectionString);
        var currentRoleCertificate = roleCertificates.Active;
        if (emergencyCertificate)
            roleCertificates.Activate("emergency");
        try
        {
            await connection.OpenAsync();
            var identity = Convert.ToString(await ScalarAsync(connection, "SELECT CONCAT(@@server_uuid,'|',@@port,'|',@@datadir)"))!.Split('|');
            if (identity.Length != 3 || !Guid.TryParse(identity[0], out var actual) || actual != uuid
                || identity[1] != port.ToString()
                || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(identity[2])), normalizedData, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Endpoint did not identify the isolated data directory.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        finally
        {
            roleCertificates.Activate(currentRoleCertificate);
        }
    }
}
catch (Exception ex)
{
    // The rehearsal uses random credentials on stdin. Avoid dumping connector diagnostics.
    Console.Error.WriteLine(ex is MySqlException sql ? $"Disposable stage {stage} failed (MySQL error {sql.Number})." : $"Disposable stage {stage} failed ({ex.GetType().Name}).");
    return 1;
}

async Task AddLoginAsync(MySqlConnection connection, string name, string password, string? subject)
{
    var tls = subject is null ? "SSL" : $"ISSUER '{Issuer}' AND SUBJECT '{subject}'";
    await using var command = new MySqlCommand($"CREATE USER '{name}'@'127.0.0.1' IDENTIFIED WITH caching_sha2_password BY @secret REQUIRE {tls}", connection);
    command.Parameters.AddWithValue("@secret", password);
    await command.ExecuteNonQueryAsync();
}

static bool NameIsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

static async Task ExecuteAsync(MySqlConnection connection, string sql)
{
    await using var command = new MySqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
}

static async Task<object?> ScalarAsync(MySqlConnection connection, string sql)
{
    await using var command = new MySqlCommand(sql, connection);
    return await command.ExecuteScalarAsync();
}

static async Task ExpectAsync(MySqlConnection connection, string sql, string expected)
{
    if (!string.Equals(Convert.ToString(await ScalarAsync(connection, sql)), expected, StringComparison.Ordinal))
        throw new InvalidOperationException("Disposable SQL result did not match its expected value.");
}

static async Task DeniedAsync(Func<Task> operation, params int[] errors)
{
    try { await operation(); }
    catch (MySqlException ex) when (errors.Contains(ex.Number)) { return; }
    throw new InvalidOperationException("Disposable SQL operation was not denied.");
}

static async Task CheckCatalogAsync(MySqlConnection connection)
{
    await using var command = new MySqlCommand("""
        SELECT Id, TenantCode, Host, ShardKey, Status, DatabaseProvider FROM hrms_catalog_anevra01_recovery.Tenants
        WHERE Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e' OR TenantCode='ANEVRA01' OR Host='anevra01.localhost'
        """, connection);
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
        throw new InvalidOperationException("Disposable catalog route is missing.");
    AnevraWelcomeInvitationMigrationGuard.ValidateCatalogRoute(Guid.Parse(Convert.ToString(reader.GetValue(0))!),
        reader.GetString(1), reader.GetString(2), reader.GetString(3), Convert.ToInt32(reader.GetValue(4)),
        Convert.ToString(reader.GetValue(5))!);
    if (await reader.ReadAsync())
        throw new InvalidOperationException("Disposable catalog route is ambiguous.");
}

static async Task<string[]> ReadTableNamesAsync(MySqlConnection connection)
{
    await using var command = new MySqlCommand("SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE()", connection);
    await using var reader = await command.ExecuteReaderAsync();
    var names = new List<string>();
    while (await reader.ReadAsync())
        names.Add(reader.GetString(0));
    return names.ToArray();
}

internal sealed record Secrets(string Root, string Migration, string Emergency, string Backup);

internal sealed class DisposableClientCertificates : IDisposable
{
    private readonly X509Store store = new(StoreName.My, StoreLocation.CurrentUser);
    private readonly X509Store chainStore = new(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
    private readonly Dictionary<string, X509Certificate2> certificates = new(StringComparer.Ordinal);
    private X509Certificate2? chainCertificate;
    public string? Active { get; private set; }

    public DisposableClientCertificates(string work)
    {
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        try
        {
            // Supply chain-building material without adding a trusted root.
            chainStore.Open(OpenFlags.ReadWrite);
            chainCertificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(work, "data", "ca.pem"));
            chainStore.Add(chainCertificate);
            foreach (var name in new[] { "migration", "emergency" })
            {
                using var pair = X509Certificate2.CreateFromPemFile(Path.Combine(work, name + ".pem"), Path.Combine(work, name + "-key.pem"));
                var certificate = X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pfx), null,
                    X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                certificates.Add(name, certificate);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Activate(string? name)
    {
        if (Active == name)
            return;
        if (Active is not null)
            store.Remove(certificates[Active]);
        Active = null;
        if (name is not null)
        {
            store.Add(certificates[name]);
            Active = name;
        }
    }

    public void Dispose()
    {
        try
        {
            Activate(null);
            foreach (var certificate in certificates.Values)
            {
                using var signer = certificate.GetRSAPrivateKey();
                if (signer is RSACng cng)
                    cng.Key.Delete();
                else if (signer is RSACryptoServiceProvider csp)
                {
                    csp.PersistKeyInCsp = false;
                    csp.Clear();
                }
                certificate.Dispose();
            }
        }
        finally
        {
            store.Dispose();
            if (chainCertificate is not null)
            {
                chainStore.Remove(chainCertificate);
                chainCertificate.Dispose();
            }
            chainStore.Dispose();
        }
    }
}
