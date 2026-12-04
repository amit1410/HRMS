using HRMS.Application.Abstractions;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;

namespace HRMS.API;

internal static class LocalQaConnectionPreflight
{
    internal static async Task<int> RunAsync(WebApplication app)
    {
        var config = app.Configuration;
        var expected = config.GetSection("LocalQa:Expected");
        var stage = "CONFIGURATION";
        try
        {
            Require(app.Environment.IsDevelopment() && config.GetValue<bool>("LocalQa:ReadOnly")
                && config["Database:StartupMode"] == "Disabled");

            var serverUuid = Guid.Parse(expected["ServerUuid"]!);
            var port = expected.GetValue<uint>("Port");
            var account = expected["Account"]!;
            var login = expected["Login"]!;
            var catalogDatabase = expected["Catalog"]!;
            var tenantDatabase = expected["Database"]!;
            var ca = expected["Ca"]!;
            var tenant = new ShardDescriptor(Guid.Parse(expected["TenantId"]!), expected["TenantCode"]!,
                expected["Host"]!, expected["ShardKey"]!, TenantStatus.Active, DatabaseProviderType.MySql);
            Require(port is > 0 and <= 65535 && File.Exists(ca)
                && new[] { account, login, catalogDatabase, tenantDatabase, tenant.TenantCode, tenant.Host, tenant.ShardKey }
                    .All(value => !string.IsNullOrWhiteSpace(value)));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;

            stage = "CATALOG";
            var catalog = services.GetRequiredService<HrmsCatalogDbContext>();
            var catalogConnection = (MySqlConnection)catalog.Database.GetDbConnection();
            var catalogOptions = CheckOptions(catalogConnection, catalogDatabase);
            await catalog.Database.OpenConnectionAsync(token);
            await CheckSessionAsync(catalogConnection, catalogDatabase);

            stage = "ROUTE";
            var resolved = await services.GetRequiredService<ITenantShardResolver>().ResolveByHostAsync(tenant.Host, token);
            Require(tenant == resolved);
            services.GetRequiredService<IShardContext>().Use(tenant);

            stage = "TENANT";
            var database = services.GetRequiredService<HrmsDbContext>();
            var tenantConnection = (MySqlConnection)database.Database.GetDbConnection();
            var tenantOptions = CheckOptions(tenantConnection, tenantDatabase);
            Require(tenantOptions.Password == catalogOptions.Password);
            await database.Database.OpenConnectionAsync(token);
            await CheckSessionAsync(tenantConnection, tenantDatabase);

            await using var command = new MySqlCommand("SELECT LOWER(Id), TenantCode, ShardKey, Status FROM Tenants", tenantConnection);
            await using var row = await command.ExecuteReaderAsync(token);
            Require(await row.ReadAsync(token) && Guid.Parse(row.GetString(0)) == tenant.TenantId
                && row.GetString(1) == tenant.TenantCode && row.GetString(2) == tenant.ShardKey
                && row.GetInt32(3) == (int)TenantStatus.Active && !await row.ReadAsync(token));

            Console.WriteLine("LOCAL_QA_PREFLIGHT_PASS");
            return 0;

            MySqlConnectionStringBuilder CheckOptions(MySqlConnection connection, string schema)
            {
                var options = new MySqlConnectionStringBuilder(connection.ConnectionString);
                Require(options.Server == "127.0.0.1" && options.Port == port && options.UserID == login
                    && options.Database == schema && options.SslMode == MySqlSslMode.VerifyCA
                    && options.SslCa == ca && !string.IsNullOrEmpty(options.Password));
                return options;
            }

            async Task CheckSessionAsync(MySqlConnection connection, string schema)
            {
                await using var identity = new MySqlCommand("SELECT @@server_uuid, @@port, CURRENT_USER(), DATABASE()", connection);
                await using (var result = await identity.ExecuteReaderAsync(token))
                {
                    Require(await result.ReadAsync(token) && Guid.Parse(result.GetString(0)) == serverUuid
                        && result.GetInt32(1) == port && result.GetString(2) == account && result.GetString(3) == schema);
                }

                await using var tls = new MySqlCommand("SHOW SESSION STATUS LIKE 'Ssl_cipher'", connection);
                await using var cipher = await tls.ExecuteReaderAsync(token);
                Require(await cipher.ReadAsync(token) && !string.IsNullOrWhiteSpace(cipher.GetString(1)));
            }
        }
        catch (MySqlException ex)
        {
            Console.Error.WriteLine($"LOCAL_QA_PREFLIGHT_FAILED {stage} MYSQL_{ex.Number}");
            return 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine($"LOCAL_QA_PREFLIGHT_FAILED {stage}");
            return 1;
        }
    }

    private static void Require(bool value)
    {
        if (!value)
            throw new InvalidOperationException("The database connection did not match the local QA configuration.");
    }
}
