using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Storage;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Application.EmployeeCodes;
using HRMS.Application.Services;
using HRMS.Application.Validators.Employees;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Infrastructure.Security;
using HRMS.Infrastructure.BulkImport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySql.Data.MySqlClient;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ClosedXML.Excel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Json;

namespace HRMS.Tests.TestSupport;

/// <summary>
/// Executable provider harness. Configuration is fully gated before this class opens a connection.
/// Provisioned databases are never automatically deleted on failure; cleanup is a separate approved action.
/// </summary>
public sealed class EmployeeImportMySqlAcceptanceRunner
{
    private readonly Action? beforeFirstConnection;

    public EmployeeImportMySqlAcceptanceRunner(Action? beforeFirstConnection = null) => this.beforeFirstConnection = beforeFirstConnection;

    public async Task<EmployeeImportMySqlRunResult> RunAsync(
        IReadOnlyDictionary<string, string?>? values = null,
        CancellationToken cancellationToken = default)
    {
        var configuration = EmployeeImportMySqlAcceptanceConfiguration.Read(
            values ?? EmployeeImportMySqlAcceptanceEnvironment.Snapshot());
        ValidateComposeConfiguration(configuration);
        ValidateStorageConfiguration(configuration);
        using var credentialScope = EmployeeImportMySqlCredentialAdapter.BeginPromptSession(configuration);
        var completed = new List<string>();
        var checkpoints = new AcceptanceCheckpointTracker(configuration.ResultPath, configuration.RunId, completed);
        var preparationDiagnostics = new EmployeeImportPreparationDiagnosticsState();
        (int ProcessedRows, int SuccessfulRows)? largeImport = null;
        var manifest = NewManifest(configuration);
        await EmployeeImportMySqlOwnershipManifest.WriteNewAsync(manifest, configuration.ManifestPath, cancellationToken);
        var stage = "provider target verification";
        try
        {
            // This is the first provider operation; the gate above has already validated every approval and target.
            beforeFirstConnection?.Invoke();
            await checkpoints.RunAsync("target_verified", () => VerifyTargetAsync(configuration, cancellationToken));
            if (configuration.DatabaseMode == EmployeeImportDatabaseMode.AdoptExistingEmpty)
            {
                stage = "run-scoped pre-provisioned database verification";
                foreach (var database in manifest.Databases)
                {
                    if (!await DatabaseExistsAsync(configuration, database.Name, cancellationToken))
                        throw new InvalidOperationException($"Pre-provisioned database '{database.Name}' does not exist.");
                    if (!await IsDatabaseEmptyAsync(configuration, database.Name, cancellationToken))
                        throw new InvalidOperationException($"Pre-provisioned database '{database.Name}' is not empty.");
                }
            }
            else
            {
                stage = "run-scoped database absence verification";
                foreach (var database in manifest.Databases)
                    if (await DatabaseExistsAsync(configuration, database.Name, cancellationToken))
                        throw new InvalidOperationException("Refusing to use an existing database in the disposable allowlist.");

                stage = "run-scoped database creation";
                foreach (var database in manifest.Databases)
                {
                    await CreateOwnedDatabaseAsync(configuration, database.Name, database.OwnershipMarker, cancellationToken);
                    manifest = Update(manifest, database.Name, created: true);
                    await EmployeeImportMySqlOwnershipManifest.WriteNewOrReplaceAsync(manifest, configuration.ManifestPath, cancellationToken);
                }
            }

            stage = "catalog migration";
            await MigrateAsync(configuration, configuration.CatalogDatabase, catalog: true, cancellationToken);
            stage = "tenant migration";
            await MigrateAsync(configuration, configuration.TenantDatabase, catalog: false, cancellationToken);
            stage = "migration-down schema migration";
            await MigrateAsync(configuration, configuration.MigrationDownDatabase, catalog: false, cancellationToken);
            manifest = manifest with { Databases = manifest.Databases.Select(x => x with { MigrationSucceeded = true }).ToArray() };
            await EmployeeImportMySqlOwnershipManifest.WriteNewOrReplaceAsync(manifest, configuration.ManifestPath, cancellationToken);
            completed.Add("Catalog and tenant MySQL migrations applied");

            stage = "employee-import schema verification";
            await VerifyImportSchemaAsync(configuration, cancellationToken);
            completed.Add("Employee import operation/row tables and tenant keys verified on MySQL");
            stage = "encrypted workbook storage verification";
            await VerifyMinioWorkbookStoreAsync(configuration, cancellationToken);
            completed.Add("S3-compatible encrypted workbook persistence, integrity, privacy, duplicate and key-rotation checks");
            stage = "employee-import worker execution";
            largeImport = await VerifyMySqlOnboardingExecutionAsync(configuration, checkpoints, preparationDiagnostics, cancellationToken);
            completed.Add("Durable prepare, confirm/queue, worker execution, generated code, audit association, and committed row outcomes");
            stage = "migration-down rollback";
            await MigrateDownAsync(configuration, cancellationToken);
            completed.Add("Migration-down database rolled back in isolation");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var failingCheckpoint = checkpoints.ActiveCheckpoint ?? CheckpointForStage(stage, checkpoints.LastCompletedCheckpoint);
            var failure = EmployeeImportMySqlFailureDiagnostics.Create(stage, exception, failingCheckpoint) with
            {
                Preparation = preparationDiagnostics.Value
            };
            await WriteResultAsync(configuration.ResultPath, new(configuration.RunId, "FAILED_RETAINED_FOR_REVIEW", completed,
                "Provider acceptance failed; owned databases were retained for inspection.", failure,
                LastCompletedCheckpoint: checkpoints.LastCompletedCheckpoint,
                FailingCheckpoint: failingCheckpoint), CancellationToken.None);
            throw new InvalidOperationException("Employee-import MySQL acceptance failed. The run-owned databases were retained; inspect the private manifest and results before any cleanup.");
        }

        var result = new EmployeeImportMySqlRunResult(configuration.RunId, "SCHEMA_PROVIDER_CHECKS_PASSED", completed,
            "Employee import execution and MinIO end-to-end scenarios completed successfully.",
            Failure: null, ProcessedRows: largeImport!.Value.ProcessedRows, SuccessfulRows: largeImport.Value.SuccessfulRows,
            LastCompletedCheckpoint: checkpoints.LastCompletedCheckpoint, FailingCheckpoint: null);
        await WriteResultAsync(configuration.ResultPath, result, cancellationToken);
        return result;
    }

    private static string CheckpointForStage(string stage, string? lastCompleted) => stage switch
    {
        "employee-import worker execution" => "worker_execution",
        "encrypted workbook storage verification" => "workbook_storage_verification",
        "employee-import schema verification" => "schema_verification",
        "migration-down rollback" => "migration_down_rollback",
        _ => lastCompleted ?? "acceptance_setup"
    };

    public async Task CleanupAsync(IReadOnlyDictionary<string, string?>? values = null, CancellationToken cancellationToken = default)
    {
        var configuration = EmployeeImportMySqlAcceptanceConfiguration.Read(values ?? EmployeeImportMySqlAcceptanceEnvironment.Snapshot(), allowExistingManifest: true);
        using var credentialScope = EmployeeImportMySqlCredentialAdapter.BeginPromptSession(configuration);
        beforeFirstConnection?.Invoke();
        var manifestText = await File.ReadAllTextAsync(configuration.ManifestPath, cancellationToken);
        var manifest = System.Text.Json.JsonSerializer.Deserialize<EmployeeImportMySqlOwnershipManifest>(manifestText,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The disposable ownership manifest is malformed.");
        if (manifest.OwnershipKind == "AdoptedExistingEmpty" || configuration.DatabaseMode == EmployeeImportDatabaseMode.AdoptExistingEmpty)
            throw new InvalidOperationException("Cleanup is refused for AdoptedExistingEmpty databases; they were provisioned outside the acceptance harness.");
        await VerifyTargetAsync(configuration, cancellationToken);
        var observed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var db in manifest.Databases)
            observed[db.Name] = await ReadOwnershipMarkerAsync(configuration, db.Name, cancellationToken);
        manifest.ValidateCleanup(configuration, IsApproved(values ?? EmployeeImportMySqlAcceptanceEnvironment.Snapshot(), EmployeeImportMySqlAcceptanceEnvironment.ApproveDelete), observed);
        foreach (var db in manifest.Databases)
        {
            await DropDatabaseAsync(configuration, db.Name, cancellationToken);
            if (await DatabaseExistsAsync(configuration, db.Name, cancellationToken))
                throw new InvalidOperationException("Disposable database absence could not be verified after cleanup.");
        }
    }

    private static EmployeeImportMySqlOwnershipManifest NewManifest(EmployeeImportMySqlAcceptanceConfiguration c)
    {
        var names = new[] { c.CatalogDatabase, c.TenantDatabase, c.MigrationDownDatabase };
        return new(1, c.DatabaseMode == EmployeeImportDatabaseMode.AdoptExistingEmpty ? "AdoptedExistingEmpty" : "OwnedByHarness",
            c.RunId, c.ServerIdentity, c.HostPort, c.ServerPort,
            names.Select(name => new EmployeeImportOwnedDatabase(name,
                c.DatabaseMode == EmployeeImportDatabaseMode.AdoptExistingEmpty ? "AdoptedExistingEmpty" : "OwnedByHarness",
                false, false,
                $"HRMS-EMPLOYEE-IMPORT-F1|{c.ServerIdentity}|{c.RunId}|{name}")).ToArray(), DateTimeOffset.UtcNow);
    }

    private static EmployeeImportMySqlOwnershipManifest Update(EmployeeImportMySqlOwnershipManifest manifest, string name, bool created) =>
        manifest with { Databases = manifest.Databases.Select(x => x.Name == name ? x with { Created = created } : x).ToArray() };

