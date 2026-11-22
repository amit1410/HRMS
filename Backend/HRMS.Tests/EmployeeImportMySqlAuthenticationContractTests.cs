using HRMS.Tests.TestSupport;
using MySql.Data.MySqlClient;

namespace HRMS.Tests;

public sealed class EmployeeImportMySqlAuthenticationContractTests
{
    [Fact]
    public void Tcp_loopback_descriptor_is_explicit_and_does_not_select_a_socket_or_wildcard_host()
    {
        var values = BuildValues();
        var configuration = EmployeeImportMySqlAcceptanceConfiguration.Read(values);
        var admin = new MySqlConnectionStringBuilder(configuration.ConnectionString!);
        var application = new MySqlConnectionStringBuilder(configuration.ApplicationConnectionString);

        Assert.Equal("127.0.0.1", admin.Server);
        Assert.Equal((uint)13307, admin.Port);
        Assert.Equal("127.0.0.1", application.Server);
        Assert.Equal((uint)13307, application.Port);
        Assert.DoesNotContain("%", configuration.ConnectionString!, StringComparison.Ordinal);
        Assert.DoesNotContain("%", configuration.ApplicationConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("unix socket", configuration.ConnectionString!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unix socket", configuration.ApplicationConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Authenticated_identity_is_checked_only_when_an_explicit_result_is_supplied()
    {
        var observed = new EmployeeImportMySqlTargetInfo("Amit", 3306, "8.0.46", "f1_admin@127.0.0.1");

        EmployeeImportMySqlTargetVerifier.VerifyCurrentUser(observed, "f1_admin@127.0.0.1");
        Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlTargetVerifier.VerifyCurrentUser(observed, "f1_admin@localhost"));
        Assert.Throws<ArgumentException>(() =>
            EmployeeImportMySqlTargetVerifier.VerifyCurrentUser(observed, ""));
    }

    [Fact]
    public void Reviewed_grants_are_exact_host_scoped_and_exclude_global_or_protected_access()
    {
        var path = Path.Combine(FindRepositoryRoot(), "employee-import-f1-adopt-20261115-f1a", "provisioning-review", "employee-import-f1-adopt-20261115-f1a-manual-dba-grants.sql");
        var sql = File.ReadAllText(path);

        Assert.Equal(3, Count(sql, "'hrms_f1_app'@'127.0.0.1'"));
        Assert.DoesNotContain("'hrms_f1_app'@'%'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ON `*`.*", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ON *.*", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hrms_web1", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hrms_catalog", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Failure_diagnostics_redact_both_exposed_passwords_and_connection_details()
    {
        const string admin = "admin-secret-must-not-appear";
        const string application = "application-secret-must-not-appear";
        var exception = new InvalidOperationException(
            $"MYSQL_1045 User=f1_admin Password={admin} ApplicationPassword={application} Server=127.0.0.1");

        var diagnostic = EmployeeImportMySqlFailureDiagnostics.Create(
            "authentication", exception, "identity_probe");
        var json = System.Text.Json.JsonSerializer.Serialize(diagnostic);

        Assert.DoesNotContain(admin, json, StringComparison.Ordinal);
        Assert.DoesNotContain(application, json, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_database_names_are_rejected_from_the_disposable_allowlist()
    {
        var values = BuildValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.TenantDatabase] = "hrms_catalog";
        values[EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] =
            $"{values[EmployeeImportMySqlAcceptanceEnvironment.CatalogDatabase]},hrms_catalog,{values[EmployeeImportMySqlAcceptanceEnvironment.MigrationDownDatabase]}";

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains("Protected", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static int Count(string value, string fragment) =>
        value.Split(fragment, StringSplitOptions.None).Length - 1;

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HRMS.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }

    private static Dictionary<string, string?> BuildValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "hrms-f1-auth-tests", Guid.NewGuid().ToString("N"));
        const string run = "run20261117auth";
        var catalog = $"hrms_ei1_{run}_catalog";
        var tenant = $"hrms_ei1_{run}_tenant";
        var migrationDown = $"hrms_ei1_{run}_migrationdown";
        return new(StringComparer.Ordinal)
        {
            [EmployeeImportMySqlAcceptanceEnvironment.Execute] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.Environment] = "isolated-employee-import-f1",
            [EmployeeImportMySqlAcceptanceEnvironment.RunId] = run,
            [EmployeeImportMySqlAcceptanceEnvironment.HostPort] = "13307",
            [EmployeeImportMySqlAcceptanceEnvironment.ServerPort] = "3306",
            [EmployeeImportMySqlAcceptanceEnvironment.ServerIdentity] = "hrmsf1mysqlrun20261117auth",
            [EmployeeImportMySqlAcceptanceEnvironment.Connection] = "Server=127.0.0.1;Port=13307;Database=mysql;User ID=f1_admin;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApplicationConnection] = "Server=127.0.0.1;Port=13307;Database=mysql;User ID=hrms_f1_app;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true",
            [EmployeeImportMySqlAcceptanceEnvironment.CatalogDatabase] = catalog,
            [EmployeeImportMySqlAcceptanceEnvironment.TenantDatabase] = tenant,
            [EmployeeImportMySqlAcceptanceEnvironment.MigrationDownDatabase] = migrationDown,
            [EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] = $"{catalog},{tenant},{migrationDown}",
            [EmployeeImportMySqlAcceptanceEnvironment.ManifestPath] = Path.Combine(root, "owner.json"),
            [EmployeeImportMySqlAcceptanceEnvironment.ResultPath] = Path.Combine(root, "result.json"),
            [EmployeeImportMySqlAcceptanceEnvironment.StorageConfiguration] = Path.Combine(root, "storage.json"),
            [EmployeeImportMySqlAcceptanceEnvironment.MinioPort] = "19000",
            [EmployeeImportMySqlAcceptanceEnvironment.ComposeProject] = $"hrms-f1-{run}",
            [EmployeeImportMySqlAcceptanceEnvironment.ComposeFile] = Path.Combine(root, "docker-compose.f1.yml"),
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveConnection] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveCreate] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveMigration] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveWorker] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveDelete] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApproveMinioRestart] = "true"
        };
    }
}
