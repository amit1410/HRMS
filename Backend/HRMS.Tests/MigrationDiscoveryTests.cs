using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Tests.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Data.Sqlite;

namespace HRMS.Tests;

public sealed class MigrationDiscoveryTests(ITestOutputHelper output)
{
    [Fact]
    public void Migration_host_finds_API_settings_when_started_from_its_project_directory()
    {
        var current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "HRMS.slnx")))
            current = current.Parent;
        Assert.NotNull(current);
        var repositoryRoot = current!.FullName;
        var migrationHostDirectory = Path.GetFullPath(Path.Combine(repositoryRoot, "Backend", "HRMS.MigrationHost"));
        var expected = Path.GetFullPath(Path.Combine(repositoryRoot, "Backend", "HRMS.API", "appsettings.json"));

        Assert.Equal(expected, global::MigrationHost.ResolveRepositorySettingsPath(
            "appsettings.json", [migrationHostDirectory]));

        var configuration = global::MigrationHost.BuildConfiguration([]);
        var root = (IConfigurationRoot)configuration;
        var providerSummary = string.Join(", ", root.Providers.Select(provider =>
            $"{provider.GetType().Name}:{(provider.TryGet("MigrationHost:AllowedCatalogs:0", out _) ? "has-allowlist" : "no-allowlist")}"));
        Assert.True(configuration["MigrationHost:AllowedCatalogs:0"] == "hrms_catalog", providerSummary);
    }

    [Fact]
    public void SqlServer_catalog_chain_contains_recovery_migrations_in_order()
    {
        using var db = new HrmsCatalogDbContext(new DbContextOptionsBuilder<HrmsCatalogDbContext>()
            .UseSqlServer("Server=not-opened;Database=not-opened;", sql =>
                sql.MigrationsAssembly(typeof(HrmsCatalogDbContext).Assembly.FullName))
            .Options);

        Assert.Equal(
            [
                "20260823113202_InitialCatalog",
                "20260905142921_AddTenantDatabaseProvider",
                "20260906130913_AddPlatformIdentity",
                "20260908151928_AddTenantLoginIdentifierMode",
                "20260908161315_AddPasswordRecoverySettings",
                "20261008130000_AddPlatformPasswordRecovery"
            ],
            db.Database.GetMigrations().ToArray());
    }

    [Fact]
    public void MySql_catalog_chain_contains_recovery_migrations_in_order()
    {
        using var db = new HrmsCatalogDbContext(new DbContextOptionsBuilder<HrmsCatalogDbContext>()
            .UseMySQL("Server=not-opened;Database=not-opened;", mysql =>
                mysql.MigrationsAssembly("HRMS.Infrastructure.MySqlCatalogMigrations"))
            .Options);

        Assert.Equal(
            [
                "20260905181639_InitialMySqlCatalogSchema",
                "20260906130913_AddPlatformIdentity",
                "20260908151956_AddTenantLoginIdentifierMode",
                "20260908163001_AddPasswordRecoverySettings",
                "20261008130000_AddPlatformPasswordRecovery"
            ],
            db.Database.GetMigrations().ToArray());
    }

    [Fact]
    public void SqlServer_tenant_chain_contains_invitations_before_recovery_table()
    {
        using var db = new HrmsDbContext(new DbContextOptionsBuilder<HrmsDbContext>()
            .UseSqlServer("Server=not-opened;Database=not-opened;", sql =>
                sql.MigrationsAssembly(typeof(HrmsDbContext).Assembly.FullName))
            .Options, new TestTenantContext());

        var migrations = db.Database.GetMigrations().ToArray();
        Assert.Contains("20260907182740_AddUserInvitations", migrations);
        Assert.Contains("20260908161324_AddPasswordResetOtps", migrations);
        Assert.True(
            Array.IndexOf(migrations, "20260907182740_AddUserInvitations")
                < Array.IndexOf(migrations, "20260908161324_AddPasswordResetOtps"));
        Assert.Contains("20260913121202_AddEmployeeNoticePeriod", migrations);
    }

    [Fact]
    public void MySql_tenant_chain_contains_invitations_before_recovery_table()
    {
        using var db = new HrmsDbContext(new DbContextOptionsBuilder<HrmsDbContext>()
            .UseMySQL("Server=not-opened;Database=not-opened;", mysql =>
                mysql.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"))
            .Options, new TestTenantContext());

        var migrations = db.Database.GetMigrations().ToArray();
        Assert.Contains("20260905172008_InitialMySqlTenantSchema", migrations);
        Assert.Contains("20260907182803_AddUserInvitations", migrations);
        Assert.Contains("20260908163000_AddPasswordResetOtps", migrations);
        Assert.Contains("20260912090001_AddAttendanceWorkflowConcurrencyVersion", migrations);
        Assert.Contains("20260913130001_AddEmployeeNoticePeriod", migrations);
        Assert.Contains("20260914152734_AddEmploymentHistoryRevisions", migrations);
        Assert.Contains("20260915100000_EnhanceUserRoleAssignments", migrations);
        Assert.Contains("20261028043743_AddEmployeeImportPersistence", migrations);
        Assert.Contains("20261028052420_AddEmployeeImportClaimLease", migrations);
        Assert.Contains("20261202223700_AddLeaveApplicabilitySelectionGroups", migrations);
        Assert.Contains("20261203160936_AddLeaveApprovalWorkflow", migrations);
        Assert.Contains("20261204033115_AddFlexibleLeaveApprovers", migrations);
        Assert.Contains("20261204090000_AddLeaveWorkflowApplicability", migrations);
        Assert.Contains("20261204163000_EmployeeOfficialEmailKey", migrations);
        Assert.Equal(102, migrations.Length);
        Assert.Equal(migrations.Length, migrations.Distinct(StringComparer.Ordinal).Count());
        Assert.True(
            Array.IndexOf(migrations, "20260907182803_AddUserInvitations")
                < Array.IndexOf(migrations, "20260908163000_AddPasswordResetOtps"));
        Assert.True(
            Array.IndexOf(migrations, "20261028043743_AddEmployeeImportPersistence")
                < Array.IndexOf(migrations, "20261028052420_AddEmployeeImportClaimLease"));
        Assert.Contains("20260913130001_AddEmployeeNoticePeriod", migrations);
    }

    [Theory]
    [InlineData(false, "uniqueidentifier")]
    [InlineData(true, "char(36)")]
    public void Employee_import_target_migration_adds_a_nullable_identifier_to_both_tenant_providers(bool mysql, string columnType)
    {
        const string prior = "20261118120000_AddEmployeeImportMode";
        const string migrationId = "20261119120000_AddEmployeeImportPreparedTarget";
        var options = new DbContextOptionsBuilder<HrmsDbContext>();
        if (mysql)
            options.UseMySQL("Server=not-opened;Database=not-opened;",
                provider => provider.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"));
        else
            options.UseSqlServer("Server=not-opened;Database=not-opened;");
        using var db = new HrmsDbContext(options.Options, new TestTenantContext());
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations[migrationId], db.Database.ProviderName!);
        var operation = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal(("EmployeeImportRows", "PreparedTargetEmployeeId", columnType),
            (operation.Table, operation.Name, operation.ColumnType));
        Assert.True(operation.IsNullable);
        Assert.Null(operation.DefaultValue);
        var script = db.GetService<IMigrator>().GenerateScript(prior, migrationId);
        Assert.Matches(@"(?is)ALTER\s+TABLE\s+[^\r\n]+EmployeeImportRows[^\r\n]+\bADD\b[^\r\n]+PreparedTargetEmployeeId", script);
    }

    [Theory]
    [InlineData(false, "20261104173442_AddEmployeeImportRecoveryAudit")]
    [InlineData(true, "20261104173339_AddEmployeeImportRecoveryAudit")]
    public async Task Employee_import_mode_migration_is_discoverable_and_backfills_legacy_rows(bool mysql, string previousMigration)
    {
        const string id = "20261118120000_AddEmployeeImportMode";
        var options = new DbContextOptionsBuilder<HrmsDbContext>();
        if (mysql)
            options.UseMySQL("Server=not-opened;Database=not-opened;",
                provider => provider.MigrationsAssembly("HRMS.Infrastructure.MySqlMigrations"));
        else
            options.UseSqlServer("Server=not-opened;Database=not-opened;");
        using var db = new HrmsDbContext(options.Options, new TestTenantContext());
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations[id], db.Database.ProviderName!);
        var operation = Assert.IsType<AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal("EmployeeImportOperations", operation.Table);
        Assert.Equal("ImportMode", operation.Name);
        Assert.Equal(0, operation.DefaultValue);
        Assert.False(operation.IsNullable);
        var script = db.GetService<IMigrator>().GenerateScript(previousMigration, id);
        Assert.Matches(@"(?is)ALTER\s+TABLE\s+[^\r\n]+EmployeeImportOperations[^\r\n]+\bADD\b[^\r\n]+ImportMode[^\r\n]+DEFAULT\s+0", script);
        output.WriteLine(script);

        // Apply the same additive operation through SQLite's SQL generator to an existing row.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var sqlite = new HrmsDbContext(new DbContextOptionsBuilder<HrmsDbContext>().UseSqlite(connection).Options,
            new TestTenantContext());
        await sqlite.Database.ExecuteSqlRawAsync("CREATE TABLE EmployeeImportOperations (Id INTEGER PRIMARY KEY)");
        await sqlite.Database.ExecuteSqlRawAsync("INSERT INTO EmployeeImportOperations (Id) VALUES (1)");
        foreach (var command in sqlite.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations))
        {
            await using var sql = connection.CreateCommand();
            sql.CommandText = command.CommandText;
            await sql.ExecuteNonQueryAsync();
        }
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT ImportMode FROM EmployeeImportOperations WHERE Id = 1";
        Assert.Equal(0L, await read.ExecuteScalarAsync());
    }
}
