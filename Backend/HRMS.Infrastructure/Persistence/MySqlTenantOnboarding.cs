using System.Security.Cryptography;
using System.Text;
using HRMS.Application.Abstractions;
using HRMS.Domain.Entities;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Sharding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MySql.Data.MySqlClient;

namespace HRMS.Infrastructure.Persistence;

internal sealed class MySqlTenantOnboarding(IConfiguration configuration, IShardConnectionStringFactory shards)
{
    private const string OwnerTable = "__HrmsProvisioningOwner";

    public HrmsCatalogDbContext OpenCatalog()
    {
        if (ConfiguredProvider.ResolveCatalogProvider(configuration) is not ConfiguredProvider.CatalogProviderKind.MySql)
            throw MissingConfiguration();

        var connection = WithProvisioningIdentity(
            ConfiguredProvider.ResolveCatalogConnectionString(configuration, ConfiguredProvider.CatalogProviderKind.MySql));
        var options = new DbContextOptionsBuilder<HrmsCatalogDbContext>()
            .UseMySQL(connection.ConnectionString, mysql => mysql.MigrationsAssembly(DatabaseProviderNames.MySqlCatalogMigrationsAssembly))
            .Options;
        return new HrmsCatalogDbContext(options);
    }

    public HrmsDbContext OpenShard(ShardDescriptor shard, IServiceProvider services)
    {
        var connection = ShardConnection(shard);
        var options = new DbContextOptionsBuilder<HrmsDbContext>()
            .UseMySQL(connection.ConnectionString, mysql => mysql.MigrationsAssembly(DatabaseProviderNames.MySqlMigrationsAssembly))
            .AddInterceptors(services.GetRequiredService<MySqlConcurrencyTokenInterceptor>())
            .Options;
        return new HrmsDbContext(options, services.GetRequiredService<ITenantContext>());
    }

    // The dedicated, non-pooled session owns the lock across registration, DDL and activation.
    public async Task<MySqlConnection> LockShardAsync(ShardDescriptor shard, CancellationToken cancellationToken)
    {
        var settings = ShardConnection(shard);
        var lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("HRMS onboarding:" + settings.Database)));
        settings.Database = string.Empty;
        settings.Pooling = false;
        var connection = new MySqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand("SELECT GET_LOCK(@name, 0)", connection);
            command.Parameters.AddWithValue("@name", lockName);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 1)
                throw new TenantProvisioningException("MySqlOnboardingInProgress", "Another request is provisioning this shard.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task AssertFreshShardAsync(
        MySqlConnection session, ShardDescriptor shard, CancellationToken cancellationToken)
    {
        if (await SchemaExistsAsync(session, ShardConnection(shard).Database, cancellationToken))
            throw ExistingShard();
    }

    public async Task PrepareShardAsync(
        MySqlConnection session, HrmsDbContext db, ShardDescriptor shard, bool retry, CancellationToken cancellationToken)
    {
        var database = ShardConnection(shard).Database;
        if (!await SchemaExistsAsync(session, database, cancellationToken))
        {
            try
            {
                await using var create = new MySqlCommand($"CREATE DATABASE `{database}`", session);
                await create.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (MySqlException ex) when (ex.Number == 1007)
            {
                throw ExistingShard();
            }
            await using var createOwner = new MySqlCommand(
                $"CREATE TABLE `{database}`.`{OwnerTable}` (Slot TINYINT NOT NULL PRIMARY KEY, TenantId CHAR(36) NOT NULL)", session);
            await createOwner.ExecuteNonQueryAsync(cancellationToken);
            await using var writeOwner = new MySqlCommand(
                $"INSERT INTO `{database}`.`{OwnerTable}` (Slot, TenantId) VALUES (1, @tenantId)", session);
            writeOwner.Parameters.AddWithValue("@tenantId", shard.TenantId.ToString("D"));
            await writeOwner.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        if (!retry)
            throw ExistingShard();

        try
        {
            await using var owner = new MySqlCommand($"SELECT TenantId FROM `{database}`.`{OwnerTable}` WHERE Slot = 1", session);
            if (!Guid.TryParse(Convert.ToString(await owner.ExecuteScalarAsync(cancellationToken)), out var tenantId)
                || tenantId != shard.TenantId)
                throw ExistingShard();
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            throw ExistingShard();
        }

        var migrations = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        TenantProvisioningService.ValidateMySqlMigrationHistory(migrations, db.Database.GetMigrations().ToArray(), database);
        if (await db.Tenants.AnyAsync(other => other.Id != shard.TenantId, cancellationToken))
            throw ExistingShard();
    }

    private static async Task<bool> SchemaExistsAsync(MySqlConnection connection, string database, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @name", connection);
        command.Parameters.AddWithValue("@name", database);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private MySqlConnectionStringBuilder ShardConnection(ShardDescriptor shard)
    {
        if (!shards.UsesManagedMySql(shard.ShardKey))
            throw new TenantProvisioningException("MySqlManagedShardRequired", "This shard key is reserved or managed MySQL provisioning is not configured.");
        var connection = WithProvisioningIdentity(shards.For(shard));
        if (!TenantProvisioningService.IsSafeMySqlDatabaseName(connection.Database))
            throw new TenantProvisioningException("MySqlDatabaseNameInvalid", "The shard key is too long for the configured MySQL database prefix.");
        return connection;
    }

    private MySqlConnectionStringBuilder WithProvisioningIdentity(string runtimeConnection)
    {
        var user = configuration["TenantProvisioning:MySqlUser"];
        var password = configuration["TenantProvisioning:MySqlPassword"];
        var options = new MySqlConnectionStringBuilder(runtimeConnection);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password)
            || user.Equals(options.UserID, StringComparison.OrdinalIgnoreCase)
            || user.Equals("root", StringComparison.OrdinalIgnoreCase)
            || options.SslMode is not (MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull))
            throw MissingConfiguration();
        options.UserID = user;
        options.Password = password;
        return options;
    }

    private static TenantProvisioningException MissingConfiguration() =>
        new("MySqlProvisioningConfigurationMissing", "The dedicated MySQL provisioning credential and CA-verified connections must be configured.");

    private static TenantProvisioningException ExistingShard() =>
        new("MySqlShardAlreadyExists", "The target MySQL database already exists and its ownership could not be established for this operation.");
}
