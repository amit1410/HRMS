using HRMS.Tests.TestSupport;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Tests;

[Collection("Provider acceptance environment")]
public sealed class EmployeeImportMySqlAcceptanceGateTests
{
    [Fact]
    public void Target_verification_rejects_wrong_identity_or_port_without_relaxing_checks()
    {
        var observed = new EmployeeImportMySqlTargetInfo("Amit", 3306, "8.0.46", "root@localhost");
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlTargetVerifier.Verify(observed, "OtherHost", 3306));
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlTargetVerifier.Verify(observed, "Amit", 3307));
        EmployeeImportMySqlTargetVerifier.Verify(observed, "Amit", 3306);
    }

    [Fact]
    public async Task Local_target_probe_matches_explicitly_supplied_loopback_expectations()
    {
        var connection = Environment.GetEnvironmentVariable("HRMS_F1_TARGET_DIAGNOSTIC_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection)) return;
        var target = await EmployeeImportMySqlTargetVerifier.ReadAsync(connection, CancellationToken.None);
        Assert.Equal("Amit", target.Hostname);
        Assert.Equal(3306, target.Port);
        Assert.StartsWith("8.0.46", target.Version, StringComparison.Ordinal);
        Assert.Contains("root@localhost", target.CurrentUser, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_target_probe_matches_the_acceptance_adapter_normalization()
    {
        var connection = Environment.GetEnvironmentVariable("HRMS_F1_TARGET_DIAGNOSTIC_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection)) return;
        var normalized = new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(connection)
        {
            Database = "mysql",
            Pooling = false
        }.ConnectionString;
        var target = await EmployeeImportMySqlTargetVerifier.ReadAsync(normalized, CancellationToken.None);
        Assert.Equal("Amit", target.Hostname);
        Assert.Equal(3306, target.Port);
    }

    [Fact]
    public async Task Synthetic_master_resolution_provisions_only_tenant_local_active_records()
    {
        using var database = new SqliteInMemoryDatabase();
        var tenantId = Guid.NewGuid();
        var tenant = new Tenant
        {
            Id = tenantId,
            TenantCode = $"F1T{tenantId:N}"[..12],
            TenantName = "Employee import F1 synthetic tenant",
            Host = $"{tenantId:N}.f1.invalid",
            ShardKey = tenantId.ToString("N"),
            DatabaseProvider = DatabaseProviderType.MySql,
            Status = TenantStatus.Active
        };

        using (var seeded = database.CreateContext(new TestTenantContext()))
        {
            await DatabaseSeeder.SeedShardAsync(seeded, new IdentityPasswordHasher(), tenant, CancellationToken.None);
            Assert.Empty(await seeded.Departments.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ToListAsync());
            Assert.Empty(await seeded.Designations.IgnoreQueryFilters().Where(x => x.TenantId == tenantId).ToListAsync());
        }

        using var context = database.CreateContext(new TestTenantContext(tenantId));
        var department = await EmployeeImportAcceptanceMasterData.ResolveDepartmentAsync(context, tenantId, CancellationToken.None);
        var designation = await EmployeeImportAcceptanceMasterData.ResolveDesignationAsync(context, tenantId, CancellationToken.None);

        Assert.StartsWith("F1SYN-DEPT-", department, StringComparison.Ordinal);
        Assert.StartsWith("F1SYN-DES-", designation, StringComparison.Ordinal);
        Assert.Single(await context.Departments.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive && x.Code == department).ToListAsync());
        Assert.Single(await context.Designations.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive && x.Code == designation).ToListAsync());
        Assert.Empty(await context.Departments.IgnoreQueryFilters().Where(x => x.TenantId != tenantId).ToListAsync());
        Assert.Empty(await context.Designations.IgnoreQueryFilters().Where(x => x.TenantId != tenantId).ToListAsync());
    }

    [Fact]
    public void Disabled_harness_fails_closed_before_parsing_connection_or_touching_resources()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.Execute] = "false";
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] = "not a connection string";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains("disabled", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Adopt_mode_requires_explicit_approval_and_is_accepted_after_preflight_approval()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.DatabaseMode] = "AdoptExistingEmpty";
        Assert.Contains("separate explicit approval", Assert.Throws<InvalidOperationException>(
            () => EmployeeImportMySqlAcceptanceConfiguration.Read(values)).Message);
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveAdoption] = "true";
        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(values);
        Assert.Equal(EmployeeImportDatabaseMode.AdoptExistingEmpty, accepted.DatabaseMode);
    }

    [Fact]
    public void Omitted_database_mode_preserves_CreateNew_default()
    {
        Assert.Equal(EmployeeImportDatabaseMode.CreateNew,
            EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValues()).DatabaseMode);
    }

    [Fact]
    public async Task Runner_never_reaches_connection_boundary_when_gate_rejects_configuration()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveConnection] = "false";
        var connectionAttempts = 0;
        var runner = new EmployeeImportMySqlAcceptanceRunner(() => connectionAttempts++);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(values));
        Assert.Equal(0, connectionAttempts);
        Assert.False(File.Exists(values[EmployeeImportMySqlAcceptanceEnvironment.ManifestPath]));
    }

    [Fact]
    public void Dedicated_configuration_does_not_read_legacy_or_existing_tenant_connection_settings()
    {
        var snapshot = EmployeeImportMySqlAcceptanceEnvironment.Snapshot();
        Assert.DoesNotContain("HRMS_PHASE1E_MYSQL_CONNECTION", snapshot.Keys);
        Assert.DoesNotContain("ConnectionStrings:Catalog", snapshot.Keys);
        Assert.DoesNotContain("Sharding:MySqlConnectionStringTemplate", snapshot.Keys);
    }

    [Fact]
    public void CI_required_mode_fails_closed_instead_of_allowing_provider_acceptance_to_skip()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.CiRequired), "true", StringComparison.OrdinalIgnoreCase))
            return;

        _ = EmployeeImportMySqlAcceptanceConfiguration.Read(EmployeeImportMySqlAcceptanceEnvironment.Snapshot());
    }

    [Fact]
    public void Failure_diagnostics_are_structured_and_do_not_copy_exception_messages()
    {
        const string secret = "Password=synthetic-secret-must-not-appear";
        var diagnostic = EmployeeImportMySqlFailureDiagnostics.Create(
            "catalog migration", new InvalidOperationException(secret), "catalog_migration_sql");
        var json = System.Text.Json.JsonSerializer.Serialize(diagnostic);

        Assert.Equal(EmployeeImportMySqlFailureDiagnostics.ProviderAcceptanceTestName, diagnostic.TestName);
        Assert.Equal("catalog migration", diagnostic.Stage);
        Assert.Equal("Migration", diagnostic.Category);
        Assert.Equal("INVALID_OPERATION", diagnostic.ErrorCode);
        Assert.Equal("catalog_migration_sql", diagnostic.FailingCheckpoint);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synthetic-secret", json, StringComparison.Ordinal);
        Assert.Contains("private test log", diagnostic.Remediation, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("synthetic_tenant_creation")]
    [InlineData("catalog_tenant_insert")]
    [InlineData("shard_seeding")]
    [InlineData("seeded_user_resolution")]
    [InlineData("employee_code_configuration")]
    [InlineData("workbook_template_loading")]
    [InlineData("designation_resolution")]
    [InlineData("department_resolution")]
    [InlineData("synthetic_rows_generation")]
    [InlineData("template_creation")]
    [InlineData("workbook_serialization")]
    [InlineData("employee_count_before_prepare")]
    [InlineData("workbook_validation")]
    [InlineData("import_prepare_persistence")]
    [InlineData("prepare_no_employee_side_effects")]
    [InlineData("http_confirmation")]
    [InlineData("queued_state_verification")]
    [InlineData("worker_startup")]
    [InlineData("row2_commit")]
    [InlineData("row3_pause")]
    [InlineData("host_shutdown")]
    [InlineData("cancellation")]
    [InlineData("lease_retention")]
    [InlineData("recovery_claim")]
    [InlineData("final_completion")]
    public async Task Every_acceptance_checkpoint_preserves_a_nonempty_failure_identifier(string checkpoint)
    {
        var resultPath = Path.Combine(Path.GetTempPath(), $"hrms-f1-checkpoint-{Guid.NewGuid():N}.json");
        try
        {
            var tracker = new EmployeeImportMySqlAcceptanceRunner.AcceptanceCheckpointTracker(resultPath, "run-test", []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tracker.RunAsync(checkpoint,
                () => throw new InvalidOperationException("secret employee detail")));

            Assert.Equal(checkpoint, tracker.ActiveCheckpoint);
            Assert.False(string.IsNullOrWhiteSpace(tracker.ActiveCheckpoint));
        }
        finally
        {
            if (File.Exists(resultPath)) File.Delete(resultPath);
        }
    }

    [Fact]
    public void Preparation_diagnostics_keep_status_code_fields_and_counts_without_values()
    {
        var result = Result<EmployeeBulkUploadValidationResult>.Failure(
            ResultStatus.ValidationFailed,
            "Workbook rejected.",
            [new ValidationError("PAN *", "masked"), new ValidationError("raw-secret-field", "masked")]);

        var diagnostic = EmployeeImportPreparationDiagnostics.FromValidation(result);

        Assert.Equal("ValidationFailed", diagnostic.ResultStatus);
        Assert.Equal("WorkbookValidation", diagnostic.Category);
        Assert.Equal("WORKBOOK_VALIDATION_VALIDATIONFAILED", diagnostic.StableCode);
        Assert.Equal(["PAN *"], diagnostic.ValidationFields);
        Assert.Null(diagnostic.ExpectedRows);
        Assert.Null(diagnostic.ActualRows);
        Assert.DoesNotContain("masked", System.Text.Json.JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
        Assert.DoesNotContain("raw-secret-field", System.Text.Json.JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
    }

    [Fact]
    public void Preparation_diagnostics_are_serialized_in_result_and_remain_sanitized()
    {
        var result = new EmployeeImportMySqlRunResult(
            "run-test", "FAILED_RETAINED_FOR_REVIEW", [], "retained",
            new EmployeeImportMySqlFailureDiagnostic(
                "test", "employee-import worker execution", "EmployeeImportExecution", "INVALID_OPERATION",
                "inspect private log", "import_prepare_persistence",
                new EmployeeImportPreparationDiagnostic("Conflict", "PreparationPersistenceConflict", "PREPARE_CONFLICT",
                    ["Department Code *"], 3, 0)));

        var json = System.Text.Json.JsonSerializer.Serialize(result);

        Assert.Contains("import_prepare_persistence", json, StringComparison.Ordinal);
        Assert.Contains("PreparationPersistenceConflict", json, StringComparison.Ordinal);
        Assert.Contains("Department Code *", json, StringComparison.Ordinal);
        Assert.Contains("ExpectedRows", json, StringComparison.Ordinal);
        Assert.Contains("ActualRows", json, StringComparison.Ordinal);
        Assert.DoesNotContain("raw employee value", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Login_path_mode_requires_an_exclusive_administrator_source()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=f1_admin;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApplicationConnection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=hrms_f1_app;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.LoginPath] = "hrms_f1_admin";
        values[EmployeeImportMySqlAcceptanceEnvironment.ConfigEditor] = "mysql_config_editor.exe";

        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(values);

        Assert.Equal("hrms_f1_admin", accepted.AdminLoginPath);
        Assert.DoesNotContain("Password", accepted.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("mysql_config_editor.exe", accepted.MySqlConfigEditorPath);
    }

    [Fact]
    public void Login_path_mode_rejects_persistent_password_fallback()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.LoginPath] = "hrms_f1_admin";

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));

        Assert.Contains("password-free", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Login_path_mode_rejects_a_root_login_path_with_an_f1_admin_provider_descriptor()
    {
        var values = ValidValuesWithLoginPath();
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=root;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));

        Assert.Contains("must both use f1_admin", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Login_path_output_requires_complete_approved_loopback_credentials()
    {
        var missing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user"] = "root", ["host"] = "127.0.0.1", ["port"] = "3306"
        };
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlCredentialAdapter.BuildConnectionString(missing, 3306));

        var wrongHost = new Dictionary<string, string>(missing) { ["password"] = "secret", ["host"] = "localhost" };
        Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlCredentialAdapter.BuildConnectionString(wrongHost, 3306));
    }

    [Fact]
    public void Masked_login_path_output_is_rejected_before_provider_connection_creation()
    {
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlCredentialAdapter.ParseOutput(
            "[hrms_f1_admin]\nuser = \"root\"\npassword = *****\nhost = \"127.0.0.1\"\nport = 3306\n"));

        Assert.Contains("masked", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Login_path_handoff_transfers_both_credentials_without_prompting_and_clears_them()
    {
        const string adminSecret = "admin-handoff-secret";
        const string applicationSecret = "application-handoff-secret";
        var oldAdmin = Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff);
        var oldApplication = Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff);
        try
        {
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff, adminSecret);
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff, applicationSecret);
            using (EmployeeImportMySqlCredentialAdapter.BeginPromptSession(EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValuesWithLoginPath())))
            {
                var admin = EmployeeImportMySqlCredentialAdapter.Connection(EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValuesWithLoginPath()), "mysql");
                var application = EmployeeImportMySqlCredentialAdapter.ApplicationConnection(EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValuesWithLoginPath()), "mysql");
                Assert.Equal(adminSecret, new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(admin).Password);
                Assert.Equal(applicationSecret, new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(application).Password);
            }

            Assert.Null(Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff));
            Assert.Null(Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff, oldAdmin);
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff, oldApplication);
        }
    }

    [Fact]
    public void Missing_handoff_in_redirected_input_fails_without_a_prompt()
    {
        var oldAdmin = Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff);
        var oldApplication = Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff);
        try
        {
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff, null);
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff, null);
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var _ = EmployeeImportMySqlCredentialAdapter.BeginPromptSession(
                    EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValuesWithLoginPath()));
            });
            if (Console.IsInputRedirected)
                Assert.Contains("redirected input is refused", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.AdminPasswordHandoff, oldAdmin);
            Environment.SetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.ApplicationPasswordHandoff, oldApplication);
        }
    }

    [Fact]
    public void Handoff_secret_never_appears_in_sanitized_failure_diagnostics()
    {
        const string secret = "handoff-secret-must-not-appear";
        var diagnostic = EmployeeImportMySqlFailureDiagnostics.Create(
            "provider connection", new InvalidOperationException($"Password={secret}"), "connection_open");
        var json = System.Text.Json.JsonSerializer.Serialize(diagnostic);
        Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Administrator_connection_rejects_restricted_application_account()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=hrms_f1_app;Password=test;Pooling=false";

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));

        Assert.Contains("administrator", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(EmployeeImportMySqlAcceptanceEnvironment.ApproveConnection)]
    [InlineData(EmployeeImportMySqlAcceptanceEnvironment.ApproveCreate)]
    [InlineData(EmployeeImportMySqlAcceptanceEnvironment.ApproveMigration)]
    [InlineData(EmployeeImportMySqlAcceptanceEnvironment.ApproveWorker)]
    public void Every_mutating_or_connecting_action_requires_its_own_approval(string approvalName)
    {
        var values = ValidValues();
        values[approvalName] = "false";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains(approvalName, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_configuration_does_not_require_delete_approval_when_run_does_not_delete_resources()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveDelete] = "false";
        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(values);
        Assert.Equal(EmployeeImportDatabaseMode.CreateNew, accepted.DatabaseMode);
    }

    [Fact]
    public void S3_storage_requires_its_own_restart_approval()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveMinioRestart] = "false";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains(EmployeeImportMySqlAcceptanceEnvironment.ApproveMinioRestart, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Filesystem_existing_loopback_mode_requires_explicit_opt_ins_and_preserves_run_root()
    {
        var values = ValidValues();
        var root = Path.Combine(Path.GetTempPath(), "hrms-employee-import-f1", "run202610280", "workbooks");
        values[EmployeeImportMySqlAcceptanceEnvironment.MySqlMode] = "ExistingLoopback";
        values[EmployeeImportMySqlAcceptanceEnvironment.ServerIdentity] = "local-mysql-host";
        values[EmployeeImportMySqlAcceptanceEnvironment.HostPort] = "3306";
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] = "Server=127.0.0.1;Port=3306;Database=mysql;User ID=f1_admin;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApplicationConnection] = "Server=127.0.0.1;Port=3306;Database=mysql;User ID=hrms_f1_app;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.StorageMode] = "FileSystem";
        values[EmployeeImportMySqlAcceptanceEnvironment.FileSystemRoot] = root;
        values.Remove(EmployeeImportMySqlAcceptanceEnvironment.MinioPort);
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveExistingLoopback] = "true";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveFileSystemStorage] = "true";

        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(values);

        Assert.Equal(EmployeeImportMySqlMode.ExistingLoopback, accepted.MySqlMode);
        Assert.Equal(EmployeeImportStorageMode.FileSystem, accepted.StorageMode);
        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(accepted.FileSystemRoot!));
    }

    [Fact]
    public void Filesystem_root_must_contain_the_exact_run_directory()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.StorageMode] = "FileSystem";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveFileSystemStorage] = "true";
        values[EmployeeImportMySqlAcceptanceEnvironment.FileSystemRoot] =
            Path.Combine(Path.GetTempPath(), "hrms-employee-import-f1", "workbooks");

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));

        Assert.Contains("run", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wrapper_generated_filesystem_root_passes_the_actual_acceptance_validator()
    {
        var values = ValidValues();
        var runId = values[EmployeeImportMySqlAcceptanceEnvironment.RunId]!;
        var runDirectory = Path.Combine(Path.GetTempPath(), $"employee-import-f1-{runId}");
        var storageRunDirectory = Path.Combine(runDirectory, runId);
        var storageRoot = Path.Combine(storageRunDirectory, "workbooks");
        values[EmployeeImportMySqlAcceptanceEnvironment.StorageMode] = "FileSystem";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveFileSystemStorage] = "true";
        values[EmployeeImportMySqlAcceptanceEnvironment.FileSystemRoot] = storageRoot;
        values.Remove(EmployeeImportMySqlAcceptanceEnvironment.MinioPort);

        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(values);

        Assert.Equal(Path.GetFullPath(storageRoot), Path.GetFullPath(accepted.FileSystemRoot!));
        Assert.Contains(runId, Path.GetFullPath(storageRoot).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("missing-run-id")]
    [InlineData("mysql-data")]
    [InlineData("protected-hrms-web1")]
    [InlineData("protected-hrms-catalog")]
    public void Filesystem_root_rejects_mismatched_run_and_protected_or_unsafe_paths(string kind)
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.StorageMode] = "FileSystem";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApproveFileSystemStorage] = "true";
        values.Remove(EmployeeImportMySqlAcceptanceEnvironment.MinioPort);
        var runId = values[EmployeeImportMySqlAcceptanceEnvironment.RunId]!;
        values[EmployeeImportMySqlAcceptanceEnvironment.FileSystemRoot] = kind switch
        {
            "missing-run-id" => Path.Combine(Path.GetTempPath(), "employee-import-f1", "workbooks"),
            "mysql-data" => Path.Combine("C:\\MySQL Server 8.0\\Data", runId, "workbooks"),
            "protected-hrms-web1" => Path.Combine(Path.GetTempPath(), "hrms_web1", runId, "workbooks"),
            "protected-hrms-catalog" => Path.Combine(Path.GetTempPath(), "hrms_catalog", runId, "workbooks"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            EmployeeImportMySqlAcceptanceConfiguration.Read(values));

        Assert.Contains("filesystem workbook root", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("hrms_catalog")]
    [InlineData("hrms_web1")]
    [InlineData("web1_archive")]
    [InlineData("mysql")]
    public void Protected_or_ambiguous_database_names_are_rejected(string forbidden)
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.CatalogDatabase] = forbidden;
        values[EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] =
            $"{forbidden},hrms_ei1_run_20261028_shard,hrms_ei1_run_20261028_down";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains("Protected", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mysql.example.invalid", "13307")]
    [InlineData("127.0.0.1", "3306")]
    public void Non_loopback_or_mismatched_mysql_endpoint_is_rejected(string host, string port)
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.HostPort] = "13307";
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] = $"Server={host};Port={port};Database=mysql;User ID=f1;Password=synthetic-test-only;Pooling=false";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.Contains("loopback", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wrong_default_database_and_unpooled_guard_are_rejected_without_connection()
    {
        var wrongDatabase = ValidValues();
        wrongDatabase[EmployeeImportMySqlAcceptanceEnvironment.Connection] = "Server=127.0.0.1;Port=13307;Database=hrms_catalog;User ID=f1;Password=test;Pooling=false";
        Assert.Contains("system database", Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(wrongDatabase)).Message);

        var pooled = ValidValues();
        pooled[EmployeeImportMySqlAcceptanceEnvironment.Connection] = "Server=127.0.0.1;Port=13307;Database=mysql;User ID=f1;Password=test;Pooling=true";
        Assert.Contains("pooling", Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(pooled)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Allowlist_must_match_exactly_three_unique_run_owned_database_names()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] =
            "hrms_ei1_run202610280_meta,hrms_ei1_run202610280_meta,hrms_ei1_run202610280_down";
        Assert.Contains("allowlist", Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values)).Message);
    }

    [Fact]
    public void Tenant_database_name_is_lowercase_and_safe_for_the_production_shard_router()
    {
        var accepted = EmployeeImportMySqlAcceptanceConfiguration.Read(ValidValues());
        Assert.Equal(accepted.TenantDatabase.ToLowerInvariant(), accepted.TenantDatabase);
        Assert.DoesNotContain(accepted.TenantDatabase, character => char.IsUpper(character));

        var uppercase = ValidValues();
        uppercase[EmployeeImportMySqlAcceptanceEnvironment.TenantDatabase] = accepted.TenantDatabase.ToUpperInvariant();
        uppercase[EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] =
            $"{accepted.CatalogDatabase},{accepted.TenantDatabase.ToUpperInvariant()},{accepted.MigrationDownDatabase}";
        Assert.Contains("run-specific prefix", Assert.Throws<InvalidOperationException>(
            () => EmployeeImportMySqlAcceptanceConfiguration.Read(uppercase)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Credentials_are_not_included_in_configuration_validation_errors()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] = "not valid; Password=do-not-leak";
        var error = Assert.Throws<InvalidOperationException>(() => EmployeeImportMySqlAcceptanceConfiguration.Read(values));
        Assert.DoesNotContain("do-not-leak", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleanup_manifest_requires_delete_approval_exact_names_and_matching_database_markers()
    {
        var values = ValidValues();
        var approved = EmployeeImportMySqlAcceptanceConfiguration.Read(values);
        var databases = new[] { approved.CatalogDatabase, approved.TenantDatabase, approved.MigrationDownDatabase }
            .Select(name => new EmployeeImportOwnedDatabase(name, "OwnedByHarness", true, true,
                $"HRMS-EMPLOYEE-IMPORT-F1|{approved.ServerIdentity}|{approved.RunId}|{name}")).ToArray();
        var manifest = new EmployeeImportMySqlOwnershipManifest(1, "OwnedByHarness", approved.RunId, approved.ServerIdentity,
            approved.HostPort, approved.ServerPort, databases, DateTimeOffset.UtcNow);
        var markers = databases.ToDictionary(x => x.Name, x => x.OwnershipMarker, StringComparer.Ordinal);

        Assert.Throws<InvalidOperationException>(() => manifest.ValidateCleanup(approved, false, markers));
        manifest.ValidateCleanup(approved, true, markers);
        markers[approved.TenantDatabase] = "foreign-owner";
        Assert.Throws<InvalidOperationException>(() => manifest.ValidateCleanup(approved, true, markers));

        var adopted = manifest with
        {
            OwnershipKind = "AdoptedExistingEmpty",
            Databases = databases.Select(x => x with { OwnershipKind = "AdoptedExistingEmpty" }).ToArray()
        };
        Assert.Throws<InvalidOperationException>(() => adopted.ValidateCleanup(approved, true,
            databases.ToDictionary(x => x.Name, x => x.OwnershipMarker, StringComparer.Ordinal)));
    }

    private static Dictionary<string, string?> ValidValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "hrms-employee-import-f1-guard-tests", Guid.NewGuid().ToString("N"));
        const string run = "run202610280";
        var catalog = $"hrms_ei1_{run}_meta";
        var tenant = $"hrms_ei1_{run}_shard";
        var down = $"hrms_ei1_{run}_down";
        return new(StringComparer.Ordinal)
        {
            [EmployeeImportMySqlAcceptanceEnvironment.Execute] = "true",
            [EmployeeImportMySqlAcceptanceEnvironment.Environment] = "isolated-employee-import-f1",
            [EmployeeImportMySqlAcceptanceEnvironment.RunId] = run,
            [EmployeeImportMySqlAcceptanceEnvironment.HostPort] = "13307",
            [EmployeeImportMySqlAcceptanceEnvironment.ServerPort] = "3306",
            [EmployeeImportMySqlAcceptanceEnvironment.ServerIdentity] = "hrmsf1mysqlrun202610280",
            [EmployeeImportMySqlAcceptanceEnvironment.Connection] = "Server=127.0.0.1;Port=13307;Database=mysql;User ID=f1;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true",
            [EmployeeImportMySqlAcceptanceEnvironment.ApplicationConnection] = "Server=127.0.0.1;Port=13307;Database=mysql;User ID=hrms_f1_app;Password=test-only;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true",
            [EmployeeImportMySqlAcceptanceEnvironment.CatalogDatabase] = catalog,
            [EmployeeImportMySqlAcceptanceEnvironment.TenantDatabase] = tenant,
            [EmployeeImportMySqlAcceptanceEnvironment.MigrationDownDatabase] = down,
            [EmployeeImportMySqlAcceptanceEnvironment.DatabaseAllowlist] = $"{catalog},{tenant},{down}",
            [EmployeeImportMySqlAcceptanceEnvironment.ManifestPath] = Path.Combine(root, "owner.json"),
            [EmployeeImportMySqlAcceptanceEnvironment.ResultPath] = Path.Combine(root, "result.json"),
            [EmployeeImportMySqlAcceptanceEnvironment.StorageConfiguration] = Path.Combine(root, "s3-test-secrets.json"),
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

    private static Dictionary<string, string?> ValidValuesWithLoginPath()
    {
        var values = ValidValues();
        values[EmployeeImportMySqlAcceptanceEnvironment.Connection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=f1_admin;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.ApplicationConnection] =
            "Server=127.0.0.1;Port=13307;Database=mysql;User ID=hrms_f1_app;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true";
        values[EmployeeImportMySqlAcceptanceEnvironment.LoginPath] = "hrms_f1_admin";
        values[EmployeeImportMySqlAcceptanceEnvironment.ConfigEditor] = "mysql_config_editor.exe";
        return values;
    }
}

/// <summary>Provider acceptance entry points are skipped unless every explicit F1 gate is present.</summary>
public sealed class EmployeeImportMySqlProviderAcceptanceEntryPoint
{
    [EmployeeImportMySqlProviderFact]
    [Trait("Category", "EmployeeImportMySqlAcceptance")]
    public Task MySql_schema_and_minio_provider_acceptance() => new EmployeeImportMySqlAcceptanceRunner().RunAsync();

    [EmployeeImportMySqlProviderFact(allowExistingManifest: true)]
    [Trait("Category", "EmployeeImportMySqlAcceptance")]
    public Task MySql_cleanup_current_owned_resources() => new EmployeeImportMySqlAcceptanceRunner().CleanupAsync();
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class EmployeeImportMySqlProviderFactAttribute : FactAttribute
{
    public EmployeeImportMySqlProviderFactAttribute(bool allowExistingManifest = false)
    {
        try { _ = EmployeeImportMySqlAcceptanceConfiguration.Read(EmployeeImportMySqlAcceptanceEnvironment.Snapshot(), allowExistingManifest); }
        catch (Exception) when (!string.Equals(
            Environment.GetEnvironmentVariable(EmployeeImportMySqlAcceptanceEnvironment.CiRequired),
            "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Employee-import MySQL/MinIO acceptance is safely skipped until its isolated configuration and all explicit approvals are present.";
        }
    }
}
