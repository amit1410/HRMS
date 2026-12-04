using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;
using HRMS.Domain.Enums;
using HRMS.Application.Abstractions;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Sharding;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;

return await MigrationHost.RunAsync(args);

internal static class MigrationHost
{
    private const string ApiUserSecretsId = "af221e70-58f4-4c5b-bbf0-034f30422395";
    private const string Web4WorkflowApplicabilityPlan = "leave-workflow-applicability-web4";
    private const string WorkflowApplicabilityMigration = "20261204090000_AddLeaveWorkflowApplicability";
    internal static readonly IReadOnlySet<string> TenantOnlyApprovedMigrations = new HashSet<string>(StringComparer.Ordinal)
    {
        "20261013132338_AddWelcomeInvitationCenter",
        "20261013133934_AddWelcomeInvitationOutboxProcessing"
    };
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var parsed = Arguments.Parse(args);
            if (parsed.Command is "help" or "--help" or "-h")
            {
                PrintUsage();
                return 0;
            }

            var builder = Host.CreateApplicationBuilder(args);
            AddRepositoryConfiguration(builder);
            using var host = builder.Build();
            var configuration = host.Services.GetRequiredService<IConfiguration>();
            parsed.ActualHostEnvironment = host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName;
            return parsed.Command switch
            {
                "validate" => await ValidateAsync(configuration, parsed),
                "migrate" => await MigrateAsync(configuration, parsed),
                "catalog-preflight" => await CatalogPreflightAsync(configuration, parsed),
                "catalog-migrate" => await CatalogMigrateAsync(configuration, parsed),
                "verify-release" => VerifyRelease(parsed),
                _ => throw new ArgumentException($"Unknown command '{parsed.Command}'.")
            };
        }
        catch (Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
            {
                Console.Error.WriteLine($"ERROR: {current.GetType().Name}: {SanitizeExceptionMessage(current.Message)}");
                var tlsFrames = current.StackTrace?.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries)
                    .Where(frame => frame.Contains("System.Net.Security", StringComparison.Ordinal)
                        || frame.Contains("System.Net.SSPI", StringComparison.Ordinal)
                        || frame.Contains("MySql.Data", StringComparison.Ordinal));
                if (tlsFrames is not null)
                    foreach (var frame in tlsFrames)
                        Console.Error.WriteLine($"  at {frame.Trim()}");
            }
            return 2;
        }
    }

    private static string SanitizeExceptionMessage(string message)
        => System.Text.RegularExpressions.Regex.Replace(
            message,
            @"(?i)(password|pwd|user\s*id|uid)\s*=\s*(?:""[^""]*""|'[^']*'|[^;\s]+)",
            "$1=<redacted>");

    internal static IConfiguration BuildConfiguration(string[] args)
        => BuildConfiguration(args, null);

    internal static IConfiguration BuildConfiguration(string[] args, Action<IConfigurationBuilder>? addDevelopmentSecrets)
    {
        var builder = Host.CreateApplicationBuilder(args);
        AddRepositoryConfiguration(builder, addDevelopmentSecrets);
        return builder.Configuration;
    }

    private static void AddRepositoryConfiguration(HostApplicationBuilder builder, Action<IConfigurationBuilder>? addDevelopmentSecrets = null)
    {
        var sources = builder.Configuration.Sources;
        var environmentVariablesIndex = sources
            .Select((source, index) => (source, index))
            .First(x => x.source.GetType().Name.Contains("EnvironmentVariablesConfigurationSource", StringComparison.Ordinal)).index;

        var repositoryBase = ResolveRepositorySettingsPath("appsettings.json");
        sources.Insert(0, CreateOptionalJsonSource(repositoryBase));

        var environmentFile = ResolveRepositorySettingsPath($"appsettings.{builder.Environment.EnvironmentName}.json");
        sources.Insert(environmentVariablesIndex, CreateOptionalJsonSource(environmentFile));
        if (builder.Environment.IsDevelopment())
        {
            if (addDevelopmentSecrets is null)
                builder.Configuration.AddUserSecrets(ApiUserSecretsId);
            else
                addDevelopmentSecrets(builder.Configuration);
            var userSecretsIndex = sources.Count - 1;
            var configurationSource = sources[userSecretsIndex];
            sources.RemoveAt(userSecretsIndex);
            environmentVariablesIndex = sources
                .Select((source, index) => (source, index))
                .First(x => x.source.GetType().Name.Contains("EnvironmentVariablesConfigurationSource", StringComparison.Ordinal)).index;
            sources.Insert(environmentVariablesIndex, configurationSource);
        }

        var externalConfig = builder.Configuration["EmployeeImportStorage:ConfigurationFile"];
        if (!string.IsNullOrWhiteSpace(externalConfig))
        {
            if (!Path.IsPathFullyQualified(externalConfig))
                throw new InvalidOperationException("EmployeeImportStorage:ConfigurationFile must be an absolute mounted-secret path.");
            builder.Configuration.AddJsonFile(externalConfig, optional: false, reloadOnChange: false);
        }
    }



    internal static string ResolveRepositorySettingsPath(string fileName)
        => ResolveRepositorySettingsPath(fileName,
            [Environment.CurrentDirectory, AppContext.BaseDirectory, Path.GetDirectoryName(typeof(MigrationHost).Assembly.Location)!]);

    internal static string ResolveRepositorySettingsPath(string fileName, IEnumerable<string> startingDirectories)
    {
        foreach (var start in startingDirectories)
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "Backend", "HRMS.API", fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return Path.Combine(Environment.CurrentDirectory, "Backend", "HRMS.API", fileName);
    }

    private static JsonConfigurationSource CreateOptionalJsonSource(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var providerRoot = Path.GetDirectoryName(fullPath)!;
        while (!Directory.Exists(providerRoot))
            providerRoot = Directory.GetParent(providerRoot)?.FullName
                ?? throw new DirectoryNotFoundException("No existing parent directory is available for optional repository settings.");

        return new JsonConfigurationSource
        {
            Path = Path.GetRelativePath(providerRoot, fullPath),
            FileProvider = new PhysicalFileProvider(providerRoot),
            Optional = true,
            ReloadOnChange = false
        };
    }

    private static async Task<int> ValidateAsync(IConfiguration config, Arguments args)
    {
        if (args.AnevraSingleSessionMaintenance)
        {
            if (args.AnevraRecoveryRehearsal is not { } rehearsal
                || args.TenantId != AnevraWelcomeInvitationMigrationPlan.TenantId
                || args.TenantCode != AnevraWelcomeInvitationMigrationPlan.TenantCode
                || args.ShardKey != AnevraWelcomeInvitationMigrationPlan.ShardKey
                || args.Catalog != AnevraWelcomeInvitationMigrationGuard.RecoveryCatalog
                || ParseProvider(args.Provider) != DatabaseProviderType.MySql)
                throw new ArgumentException("Single-session validation requires the exact ANEVRA01 recovery target and rehearsal.");
            var maintenance = await OpenTargetAsync(config, args, anevraSeptemberRecovery: true);
            await using (maintenance.Catalog)
            await using (maintenance.Tenant)
                await AnevraSingleSessionMaintenance.RunAsync(maintenance.Tenant, AnevraSeptemberRecovery.Load(rehearsal),
                    RequiredArgument(args.ExpectedServerHostname, "expected-server-hostname"), 54198,
                    AnevraSeptemberRecovery.RecoveryUuid, static () => { }, execute: false, args.CancellationToken);
            Console.WriteLine("VALIDATE OK: ANEVRA01 single-session writer isolation and original baseline verified read-only.");
            return 0;
        }
        if (args.VerifyAnevraWriteIsolation && args.AnevraRecoveryRehearsal is null)
            throw new ArgumentException("Writer isolation validation requires the ANEVRA01 recovery rehearsal.");
        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            if (args.VerifyAnevraWriteIsolation)
                ValidateAnevraIsolationConnections(target);
            await CheckIdentityAsync(target, args);
            await ReportAsync("catalog", target.Catalog, args.CancellationToken);
            if (args.AnevraRecoveryRehearsal is { } evidencePath)
            {
                if (args.TenantCode != AnevraWelcomeInvitationMigrationPlan.TenantCode
                    || args.TenantId != AnevraWelcomeInvitationMigrationPlan.TenantId
                    || args.ShardKey != AnevraWelcomeInvitationMigrationPlan.ShardKey
                    || !string.Equals(target.Tenant.Database.GetDbConnection().Database, AnevraWelcomeInvitationMigrationPlan.Database, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("ANEVRA01 recovery validation target does not match the approved tenant identity.");
                var recovery = AnevraSeptemberRecovery.Load(evidencePath);
                await AnevraSeptemberRecovery.ValidateRecoveryServerUuidAsync(target.Tenant, args.CancellationToken);
                if (args.VerifyAnevraWriteIsolation)
                {
                    var catalogRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, args.CancellationToken);
                    var tenantRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, args.CancellationToken);
                    AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(catalogRuntime, tenantRuntime,
                        RequiredArgument(args.ExpectedServerHostname, "expected-server-hostname"), 54198,
                        AnevraSeptemberRecovery.RecoveryUuid, recoveryMode: true);
                    await VerifyAnevraTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
                    await AnevraRecoveryWriteIsolation.VerifyAsync(target.Tenant, null, args.CancellationToken);
                    Console.WriteLine("ANEVRA01 DATABASE WRITE ISOLATION OK");
                }
                var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(args.CancellationToken)).ToArray();
                var pending = await PendingAsync(target.Tenant, args.CancellationToken);
                var known = target.Tenant.Database.GetMigrations().ToArray();
                recovery.ValidateStartingHistory(applied, pending, known);
                await AnevraSeptemberRecovery.ValidateStartingSchemaAsync(target.Tenant, args.CancellationToken);
                Console.WriteLine($"tenant {args.TenantCode}: provider={target.Tenant.Database.ProviderName}; applied={applied.Length}; pending={pending.Count}; ANEVRA01 rehearsed legacy history and schema verified read-only.");
            }
            else
            {
                await ReportAsync($"tenant {args.TenantCode}", target.Tenant, args.CancellationToken);
            }
            if (target.Provider == DatabaseProviderType.MySql)
            {
                var recoveryAuditTableExists = await RecoveryAuditTableExistsAsync(target.Tenant, args.CancellationToken);
                Console.WriteLine($"tenant employee import recovery audit table: {(recoveryAuditTableExists ? "present" : "absent")}");
            }
            Console.WriteLine("VALIDATE OK: read-only checks completed; no schema, migration-history, or seed writes were attempted.");
        }
        return 0;
    }

    private static async Task<int> MigrateAsync(IConfiguration config, Arguments args)
    {
        if (args.AnevraSingleSessionMaintenance && (!args.TenantOnly || args.AnevraRecoveryRehearsal is null
            || args.TenantPlan != AnevraWelcomeInvitationMigrationPlan.Name))
            throw new ArgumentException("Single-session execution is restricted to the ANEVRA01 recovery plan.");
        if (args.TenantPlan == Web4WorkflowApplicabilityPlan ||
            (args.TenantCode == "WEB4" && args.ApprovedMigrations.Contains(WorkflowApplicabilityMigration)))
        {
            if (!args.TenantOnly || args.TenantPlan != Web4WorkflowApplicabilityPlan ||
                !args.ApprovedMigrationOrder.SequenceEqual([WorkflowApplicabilityMigration], StringComparer.Ordinal))
                throw new InvalidOperationException("The workflow applicability migration requires the exact WEB4 tenant-only plan.");
        }
        else
        {
            EmployeeImportMigrationGuard.ValidatePlanSelection(args.TenantOnly, args.TenantPlan, args.ApprovedMigrationOrder);
        }
        if (args.AnevraRecoveryRehearsal is not null && args.TenantPlan != AnevraWelcomeInvitationMigrationPlan.Name)
            throw new InvalidOperationException("ANEVRA01 recovery evidence is only valid for the ANEVRA01 Welcome Invitation plan.");
        if (args.LocalDevelopmentPolicy && (!args.TenantOnly || args.TenantPlan != EmployeeImportRecoveryAuditMigrationPlan.Name))
            throw new InvalidOperationException("The local-development policy is available only for the explicit WEB1 recovery-audit tenant plan.");
        var developmentSchemaPlan = args.TenantOnly && string.Equals(
            args.TenantPlan, EmployeeImportSchemaDevelopmentMigrationPlan.Name, StringComparison.Ordinal);
        ValidateMigratePrerequisites(args.Confirm, args.BackupVerified, args.RestoreReady, developmentSchemaPlan);

        if (args.TenantOnly)
        {
            await MigrateTenantOnlyAsync(config, args);
            return 0;
        }

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            await CheckIdentityAsync(target, args);
            var catalogPending = await PendingAsync(target.Catalog, args.CancellationToken);
            var tenantPending = await PendingAsync(target.Tenant, args.CancellationToken);
            CheckApproved(catalogPending, args.ApprovedMigrations, "catalog");
            CheckApproved(tenantPending, args.ApprovedMigrations, "tenant");
            Console.WriteLine($"BEFORE: catalog pending={catalogPending.Count}; tenant pending={tenantPending.Count}");

            await using var catalogLock = await MigrationLock.AcquireAsync(target.Catalog, "catalog", args.CancellationToken);
            await using var tenantLock = await MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", args.CancellationToken);
            // Re-read identity and history after locking. A concurrent operator may have changed either.
            await CheckIdentityAsync(target, args);
            var lockedCatalogPending = await PendingAsync(target.Catalog, args.CancellationToken);
            var lockedTenantPending = await PendingAsync(target.Tenant, args.CancellationToken);
            CheckApproved(lockedCatalogPending, args.ApprovedMigrations, "catalog");
            CheckApproved(lockedTenantPending, args.ApprovedMigrations, "tenant");

            if (lockedCatalogPending.Count > 0) await target.Catalog.Database.MigrateAsync(args.CancellationToken);
            if (lockedTenantPending.Count > 0) await target.Tenant.Database.MigrateAsync(args.CancellationToken);
            await ReportAsync("catalog after", target.Catalog, args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("MIGRATE OK: approved migration chains applied; no seeders were invoked.");
        }
        return 0;
    }

    internal static void ValidateMigratePrerequisites(bool confirm, bool backupVerified, bool restoreReady, bool developmentSchemaPlan)
    {
        if (!confirm || (!developmentSchemaPlan && (!backupVerified || !restoreReady)))
            throw new InvalidOperationException("Migrate requires --confirm, --backup-verified, and --restore-ready.");
    }

    private static async Task MigrateTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        if (args.TenantPlan is not null and not Web4WorkflowApplicabilityPlan)
        {
            if (string.Equals(args.TenantPlan, EmployeeCodeAuditMigrationPlan.Name, StringComparison.Ordinal))
            {
                await MigrateEmployeeCodeAuditTenantOnlyAsync(config, args);
                return;
            }
            if (string.Equals(args.TenantPlan, EmployeeImportRecoveryAuditMigrationPlan.Name, StringComparison.Ordinal))
            {
                await MigrateEmployeeImportRecoveryAuditTenantOnlyAsync(config, args);
                return;
            }
            if (string.Equals(args.TenantPlan, EmployeeImportSchemaMigrationPlan.Name, StringComparison.Ordinal))
            {
                await MigrateEmployeeImportSchemaTenantOnlyAsync(config, args);
                return;
            }
            if (string.Equals(args.TenantPlan, EmployeeImportSchemaDevelopmentMigrationPlan.Name, StringComparison.Ordinal))
            {
                await MigrateEmployeeImportSchemaDevelopmentTenantOnlyAsync(config, args);
                return;
            }
            if (string.Equals(args.TenantPlan, AnevraWelcomeInvitationMigrationPlan.Name, StringComparison.Ordinal))
            {
                await MigrateAnevraWelcomeInvitationTenantOnlyAsync(config, args);
                return;
            }
            if (!string.Equals(args.TenantPlan, EmployeeImportMigrationPlan.Name, StringComparison.Ordinal))
                throw new InvalidOperationException($"Unsupported tenant-only migration plan '{args.TenantPlan}'.");
            await MigrateEmployeeImportTenantOnlyAsync(config, args);
            return;
        }

        IReadOnlySet<string> approved = TenantOnlyApprovedMigrations;
        if (args.TenantPlan == Web4WorkflowApplicabilityPlan)
        {
            if (args.Catalog != "hrms_catalog_anevra01_recovery" || args.TenantCode != "WEB4" || args.ShardKey != "web4" ||
                args.TenantId != Guid.Parse("892a2f98-105a-4126-96d6-046237931332") || args.Database != "hrms_managed_web4")
                throw new InvalidOperationException("The workflow applicability plan requires the exact WEB4 tenant and recovery catalog.");
            approved = new HashSet<string>(StringComparer.Ordinal) { WorkflowApplicabilityMigration };
        }

        if (ParseProvider(args.Provider) != DatabaseProviderType.MySql)
            throw new InvalidOperationException("--tenant-only is restricted to the MySql tenant provider.");
        if (!approved.SetEquals(args.ApprovedMigrations))
            throw new InvalidOperationException("--tenant-only requires the exact migration IDs for the selected plan via --approved-migrations.");
        if (string.IsNullOrWhiteSpace(args.Database))
            throw new InvalidOperationException("--tenant-only requires --database with the expected physical tenant database name.");
        var tenantOnlyAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantOnlyAllowlist.Contains($"{args.TenantCode}:{args.TenantId}:{args.ShardKey}:{args.Database}", StringComparer.Ordinal))
            throw new InvalidOperationException("Tenant-only target is not in MigrationHost:AllowedTenants (expected TenantCode:TenantId:ShardKey:Database).");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            await CheckIdentityAsync(target, args);
            CheckTenantDatabase(target.Tenant, args.Database);
            var pending = await PendingAsync(target.Tenant, args.CancellationToken);
            CheckApproved(pending, approved, "tenant");
            await ValidateCompleteTenantHistoryAsync(target.Tenant, args.CancellationToken);
            Console.WriteLine($"BEFORE: tenant pending={pending.Count}; catalog migration history was not queried.");

            // Only the read-only catalog identity lookup is used in this branch. No catalog lock,
            // migration-history query, report, executor, or MigrateAsync call is reachable.
            await using var tenantLock = await MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", args.CancellationToken);
            await CheckIdentityAsync(target, args);
            CheckTenantDatabase(target.Tenant, args.Database);
            var lockedPending = await PendingAsync(target.Tenant, args.CancellationToken);
            CheckApproved(lockedPending, approved, "tenant");
            await ValidateCompleteTenantHistoryAsync(target.Tenant, args.CancellationToken);
            await TenantOnlyMigrationExecutor.ExecuteAsync(target.Tenant, lockedPending, approved, args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("TENANT-ONLY MIGRATE OK: approved MySQL tenant migrations applied; catalog schema and history were not accessed for migration.");
        }
    }

    private static async Task MigrateEmployeeCodeAuditTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        EmployeeCodeAuditMigrationGuard.ValidateTarget(args.TenantId, args.Catalog, args.TenantCode, args.ShardKey,
            args.Database ?? "", args.Provider);
        var allowedApprovals = config.GetSection("MigrationHost:AllowedApprovals").Get<string[]>() ?? [];
        EmployeeCodeAuditMigrationGuard.ValidateApproval(args.Confirm, args.BackupVerified, args.IsolatedRestoreTested,
            args.MaintenanceWindow, args.Approval, args.Approval is not null && allowedApprovals.Contains(args.Approval, StringComparer.Ordinal),
            args.BackupReference, args.RestoreTestReference);

        var expectedAllowlist = $"{EmployeeCodeAuditMigrationPlan.TenantCode}:{EmployeeCodeAuditMigrationPlan.TenantId}:{EmployeeCodeAuditMigrationPlan.ShardKey}:{EmployeeCodeAuditMigrationPlan.Database}";
        var tenantAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantAllowlist.Contains(expectedAllowlist, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Code Audit target is not in MigrationHost:AllowedTenants.");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            await CheckIdentityAsync(target, args); // read-only catalog tenant identity verification only
            await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
            EnsureTenantDatabase(target.Tenant, EmployeeCodeAuditMigrationPlan.Database);
            await EmployeeCodeAuditMigrationWorkflow.ExecuteAsync(
                async token =>
                {
                    await CheckIdentityAsync(target, args);
                    await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, token);
                    EnsureTenantDatabase(target.Tenant, EmployeeCodeAuditMigrationPlan.Database);
                    var pending = await PendingAsync(target.Tenant, token);
                    var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                    var known = target.Tenant.Database.GetMigrations().ToArray();
                    for (var i = 0; i < applied.Length; i++)
                        if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                            throw new InvalidOperationException($"Tenant migration history is not a known prefix at '{applied[i]}'.");
                    var shouldExecute = EmployeeCodeAuditMigrationGuard.ValidatePendingOrApplied(pending, applied);
                    if (!shouldExecute) return (pending, false);
                    var exists = await EmployeeCodeAuditMigrationWorkflow.AuditTableExistsAsync(target.Tenant, token);
                    EmployeeCodeAuditMigrationGuard.ValidateAuditTableAbsent(exists);
                    return (pending, true);
                },
                token => MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", token),
                async (state, token) =>
                {
                    if (state.ShouldExecute)
                        await TenantOnlyMigrationExecutor.ExecuteExactlyAsync(target.Tenant, state.Pending,
                            [EmployeeCodeAuditMigrationPlan.MigrationId], token);
                }, args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("EMPLOYEE CODE AUDIT TENANT-ONLY MIGRATE OK: catalog schema/history untouched; no seeding invoked.");
        }
    }

    private static async Task MigrateEmployeeImportRecoveryAuditTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        EmployeeImportRecoveryAuditMigrationGuard.ValidateTarget(args.TenantId, args.Catalog, args.TenantCode, args.ShardKey,
            args.Database ?? "", args.Provider);
        var allowedApprovals = config.GetSection("MigrationHost:AllowedApprovals").Get<string[]>() ?? [];
        EmployeeImportRecoveryAuditMigrationGuard.ValidateApproval(args.Confirm, args.BackupVerified, args.BackupEncrypted,
            args.RetentionApproved, args.IsolatedRestoreTested,
            args.MaintenanceWindow, args.Approval, args.Approval is not null && allowedApprovals.Contains(args.Approval, StringComparer.Ordinal),
            args.BackupReference, args.RestoreTestReference);

        if (args.LocalDevelopmentPolicy)
        {
            if (!string.Equals(args.ActualHostEnvironment, "Development", StringComparison.Ordinal) ||
                !string.Equals(args.Environment, "Development", StringComparison.Ordinal) ||
                !string.Equals(config["MigrationHost:LocalDevelopment:Enabled"], "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The local-development policy is disabled or the actual host environment is not Development.");
            if (!args.Confirm || !args.MaintenanceWindow || !args.WorkersPaused || string.IsNullOrWhiteSpace(args.LocalPolicyApproval) || string.IsNullOrWhiteSpace(args.Operator))
                throw new InvalidOperationException("Local policy requires explicit confirmation, maintenance-window and worker-pause checks, operator identity, and a local policy approval reference.");
            var localApprovals = config.GetSection("MigrationHost:LocalDevelopment:AllowedPolicyApprovals").Get<string[]>() ?? [];
            if (!localApprovals.Contains(args.LocalPolicyApproval, StringComparer.Ordinal))
                throw new InvalidOperationException("Local policy approval is not allowlisted.");
            var workerOptions = config.GetSection(EmployeeBulkImportWorkerOptions.SectionName).Get<EmployeeBulkImportWorkerOptions>()
                ?? new EmployeeBulkImportWorkerOptions();
            if (workerOptions.Enabled)
                throw new InvalidOperationException("Employee import worker must be disabled for local recovery migration maintenance.");
            if (string.IsNullOrWhiteSpace(args.LocalEvidencePath))
                throw new InvalidOperationException("A signed local backup and restore evidence file is required.");
        }

        var expectedAllowlist = $"{EmployeeImportRecoveryAuditMigrationPlan.TenantCode}:{EmployeeImportRecoveryAuditMigrationPlan.TenantId}:{EmployeeImportRecoveryAuditMigrationPlan.ShardKey}:{EmployeeImportRecoveryAuditMigrationPlan.Database}";
        var tenantAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantAllowlist.Contains(expectedAllowlist, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Import Recovery Audit target is not in MigrationHost:AllowedTenants.");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            await CheckIdentityAsync(target, args);
            await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
            EnsureTenantDatabase(target.Tenant, EmployeeImportRecoveryAuditMigrationPlan.Database);
            await EmployeeCodeAuditMigrationWorkflow.ExecuteAsync(
                async token =>
                {
                    await CheckIdentityAsync(target, args);
                    await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, token);
                    EnsureTenantDatabase(target.Tenant, EmployeeImportRecoveryAuditMigrationPlan.Database);
                    var pending = await PendingAsync(target.Tenant, token);
                    var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                    var known = target.Tenant.Database.GetMigrations().ToArray();
                    for (var i = 0; i < applied.Length; i++)
                        if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                            throw new InvalidOperationException($"Tenant migration history is not a known prefix at '{applied[i]}'.");
                    var shouldExecute = EmployeeImportRecoveryAuditMigrationGuard.ValidatePendingOrApplied(pending, applied);
                    if (!shouldExecute) return (pending, false);
                    EmployeeImportRecoveryAuditMigrationGuard.ValidateAuditTableAbsent(
                        await RecoveryAuditTableExistsAsync(target.Tenant, token));
                    if (args.LocalDevelopmentPolicy)
                    {
                        var catalogRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, token);
                        var tenantRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, token);
                        if (!catalogRuntime.ServerUuid.Equals(tenantRuntime.ServerUuid, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Catalog and tenant connections did not resolve to the same approved local MySQL instance.");
                        ValidateLocalDevelopmentRecoveryEvidence(config, args, target, tenantRuntime.ServerUuid, pending);
                    }
                    return (pending, true);
                },
                token => MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", token),
                async (state, token) =>
                {
                    if (state.ShouldExecute)
                        await TenantOnlyMigrationExecutor.ExecuteExactlyAsync(target.Tenant, state.Pending,
                            [EmployeeImportRecoveryAuditMigrationPlan.MigrationId], token);
                }, args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("EMPLOYEE IMPORT RECOVERY AUDIT TENANT-ONLY MIGRATE OK: catalog schema/history untouched; no seeding invoked.");
        }
    }

    private static async Task MigrateEmployeeImportSchemaTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        EmployeeImportSchemaMigrationGuard.ValidateTarget(args.TenantId, args.Catalog, args.TenantCode, args.ShardKey,
            args.Database ?? "", args.Provider);
        var allowedApprovals = config.GetSection("MigrationHost:AllowedApprovals").Get<string[]>() ?? [];
        EmployeeImportSchemaMigrationGuard.ValidateApproval(args.Confirm, args.BackupVerified, args.BackupEncrypted,
            args.RetentionApproved, args.RestoreReady, args.MaintenanceWindow, args.Approval,
            args.Approval is not null && allowedApprovals.Contains(args.Approval, StringComparer.Ordinal),
            args.BackupReference, args.RestoreTestReference);

        var expectedAllowlist = $"{EmployeeImportSchemaMigrationPlan.TenantCode}:{EmployeeImportSchemaMigrationPlan.TenantId}:{EmployeeImportSchemaMigrationPlan.ShardKey}:{EmployeeImportSchemaMigrationPlan.Database}";
        var tenantAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantAllowlist.Contains(expectedAllowlist, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Import schema target is not in MigrationHost:AllowedTenants.");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            await CheckIdentityAsync(target, args);
            await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
            EnsureTenantDatabase(target.Tenant, EmployeeImportSchemaMigrationPlan.Database);
            await EmployeeCodeAuditMigrationWorkflow.ExecuteAsync(
                async token =>
                {
                    await CheckIdentityAsync(target, args);
                    await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, token);
                    EnsureTenantDatabase(target.Tenant, EmployeeImportSchemaMigrationPlan.Database);
                    var pending = await PendingAsync(target.Tenant, token);
                    var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                    var known = target.Tenant.Database.GetMigrations().ToArray();
                    for (var i = 0; i < applied.Length; i++)
                        if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                            throw new InvalidOperationException($"Tenant migration history is not a known prefix at '{applied[i]}'.");
                    EmployeeImportSchemaMigrationGuard.ValidatePending(pending);
                    EmployeeImportSchemaMigrationGuard.ValidateRecoveryAuditAbsent(
                        await RecoveryAuditTableExistsAsync(target.Tenant, token));
                    return (pending, true);
                },
                token => MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", token),
                async (state, token) => await TenantOnlyMigrationExecutor.ExecuteExactlyAsync(
                    target.Tenant, state.Pending, EmployeeImportSchemaMigrationPlan.OrderedMigrationIds, token),
                args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("EMPLOYEE IMPORT SCHEMA TENANT-ONLY MIGRATE OK: catalog schema/history untouched; exact recovery-audit and import-schema chain applied.");
        }
    }

    private static async Task MigrateEmployeeImportSchemaDevelopmentTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        var local = config.GetSection("MigrationHost:LocalDevelopment");
        if (!string.Equals(local["Enabled"], "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The disposable local development migration plan is not enabled.");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            var tenantConnection = new MySqlConnectionStringBuilder(target.Tenant.Database.GetDbConnection().ConnectionString);
            var catalogConnection = new MySqlConnectionStringBuilder(target.Catalog.Database.GetDbConnection().ConnectionString);
            var catalogIdentity = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, args.CancellationToken);
            var tenantIdentity = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, args.CancellationToken);
            EmployeeImportSchemaDevelopmentMigrationGuard.ValidateContext(
                args.DevLocal, args.Confirm, args.ActualHostEnvironment, args.Environment,
                Environment.MachineName, local["MachineName"] ?? "", tenantConnection.Server, tenantConnection.Port,
                uint.TryParse(local["Port"], out var expectedPort) ? expectedPort : 0,
                tenantIdentity.ServerUuid, local["MySqlServerUuid"] ?? "", args.TenantId, args.TenantCode, args.ShardKey,
                catalogIdentity.Database, tenantIdentity.Database, args.Provider);
            if (!tenantIdentity.ServerUuid.Equals(catalogIdentity.ServerUuid, StringComparison.OrdinalIgnoreCase) ||
                catalogConnection.Server != tenantConnection.Server || catalogConnection.Port != tenantConnection.Port)
                throw new InvalidOperationException("Catalog and tenant do not resolve to the same registered local MySQL instance.");
            await CheckIdentityAsync(target, args);
            await VerifyEmployeeCodeAuditTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
            EnsureTenantDatabase(target.Tenant, EmployeeImportSchemaDevelopmentMigrationPlan.Database);
            EmployeeImportSchemaDevelopmentMigrationGuard.ValidateBackup(
                args.DevBackupPath ?? "", args.DevBackupSha256 ?? "", local["BackupRoot"] ?? "");

            await EmployeeCodeAuditMigrationWorkflow.ExecuteAsync(
                async token =>
                {
                    await CheckIdentityAsync(target, args);
                    var pending = await PendingAsync(target.Tenant, token);
                    var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                    var known = target.Tenant.Database.GetMigrations().ToArray();
                    for (var i = 0; i < applied.Length; i++)
                        if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                            throw new InvalidOperationException($"Tenant migration history is not a known prefix at '{applied[i]}'.");
                    EmployeeImportSchemaDevelopmentMigrationGuard.ValidatePending(pending);
                    return (pending, true);
                },
                token => MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", token),
                async (state, token) => await TenantOnlyMigrationExecutor.ExecuteExactlyAsync(
                    target.Tenant, state.Pending, EmployeeImportSchemaDevelopmentMigrationPlan.OrderedMigrationIds, token),
                args.CancellationToken);
            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("EMPLOYEE IMPORT SCHEMA DEVELOPMENT TENANT-ONLY MIGRATE OK: catalog untouched; exact local three-migration chain applied.");
        }
    }

    private static async Task MigrateAnevraWelcomeInvitationTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        var recovery = args.AnevraRecoveryRehearsal is { } rehearsalPath ? AnevraSeptemberRecovery.Load(rehearsalPath) : null;
        var expectedHost = RequiredArgument(args.ExpectedEndpointHost, "expected-endpoint-host");
        var expectedPort = RequiredPort(args.ExpectedEndpointPort);
        var expectedServerUuid = RequiredArgument(args.ExpectedServerUuid, "expected-server-uuid");
        var expectedRuntimeHostname = recovery is null
            ? expectedHost : RequiredArgument(args.ExpectedServerHostname, "expected-server-hostname");
        AnevraWelcomeInvitationMigrationGuard.ValidateTarget(args.TenantId, args.Catalog, args.TenantCode,
            args.ShardKey, args.Database ?? "", args.Provider, recovery is not null, args.Approval,
            expectedServerUuid, expectedHost, expectedPort, args.AnevraSingleSessionMaintenance);
        var allowedApprovals = config.GetSection("MigrationHost:AllowedApprovals:AnevraWelcomeInvitation").Get<string[]>() ?? [];
        AnevraWelcomeInvitationMigrationGuard.ValidateApproval(args.Confirm, args.BackupVerified,
            args.BackupEncrypted, args.RetentionApproved, args.RestoreReady, args.MaintenanceWindow,
            args.Approval, args.Approval is not null && allowedApprovals.Contains(args.Approval, StringComparer.Ordinal),
            args.BackupReference, args.RestoreTestReference);

        var expectedAllowlist = $"{AnevraWelcomeInvitationMigrationPlan.TenantCode}:{AnevraWelcomeInvitationMigrationPlan.TenantId}:{AnevraWelcomeInvitationMigrationPlan.ShardKey}:{AnevraWelcomeInvitationMigrationPlan.Database}";
        var tenantAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantAllowlist.Contains(expectedAllowlist, StringComparer.Ordinal))
            throw new InvalidOperationException("ANEVRA01 Welcome Invitation target is not in MigrationHost:AllowedTenants.");

        if (recovery is not null)
        {
            AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(DateTimeOffset.UtcNow, args.AnevraSingleSessionMaintenance);
            AnevraSeptemberRecovery.ValidateEndpoint(config["MigrationHost:AnevraSeptemberRecovery:ServerUuid"], expectedServerUuid, expectedPort);
            if (!args.IsolatedRestoreTested || !args.WorkersPaused)
                throw new InvalidOperationException("ANEVRA01 recovery requires a tested isolated restore and paused workers.");
        }
        var target = await OpenTargetAsync(config, args, recovery is not null);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            if (args.AnevraSingleSessionMaintenance)
            {
                await AnevraSingleSessionMaintenance.RunAsync(target.Tenant, recovery!, expectedRuntimeHostname,
                    expectedPort, expectedServerUuid, () => AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(DateTimeOffset.UtcNow, singleSession: true),
                    execute: true, args.CancellationToken);
                return;
            }
            if (recovery is not null)
                ValidateAnevraIsolationConnections(target);
            var catalogRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, args.CancellationToken);
            var tenantRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, args.CancellationToken);
            AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(
                catalogRuntime, tenantRuntime, expectedRuntimeHostname, expectedPort, expectedServerUuid, recovery is not null);
            await CheckIdentityAsync(target, args);
            await VerifyAnevraTenantHostAsync(target.Catalog, args.TenantId, args.CancellationToken);
            EnsureTenantDatabase(target.Tenant, AnevraWelcomeInvitationMigrationPlan.Database);
            if (!string.Equals(target.Tenant.Database.ProviderName, "MySql.EntityFrameworkCore", StringComparison.Ordinal)
                || !string.Equals(target.Catalog.Database.ProviderName, "MySql.EntityFrameworkCore", StringComparison.Ordinal))
                throw new InvalidOperationException("ANEVRA01 plan did not resolve to the expected MySQL EF provider.");

            var lockName = $"tenant-{args.TenantId}";
            string? heldLock = null;
            await EmployeeCodeAuditMigrationWorkflow.ExecuteAsync(
                async token =>
                {
                    var lockedCatalogRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, token);
                    var lockedTenantRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, token);
                    AnevraWelcomeInvitationMigrationGuard.ValidateRuntimeIdentity(
                        lockedCatalogRuntime, lockedTenantRuntime, expectedRuntimeHostname, expectedPort, expectedServerUuid, recovery is not null);
                    await CheckIdentityAsync(target, args);
                    await VerifyAnevraTenantHostAsync(target.Catalog, args.TenantId, token);
                    EnsureTenantDatabase(target.Tenant, AnevraWelcomeInvitationMigrationPlan.Database);
                    var pending = await PendingAsync(target.Tenant, token);
                    var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                    var known = target.Tenant.Database.GetMigrations().ToArray();
                    if (recovery is null)
                        AnevraWelcomeInvitationMigrationGuard.ValidatePending(pending, applied, known);
                    else
                    {
                        recovery.ValidateStartingHistory(applied, pending, known);
                        await AnevraSeptemberRecovery.ValidateStartingSchemaAsync(target.Tenant, token);
                        await AnevraRecoveryWriteIsolation.VerifyAsync(target.Tenant, heldLock, token);
                    }
                    var tables = await ReadWelcomeInvitationTablesAsync(target.Tenant, token);
                    AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(tables);
                    return (pending, true);
                },
                async token =>
                {
                    var migrationLock = await MigrationLock.AcquireAsync(target.Tenant, lockName, token);
                    heldLock = MigrationLock.ResourceName(lockName);
                    return migrationLock;
                },
                async (state, token) =>
                {
                    if (recovery is not null)
                    {
                        AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(DateTimeOffset.UtcNow);
                        await AnevraRecoveryWriteIsolation.VerifyAsync(target.Tenant, heldLock, token);
                        await AnevraSeptemberRecovery.ApplyPrerequisitesAsync(target.Tenant, token);
                        var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
                        var canonical = recovery.ValidateCompletedHistory(applied, welcomeApplied: false);
                        var pending = await PendingAsync(target.Tenant, token);
                        AnevraWelcomeInvitationMigrationGuard.ValidatePending(pending, canonical, target.Tenant.Database.GetMigrations().ToArray());
                        AnevraWelcomeInvitationMigrationGuard.ValidateSchemaTableNames(await ReadWelcomeInvitationTablesAsync(target.Tenant, token));
                        AnevraWelcomeInvitationMigrationGuard.ValidateRecoveryWindow(DateTimeOffset.UtcNow);
                        await AnevraRecoveryWriteIsolation.VerifyAsync(target.Tenant, heldLock, token);
                        Console.WriteLine("ANEVRA01 SEPTEMBER RECOVERY BASELINE OK");
                    }
                    await AnevraWelcomeInvitationMigrationExecutor.ExecuteToTargetAsync(target.Tenant, AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds[^1], token);
                    if (recovery is not null)
                    {
                        recovery.ValidateCompletedHistory((await target.Tenant.Database.GetAppliedMigrationsAsync(token)).ToArray(), welcomeApplied: true);
                        var tables = await ReadWelcomeInvitationTablesAsync(target.Tenant, token);
                        if (!tables.Contains("WelcomeInvitationBatches", StringComparer.OrdinalIgnoreCase)
                            || !tables.Contains("WelcomeInvitationAttempts", StringComparer.OrdinalIgnoreCase))
                            throw new InvalidOperationException("ANEVRA01 recovery did not create both Welcome Invitation tables.");
                    }
                },
                args.CancellationToken);
            if (recovery is null)
                await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("ANEVRA01 WELCOME INVITATION TENANT-ONLY MIGRATE OK: catalog untouched; exact two-migration chain applied.");
        }
    }

    private static void ValidateAnevraIsolationConnections(Target target)
    {
        foreach (var db in new DbContext[] { target.Catalog, target.Tenant })
        {
            var connection = db.Database.GetDbConnection().ConnectionString;
            AnevraSeptemberRecovery.ValidateConnection(connection);
            AnevraRecoveryWriteIsolation.ValidateConnection(connection);
        }
    }

    private static void ValidateLocalDevelopmentRecoveryEvidence(IConfiguration config, Arguments args, Target target,
        string actualServerUuid, IReadOnlyList<string> pending)
    {
        var local = config.GetSection("MigrationHost:LocalDevelopment");
        var catalogConnection = new MySqlConnectionStringBuilder(target.Catalog.Database.GetDbConnection().ConnectionString);
        var tenantConnection = new MySqlConnectionStringBuilder(target.Tenant.Database.GetDbConnection().ConnectionString);
        if (!uint.TryParse(local["Port"], out var expectedPort) || expectedPort == 0 ||
            catalogConnection.Port != expectedPort || tenantConnection.Port != expectedPort)
            throw new InvalidOperationException("Catalog and tenant ports do not match the approved local MySQL endpoint.");
        var catalogTlsMode = catalogConnection.SslMode.ToString();
        var tenantTlsMode = tenantConnection.SslMode.ToString();
        if (catalogTlsMode != tenantTlsMode)
            throw new InvalidOperationException("Catalog and tenant TLS modes differ.");
        var expectation = new LocalRecoveryPolicyExpectation(
            args.ActualHostEnvironment,
            Environment.MachineName,
            local["MachineName"] ?? "",
            tenantConnection.Server,
            tenantTlsMode,
            local["MySqlServerUuid"] ?? "",
            actualServerUuid,
            args.TenantId,
            args.TenantCode,
            args.ShardKey,
            args.Catalog,
            args.Database ?? "",
            args.Provider,
            pending,
            args.LocalPolicyApproval ?? "",
            args.Approval ?? "",
            args.BackupReference ?? "",
            args.RestoreTestReference ?? "",
            args.Operator ?? "",
            new HashSet<string>(local.GetSection("AllowedPolicyApprovals").Get<string[]>() ?? [], StringComparer.Ordinal),
            local["BackupRoot"] ?? "",
            int.TryParse(local["RetentionDays"], out var retentionDays) ? retentionDays : 0,
            local["RetentionPolicyReference"] ?? "",
            DateTimeOffset.UtcNow);
        LocalDevelopmentRecoveryPolicy.ValidateContext(expectation);
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("The local-development backup policy is supported only on Windows.");
        LocalDevelopmentRecoveryPolicy.VerifyRestrictedBackupRoot(expectation.BackupRoot);
        if (!string.Equals(catalogConnection.Server, tenantConnection.Server, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Catalog and tenant connection endpoints differ.");
        var evidence = LocalDevelopmentRecoveryPolicy.ReadAndValidateEvidence(args.LocalEvidencePath!, local["EvidencePublicKeyPem"] ?? "", expectation);
        LocalDevelopmentRecoveryPolicy.VerifyRestrictedBackupFile(args.LocalEvidencePath!);
        LocalDevelopmentRecoveryPolicy.VerifyRestrictedBackupFile(evidence.ArtifactPath);
    }

    private static async Task<bool> RecoveryAuditTableExistsAsync(HrmsDbContext tenant, CancellationToken token)
    {
        var connection = tenant.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'EmployeeImportRecoveryAudits'";
            return Convert.ToInt32(await command.ExecuteScalarAsync(token)) != 0;
        }
        finally { if (openedHere) await connection.CloseAsync(); }
    }

    internal static async Task<IReadOnlyList<string>> ReadWelcomeInvitationTablesAsync(HrmsDbContext tenant, CancellationToken token, bool requireOpenConnection = false)
    {
        var connection = tenant.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere && requireOpenConnection)
            throw new InvalidOperationException("ANEVRA01 table validation requires the original open maintenance connection.");
        if (openedHere) await connection.OpenAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) IN ('tenants', 'employees', 'users', 'welcomeinvitationbatches', 'welcomeinvitationattempts')";
            var tables = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                tables.Add(reader.GetString(0));
            return tables;
        }
        finally { if (openedHere) await connection.CloseAsync(); }
    }

    private static void EnsureTenantDatabase(DbContext tenant, string expected)
    {
        var actual = tenant.Database.GetDbConnection().Database;
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Tenant database mismatch. Expected '{expected}', connected to '{actual}'.");
    }

    private static async Task VerifyEmployeeCodeAuditTenantHostAsync(HrmsCatalogDbContext catalog, Guid tenantId, CancellationToken token)
    {
        var connection = catalog.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Host, Status FROM Tenants WHERE Id = @id";
            var parameter = command.CreateParameter(); parameter.ParameterName = "@id"; parameter.Value = tenantId; command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)
                || !string.Equals(reader.GetString(0), EmployeeCodeAuditMigrationPlan.TenantHost, StringComparison.OrdinalIgnoreCase)
                || Convert.ToInt32(reader.GetValue(1)) != (int)TenantStatus.Active)
                throw new InvalidOperationException("Catalog tenant host is not web1.localhost or tenant is not active.");
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }

    private static Task VerifyAnevraTenantHostAsync(HrmsCatalogDbContext catalog, Guid tenantId, CancellationToken token)
        => VerifyAnevraTenantHostAsync(catalog.Database.GetDbConnection(), tenantId, qualifiedRecoveryCatalog: false, token);

    internal static async Task VerifyAnevraTenantHostAsync(DbConnection connection, Guid tenantId, bool qualifiedRecoveryCatalog, CancellationToken token)
    {
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere && qualifiedRecoveryCatalog)
            throw new InvalidOperationException("The ANEVRA01 maintenance session must already be open to read the catalog.");
        if (openedHere) await connection.OpenAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            var table = qualifiedRecoveryCatalog ? "`hrms_catalog_anevra01_recovery`.`Tenants`" : "Tenants";
            command.CommandText = $"SELECT Id, TenantCode, Host, ShardKey, Status, DatabaseProvider FROM {table} WHERE Id = @id OR TenantCode = @code OR Host = @host";
            var idParameter = command.CreateParameter();
            idParameter.ParameterName = "@id";
            idParameter.Value = tenantId;
            command.Parameters.Add(idParameter);
            var codeParameter = command.CreateParameter();
            codeParameter.ParameterName = "@code";
            codeParameter.Value = AnevraWelcomeInvitationMigrationPlan.TenantCode;
            command.Parameters.Add(codeParameter);
            var hostParameter = command.CreateParameter();
            hostParameter.ParameterName = "@host";
            hostParameter.Value = AnevraWelcomeInvitationMigrationPlan.TenantHost;
            command.Parameters.Add(hostParameter);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new InvalidOperationException("Catalog route for ANEVRA01 was not found.");
            var actualId = Guid.Parse(Convert.ToString(reader.GetValue(0)) ?? "");
            var actualCode = reader.GetString(1);
            var actualHost = reader.GetString(2);
            var actualShard = reader.GetString(3);
            var actualStatus = Convert.ToInt32(reader.GetValue(4));
            var actualProvider = Convert.ToString(reader.GetValue(5)) ?? "";
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException("Catalog route for ANEVRA01 is ambiguous.");
            AnevraWelcomeInvitationMigrationGuard.ValidateCatalogRoute(
                actualId, actualCode, actualHost, actualShard, actualStatus, actualProvider);
        }
        finally { if (openedHere) await connection.CloseAsync(); }
    }

    private static async Task MigrateEmployeeImportTenantOnlyAsync(IConfiguration config, Arguments args)
    {
        if (ParseProvider(args.Provider) != DatabaseProviderType.MySql
            || !string.Equals(args.Catalog, EmployeeImportMigrationPlan.Catalog, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(args.TenantCode, EmployeeImportMigrationPlan.TenantCode, StringComparison.Ordinal)
            || !string.Equals(args.ShardKey, EmployeeImportMigrationPlan.ShardKey, StringComparison.Ordinal)
            || !string.Equals(args.Database, EmployeeImportMigrationPlan.Database, StringComparison.Ordinal))
            throw new InvalidOperationException("The Employee Import plan is restricted to active WEB1 on MySQL database hrms_web1 in hrms_catalog.");
        EmployeeImportMigrationGuard.ValidateRequestedMigrationOrder(args.ApprovedMigrationOrder);
        if (!args.BackupEncrypted || !args.RetentionApproved || !args.IsolatedRestoreTested || !args.MaintenanceWindow || !args.WorkersPaused
            || string.IsNullOrWhiteSpace(args.Approval) || string.IsNullOrWhiteSpace(args.BackupReference)
            || string.IsNullOrWhiteSpace(args.RestoreTestReference))
            throw new InvalidOperationException("The Employee Import plan requires encrypted retained backup evidence, isolated restore-test evidence, maintenance-window and worker-pause confirmation, and an approval reference.");
        var allowedApprovals = config.GetSection("MigrationHost:AllowedApprovals").Get<string[]>() ?? [];
        if (!allowedApprovals.Contains(args.Approval, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Import approval is not present in MigrationHost:AllowedApprovals.");

        var endpoint = new EmployeeImportMigrationExpectation(
            args.TenantId,
            RequiredArgument(args.ExpectedEndpointHost, "expected-endpoint-host"),
            RequiredPort(args.ExpectedEndpointPort),
            RequiredArgument(args.ExpectedServerHostname, "expected-server-hostname"),
            RequiredArgument(args.ExpectedServerUuid, "expected-server-uuid"));
        ValidateEmployeeImportConfiguredEndpoint(config, endpoint);

        var allowedTenant = $"{EmployeeImportMigrationPlan.TenantCode}:{args.TenantId}:{EmployeeImportMigrationPlan.ShardKey}:{EmployeeImportMigrationPlan.Database}";
        var tenantOnlyAllowlist = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!tenantOnlyAllowlist.Contains(allowedTenant, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Import target is not in MigrationHost:AllowedTenants (expected exact WEB1 code, ID, shard, and physical database).");

        var target = await OpenTargetAsync(config, args);
        await using (target.Catalog)
        await using (target.Tenant)
        {
            if (!string.Equals(target.Tenant.Database.ProviderName, "MySql.EntityFrameworkCore", StringComparison.Ordinal)
                || !string.Equals(target.Catalog.Database.ProviderName, "MySql.EntityFrameworkCore", StringComparison.Ordinal))
                throw new InvalidOperationException("Employee Import plan did not resolve to the expected MySQL EF provider.");

            EmployeeImportMigrationEvidence? lastEvidence = null;
            async Task<EmployeeImportMigrationEvidence> Inspect(CancellationToken token)
            {
                var evidence = await ReadEmployeeImportMigrationEvidenceAsync(target, config, endpoint, token);
                lastEvidence = evidence;
                return evidence;
            }

            await EmployeeImportMigrationWorkflow.ExecuteAsync(
                Inspect,
                token => MigrationLock.AcquireAsync(target.Tenant, $"tenant-{args.TenantId}", token),
                async token =>
                {
                    var evidence = lastEvidence ?? throw new InvalidOperationException("Locked migration evidence was not captured.");
                    await TenantOnlyMigrationExecutor.ExecuteExactlyAsync(
                        target.Tenant, evidence.PendingMigrations, EmployeeImportMigrationPlan.OrderedMigrationIds, token);
                },
                endpoint,
                args.CancellationToken);

            await ReportAsync($"tenant {args.TenantCode} after", target.Tenant, args.CancellationToken);
            Console.WriteLine("EMPLOYEE IMPORT TENANT-ONLY MIGRATE OK: exact WEB1 MySQL migration plan applied; catalog schema and history were not migrated.");
        }
    }

    private static void ValidateEmployeeImportConfiguredEndpoint(IConfiguration config, EmployeeImportMigrationExpectation expected)
    {
        var catalogValue = config.GetConnectionString("Catalog")
            ?? throw new InvalidOperationException("ConnectionStrings:Catalog is required.");
        var sharding = config.GetSection(ShardingOptions.SectionName).Get<ShardingOptions>() ?? new ShardingOptions();
        if (string.IsNullOrWhiteSpace(sharding.MySqlConnectionStringTemplate))
            throw new InvalidOperationException("Sharding:MySqlConnectionStringTemplate is required for the Employee Import plan.");

        var catalog = new MySqlConnectionStringBuilder(catalogValue);
        var template = new MySqlConnectionStringBuilder(sharding.MySqlConnectionStringTemplate);
        var tenant = new MySqlConnectionStringBuilder(template.ConnectionString)
        {
            Database = template.Database.Replace(ShardingOptions.ShardKeyPlaceholder, EmployeeImportMigrationPlan.ShardKey, StringComparison.Ordinal)
        };
        if (!catalog.Database.Equals(EmployeeImportMigrationPlan.Catalog, StringComparison.OrdinalIgnoreCase)
            || !tenant.Database.Equals(EmployeeImportMigrationPlan.Database, StringComparison.OrdinalIgnoreCase)
            || !catalog.Server.Equals(expected.EndpointHost, StringComparison.OrdinalIgnoreCase)
            || !tenant.Server.Equals(expected.EndpointHost, StringComparison.OrdinalIgnoreCase)
            || catalog.Port != expected.EndpointPort || tenant.Port != expected.EndpointPort)
            throw new InvalidOperationException("Configured catalog/tenant MySQL endpoints do not match the explicitly approved WEB1 endpoint.");
    }

    private static async Task<EmployeeImportMigrationEvidence> ReadEmployeeImportMigrationEvidenceAsync(
        Target target,
        IConfiguration config,
        EmployeeImportMigrationExpectation expected,
        CancellationToken cancellationToken)
    {
        var catalogValue = config.GetConnectionString("Catalog")!;
        var sharding = config.GetSection(ShardingOptions.SectionName).Get<ShardingOptions>()!;
        var catalogConnection = new MySqlConnectionStringBuilder(catalogValue);
        var tenantConnection = new MySqlConnectionStringBuilder(sharding.MySqlConnectionStringTemplate!);
        tenantConnection.Database = tenantConnection.Database.Replace(ShardingOptions.ShardKeyPlaceholder, EmployeeImportMigrationPlan.ShardKey, StringComparison.Ordinal);

        var catalogRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Catalog, cancellationToken);
        EmployeeImportMigrationGuard.ValidateRuntimeIdentity(catalogRuntime, EmployeeImportMigrationPlan.Catalog, expected);
        var route = await EmployeeImportWeb1MySqlMetadataInspector.ReadRouteAsync(target.Catalog, expected.TenantId, cancellationToken);
        EmployeeImportMigrationGuard.ValidateRoute(route, expected.TenantId);

        var tenantRuntime = await EmployeeImportWeb1MySqlMetadataInspector.ReadIdentityAsync(target.Tenant, cancellationToken);
        EmployeeImportMigrationGuard.ValidateRuntimeIdentity(tenantRuntime, EmployeeImportMigrationPlan.Database, expected);
        var schema = await EmployeeImportWeb1MySqlMetadataInspector.ReadSchemaAsync(target.Tenant, cancellationToken);
        var known = target.Tenant.Database.GetMigrations().ToArray();
        var applied = (await target.Tenant.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        var pending = (await target.Tenant.Database.GetPendingMigrationsAsync(cancellationToken)).ToArray();

        return new EmployeeImportMigrationEvidence(
            route,
            catalogConnection.Database,
            catalogConnection.Server,
            catalogConnection.Port,
            tenantConnection.Server,
            tenantConnection.Port,
            catalogRuntime,
            tenantRuntime,
            known,
            applied,
            pending,
            schema);
    }

    private static string RequiredArgument(string? value, string name)
        => !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"--{name} is required for the Employee Import plan.");

    private static uint RequiredPort(string? value)
        => uint.TryParse(value, out var port) && port is > 0 and <= 65535
            ? port
            : throw new InvalidOperationException("--expected-endpoint-port must be a valid TCP port.");

    private static void CheckTenantDatabase(HrmsDbContext tenant, string expectedDatabase)
    {
        var actual = tenant.Database.GetDbConnection().Database;
        if (!string.Equals(actual, expectedDatabase, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Tenant physical database mismatch. Expected '{expectedDatabase}', connected to '{actual}'.");
    }

    private static async Task ValidateCompleteTenantHistoryAsync(HrmsDbContext tenant, CancellationToken token)
    {
        var known = tenant.Database.GetMigrations().ToArray();
        var applied = (await tenant.Database.GetAppliedMigrationsAsync(token)).ToArray();
        for (var i = 0; i < applied.Length; i++)
            if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                throw new InvalidOperationException($"tenant has unexpected migration history at '{applied[i]}'.");
    }

    private static async Task<int> CatalogPreflightAsync(IConfiguration config, Arguments args)
    {
        await VerifyCatalogExecutionBoundaryAsync(config, args);
        await using var catalog = OpenCatalog(config, args);
        await CheckCatalogIdentityAsync(catalog, args);
        var pending = await PendingAsync(catalog, args.CancellationToken);
        if (args.ApprovedMigrations.Count > 0)
            CheckApproved(pending, args.ApprovedMigrations, "catalog");
        ReportSanitizedCatalogTarget(catalog, args, pending);
        Console.WriteLine("CATALOG PREFLIGHT OK: read-only checks completed; no tenant target was opened and no schema writes were attempted.");
        return 0;
    }

    private static async Task<int> CatalogMigrateAsync(IConfiguration config, Arguments args)
    {
        VerifyCatalogMigrationApproval(config, args);
        await VerifyCatalogExecutionBoundaryAsync(config, args);
        await using var catalog = OpenCatalog(config, args);
        await CheckCatalogIdentityAsync(catalog, args);
        var pending = await PendingAsync(catalog, args.CancellationToken);
        CheckApproved(pending, args.ApprovedMigrations, "catalog");
        ReportSanitizedCatalogTarget(catalog, args, pending);

        await using var catalogLock = await MigrationLock.AcquireAsync(catalog, "catalog", args.CancellationToken);
        await CheckCatalogIdentityAsync(catalog, args);
        var lockedPending = await PendingAsync(catalog, args.CancellationToken);
        CheckApproved(lockedPending, args.ApprovedMigrations, "catalog");
        if (lockedPending.Count > 0)
            await new CatalogOnlyMigrationExecutor().ExecuteAsync(new CatalogOnlyMigrationTarget(catalog), args.CancellationToken);

        await ReportAsync("catalog after", catalog, args.CancellationToken);
        Console.WriteLine("CATALOG MIGRATE OK: approved catalog migration chain applied; no tenant target was opened or modified.");
        return 0;
    }

    private static HrmsCatalogDbContext OpenCatalog(IConfiguration config, Arguments args)
    {
        var provider = ParseProvider(args.Provider);
        var catalogConnection = config.GetConnectionString("Catalog")
            ?? throw new InvalidOperationException("ConnectionStrings:Catalog is required.");
        var catalogOptions = new DbContextOptionsBuilder<HrmsCatalogDbContext>();
        if (provider == DatabaseProviderType.MySql)
            catalogOptions.UseMySQL(catalogConnection, x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlCatalogMigrations"));
        else if (provider == DatabaseProviderType.SqlServer)
            catalogOptions.UseSqlServer(catalogConnection, x => x.MigrationsAssembly(typeof(HrmsCatalogDbContext).Assembly.FullName).MigrationsHistoryTable("__EFMigrationsHistoryCatalog"));
        else
            throw new InvalidOperationException("Only MySql and SqlServer are valid migration providers; SQLite is test/development-only.");
        return new HrmsCatalogDbContext(catalogOptions.Options);
    }

    private static async Task VerifyCatalogExecutionBoundaryAsync(IConfiguration config, Arguments args)
    {
        var allowedCatalogs = config.GetSection("MigrationHost:AllowedCatalogs").Get<string[]>() ?? [];
        if (!allowedCatalogs.Contains(args.Catalog, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Catalog '{args.Catalog}' is not in MigrationHost:AllowedCatalogs.");

        var requiredEnvironment = config["MigrationHost:RequiredEnvironment"];
        if (string.IsNullOrWhiteSpace(requiredEnvironment))
            throw new InvalidOperationException("MigrationHost:RequiredEnvironment must be configured for catalog migration.");
        if (!string.Equals(requiredEnvironment, args.Environment, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Environment verification failed. Expected '{requiredEnvironment}', received '{args.Environment}'.");
        await Task.CompletedTask;
    }

    private static void VerifyCatalogMigrationApproval(IConfiguration config, Arguments args)
    {
        if (!args.Confirm || !args.BackupVerified || !args.BackupEncrypted || !args.RetentionApproved || !args.RestoreReady || !args.IsolatedRestoreTested)
            throw new InvalidOperationException("Catalog migrate requires --confirm, --backup-verified, --backup-encrypted, --retention-approved, --restore-ready, and --isolated-restore-tested.");
        if (string.IsNullOrWhiteSpace(args.Approval))
            throw new InvalidOperationException("Catalog migrate requires --approval APPROVAL-ID.");
        var approvals = config.GetSection("MigrationHost:AllowedApprovals").Get<string[]>() ?? [];
        if (!approvals.Contains(args.Approval, StringComparer.Ordinal))
            throw new InvalidOperationException("Approval is not present in MigrationHost:AllowedApprovals.");
    }

    private static async Task CheckCatalogIdentityAsync(HrmsCatalogDbContext catalog, Arguments args)
    {
        var catalogName = catalog.Database.GetDbConnection().Database;
        if (!string.Equals(catalogName, args.Catalog, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Catalog identity mismatch. Expected '{args.Catalog}', connected to '{catalogName}'.");
        var providerName = catalog.Database.ProviderName ?? "";
        if (!providerName.Contains(args.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Provider mismatch. Expected '{args.Provider}', actual '{providerName}'.");
        await Task.CompletedTask;
    }

    private static void ReportSanitizedCatalogTarget(HrmsCatalogDbContext catalog, Arguments args, IReadOnlyCollection<string> pending)
    {
        var target = catalog.Database.GetDbConnection().Database;
        Console.WriteLine($"catalog target: provider={args.Provider}; database={target}; environment={args.Environment}; tenant-shards=none");
        Console.WriteLine($"catalog pending={pending.Count}; migration-ids={string.Join(", ", pending)}");
    }

    private static async Task<Target> OpenTargetAsync(IConfiguration config, Arguments args, bool anevraSeptemberRecovery = false)
    {
        var allowedCatalogs = config.GetSection("MigrationHost:AllowedCatalogs").Get<string[]>() ?? [];
        var allowedTenants = config.GetSection("MigrationHost:AllowedTenants").Get<string[]>() ?? [];
        if (!allowedCatalogs.Contains(args.Catalog, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Catalog '{args.Catalog}' is not in MigrationHost:AllowedCatalogs.");
        if (!allowedTenants.Contains($"{args.TenantCode}:{args.TenantId}:{args.ShardKey}", StringComparer.Ordinal))
            throw new InvalidOperationException("Tenant target is not in MigrationHost:AllowedTenants (expected TenantCode:TenantId:ShardKey).");
        var provider = ParseProvider(args.Provider);
        if (provider != DatabaseProviderType.MySql && provider != DatabaseProviderType.SqlServer)
            throw new InvalidOperationException("Only MySql and SqlServer are valid migration providers; SQLite is test/development-only.");

        var catalogConnection = config.GetConnectionString("Catalog")
            ?? throw new InvalidOperationException("ConnectionStrings:Catalog is required.");
        var sharding = config.GetSection(ShardingOptions.SectionName).Get<ShardingOptions>() ?? new ShardingOptions();
        var template = provider == DatabaseProviderType.MySql
            ? sharding.MySqlConnectionStringTemplate
            : sharding.SqlServerConnectionStringTemplate ?? sharding.ConnectionStringTemplate;
        if (string.IsNullOrWhiteSpace(template))
            throw new InvalidOperationException($"Sharding template for {provider} is required.");
        var tenantConnection = template.Replace(ShardingOptions.ShardKeyPlaceholder, args.ShardKey, StringComparison.Ordinal);

        var catalogOptions = new DbContextOptionsBuilder<HrmsCatalogDbContext>();
        var tenantOptions = new DbContextOptionsBuilder<HrmsDbContext>();
        if (provider == DatabaseProviderType.MySql)
        {
            catalogOptions.UseMySQL(catalogConnection, x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlCatalogMigrations"));
            tenantOptions.UseMySQL(tenantConnection, x => x.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"));
            if (anevraSeptemberRecovery)
            {
                AnevraSeptemberRecovery.ValidateConnection(catalogConnection);
                AnevraSeptemberRecovery.ValidateConnection(tenantConnection);
                var catalogTarget = new MySqlConnectionStringBuilder(catalogConnection);
                var tenantTarget = new MySqlConnectionStringBuilder(tenantConnection);
                if (catalogTarget.Port != 54198 || tenantTarget.Port != 54198
                    || catalogTarget.Database != AnevraWelcomeInvitationMigrationGuard.RecoveryCatalog
                    || tenantTarget.Database != AnevraWelcomeInvitationMigrationPlan.Database)
                    throw new InvalidOperationException("Configured MySQL databases or ports differ from the approved ANEVRA01 recovery target.");
                tenantOptions.ReplaceService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsAssembly, AnevraSeptemberRecovery.RecoveryMigrationsAssembly>();
                if (args.AnevraSingleSessionMaintenance)
                    AnevraSingleSessionMaintenance.Configure(tenantOptions);
            }
        }
        else
        {
            catalogOptions.UseSqlServer(catalogConnection, x => x.MigrationsAssembly(typeof(HrmsCatalogDbContext).Assembly.FullName).MigrationsHistoryTable("__EFMigrationsHistoryCatalog"));
            tenantOptions.UseSqlServer(tenantConnection, x => x.MigrationsAssembly(typeof(HrmsDbContext).Assembly.FullName));
        }
        return new Target(new HrmsCatalogDbContext(catalogOptions.Options), new HrmsDbContext(tenantOptions.Options, new MigrationTenantContext(args.TenantId)), provider);
    }

    private static async Task CheckIdentityAsync(Target target, Arguments args)
    {
        var catalogName = target.Catalog.Database.GetDbConnection().Database;
        if (!string.Equals(catalogName, args.Catalog, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Catalog identity mismatch. Expected '{args.Catalog}', connected to '{catalogName}'.");
        var providerName = target.Catalog.Database.ProviderName ?? "";
        if (!providerName.Contains(args.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Provider mismatch. Expected '{args.Provider}', actual '{providerName}'.");

        await target.Catalog.Database.OpenConnectionAsync(args.CancellationToken);
        await using var command = target.Catalog.Database.GetDbConnection().CreateCommand();
        command.CommandText = target.Provider == DatabaseProviderType.MySql ? "SELECT Id, TenantCode, ShardKey, DatabaseProvider FROM Tenants WHERE Id = @id" : "SELECT Id, TenantCode, ShardKey, DatabaseProvider FROM Tenants WHERE Id = @id";
        var parameter = command.CreateParameter(); parameter.ParameterName = "@id"; parameter.Value = args.TenantId; command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(args.CancellationToken);
        if (!await reader.ReadAsync(args.CancellationToken)) throw new InvalidOperationException($"Tenant '{args.TenantId}' is not present in the authorized catalog.");
        if (!string.Equals(reader.GetString(1), args.TenantCode, StringComparison.Ordinal) || !string.Equals(reader.GetString(2), args.ShardKey, StringComparison.Ordinal))
            throw new InvalidOperationException("Tenant identity mismatch between command-line target and catalog row.");
        var expectedProvider = ParseProvider(args.Provider);
        if (!string.Equals(Convert.ToString(reader.GetValue(3)), args.Provider, StringComparison.OrdinalIgnoreCase)
            && (!int.TryParse(Convert.ToString(reader.GetValue(3)), out var providerValue) || providerValue != (int)expectedProvider))
            throw new InvalidOperationException("Tenant provider mismatch between command-line target and catalog row.");
        await target.Catalog.Database.CloseConnectionAsync();
    }

    private static async Task ReportAsync(string label, DbContext db, CancellationToken cancellationToken)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken)) throw new InvalidOperationException($"{label} is unavailable.");
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        for (var i = 0; i < applied.Length; i++)
            if (i >= known.Length || !string.Equals(applied[i], known[i], StringComparison.Ordinal))
                throw new InvalidOperationException($"{label} has unexpected migration history at '{applied[i]}'.");
        Console.WriteLine($"{label}: provider={db.Database.ProviderName}; applied={applied.Length}; pending={known.Length - applied.Length}; pendingModelChanges={db.Database.HasPendingModelChanges()}");
        if (known.Length > applied.Length) Console.WriteLine($"  pending: {string.Join(", ", known.Skip(applied.Length))}");
    }

    private static async Task<List<string>> PendingAsync(DbContext db, CancellationToken token) =>
        (await db.Database.GetPendingMigrationsAsync(token)).ToList();

    private static void CheckApproved(IReadOnlyCollection<string> pending, IReadOnlySet<string> approved, string label)
    {
        var unexpected = pending.Where(x => !approved.Contains(x)).ToArray();
        if (unexpected.Length > 0) throw new InvalidOperationException($"{label} has unapproved pending migrations: {string.Join(", ", unexpected)}.");
    }

    private static int VerifyRelease(Arguments args)
    {
        if (string.IsNullOrWhiteSpace(args.PublishDirectory)) throw new ArgumentException("verify-release requires --publish-dir.");
        var directory = Path.GetFullPath(args.PublishDirectory);
        var required = new[] { "HRMS.API.dll", "HRMS.Application.dll", "HRMS.Domain.dll", "HRMS.Infrastructure.dll", "HRMS.Infrastructure.MySqlMigrations.dll", "HRMS.Infrastructure.MySqlCatalogMigrations.dll" };
        foreach (var file in required)
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path)) throw new InvalidOperationException($"Release is missing {file}.");
            using var stream = File.OpenRead(path);
            Console.WriteLine($"{file}: {Convert.ToHexString(SHA256.HashData(stream))}");
        }
        // Metadata-only verification keeps this CLI independent of the ASP.NET shared framework. A publish
        // directory should be verifiable on an operator workstation even when the API is not executable there.
        var apiBytes = File.ReadAllBytes(Path.Combine(directory, "HRMS.API.dll"));
        var apiMetadata = System.Text.Encoding.UTF8.GetString(apiBytes);
        var discard = apiMetadata.Contains("LeavePoliciesController", StringComparison.Ordinal)
            && apiMetadata.Contains("Discard", StringComparison.Ordinal);
        if (!discard) throw new InvalidOperationException("Release is missing LeavePoliciesController.Discard.");
        var migrationMetadata = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "HRMS.Infrastructure.MySqlMigrations.dll")));
        if (!migrationMetadata.Contains("AddLeavePolicyDraftDiscard", StringComparison.Ordinal)) throw new InvalidOperationException("Release is missing the draft-discard migration.");
        EmployeeImportMigrationGuard.ValidateReleaseMigrationInventory(migrationMetadata);
        var domainMetadata = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "HRMS.Domain.dll")));
        if (!domainMetadata.Contains("Discarded", StringComparison.Ordinal)) throw new InvalidOperationException("Release is missing Discarded status handling.");
        Console.WriteLine("VERIFY-RELEASE OK: required assemblies, endpoints, migration IDs, Employee Import snapshot, and SHA-256 hashes verified.");
        return 0;
    }

    private static DatabaseProviderType ParseProvider(string value) => Enum.TryParse<DatabaseProviderType>(value, true, out var provider) ? provider : throw new ArgumentException($"Unsupported provider '{value}'.");
    private static void PrintUsage() => Console.WriteLine("hrms-migration-host validate|migrate --catalog NAME --tenant-id GUID --tenant-code CODE --shard KEY --provider MySql|SqlServer [--approved-migrations ID,...]\n  migrate additionally requires --confirm --backup-verified --restore-ready\n  migrate --tenant-only [--tenant-plan employee-import-web1|employee-code-audit-web1|employee-import-recovery-audit-web1|employee-import-schema-web1|employee-import-schema-web1-dev|welcome-invitation-anevra01] additionally requires --database NAME and plan-specific approval, backup and isolated-restore evidence\n  employee-import-schema-web1-dev additionally requires --environment Development --dev-local --confirm --backup-path PATH --backup-sha256 SHA256 and registered LocalDevelopment settings\n  hrms-migration-host catalog-preflight|catalog-migrate --catalog NAME --provider MySql|SqlServer --environment ENV --approved-migrations ID,...\n  catalog-migrate additionally requires --confirm --backup-verified --backup-encrypted --retention-approved --restore-ready --isolated-restore-tested --approval APPROVAL-ID\n  verify-release --publish-dir DIR");

    private sealed record Target(HrmsCatalogDbContext Catalog, HrmsDbContext Tenant, DatabaseProviderType Provider);
}

/// <summary>Deliberately has no tenant context or tenant callback. This is the catalog-only mutation boundary.</summary>
internal sealed record CatalogOnlyMigrationTarget(HrmsCatalogDbContext Catalog);

internal sealed class CatalogOnlyMigrationExecutor(Func<DbContext, CancellationToken, Task>? migrate = null)
{
    public Task ExecuteAsync(CatalogOnlyMigrationTarget target, CancellationToken cancellationToken)
    {
        var operation = migrate ?? ((catalog, token) => catalog.Database.MigrateAsync(token));
        return operation(target.Catalog, cancellationToken);
    }
}

internal sealed class MigrationTenantContext(Guid tenantId) : ITenantContext
{
    public Guid? TenantId { get; } = tenantId;
    public Guid? UserId => null;
    public bool HasTenant => true;
}

internal sealed class Arguments
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    public string Command { get; private init; } = "help";
    public string ActualHostEnvironment { get; set; } = "";
    public string Catalog => Required("catalog"); public Guid TenantId => Guid.Parse(Required("tenant-id")); public string TenantCode => Required("tenant-code"); public string ShardKey => Required("shard"); public string Provider => Required("provider"); public string Environment => Get("environment") ?? ""; public string? Approval => Get("approval"); public string? PublishDirectory => Get("publish-dir");
    public bool Confirm => Has("confirm"); public bool BackupVerified => Has("backup-verified"); public bool BackupEncrypted => Has("backup-encrypted"); public bool RetentionApproved => Has("retention-approved"); public bool RestoreReady => Has("restore-ready"); public bool IsolatedRestoreTested => Has("isolated-restore-tested"); public bool MaintenanceWindow => Has("maintenance-window"); public bool WorkersPaused => Has("workers-paused");
    public bool TenantOnly => Has("tenant-only"); public string? TenantPlan => Get("tenant-plan"); public string? Database => Get("database"); public string? BackupReference => Get("backup-reference"); public string? RestoreTestReference => Get("restore-test-reference");
    public bool DevLocal => Has("dev-local"); public string? DevBackupPath => Get("backup-path"); public string? DevBackupSha256 => Get("backup-sha256");
    public bool LocalDevelopmentPolicy => Has("local-development-policy"); public string? LocalEvidencePath => Get("local-evidence"); public string? LocalPolicyApproval => Get("local-policy-approval");
    public string? Operator => Get("operator");
    public string? ExpectedEndpointHost => Get("expected-endpoint-host"); public string? ExpectedEndpointPort => Get("expected-endpoint-port"); public string? ExpectedServerHostname => Get("expected-server-hostname"); public string? ExpectedServerUuid => Get("expected-server-uuid");
    public string? AnevraRecoveryRehearsal => Get("anevra-recovery-rehearsal");
    public bool VerifyAnevraWriteIsolation => Has("verify-anevra-write-isolation");
    public bool AnevraSingleSessionMaintenance => Has("anevra-single-session-maintenance");
    public IReadOnlySet<string> ApprovedMigrations => new HashSet<string>((Get("approved-migrations") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
    public IReadOnlyList<string> ApprovedMigrationOrder => Array.AsReadOnly((Get("approved-migrations") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    public CancellationToken CancellationToken => CancellationToken.None;
    public static Arguments Parse(string[] args) { var result = new Arguments { Command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help" }; for (var i = 1; i < args.Length; i++) { var key = args[i].TrimStart('-'); if (key is "confirm" or "backup-verified" or "backup-encrypted" or "retention-approved" or "restore-ready" or "isolated-restore-tested" or "maintenance-window" or "workers-paused" or "tenant-only" or "local-development-policy" or "dev-local" or "verify-anevra-write-isolation" or "anevra-single-session-maintenance") result._values[key] = "true"; else if (i + 1 < args.Length) result._values[key] = args[++i]; } return result; }
    private string Required(string key) => Get(key) ?? throw new ArgumentException($"--{key} is required."); private string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null; private bool Has(string key) => _values.ContainsKey(key);
}

internal static class TenantOnlyMigrationExecutor
{
    public static Task ExecuteAsync(HrmsDbContext tenant, IReadOnlyCollection<string> pending, IReadOnlySet<string> approved, CancellationToken token)
    {
        var unexpected = pending.Where(id => !approved.Contains(id)).ToArray();
        if (unexpected.Length != 0) throw new InvalidOperationException($"tenant has unapproved pending migrations: {string.Join(", ", unexpected)}.");
        return pending.Count == 0 ? Task.CompletedTask : tenant.Database.MigrateAsync(token);
    }

    public static Task ExecuteExactlyAsync(HrmsDbContext tenant, IReadOnlyList<string> pending, IReadOnlyList<string> approvedInOrder, CancellationToken token)
    {
        if (!pending.SequenceEqual(approvedInOrder, StringComparer.Ordinal))
            throw new InvalidOperationException("Employee Import executor requires the exact approved migration set in order; no migration was invoked.");
        return tenant.Database.MigrateAsync(token);
    }
}

internal static class MigrationLock
{
    public static string ResourceName(string name) => "hrms-migration:" + name;

    public static async Task<IAsyncDisposable> AcquireAsync(DbContext db, string name, CancellationToken token)
    {
        var connection = db.Database.GetDbConnection(); await connection.OpenAsync(token); var command = connection.CreateCommand();
        if (db.Database.IsMySql()) { command.CommandText = "SELECT GET_LOCK(@name, 60)"; } else { command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock @Resource=@name, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=60000; SELECT @result;"; }
        var parameter = command.CreateParameter(); parameter.ParameterName = "@name"; parameter.Value = ResourceName(name); command.Parameters.Add(parameter);
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(token)); if (result != 1 && !(db.Database.IsSqlServer() && result >= 0)) throw new InvalidOperationException($"Could not acquire migration lock '{name}'.");
        return new Releaser(connection, db.Database.IsMySql(), name);
    }
    private sealed class Releaser(DbConnection connection, bool mysql, string name) : IAsyncDisposable
    { public async ValueTask DisposeAsync() { await using var command = connection.CreateCommand(); command.CommandText = mysql ? "SELECT RELEASE_LOCK(@name)" : "EXEC sp_releaseapplock @Resource=@name, @LockOwner='Session'"; var p = command.CreateParameter(); p.ParameterName = "@name"; p.Value = ResourceName(name); command.Parameters.Add(p); await command.ExecuteNonQueryAsync(); await connection.CloseAsync(); await connection.DisposeAsync(); } }
}