    private static async Task VerifyTargetAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        var target = await EmployeeImportMySqlTargetVerifier.ReadAsync(
            EmployeeImportMySqlCredentialAdapter.Connection(c, "mysql"), ct);
        EmployeeImportMySqlTargetVerifier.Verify(target, c.ServerIdentity, c.ServerPort);
    }

    private static void ValidateStorageConfiguration(EmployeeImportMySqlAcceptanceConfiguration c)
    {
        if (!File.Exists(c.StorageConfigurationPath))
            throw new InvalidOperationException("The private test-only S3/encryption configuration file is missing.");
        var config = new ConfigurationBuilder().AddJsonFile(c.StorageConfigurationPath, optional: false, reloadOnChange: false).Build();
        var options = EmployeeImportStorageOptions.LoadAndValidate(config, new AcceptanceHostEnvironment());
        if (c.StorageMode == EmployeeImportStorageMode.FileSystem)
        {
            if (options.Provider != EmployeeImportStorageProvider.FileSystem || string.IsNullOrWhiteSpace(options.RootPath))
                throw new InvalidOperationException("Filesystem acceptance requires EmployeeImportStorage:Provider=FileSystem.");
            var expectedRoot = c.FileSystemRoot;
            if (string.IsNullOrWhiteSpace(expectedRoot) || !string.Equals(Path.GetFullPath(options.RootPath), Path.GetFullPath(expectedRoot), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Filesystem acceptance root must exactly match the approved run-scoped root.");
            return;
        }
        if (options.Provider != EmployeeImportStorageProvider.S3 || options.Endpoint is null ||
            !string.Equals(options.Endpoint.Host, "127.0.0.1", StringComparison.Ordinal) || options.Endpoint.Port != c.MinioPort ||
            options.UseTls || !options.AllowInsecureDevelopmentEndpoint ||
            options.CredentialMode != EmployeeImportStorageCredentialMode.Static ||
            !string.Equals(options.Bucket, $"hrms-employee-import-{c.RunId.ToLowerInvariant()}", StringComparison.Ordinal))
            throw new InvalidOperationException("Employee-import provider acceptance requires the configured private loopback MinIO endpoint in Development mode.");
        if (config.GetSection("EmployeeImportStorage:Encryption:Keys").GetChildren().Count() < 2)
            throw new InvalidOperationException("MinIO key-rotation acceptance requires at least two externally supplied test encryption keys.");
    }

    private static void ValidateComposeConfiguration(EmployeeImportMySqlAcceptanceConfiguration c)
    {
        if (c.MySqlMode == EmployeeImportMySqlMode.ExistingLoopback) return;
        if (!File.Exists(c.ComposeFile) || !string.Equals(Path.GetFileName(c.ComposeFile), "docker-compose.f1.yml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The configured F1 Compose file is missing or is not the dedicated employee-import stack file.");
    }

    private static async Task<bool> DatabaseExistsAsync(EmployeeImportMySqlAcceptanceConfiguration c, string name, CancellationToken ct)
    {
        await using var connection = await OpenInspectionAsync(c, ct);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = @db";
        command.Parameters.AddWithValue("@db", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<bool> IsDatabaseEmptyAsync(EmployeeImportMySqlAcceptanceConfiguration c, string name, CancellationToken ct)
    {
        await using var connection = await OpenInspectionAsync(c, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = @db";
        command.Parameters.AddWithValue("@db", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 0;
    }

    private static async Task CreateOwnedDatabaseAsync(EmployeeImportMySqlAcceptanceConfiguration c, string name, string marker, CancellationToken ct)
    {
        ValidateIdentifier(name);
        await using var server = await OpenAdminAsync(c, ct);
        await using (var create = server.CreateCommand()) { create.CommandText = $"CREATE DATABASE `{name}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci"; await create.ExecuteNonQueryAsync(ct); }
        await using var database = await OpenDatabaseAsync(c, name, ct);
        await using var ownership = database.CreateCommand();
        ownership.CommandText = "CREATE TABLE `__HRMS_EmployeeImportF1_Ownership` (Id INT NOT NULL PRIMARY KEY, RunId VARCHAR(48) NOT NULL, ServerIdentity VARCHAR(255) NOT NULL, DatabaseName VARCHAR(64) NOT NULL, Marker VARCHAR(512) NOT NULL); INSERT INTO `__HRMS_EmployeeImportF1_Ownership` VALUES (1,@run,@server,@database,@marker)";
        ownership.Parameters.AddWithValue("@run", c.RunId); ownership.Parameters.AddWithValue("@server", c.ServerIdentity);
        ownership.Parameters.AddWithValue("@database", name); ownership.Parameters.AddWithValue("@marker", marker);
        await ownership.ExecuteNonQueryAsync(ct);
    }

    private static async Task MigrateAsync(EmployeeImportMySqlAcceptanceConfiguration c, string name, bool catalog, CancellationToken ct)
    {
        if (catalog)
        {
            await using var context = CreateCatalogContext(c, name);
            await context.Database.MigrateAsync(ct);
        }
        else
        {
            await using var context = CreateTenantContext(c, name);
            await context.Database.MigrateAsync(ct);
        }
    }

    private static async Task VerifyImportSchemaAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        await using var context = CreateTenantContext(c, c.TenantDatabase);
        if (!await context.Database.CanConnectAsync(ct)) throw new InvalidOperationException("Disposable tenant database is unavailable after migration.");
        var operation = context.Model.FindEntityType(typeof(HRMS.Domain.Entities.EmployeeImportOperation))
            ?? throw new InvalidOperationException("Employee import operation mapping is missing.");
        var row = context.Model.FindEntityType(typeof(HRMS.Domain.Entities.EmployeeImportRow))
            ?? throw new InvalidOperationException("Employee import row mapping is missing.");
        if (operation.GetIndexes().All(x => !x.IsUnique || !x.Properties.Any(p => p.Name == nameof(HRMS.Domain.Entities.EmployeeImportOperation.WorkbookSha256))) ||
            row.GetIndexes().All(x => !x.IsUnique || !x.Properties.Any(p => p.Name == nameof(HRMS.Domain.Entities.EmployeeImportRow.ExcelRowNumber))))
            throw new InvalidOperationException("Employee import uniqueness mappings are incomplete.");
        await context.Database.ExecuteSqlRawAsync("SELECT 1 FROM EmployeeImportOperations LIMIT 0", ct);
        await context.Database.ExecuteSqlRawAsync("SELECT 1 FROM EmployeeImportRows LIMIT 0", ct);
    }

    private static async Task<(int ProcessedRows, int SuccessfulRows)> VerifyMySqlOnboardingExecutionAsync(EmployeeImportMySqlAcceptanceConfiguration c, AcceptanceCheckpointTracker checkpoints, EmployeeImportPreparationDiagnosticsState preparationDiagnostics, CancellationToken ct)
    {
        await checkpoints.BeginAsync("synthetic_tenant_creation");
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var canonicalTenantCode = EmployeeImportF1TenantIdentity.TenantCode(tenantId);
        var shard = new Tenant
        {
            Id = tenantId, TenantCode = canonicalTenantCode, TenantName = "Employee import F1 synthetic tenant",
            Host = $"{tenantId:N}.f1.invalid",
            // The normal MySQL development template owns the stable `hrms_` database prefix.
            // Keep the catalog shard key as the suffix so runtime routing resolves exactly to the
            // run-owned database created by this harness (and never to a doubled `hrms_hrms_...` name).
            ShardKey = c.TenantDatabase.StartsWith("hrms_", StringComparison.Ordinal)
                ? c.TenantDatabase[5..]
                : c.TenantDatabase,
            DatabaseProvider = DatabaseProviderType.MySql, Status = TenantStatus.Active
        };
        await checkpoints.CompleteAsync();
        await checkpoints.RunAsync("catalog_tenant_insert", async () =>
        {
            await using var catalog = CreateCatalogContext(c, c.CatalogDatabase);
            catalog.Tenants.Add(shard);
            await catalog.SaveChangesAsync(ct);
        });
        var tenant = new TestTenantContext(tenantId, userId);
        await using (var db = CreateTenantContext(c, c.TenantDatabase, tenant))
        {
            await checkpoints.RunAsync("shard_seeding", () => DatabaseSeeder.SeedShardAsync(db, new IdentityPasswordHasher(), shard, ct,
                configuration: new ConfigurationBuilder().Build(), isDevelopment: false));
            Guid seededUser = Guid.Empty;
            await checkpoints.RunAsync("seeded_user_resolution", async () =>
            {
                var tenantUserIds = await db.Users.IgnoreQueryFilters()
                    .Where(x => x.TenantId == tenantId)
                    .Select(x => x.Id)
                    .ToListAsync(ct);
                if (tenantUserIds.Count == 0)
                {
                    // The synthetic tenant is intentionally absent from SeedData.Users. Provision one
                    // non-production identity in this disposable shard so the real API path has a
                    // tenant-owned subject without changing production seed data.
                    db.Users.Add(new User
                    {
                        Id = userId,
                        TenantId = tenantId,
                        Email = $"employee-import-f1-{tenantId:N}@local.invalid",
                        FirstName = "Employee Import F1",
                        LastName = "Synthetic User",
                        IsActive = true,
                        PasswordHash = new IdentityPasswordHasher().Hash(Guid.NewGuid().ToString("N"))
                    });
                    await db.SaveChangesAsync(ct);
                    tenantUserIds.Add(userId);
                }

                if (tenantUserIds.Count != 1)
                    throw new InvalidOperationException("Synthetic acceptance tenant must have exactly one test user after shard seeding.");

                seededUser = tenantUserIds[0];
                var tenantAdminRoleId = SeedData.RoleId(RoleNames.TenantAdmin);
                if (!await db.UserRoles.IgnoreQueryFilters().AnyAsync(x =>
                        x.TenantId == tenantId && x.UserId == seededUser && x.RoleId == tenantAdminRoleId, ct))
                {
                    var assignment = new UserRole
                    {
                        Id = Guid.NewGuid(),
                        UserId = seededUser,
                        RoleId = tenantAdminRoleId,
                        TenantId = tenantId,
                        EffectiveFrom = DateOnly.FromDateTime(DateTime.UtcNow),
                        AssignmentSource = RoleAssignmentSource.System,
                        AssignedByUserId = seededUser,
                        AssignmentReason = "Disposable employee-import F1 acceptance identity",
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    db.UserRoles.Add(assignment);
                    db.UserRoleAssignmentEvents.Add(new UserRoleAssignmentEvent
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        AssignmentId = assignment.Id,
                        UserId = seededUser,
                        RoleId = tenantAdminRoleId,
                        EventType = UserRoleAssignmentEventType.Assigned,
                        EffectiveFrom = assignment.EffectiveFrom,
                        AssignmentSource = assignment.AssignmentSource,
                        Reason = assignment.AssignmentReason,
                        PerformedByUserId = seededUser,
                        OccurredAtUtc = assignment.CreatedAtUtc
                    });
                    await db.SaveChangesAsync(ct);
                }
            });
            tenant.UserId = seededUser;
            var authorization = new AcceptanceAuthorization(Permissions.Employee.Import, Permissions.Employee.Create,
                Permissions.EmployeeSensitive.Edit, Permissions.EmploymentHistory.Change);
            var clock = TimeProvider.System;
            var codeService = new EmployeeCodeConfigurationService(db, tenant, new EmployeeCodeConfigurationRequestValidator());
            await checkpoints.RunAsync("employee_code_configuration", async () =>
            {
                var codeConfig = await codeService.SaveAsync(new EmployeeCodeConfigurationRequest
                {
                    AutoGenerate = true, AssignmentMode = EmployeeCodeAssignmentMode.Auto, GenerationMethod = EmployeeCodeGenerationMethod.Simple,
                    Prefix = "F1", Separator = "-", NextNumber = 1, Padding = 5, EffectiveFrom = DateOnly.FromDateTime(DateTime.UtcNow)
                }, ct);
                if (!codeConfig.Succeeded) throw new InvalidOperationException("Synthetic employee-code configuration could not be established.");
            });

            var jobStatus = new JobStatusService(db, tenant, authorization, clock);
            var employment = new EmployeeEmploymentService(db, tenant, authorization, Microsoft.Extensions.Logging.Abstractions.NullLogger<EmployeeEmploymentService>.Instance,
                new EmployeeCodeRuleMatcher(), new EmployeeCodeRenderer(), new EmployeeCodeSequenceService(db, tenant), clock, jobStatusService: jobStatus);
            var employeeService = new EmployeeService(db, tenant, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<EmployeeService>.Instance,
                jobStatusService: jobStatus, employmentService: employment, authorization: authorization);
            var validation = new EmployeeBulkUploadValidationService(db, tenant, new EmployeePersonalDetailsRequestValidator(),
                new EmployeeContactRequestValidator(), new EmploymentChangeRequestValidator());
            var persistence = new EmployeeImportPersistenceService(db, tenant, clock);
            var storeConfig = new ConfigurationBuilder().AddJsonFile(c.StorageConfigurationPath, optional: false, reloadOnChange: false).Build();
            var storageOptions = EmployeeImportStorageOptions.LoadAndValidate(storeConfig, new AcceptanceHostEnvironment());
            var workerContext = new EmployeeImportWorkerExecutionContext();
            IEmployeeImportWorkbookStore workbookStore = c.StorageMode == EmployeeImportStorageMode.FileSystem
                ? new EncryptedFileEmployeeImportWorkbookStore(storeConfig, new AcceptanceHostEnvironment(), tenant, clock,
                    new EmployeeImportWorkbookCipher(storeConfig))
                : CreateS3Store(storeConfig, storageOptions, tenant, clock);
            var execution = new EmployeeBulkImportExecutionService(db, tenant, validation, persistence, workbookStore, employeeService, workerContext);
            Result<byte[]>? template = null;
            await checkpoints.RunAsync("template_creation", async () =>
            {
                template = await new EmployeeBulkUploadTemplateService(db, tenant).GenerateAsync(ct);
                if (!template.Succeeded) throw new InvalidOperationException("Synthetic workbook template generation failed.");
            });
            (XLWorkbook Workbook, IXLWorksheet Sheet, IReadOnlyDictionary<string, int> Columns)? loadedWorkbook = null;
            await checkpoints.RunAsync("workbook_template_loading", () =>
            {
                loadedWorkbook = LoadSyntheticWorkbook(template!.Value!);
                return Task.CompletedTask;
            });
            using var workbook = loadedWorkbook!.Value.Workbook;
            var sheet = loadedWorkbook.Value.Sheet;
            var columns = loadedWorkbook.Value.Columns;
            var designation = string.Empty;
            await checkpoints.RunAsync("designation_resolution", async () =>
            {
                designation = await EmployeeImportAcceptanceMasterData.ResolveDesignationAsync(db, tenantId, ct);
            });
            var department = string.Empty;
            await checkpoints.RunAsync("department_resolution", async () =>
            {
                department = await EmployeeImportAcceptanceMasterData.ResolveDepartmentAsync(db, tenantId, ct);
            });
            var tenRowScenario = string.Equals(Environment.GetEnvironmentVariable("HRMS_EMPLOYEE_IMPORT_F1_SCENARIO"), "TenRows", StringComparison.Ordinal);
            var initialNames = tenRowScenario
                ? Enumerable.Range(1, 10).Select(index => $"SyntheticF1{index:00}").ToArray()
                : ["SyntheticF1A", "SyntheticF1B", "SyntheticF1C"];
            var sensitiveIdentifiers = Array.Empty<string>();
            await checkpoints.RunAsync("synthetic_rows_generation", () =>
            {
                AddSyntheticRows(sheet, columns, department, designation, initialNames, RandomNumberGenerator.GetInt32(0, 10000));
                sensitiveIdentifiers = initialNames.SelectMany((_, index) => new[]
                {
                    sheet.Cell(index + 2, columns["Aadhaar Number *"]).GetString(),
                    sheet.Cell(index + 2, columns["PAN *"]).GetString()
                }).ToArray();
                return Task.CompletedTask;
            });
            byte[] bytes = [];
            var before = 0;
            Result<EmployeeBulkImportPreparationDto>? prepared = null;
            await checkpoints.RunAsync("workbook_serialization", () =>
            {
                using var stream = new MemoryStream(); workbook.SaveAs(stream); bytes = stream.ToArray();
                if (bytes.Length == 0) throw new InvalidOperationException("Synthetic workbook serialization produced no bytes.");
                return Task.CompletedTask;
            });
            await checkpoints.RunAsync("employee_count_before_prepare", async () =>
            {
                before = await db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId, ct);
            });
            await checkpoints.RunAsync("workbook_validation", async () =>
            {
                using var input = new MemoryStream(bytes, writable: false);
                var validationResult = await validation.ValidateForExecutionAsync(input, ct);
                if (!validationResult.Succeeded)
                {
                    preparationDiagnostics.Value = EmployeeImportPreparationDiagnostics.FromValidation(validationResult);
                    throw new InvalidOperationException("Synthetic employee workbook failed the read-only validation invariant.");
                }
                preparationDiagnostics.Value = EmployeeImportPreparationDiagnostics.FromValidation(validationResult);
            });
            await checkpoints.RunAsync("import_prepare_persistence", async () =>
            {
                using var input = new MemoryStream(bytes, writable: false);
                prepared = await execution.PrepareAsync(input, "synthetic-f1.xlsx", ct);
                if (!prepared.Succeeded)
                {
                    preparationDiagnostics.Value = EmployeeImportPreparationDiagnostics.FromPreparation(prepared, preparationDiagnostics.Value?.ExpectedRows);
                    throw new InvalidOperationException("Synthetic employee import preparation returned a non-success result.");
                }
                preparationDiagnostics.Value = preparationDiagnostics.Value with
                {
                    ResultStatus = prepared.Status.ToString(),
                    Category = "PreparationSucceeded",
                    StableCode = "PREPARE_SUCCESS",
                    ActualRows = prepared.Value.TotalRows
                };
            });
            await checkpoints.RunAsync("prepare_no_employee_side_effects", async () =>
            {
                if (await db.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId, ct) != before)
                    throw new InvalidOperationException("Preparation created an employee before confirmation.");
            });
            var shardDescriptor = new ShardDescriptor(shard.Id, shard.TenantCode, shard.Host, shard.ShardKey, shard.Status, shard.DatabaseProvider);
            await checkpoints.RunAsync("http_confirmation", () => ConfirmOverHttpAsync(c, shardDescriptor, tenantId, seededUser, prepared!.Value!, ct));
            await checkpoints.RunAsync("queued_state_verification", async () =>
            {
                var confirmedState = await ReadOperationStateAsync(c, tenantId, seededUser, prepared!.Value.OperationId, ct);
                if (confirmedState != EmployeeImportOperationState.Queued)
                    throw new InvalidOperationException("HTTP confirmation did not durably queue the import before worker startup.");
                await using var afterConfirmation = CreateTenantContext(c, c.TenantDatabase, tenant);
                if (await afterConfirmation.Employees.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId, ct) != before)
                    throw new InvalidOperationException("HTTP 202 confirmation created employees before the isolated worker started.");
            });

            // First isolated API host simulates a process interruption after row 2 commits and before row 3 starts.
            var interruptAtNextRow = new PauseAtRowStartInterceptor(3);
            using var interruptedHost = new EmployeeImportF1ApiFactory(c, workerEnabled: true,
                shard.TenantCode, prepared!.Value.OperationId, interruptAtNextRow);
            var configuredWorker = interruptedHost.Server.Services.GetServices<IHostedService>()
                .OfType<EmployeeBulkImportWorker>()
                .SingleOrDefault();
            if (configuredWorker is null)
                throw new InvalidOperationException("WORKER_SERVICE_NOT_REGISTERED");
            var workerDiagnostics = configuredWorker.StartupDiagnostics;
            if (!workerDiagnostics.Enabled)
                throw new InvalidOperationException("WORKER_DISABLED");
            if (workerDiagnostics.PollIntervalSeconds != 1 ||
                !workerDiagnostics.TargetTenantConfigured ||
                !workerDiagnostics.TargetOperationConfigured)
                throw new InvalidOperationException("WORKER_OPTIONS_INCOMPLETE");
            if (!configuredWorker.IsConfiguredFor(shard.TenantCode, prepared.Value.OperationId))
                throw new InvalidOperationException("WORKER_TARGET_MISMATCH");
            await checkpoints.RunAsync("worker_startup", () => Task.CompletedTask);
            using (var interruptedClient = interruptedHost.CreateClientFor(shard.Host))
            {
                interruptedClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                    permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
                await checkpoints.RunAsync("row2_commit", () => WaitForImportAsync(c, tenantId, seededUser, prepared!.Value.OperationId,
                    async (context, operation) => operation.State == EmployeeImportOperationState.Processing &&
                        await context.EmployeeImportRows.IgnoreQueryFilters().AnyAsync(x => x.TenantId == tenantId && x.OperationId == operation.Id &&
                            x.ExcelRowNumber == 2 && x.Status == EmployeeImportRowStatus.Succeeded, ct), ct));
                // Stop the isolated host while the worker is paused before row 3. Throwing from
                // SaveChanges would be treated as a recoverable row failure by the worker and
                // would not simulate a process interruption or preserve the processing lease.
                await checkpoints.RunAsync("row3_pause", () => interruptAtNextRow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(45), ct));
                await checkpoints.RunAsync("host_shutdown", () =>
                {
                    // Dispose the isolated host to model an abrupt process interruption while the
                    // row-save interceptor is paused. The subsequent cancellation checkpoint proves
                    // the real hosted worker observed shutdown before recovery begins.
                    interruptedHost.Dispose();
                    return Task.CompletedTask;
                });
                await checkpoints.RunAsync("cancellation", () => interruptAtNextRow.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
            }

            var oldLeaseId = Guid.Empty;
            var operationToExpire = prepared.Value.OperationId;
            await using (var afterInterruption = CreateTenantContext(c, c.TenantDatabase, tenant))
            {
                await checkpoints.RunAsync("lease_retention", async () =>
                {
                    var interrupted = await afterInterruption.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared!.Value.OperationId, ct);
                    if (interrupted.State != EmployeeImportOperationState.Processing || interrupted.ClaimLeaseId is null)
                        throw new InvalidOperationException("Interrupted import did not retain a recoverable processing lease.");
                    oldLeaseId = interrupted.ClaimLeaseId.Value;
                    operationToExpire = interrupted.Id;
                });
                await checkpoints.RunAsync("interruption_lease_expired", () => ExpireLeaseAsync(c, tenantId, operationToExpire, ct));
            }

            var pauseAtRecovery = new PauseAtRowStartInterceptor(3);
            using var recoveryHost = new EmployeeImportF1ApiFactory(c, workerEnabled: true,
                shard.TenantCode, prepared.Value.OperationId, pauseAtRecovery);
            using var recoveryClient = recoveryHost.CreateClientFor(shard.Host);
            recoveryClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
            await checkpoints.RunAsync("recovery_worker_paused", () => pauseAtRecovery.Entered.Task.WaitAsync(TimeSpan.FromSeconds(45), ct));
            using var concurrentHost = new EmployeeImportF1ApiFactory(c, workerEnabled: true,
                shard.TenantCode, prepared.Value.OperationId);
            using var concurrentClient = concurrentHost.CreateClientFor(shard.Host);
            concurrentClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));

            await using var fencingDb = CreateTenantContext(c, c.TenantDatabase, tenant);
            var stalePersistence = new EmployeeImportPersistenceService(fencingDb, tenant, clock);
            await checkpoints.RunAsync("recovery_claim", async () =>
            {
                var currentLease = await fencingDb.EmployeeImportOperations.IgnoreQueryFilters().Where(x => x.Id == prepared!.Value.OperationId)
                    .Select(x => x.ClaimLeaseId).SingleAsync(ct);
                if (currentLease is null || currentLease == oldLeaseId)
                    throw new InvalidOperationException("Expired lease was not replaced by recovery worker ownership.");
            });
            await checkpoints.RunAsync("stale_worker_renewal_rejected", async () =>
            {
                var staleRenewal = await stalePersistence.RenewClaimAsync(prepared.Value.OperationId, oldLeaseId, ct);
                if (staleRenewal.Succeeded) throw new InvalidOperationException("Stale worker was able to renew a reclaimed lease.");
            });
            var existingEmployee = await fencingDb.Employees.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.FirstName == initialNames[0])
                .Select(x => new { x.Id, x.EmployeeCode }).SingleAsync(ct);
            await using (var staleTransaction = await fencingDb.Database.BeginTransactionAsync(ct))
            {
                var staleOutcome = await stalePersistence.CompleteRowWithinTransactionAsync(prepared.Value.OperationId, 3,
                    existingEmployee.Id, existingEmployee.EmployeeCode, oldLeaseId, staleTransaction, ct);
                await staleTransaction.RollbackAsync(ct);
                if (staleOutcome.Succeeded) throw new InvalidOperationException("Stale worker committed a row outcome after lease ownership changed.");
            }

            pauseAtRecovery.Release.TrySetResult();
            await checkpoints.RunAsync("final_completion", () => WaitForImportAsync(c, tenantId, seededUser, prepared!.Value.OperationId,
                (_, operation) => Task.FromResult(operation.State == EmployeeImportOperationState.Completed), ct));
            await checkpoints.BeginAsync("post_recovery_direct_status");
            var status = await execution.GetStatusAsync(prepared.Value.OperationId, cancellationToken: ct);
            if (!status.Succeeded || status.Value!.State != "Completed" || status.Value.SucceededRows != initialNames.Length ||
                status.Value.Rows.Select(x => x.EmployeeCode).Distinct(StringComparer.Ordinal).Count() != initialNames.Length)
                throw new InvalidOperationException("Recovered hosted worker did not complete each employee exactly once with unique generated codes.");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_direct_status_verified");
            var publicStatus = System.Text.Json.JsonSerializer.Serialize(status.Value);
            if (sensitiveIdentifiers.Any(value => publicStatus.Contains(value, StringComparison.Ordinal)))
                throw new InvalidOperationException("Sensitive synthetic identifiers leaked into the import status response.");
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_durable_counts");
            var importedEmployees = await db.Employees.IgnoreQueryFilters().Where(x => initialNames.Contains(x.FirstName)).ToListAsync(ct);
            if (importedEmployees.Count != initialNames.Length || importedEmployees.Any(x => x.TenantId != tenantId || string.IsNullOrWhiteSpace(x.EmployeeCode)))
                throw new InvalidOperationException("Hosted worker did not persist every employee under the catalog-selected tenant shard with a generated code.");
            var audits = await db.EmployeeAuditLogs.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.ImportBatchId == prepared.Value.OperationId).CountAsync(ct);
            if (audits < initialNames.Length) throw new InvalidOperationException("Employee import audit association was not persisted for each successful row.");
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_history");
            db.ClearChangeTracker();
            var operation = await db.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId, ct);
            if (operation.SucceededRows != initialNames.Length || operation.FailedRows != 0 || operation.SkippedRows != 0)
                throw new InvalidOperationException("MySQL durable row outcome counts are inconsistent after recovery.");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_durable_counts_verified");
            var history = await execution.GetHistoryAsync(1, 50, ct);
            if (!history.Succeeded || history.Value!.TotalCount == 0 || history.Value.Items.All(x => x.OperationId != prepared.Value.OperationId))
                throw new InvalidOperationException("Completed import is missing from tenant history.");
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_http_status");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_history_verified");

            var httpStatus = await recoveryClient.GetAsync($"/api/employees/bulk-upload/{prepared.Value.OperationId:D}", ct);
            var httpStatusBody = await httpStatus.Content.ReadAsStringAsync(ct);
            if (!httpStatus.IsSuccessStatusCode || !httpStatusBody.Contains("Completed", StringComparison.Ordinal) ||
                sensitiveIdentifiers.Any(value => httpStatusBody.Contains(value, StringComparison.Ordinal)))
                throw new InvalidOperationException("Tenant-scoped status API failed or exposed a synthetic sensitive identifier.");
            var httpHistory = await recoveryClient.GetAsync("/api/employees/bulk-upload/history?page=1&pageSize=20", ct);
            if (!httpHistory.IsSuccessStatusCode) throw new InvalidOperationException("Tenant-scoped import history API failed.");
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_foreign_http");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_http_status_verified");
            using (var foreignTenantClient = recoveryHost.CreateClientFor(shard.Host))
            {
                foreignTenantClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                    TestTokens.Create(Guid.NewGuid(), Guid.NewGuid(), "FOREIGN_F1",
                        permissions: [Permissions.Employee.Import]));
                var foreignTenantResponse = await foreignTenantClient.GetAsync($"/api/employees/bulk-upload/{prepared.Value.OperationId:D}", ct);
                if (foreignTenantResponse.IsSuccessStatusCode)
                    throw new InvalidOperationException("A foreign tenant token read the run-owned import status through HTTP.");
            }
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_cross_tenant");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_foreign_http_rejected");

            var otherTenant = new TestTenantContext(Guid.NewGuid(), Guid.NewGuid());
            await using (var otherTenantDb = CreateTenantContext(c, c.TenantDatabase, otherTenant))
            {
                var otherPersistence = new EmployeeImportPersistenceService(otherTenantDb, otherTenant, clock);
                var crossTenantRead = await otherPersistence.GetAsync(prepared.Value.OperationId, ct);
                if (crossTenantRead.Succeeded) throw new InvalidOperationException("A different tenant resolved this import operation.");
            }
            await checkpoints.CompleteAsync();
            await checkpoints.BeginAsync("post_recovery_host_disposal");
            Console.Error.WriteLine("EmployeeImportF1Checkpoint=post_recovery_cross_tenant_read_rejected");
            recoveryHost.Dispose();
            concurrentHost.Dispose();
            await checkpoints.CompleteAsync();

            if (tenRowScenario)
            {
                await checkpoints.BeginAsync("ten_row_employee_master_api");
                using var masterHost = new EmployeeImportF1ApiFactory(c, workerEnabled: false);
                using var masterClient = masterHost.CreateClientFor(shard.Host);
                masterClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                    TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                        permissions: [Permissions.Employee.View, Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
                var masterResponse = await masterClient.GetAsync("/api/employees?page=1&pageSize=100", ct);
                var masterBody = await masterResponse.Content.ReadAsStringAsync(ct);
                if (!masterResponse.IsSuccessStatusCode || initialNames.Any(name => !masterBody.Contains(name, StringComparison.Ordinal)))
                    throw new InvalidOperationException("The ten-row employees API did not expose every created employee.");
                await checkpoints.CompleteAsync();

                await checkpoints.BeginAsync("ten_row_repeated_upload");
                using var repeatedInput = new MemoryStream(bytes, writable: false);
                var repeated = await execution.PrepareAsync(repeatedInput, "synthetic-f1.xlsx", ct);
                var repeatedErrors = repeated.Errors ?? [];
                var existingOperationId = repeatedErrors
                    .Where(error => error.Field == "existingOperationId")
                    .Select(error => Guid.TryParse(error.Message, out var id) ? id : Guid.Empty)
                    .FirstOrDefault();
                var idempotent = repeated.Succeeded
                    ? repeated.Value!.OperationId == prepared.Value.OperationId
                    : repeated.Status == ResultStatus.Conflict && existingOperationId == prepared.Value.OperationId;
                var operationCount = await db.EmployeeImportOperations.IgnoreQueryFilters()
                    .CountAsync(x => x.TenantId == tenantId && x.TotalRows == initialNames.Length, ct);
                var employeeCount = await db.Employees.IgnoreQueryFilters()
                    .CountAsync(x => x.TenantId == tenantId && initialNames.Contains(x.FirstName), ct);
                if (!idempotent || operationCount != 1 || employeeCount != initialNames.Length)
                {
                    var errorShape = string.Join(",", repeatedErrors.Select(error =>
                        $"{error.Field}:{(Guid.TryParse(error.Message, out _) ? "guid" : "text")}"));
                    throw new InvalidOperationException(
                        $"F1_TEN_ROW_REPEAT_DIAGNOSTIC status={repeated.Status}; succeeded={repeated.Succeeded}; " +
                        $"errorShape={errorShape}; existingOperationIdMatch={existingOperationId == prepared.Value.OperationId}; " +
                        $"operationCount={operationCount}; employeeCount={employeeCount}; sameWorkbookBytes=true; " +
                        $"sameTenant=true; sameAuthenticatedUser=true");
                }
                await checkpoints.CompleteAsync();
                return (initialNames.Length, initialNames.Length);
            }

            await checkpoints.BeginAsync("ten_thousand_row_scenario");
            var largeImport = await VerifyTenThousandRowScenarioAsync(c, db, execution, validation, shardDescriptor, tenantId, seededUser,
                shard, tenant, template.Value!, department, designation, ct);
            await checkpoints.CompleteAsync();

            // A runtime failure after a prior row committed must retain that success and close later rows as skipped.
            var partialNames = new[] { $"SyntheticPartialOk{RandomNumberGenerator.GetInt32(1000, 9999)}", $"SyntheticPartialFail{RandomNumberGenerator.GetInt32(1000, 9999)}" };
            using var partialWorkbook = new XLWorkbook(new MemoryStream(template.Value!));
            var partialSheet = partialWorkbook.Worksheet("Employees");
            var partialColumns = partialSheet.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
            AddSyntheticRows(partialSheet, partialColumns, department, designation, partialNames, RandomNumberGenerator.GetInt32(0, 10000));
            using var partialStream = new MemoryStream(); partialWorkbook.SaveAs(partialStream);
            using var partialInput = new MemoryStream(partialStream.ToArray(), writable: false);
            var partialPrepared = await execution.PrepareAsync(partialInput, "synthetic-partial-f1.xlsx", ct);
            if (!partialPrepared.Succeeded) throw new InvalidOperationException("Synthetic partial-failure workbook did not validate.");
            await ConfirmOverHttpAsync(c, shardDescriptor, tenantId, seededUser, partialPrepared.Value!, ct);
            using (var partialHost = new EmployeeImportF1ApiFactory(c, workerEnabled: true,
                       shard.TenantCode, partialPrepared.Value.OperationId, new FailEmployeeSaveInterceptor(partialNames[1])))
            using (var partialClient = partialHost.CreateClientFor(shard.Host))
            {
                partialClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                    permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
                await WaitForImportAsync(c, tenantId, seededUser, partialPrepared.Value.OperationId,
                    (_, operation) => Task.FromResult(operation.State == EmployeeImportOperationState.PartiallyCompleted), ct);
                var partialStatus = await partialClient.GetAsync($"/api/employees/bulk-upload/{partialPrepared.Value.OperationId:D}", ct);
                var partialBody = await partialStatus.Content.ReadAsStringAsync(ct);
                if (!partialStatus.IsSuccessStatusCode || !partialBody.Contains("PartiallyCompleted", StringComparison.Ordinal) ||
                    !partialBody.Contains("SucceededRows\":1", StringComparison.OrdinalIgnoreCase) ||
                    !partialBody.Contains("FailedRows\":1", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Partial runtime failure did not produce accurate sanitized status counts.");
                await using var partialDb = CreateTenantContext(c, c.TenantDatabase, tenant);
                var partialOperation = await partialDb.EmployeeImportOperations.IgnoreQueryFilters()
                    .SingleAsync(x => x.TenantId == tenantId && x.Id == partialPrepared.Value.OperationId, ct);
                if (partialOperation.SucceededRows != 1 || partialOperation.FailedRows != 1 || partialOperation.SkippedRows != 0)
                    throw new InvalidOperationException("Partial import success/failure/skipped counts are not durable and exact.");
            }

            // Fresh DbContext simulates process restart after the row transaction committed.
            await using (var restartedDb = CreateTenantContext(c, c.TenantDatabase, tenant))
            {
                var afterRestart = await restartedDb.Employees.IgnoreQueryFilters()
                    .CountAsync(x => x.TenantId == tenantId && initialNames.Contains(x.FirstName), ct);
                var restartedOperation = await restartedDb.EmployeeImportOperations.IgnoreQueryFilters()
                    .SingleAsync(x => x.Id == prepared.Value.OperationId, ct);
                if (afterRestart != initialNames.Length || restartedOperation.SucceededRows != initialNames.Length)
                    throw new InvalidOperationException("Committed employees and row-success outcomes were not durable across a fresh context.");
            }

            // Two independent MySQL connections racing for one queued operation must produce one owner.
            var extraTokenHash = Convert.ToHexString(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var extraWorkbookHash = Convert.ToHexString(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var extra = await persistence.BeginPreparationAsync(extraWorkbookHash, extraTokenHash, 1, Guid.NewGuid(), "claim-race.xlsx", ct);
            if (!extra.Succeeded) throw new InvalidOperationException("Could not create the synthetic concurrent-claim operation.");
            var prepLease = extra.Value!.ClaimLeaseId ?? throw new InvalidOperationException("Preparation claim was not persisted.");
            if (!(await persistence.CompletePreparationAsync(extra.Value.Id, prepLease, "Synthetic claim race", ct)).Succeeded ||
                !(await persistence.EnqueueAsync(extra.Value.Id, extraTokenHash, ct)).Succeeded)
                throw new InvalidOperationException("Synthetic claim-race operation could not be queued.");
            await using var claimDbA = CreateTenantContext(c, c.TenantDatabase, tenant);
            await using var claimDbB = CreateTenantContext(c, c.TenantDatabase, tenant);
            var claimA = new EmployeeImportPersistenceService(claimDbA, tenant, clock)
                .ClaimQueuedOperationAsync(extra.Value.Id, Guid.NewGuid(), ct);
            var claimB = new EmployeeImportPersistenceService(claimDbB, tenant, clock)
                .ClaimQueuedOperationAsync(extra.Value.Id, Guid.NewGuid(), ct);
            var claims = await Task.WhenAll(claimA, claimB);
            if (claims.Count(x => x.Succeeded && x.Value is not null) != 1)
                throw new InvalidOperationException("Concurrent MySQL workers did not produce exactly one claim owner.");
            // The unique operation/object identity was created by this run; deletion uses the store's retention guard.
            await workbookStore.DeleteExpiredAsync(prepared.Value.OperationId, DateTime.UtcNow.AddYears(-20), ct);
            CryptographicOperations.ZeroMemory(bytes);
            return largeImport;
        }
    }

    private static async Task MigrateDownAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        await using var context = CreateTenantContext(c, c.MigrationDownDatabase);
        var migrations = (await context.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        if (migrations.Length == 0) throw new InvalidOperationException("Migration-down verification database has no applied migrations.");
        await context.GetService<IMigrator>().MigrateAsync((string?)null, ct);
        if ((await context.Database.GetAppliedMigrationsAsync(ct)).Any()) throw new InvalidOperationException("Migration-down verification left applied tenant migrations.");
    }

    private static async Task VerifyMinioWorkbookStoreAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        var config = new ConfigurationBuilder().AddJsonFile(c.StorageConfigurationPath, optional: false, reloadOnChange: false).Build();
        var environment = new AcceptanceHostEnvironment();
        var options = EmployeeImportStorageOptions.LoadAndValidate(config, environment);
        if (c.StorageMode == EmployeeImportStorageMode.FileSystem)
        {
            await VerifyFileSystemWorkbookStoreAsync(c, config, environment, ct);
            return;
        }
        if (options.Provider != EmployeeImportStorageProvider.S3 || options.Endpoint is null ||
            !string.Equals(options.Endpoint.Host, "127.0.0.1", StringComparison.Ordinal) || options.Endpoint.Port != c.MinioPort ||
            options.UseTls || !options.AllowInsecureDevelopmentEndpoint)
            throw new InvalidOperationException("Employee-import provider acceptance requires the configured private loopback MinIO endpoint in Development mode.");

        var aws = new AmazonS3Config
        {
            ServiceURL = options.Endpoint.ToString().TrimEnd('/'), AuthenticationRegion = options.Region,
            ForcePathStyle = true, Timeout = TimeSpan.FromSeconds(15), MaxErrorRetry = 0
        };
        var credentials = StaticAcceptanceCredentials(options);
        using var client = new AmazonS3Client(credentials, aws);
        using var anonymous = new AmazonS3Client(new AnonymousAWSCredentials(), aws);
        var tenantId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var tenant = new TestTenantContext(tenantId, Guid.NewGuid());
        var clock = TimeProvider.System;
        var cipher = new EmployeeImportWorkbookCipher(config);
        var store = new S3EmployeeImportWorkbookStore(config, environment, tenant, clock, cipher, new S3EmployeeImportObjectClient(client));
        var workbookBytes = CreateSyntheticWorkbook();
        var hash = Convert.ToHexString(SHA256.HashData(workbookBytes));
        try
        {
            await using var input = new MemoryStream(workbookBytes, writable: false);
            await store.SaveAsync(operationId, input, hash, ct);
            await RestartOwnedMinioContainerAsync(c, ct);
            Assert(await store.IsAvailableAsync(operationId, ct), "Uploaded private MinIO object was not found.");
            await AssertThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var repeated = new MemoryStream(workbookBytes, writable: false);
                await store.SaveAsync(operationId, repeated, hash, ct);
            }, "Duplicate object upload was not rejected.");

            await using (var download = await store.OpenReadAsync(operationId, hash, ct) ?? throw new InvalidOperationException("Encrypted workbook download returned no object."))
            using (var output = new MemoryStream())
            {
                await download.CopyToAsync(output, ct);
                Assert(SHA256.HashData(output.ToArray()).AsSpan().SequenceEqual(Convert.FromHexString(hash)), "Downloaded workbook SHA-256 differs from uploaded content.");
            }
            await AssertThrowsAsync<InvalidDataException>(async () => { await using var _ = await store.OpenReadAsync(operationId, new string('0', 64), ct); }, "Mismatched workbook hash was accepted.");

            using (var raw = await client.GetObjectAsync(options.Bucket, ObjectKey(tenantId, operationId), ct))
            using (var encryptedStream = new MemoryStream())
            {
                await raw.ResponseStream.CopyToAsync(encryptedStream, ct);
                var envelope = encryptedStream.ToArray();
                var keys = config.GetSection("EmployeeImportStorage:Encryption:Keys").GetChildren().ToArray();
                var initialKey = config["EmployeeImportStorage:Encryption:ActiveKeyId"];
                var alternate = keys.FirstOrDefault(x => !string.Equals(x.Key, initialKey, StringComparison.Ordinal));
                if (alternate is null) throw new InvalidOperationException("Key-rotation acceptance requires at least two externally supplied persistent test keys.");
                var rotatedSettings = config.AsEnumerable().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
                rotatedSettings["EmployeeImportStorage:Encryption:ActiveKeyId"] = alternate.Key;
                var rotatedConfiguration = new ConfigurationBuilder().AddInMemoryCollection(rotatedSettings).Build();
                var rotatedCipher = new EmployeeImportWorkbookCipher(rotatedConfiguration);
                var recovered = rotatedCipher.Decrypt(tenantId, operationId, envelope);
                Assert(SHA256.HashData(recovered).AsSpan().SequenceEqual(Convert.FromHexString(hash)), "Previous-key decryption failed after active-key rotation.");
                CryptographicOperations.ZeroMemory(recovered);

                envelope[^1] ^= 0x01;
                using var tampered = new MemoryStream(envelope, writable: false);
                await client.PutObjectAsync(new PutObjectRequest { BucketName = options.Bucket, Key = ObjectKey(tenantId, operationId), InputStream = tampered, ContentType = "application/octet-stream" }, ct);
                await AssertThrowsAsync<InvalidDataException>(async () => { await using var _ = await store.OpenReadAsync(operationId, hash, ct); }, "Tampered MinIO ciphertext was accepted.");
            }

            var otherTenant = new TestTenantContext(Guid.NewGuid(), Guid.NewGuid());
            var otherStore = new S3EmployeeImportWorkbookStore(config, environment, otherTenant, clock, cipher, new S3EmployeeImportObjectClient(client));
            Assert(await otherStore.OpenReadAsync(operationId, hash, ct) is null, "Cross-tenant object lookup returned another tenant's artifact.");
            try
            {
                using var anonymousRead = await anonymous.GetObjectAsync(options.Bucket, ObjectKey(tenantId, operationId), ct);
                throw new InvalidOperationException("Anonymous access to the private workbook bucket succeeded.");
            }
            catch (AmazonS3Exception) { }

            // New store/client objects simulate an application restart while retaining the same external bucket and key ring.
            using var restartedClient = new AmazonS3Client(credentials, aws);
            var restartedStore = new S3EmployeeImportWorkbookStore(config, environment, tenant, clock, cipher, new S3EmployeeImportObjectClient(restartedClient));
            Assert(await restartedStore.IsAvailableAsync(operationId, ct), "Workbook object did not survive client restart.");
        }
        finally { CryptographicOperations.ZeroMemory(workbookBytes); }
    }

    private static async Task VerifyFileSystemWorkbookStoreAsync(EmployeeImportMySqlAcceptanceConfiguration c,
        IConfiguration config, IHostEnvironment environment, CancellationToken ct)
    {
        var options = EmployeeImportStorageOptions.LoadAndValidate(config, environment);
        if (options.Provider != EmployeeImportStorageProvider.FileSystem || string.IsNullOrWhiteSpace(options.RootPath))
            throw new InvalidOperationException("Filesystem acceptance requires the encrypted filesystem workbook store.");
        var tenantId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var tenant = new TestTenantContext(tenantId, Guid.NewGuid());
        var store = new EncryptedFileEmployeeImportWorkbookStore(config, environment, tenant, TimeProvider.System,
            new EmployeeImportWorkbookCipher(config));
        var workbookBytes = CreateSyntheticWorkbook();
        var hash = Convert.ToHexString(SHA256.HashData(workbookBytes));
        try
        {
            await using var input = new MemoryStream(workbookBytes, writable: false);
            await store.SaveAsync(operationId, input, hash, ct);
            Assert(await store.IsAvailableAsync(operationId, ct), "Encrypted filesystem workbook was not persisted.");
            await using var output = await store.OpenReadAsync(operationId, hash, ct) ?? throw new InvalidOperationException("Encrypted filesystem workbook could not be read.");
            using var restored = new MemoryStream();
            await output.CopyToAsync(restored, ct);
            Assert(SHA256.HashData(restored.ToArray()).AsSpan().SequenceEqual(Convert.FromHexString(hash)), "Filesystem workbook hash changed after round-trip.");
            var otherTenant = new TestTenantContext(Guid.NewGuid(), Guid.NewGuid());
            var otherStore = new EncryptedFileEmployeeImportWorkbookStore(config, environment, otherTenant, TimeProvider.System,
                new EmployeeImportWorkbookCipher(config));
            Assert(await otherStore.OpenReadAsync(operationId, hash, ct) is null, "Filesystem workbook lookup crossed tenant scope.");
        }
        finally { CryptographicOperations.ZeroMemory(workbookBytes); }
    }

    private static IEmployeeImportWorkbookStore CreateS3Store(IConfiguration config, EmployeeImportStorageOptions options,
        ITenantContext tenant, TimeProvider clock)
    {
        var s3Config = new AmazonS3Config { ServiceURL = options.Endpoint!.ToString().TrimEnd('/'), AuthenticationRegion = options.Region, ForcePathStyle = true, Timeout = TimeSpan.FromSeconds(15), MaxErrorRetry = 0 };
        var client = new AmazonS3Client(StaticAcceptanceCredentials(options), s3Config);
        return new S3EmployeeImportWorkbookStore(config, new AcceptanceHostEnvironment(), tenant, clock,
            new EmployeeImportWorkbookCipher(config), new S3EmployeeImportObjectClient(client));
    }

    private static byte[] CreateSyntheticWorkbook()
    {
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Employees").Cell("A1").Value = "Synthetic acceptance row";
        using var output = new MemoryStream(); workbook.SaveAs(output); return output.ToArray();
    }

    private static string ObjectKey(Guid tenant, Guid operation) => $"employee-import-workbooks/{tenant:N}/{operation:N}.hrw";

    private static async Task RestartOwnedMinioContainerAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        var ids = await RunDockerAsync(["ps", "--filter", $"label=com.hrms.run-id={c.RunId}", "--filter", "label=com.hrms.owner=employee-bulk-import-f1",
            "--filter", "label=com.hrms.disposable=true", "--filter", "label=com.docker.compose.service=minio", "--filter", $"label=com.docker.compose.project={c.ComposeProject}", "--format", "{{.ID}}"], ct);
        var idList = ids.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (idList.Length != 1) throw new InvalidOperationException("MinIO restart refused: exactly one run-owned MinIO container was not found.");

        var labelsJson = await RunDockerAsync(["inspect", "--format", "{{json .Config.Labels}}", idList[0]], ct);
        using var labels = System.Text.Json.JsonDocument.Parse(labelsJson);
        var root = labels.RootElement;
        string Label(string name) => root.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;
        if (Label("com.hrms.disposable") != "true" || Label("com.hrms.owner") != "employee-bulk-import-f1" ||
            Label("com.hrms.run-id") != c.RunId || Label("com.docker.compose.project") != c.ComposeProject ||
            Label("com.docker.compose.service") != "minio")
            throw new InvalidOperationException("MinIO restart refused because container ownership labels did not match the approved run.");

        _ = await RunDockerAsync(["restart", "--time", "20", idList[0]], ct);
        var running = await RunDockerAsync(["inspect", "--format", "{{.State.Running}}", idList[0]], ct);
        if (!string.Equals(running.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The owned MinIO container did not return to running state after restart.");
    }

    private static async Task<string> RunDockerAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new System.Diagnostics.ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new System.Diagnostics.Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Docker CLI could not be started for the approved MinIO restart check.");
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            _ = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException("Docker ownership check or controlled MinIO restart failed.");
            return output.Trim();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Docker CLI is unavailable; MinIO restart acceptance cannot run.");
        }
    }

    private static (XLWorkbook Workbook, IXLWorksheet Sheet, IReadOnlyDictionary<string, int> Columns) LoadSyntheticWorkbook(byte[] templateBytes)
    {
        var workbook = new XLWorkbook(new MemoryStream(templateBytes, writable: false));
        try
        {
            LegacyEmployeeImportWorkbook.RestoreInputHeaders(workbook);
            var sheet = workbook.Worksheet("Employees");
            var columns = sheet.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
            var requiredHeaders = new[]
            {
                "First Name *", "Last Name *", "Aadhaar Number *", "PAN *", "Date of Joining *",
                "Job Status *", "Employment Effective From *", "Department Code *", "Designation Code *",
                "Employment Change Reason *", "Employment Type *"
            };
            if (requiredHeaders.Any(header => !columns.ContainsKey(header)))
                throw new InvalidOperationException("Synthetic employee workbook is missing a required Employees header.");
            return (workbook, sheet, columns);
        }
        catch
        {
            workbook.Dispose();
            throw;
        }
    }

    private static void AddSyntheticRows(IXLWorksheet sheet, IReadOnlyDictionary<string, int> columns, string departmentCode, string designationCode, IReadOnlyList<string> firstNames, int uniqueSeed)
    {
        var today = DateTime.UtcNow.Date;
        for (var index = 0; index < firstNames.Count; index++)
        {
            var row = index + 2;
            void Text(string header, string value) => sheet.Cell(row, columns[header]).SetValue(value);
            Text("First Name *", firstNames[index]);
            Text("Last Name *", "Acceptance");
            Text("Aadhaar Number *", $"9{uniqueSeed:00000}{index + 1:000000}");
            Text("PAN *", $"SYNTH{(uniqueSeed + index) % 10000:0000}A");
            sheet.Cell(row, columns["Date of Joining *"]).SetValue(today);
            Text("Job Status *", "On Probation");
            sheet.Cell(row, columns["Employment Effective From *"]).SetValue(today);
            Text("Department Code *", departmentCode);
            Text("Designation Code *", designationCode);
            Text("Employment Change Reason *", "NewJoining");
            Text("Employment Type *", "FullTime");
        }
    }

    private static async Task ConfirmOverHttpAsync(EmployeeImportMySqlAcceptanceConfiguration c, ShardDescriptor shard,
        Guid tenantId, Guid userId, EmployeeBulkImportPreparationDto prepared, CancellationToken cancellationToken)
    {
        var phase = "host_create";
        try
        {
            using var host = new EmployeeImportF1ApiFactory(c, workerEnabled: false);
            phase = "client_create";
            using var client = host.CreateClientFor(shard.Host);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                TestTokens.Create(userId, tenantId, shard.TenantCode,
                    permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            phase = "confirm_request";
            HttpResponseMessage response;

            try
            {
                response = await client.PostAsJsonAsync("/api/employees/bulk-upload/confirm",
                    new { operationId = prepared.OperationId, confirmationToken = prepared.ConfirmationToken, confirm = true }, timeout.Token);
            }
            catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException("HTTP_CONFIRMATION_TIMEOUT", exception);
            }
            catch (HttpRequestException exception)
            {
                throw new InvalidOperationException("HTTP_CONFIRMATION_REQUEST_FAILED", exception);
            }
            phase = "confirm_response";
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.Accepted)
                {
                    var category = await SafeApiFailureCategoryAsync(response);
                    throw new InvalidOperationException($"HTTP_CONFIRMATION_STATUS_{(int)response.StatusCode}_{category}");
                }
            }
            phase = "replay_request";
            using var replay = await client.PostAsJsonAsync("/api/employees/bulk-upload/confirm",
                new { operationId = prepared.OperationId, confirmationToken = prepared.ConfirmationToken, confirm = true }, timeout.Token);
            phase = "replay_response";
            if (replay.StatusCode == HttpStatusCode.Accepted)
                throw new InvalidOperationException("HTTP_CONFIRMATION_REPLAY_ACCEPTED");
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("HTTP_CONFIRMATION_", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"HTTP_CONFIRMATION_PHASE_{phase}_{exception.GetType().Name}", exception);
        }
    }

    private static async Task<string> SafeApiFailureCategoryAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var message = document.RootElement.TryGetProperty("message", out var value)
                ? value.GetString() ?? string.Empty
                : string.Empty;
            if (message.Contains("authenticated tenant and user", StringComparison.OrdinalIgnoreCase)) return "AUTHENTICATED_USER_CONTEXT";
            if (message.Contains("tenant context", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("tenant id", StringComparison.OrdinalIgnoreCase)) return "TENANT_ID_REQUIRED";
            if (message.Contains("savechanges", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("saving changes", StringComparison.OrdinalIgnoreCase)) return "DATABASE_SAVE";
            if (message.Contains("catalog", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("resolve", StringComparison.OrdinalIgnoreCase)) return "CATALOG_RESOLUTION";
            if (message.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("authorized", StringComparison.OrdinalIgnoreCase)) return "AUTHORIZATION";
            if (message.Contains("tenant", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("workspace", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("shard", StringComparison.OrdinalIgnoreCase)) return "TENANT_CONTEXT";
            if (message.Contains("saving", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("database", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("update", StringComparison.OrdinalIgnoreCase)) return "SAVE_FAILURE";
            if (message.Contains("operation", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("confirmation", StringComparison.OrdinalIgnoreCase)) return "CONFIRMATION_SERVICE";
            return "UNHANDLED";
        }
        catch
        {
            return "UNREADABLE_ERROR_ENVELOPE";
        }
    }

    private static async Task<EmployeeImportOperationState> ReadOperationStateAsync(EmployeeImportMySqlAcceptanceConfiguration c,
        Guid tenantId, Guid userId, Guid operationId, CancellationToken cancellationToken)
    {
        await using var context = CreateTenantContext(c, c.TenantDatabase, new TestTenantContext(tenantId, userId));
        return await context.EmployeeImportOperations
            .Where(x => x.Id == operationId).Select(x => x.State).SingleAsync(cancellationToken);
    }

    private static async Task WaitForImportAsync(EmployeeImportMySqlAcceptanceConfiguration c, Guid tenantId, Guid userId, Guid operationId,
        Func<HrmsDbContext, EmployeeImportOperation, Task<bool>> condition, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        while (!timeout.IsCancellationRequested)
        {
            await using var context = CreateTenantContext(c, c.TenantDatabase, new TestTenantContext(tenantId, userId));
            var operation = await context.EmployeeImportOperations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == operationId, timeout.Token);
            if (operation is not null && await condition(context, operation)) return;
            await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
        }
        throw new TimeoutException("The isolated employee-import worker did not reach the expected deterministic state within 45 seconds.");
    }

    private static async Task ExpireLeaseAsync(EmployeeImportMySqlAcceptanceConfiguration c, Guid tenantId, Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var context = CreateTenantContext(c, c.TenantDatabase, new TestTenantContext(tenantId));
        var changed = await context.EmployeeImportOperations.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Id == operationId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.ClaimLeaseExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)), cancellationToken);
        if (changed != 1) throw new InvalidOperationException("Could not expire exactly the run-owned operation lease for recovery testing.");
    }

    private sealed class PauseAtRowStartInterceptor(int excelRow) : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var isTarget = eventData.Context?.ChangeTracker.Entries<EmployeeImportRow>().Any(entry =>
                entry.Entity.ExcelRowNumber == excelRow && entry.Entity.Status == EmployeeImportRowStatus.Processing) == true;
            if (isTarget)
            {
                Entered.TrySetResult();
                try
                {
                    await Release.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    CancellationObserved.TrySetResult();
                    throw;
                }
            }
            return result;
        }
    }

    internal sealed class AcceptanceCheckpointTracker(string resultPath, string runId, List<string> completedChecks)
    {
        public string? ActiveCheckpoint { get; private set; }
        public string? LastCompletedCheckpoint { get; private set; }

        public async Task RunAsync(string checkpoint, Func<Task> action)
        {
            await BeginAsync(checkpoint);
            await action();
            await CompleteAsync();
        }

        public Task BeginAsync(string checkpoint)
        {
            if (string.IsNullOrWhiteSpace(checkpoint) || checkpoint.Length > 80 ||
                checkpoint.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-'))
                throw new ArgumentException("Checkpoint identifiers must be sanitized ASCII identifiers.", nameof(checkpoint));
            ActiveCheckpoint = checkpoint;
            return PersistAsync();
        }

        public async Task CompleteAsync()
        {
            if (ActiveCheckpoint is null) throw new InvalidOperationException("No active acceptance checkpoint exists.");
            var completed = ActiveCheckpoint;
            LastCompletedCheckpoint = completed;
            ActiveCheckpoint = null;
            try
            {
                await PersistAsync();
            }
            catch
            {
                // The checkpoint that completed is still the operation most likely to have failed
                // if result persistence itself breaks. Never turn that into an empty diagnostic.
                ActiveCheckpoint = completed;
                throw;
            }
        }

        private Task PersistAsync() => WriteResultAsync(resultPath,
            new EmployeeImportMySqlRunResult(runId, "RUNNING", completedChecks,
                "Provider acceptance is in progress; owned databases remain run-scoped.", null,
                LastCompletedCheckpoint: LastCompletedCheckpoint,
                FailingCheckpoint: ActiveCheckpoint), CancellationToken.None);
    }

    private static async Task<(int ProcessedRows, int SuccessfulRows)> VerifyTenThousandRowScenarioAsync(
        EmployeeImportMySqlAcceptanceConfiguration c,
        HrmsDbContext db,
        IEmployeeBulkImportExecutionService execution,
        EmployeeBulkUploadValidationService validation,
        ShardDescriptor shardDescriptor,
        Guid tenantId,
        Guid seededUser,
        Tenant shard,
        TestTenantContext tenant,
        byte[] templateBytes,
        string department,
        string designation,
        CancellationToken ct)
    {
        const int totalRows = 10_000;
        var firstNames = Enumerable.Range(1, totalRows).Select(index => $"Synthetic10K{index:00000}").ToArray();
        var failedNames = new[] { firstNames[0], firstNames[4_998], firstNames[9_998] };
        using var workbook = new XLWorkbook(new MemoryStream(templateBytes));
        var sheet = workbook.Worksheet("Employees");
        var columns = sheet.Row(1).CellsUsed().ToDictionary(x => x.GetString(), x => x.Address.ColumnNumber);
        // Keep the Aadhaar generator at a five-digit seed so the final six-digit row suffix
        // remains exactly 12 digits through row 10,000.
        AddSyntheticRows(sheet, columns, department, designation, firstNames, 0);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        var workbookBytes = stream.ToArray();
        using var validationInput = new MemoryStream(workbookBytes, writable: false);
        var validationResult = await validation.ValidateAsync(validationInput, ct);
        if (!validationResult.Succeeded || validationResult.Value!.InvalidRows != 0)
        {
            var invalid = validationResult.Value?.Rows
                .Where(row => row.Status == "Invalid")
                .SelectMany(row => row.Issues.Select(issue => $"{row.RowNumber}:{issue.FieldName}:{issue.ErrorCode}"))
                .Take(8)
                .ToArray() ?? [];
            throw new InvalidOperationException($"F1_10K_VALIDATE_{validationResult.Status}_{validationResult.Value?.InvalidRows ?? -1}_{string.Join(',', invalid)}");
        }
        using var input = new MemoryStream(workbookBytes, writable: false);
        var prepared = await execution.PrepareAsync(input, "synthetic-10000-f1.xlsx", ct);
        if (!prepared.Succeeded || prepared.Value!.TotalRows != totalRows)
        {
            var fields = string.Join('|', prepared.Errors.Select(error => error.Field).Where(field => !string.IsNullOrWhiteSpace(field)).Distinct(StringComparer.Ordinal));
            throw new InvalidOperationException($"F1_10K_PREPARE_{prepared.Status}_{prepared.Value?.TotalRows ?? 0}_{fields}");
        }

        await ConfirmOverHttpAsync(c, shardDescriptor, tenantId, seededUser, prepared.Value, ct);
        var failureInterceptor = new FailEmployeeSaveInterceptor(failedNames);
        using var workerHost = new EmployeeImportF1ApiFactory(c, workerEnabled: true,
            shard.TenantCode, prepared.Value.OperationId, failureInterceptor);
        using var workerClient = workerHost.CreateClientFor(shard.Host);
        workerClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", TestTokens.Create(seededUser, tenantId, shard.TenantCode,
                permissions: [Permissions.Employee.Import, Permissions.Employee.Create, Permissions.EmployeeSensitive.Edit]));
        await WaitForImportAsync(c, tenantId, seededUser, prepared.Value.OperationId,
            (_, operation) => Task.FromResult(operation.State == EmployeeImportOperationState.PartiallyCompleted), ct);

        await using var verificationDb = CreateTenantContext(c, c.TenantDatabase, tenant);
        var imported = await verificationDb.Employees.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && firstNames.Contains(x.FirstName))
            .ToListAsync(ct);
        if (imported.Count != totalRows - failedNames.Length || imported.Select(x => x.FirstName).Distinct(StringComparer.Ordinal).Count() != imported.Count ||
            imported.Select(x => x.EmployeeCode).Where(x => x is not null).Distinct(StringComparer.Ordinal).Count() != imported.Count)
            throw new InvalidOperationException("The 10,000-row import did not create each valid employee exactly once with unique generated codes.");
        if (await verificationDb.Employees.IgnoreQueryFilters().AnyAsync(x => x.TenantId == tenantId && failedNames.Contains(x.FirstName), ct))
            throw new InvalidOperationException("A deliberately failed employee survived its row transaction; rollback was not verified.");

        var operation = await verificationDb.EmployeeImportOperations.IgnoreQueryFilters().SingleAsync(x => x.Id == prepared.Value.OperationId, ct);
        if (operation.TotalRows != totalRows || operation.SucceededRows != totalRows - 3 || operation.FailedRows != 3 || operation.SkippedRows != 0)
            throw new InvalidOperationException("The 10,000-row operation counters are not exactly 9,997 succeeded, 3 failed, 0 skipped.");
        if (await verificationDb.EmployeeImportRows.IgnoreQueryFilters().AnyAsync(x => x.OperationId == operation.Id && x.Status == EmployeeImportRowStatus.Pending, ct))
            throw new InvalidOperationException("The completed 10,000-row import left pending rows.");

        var statusPages = new List<EmployeeBulkImportRowResultDto>();
        for (var page = 1; page <= 10; page++)
        {
            using var response = await workerClient.GetAsync($"/api/employees/bulk-upload/{operation.Id:D}?resultPage={page}&resultPageSize=1000", ct);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"10,000-row status page {page} was not retrievable.");
            var envelope = await response.Content.ReadFromJsonAsync<ApiResponse<EmployeeBulkImportStatusDto>>(cancellationToken: ct)
                ?? throw new InvalidOperationException("10,000-row status response was empty.");
            if (envelope.Data is null || envelope.Data.ResultTotalRows != totalRows || envelope.Data.ResultTotalPages != 10 || envelope.Data.Rows.Count != 1000)
                throw new InvalidOperationException("10,000-row status pagination returned inaccurate totals.");
            statusPages.AddRange(envelope.Data.Rows);
        }
        var failedResults = statusPages.Where(x => x.Status == EmployeeImportRowStatus.Failed.ToString()).ToArray();
        if (statusPages.Count != totalRows || failedResults.Select(x => x.ExcelRowNumber).ToArray() is not [2, 5000, 10000] ||
            failedResults.Any(x => x.ErrorCode != "employee.create_failed" || string.IsNullOrWhiteSpace(x.Message) || x.Message.Contains("Synthetic", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The 10,000-row status response did not preserve the three specific sanitized failed-row outcomes.");

        using var csvResponse = await workerClient.GetAsync($"/api/employees/bulk-upload/{operation.Id:D}/failed-rows.csv", ct);
        if (!csvResponse.IsSuccessStatusCode) throw new InvalidOperationException("Failed-row CSV export was not available for the 10,000-row operation.");
        var csv = await csvResponse.Content.ReadAsStringAsync(ct);
        var csvLines = csv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (csvLines.Length != 4 || !csvLines[0].Contains("Excel Row", StringComparison.Ordinal) ||
            !csvLines.Any(x => x.StartsWith("2,Failed,", StringComparison.Ordinal)) ||
            !csvLines.Any(x => x.StartsWith("5000,Failed,", StringComparison.Ordinal)) ||
            !csvLines.Any(x => x.StartsWith("10000,Failed,", StringComparison.Ordinal)))
            throw new InvalidOperationException("Failed-row CSV export did not contain exactly the three durable failed rows.");

        return (operation.TotalRows, operation.SucceededRows);
    }

    private sealed class FailEmployeeSaveInterceptor(params string[] firstNames) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var fail = eventData.Context?.ChangeTracker.Entries<Employee>().Any(entry =>
                entry.State == EntityState.Added && firstNames.Contains(entry.Entity.FirstName, StringComparer.Ordinal)) == true;
            if (fail) throw new InvalidOperationException("Synthetic F1 employee persistence failure.");
            return ValueTask.FromResult(result);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static AWSCredentials StaticAcceptanceCredentials(EmployeeImportStorageOptions options)
    {
        if (options.CredentialMode != EmployeeImportStorageCredentialMode.Static ||
            string.IsNullOrWhiteSpace(options.AccessKey) || string.IsNullOrWhiteSpace(options.SecretKey))
            throw new InvalidOperationException("F1 requires explicit static disposable MinIO credentials; external/default credential chains are disabled.");
        return new BasicAWSCredentials(options.AccessKey, options.SecretKey);
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try { await action(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message);
    }

    private static HrmsDbContext CreateTenantContext(EmployeeImportMySqlAcceptanceConfiguration c, string db, TestTenantContext? tenant = null) =>
        new(new DbContextOptionsBuilder<HrmsDbContext>().UseMySQL(Connection(c, db), x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations")).Options,
            tenant ?? new TestTenantContext());
    private static HrmsCatalogDbContext CreateCatalogContext(EmployeeImportMySqlAcceptanceConfiguration c, string db) =>
        new(new DbContextOptionsBuilder<HrmsCatalogDbContext>().UseMySQL(ApplicationConnection(c, db), x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlCatalogMigrations")).Options);
    private static string Connection(EmployeeImportMySqlAcceptanceConfiguration c, string db)
        => ApplicationConnection(c, db);
    private static string ApplicationConnection(EmployeeImportMySqlAcceptanceConfiguration c, string db)
        => EmployeeImportMySqlCredentialAdapter.ApplicationConnection(c, db);
    private static async Task<MySqlConnection> OpenAdminAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct)
    {
        var connection = new MySqlConnection(EmployeeImportMySqlCredentialAdapter.Connection(c, "mysql"));
        await connection.OpenAsync(ct);
        return connection;
    }
    private static Task<MySqlConnection> OpenInspectionAsync(EmployeeImportMySqlAcceptanceConfiguration c, CancellationToken ct) =>
        c.DatabaseMode == EmployeeImportDatabaseMode.AdoptExistingEmpty
            ? OpenAsync(ApplicationConnection(c, "mysql"), ct)
            : OpenAdminAsync(c, ct);
    private static Task<MySqlConnection> OpenDatabaseAsync(EmployeeImportMySqlAcceptanceConfiguration c, string db, CancellationToken ct) => OpenAsync(Connection(c, db), ct);
    private static async Task<MySqlConnection> OpenAsync(string value, CancellationToken ct) { var connection = new MySqlConnection(value); await connection.OpenAsync(ct); return connection; }
    private static async Task<object?> ScalarAsync(MySqlConnection connection, string sql, CancellationToken ct) { await using var command = connection.CreateCommand(); command.CommandText = sql; return await command.ExecuteScalarAsync(ct); }
    private static async Task<string> ReadOwnershipMarkerAsync(EmployeeImportMySqlAcceptanceConfiguration c, string db, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(c, db, ct);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Marker FROM `__HRMS_EmployeeImportF1_Ownership` WHERE Id=1";
        return Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
    private static async Task DropDatabaseAsync(EmployeeImportMySqlAcceptanceConfiguration c, string db, CancellationToken ct)
    {
        ValidateIdentifier(db); await using var connection = await OpenAdminAsync(c, ct);
        await using var command = connection.CreateCommand(); command.CommandText = $"DROP DATABASE `{db}`"; await command.ExecuteNonQueryAsync(ct);
    }
    private static void ValidateIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new InvalidOperationException("Invalid database identifier; refusing provider operation.");
    }
    private static bool IsApproved(IReadOnlyDictionary<string, string?> values, string key) => values.TryGetValue(key, out var value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    private static async Task WriteResultAsync(string path, EmployeeImportMySqlRunResult result, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(result,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }), ct);
    }

    private sealed class AcceptanceHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "HRMS.Tests.EmployeeImportF1";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(AppContext.BaseDirectory);
    }

    private sealed class AcceptanceAuthorization(params string[] permissions) : ICurrentAuthorizationContext
    {
        private readonly HashSet<string> granted = permissions.ToHashSet(StringComparer.Ordinal);
        public bool HasAnyPermission(params string[] requested) => requested.Any(granted.Contains);
    }
}

internal static class EmployeeImportAcceptanceMasterData
{
    public static async Task<string> ResolveDepartmentAsync(HrmsDbContext db, Guid tenantId, CancellationToken ct)
    {
        var code = await db.Departments.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive)
            .OrderBy(x => x.Code)
            .Select(x => x.Code)
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(code))
            return code;

        var syntheticCode = $"F1SYN-DEPT-{tenantId:N}"[..20];
        db.Departments.Add(new Department
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Code = syntheticCode,
            Name = "F1 Synthetic Department",
            Description = "Disposable employee-import acceptance master data.",
            IsActive = true
        });
        await db.SaveChangesAsync(ct);

        var resolved = await db.Departments.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive && x.Code == syntheticCode)
            .Select(x => x.Code)
            .SingleOrDefaultAsync(ct);
        return resolved ?? throw new InvalidOperationException("Synthetic acceptance tenant has no active department after disposable provisioning.");
    }

    public static async Task<string> ResolveDesignationAsync(HrmsDbContext db, Guid tenantId, CancellationToken ct)
    {
        var code = await db.Designations.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive)
            .OrderBy(x => x.Code)
            .Select(x => x.Code)
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(code))
            return code;

        var syntheticCode = $"F1SYN-DES-{tenantId:N}"[..20];
        db.Designations.Add(new Designation
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Code = syntheticCode,
            Name = "F1 Synthetic Designation",
            Description = "Disposable employee-import acceptance master data.",
            IsActive = true
        });
        await db.SaveChangesAsync(ct);

        var resolved = await db.Designations.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.IsActive && x.Code == syntheticCode)
            .Select(x => x.Code)
            .SingleOrDefaultAsync(ct);
        return resolved ?? throw new InvalidOperationException("Synthetic acceptance tenant has no active designation after disposable provisioning.");
    }
}

internal sealed class EmployeeImportPreparationDiagnosticsState
{
    public EmployeeImportPreparationDiagnostic? Value { get; set; }
}

internal static class EmployeeImportPreparationDiagnostics
{
    private static readonly HashSet<string> AllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "workbook", "Employees", "First Name *", "Last Name *", "Aadhaar Number *", "PAN *",
        "Date of Joining *", "Job Status *", "Employment Effective From *", "Department Code *",
        "Designation Code *", "Employment Change Reason *", "Employment Type *", "employee", "tenant",
        "authorization", "storage", "database"
    };

    public static EmployeeImportPreparationDiagnostic FromValidation(Result<EmployeeBulkUploadValidationResult> result) =>
        new(
            result.Status.ToString(),
            result.Succeeded ? "WorkbookValidationSucceeded" : Category(result.Status),
            result.Succeeded ? "WORKBOOK_VALIDATION_SUCCESS" : $"WORKBOOK_VALIDATION_{result.Status.ToString().ToUpperInvariant()}",
            Fields(result.Errors),
            result.Value?.Preview.TotalRows,
            result.Value?.ValidatedRows.Count);

    public static EmployeeImportPreparationDiagnostic FromPreparation(Result<EmployeeBulkImportPreparationDto> result, int? expectedRows) =>
        new(
            result.Status.ToString(),
            Category(result.Status),
            $"PREPARE_{result.Status.ToString().ToUpperInvariant()}",
            Fields(result.Errors),
            expectedRows,
            result.Value?.TotalRows);

    private static string Category(ResultStatus status) => status switch
    {
        ResultStatus.ValidationFailed => "WorkbookValidation",
        ResultStatus.Unauthorized or ResultStatus.Forbidden => "Authorization",
        ResultStatus.Conflict => "PreparationPersistenceConflict",
        ResultStatus.ServiceUnavailable => "PreparationStorageUnavailable",
        _ => "PreparationFailure"
    };

    private static IReadOnlyList<string> Fields(IReadOnlyList<ValidationError>? errors) =>
        (errors ?? []).Select(x => x.Field)
            .Where(x => AllowedFields.Contains(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

public sealed record EmployeeImportPreparationDiagnostic(
    string ResultStatus,
    string Category,
    string StableCode,
    IReadOnlyList<string> ValidationFields,
    int? ExpectedRows,
    int? ActualRows);

public sealed record EmployeeImportMySqlRunResult(
    string RunId,
    string Status,
    IReadOnlyList<string> CompletedChecks,
    string Notes,
    EmployeeImportMySqlFailureDiagnostic? Failure = null,
    int? ProcessedRows = null,
    int? SuccessfulRows = null,
    string? LastCompletedCheckpoint = null,
    string? FailingCheckpoint = null);
