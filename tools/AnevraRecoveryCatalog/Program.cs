using HRMS.Infrastructure.Persistence.Catalog;
using Microsoft.EntityFrameworkCore;
using MySql.EntityFrameworkCore.Extensions;
using MySql.Data.MySqlClient;

const string catalogName = "hrms_catalog_anevra01_recovery";
const string tenantDatabase = "hrms_anevra01";
const string expectedUuid = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222";
const string tenantId = "f92b6b9a-512a-42b2-b653-907cc2c1f70e";
var catalogConnectionText = Environment.GetEnvironmentVariable("ConnectionStrings__MySqlCatalog")
    ?? throw new InvalidOperationException("Catalog connection is required.");
var tenantConnectionText = Environment.GetEnvironmentVariable("ANEVRA_TENANT_CONNECTION")
    ?? throw new InvalidOperationException("Tenant verification connection is required.");

var catalogBuilder = new MySqlConnectionStringBuilder(catalogConnectionText);
var tenantBuilder = new MySqlConnectionStringBuilder(tenantConnectionText);
if (catalogBuilder.Server != "127.0.0.1" || catalogBuilder.Port != 54198 || catalogBuilder.Database != catalogName ||
    tenantBuilder.Server != "127.0.0.1" || tenantBuilder.Port != 54198 || tenantBuilder.Database != tenantDatabase ||
    catalogBuilder.SslMode != MySqlSslMode.VerifyCA || tenantBuilder.SslMode != MySqlSslMode.VerifyCA ||
    catalogBuilder.SslCa != tenantBuilder.SslCa)
    throw new InvalidOperationException("Recovery endpoint, database, or TLS configuration does not match the approved target.");

var serverProbe = new MySqlConnectionStringBuilder(catalogConnectionText) { Database = string.Empty };
await using (var server = new MySqlConnection(serverProbe.ConnectionString))
{
    await server.OpenAsync();
    await using var identity = server.CreateCommand();
    identity.CommandText = "SELECT @@server_uuid";
    if (!string.Equals(Convert.ToString(await identity.ExecuteScalarAsync()), expectedUuid, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Connected MySQL server UUID does not match the approved recovery instance.");
}

await using (var tenant = new MySqlConnection(tenantConnectionText))
{
    await tenant.OpenAsync();
    await using var baseline = tenant.CreateCommand();
    baseline.CommandText = "SELECT (SELECT COUNT(*) FROM Employees), (SELECT COUNT(*) FROM __EFMigrationsHistory), @@server_uuid, DATABASE()";
    await using var result = await baseline.ExecuteReaderAsync();
    await result.ReadAsync();
    if (result.GetInt64(0) != 5 || result.GetInt64(1) != 22 ||
        result.GetString(2) != expectedUuid || result.GetString(3) != tenantDatabase)
        throw new InvalidOperationException("Tenant baseline verification failed before catalog changes.");
}

var options = new DbContextOptionsBuilder<HrmsCatalogDbContext>()
    .UseMySQL(catalogConnectionText, mysql => mysql.MigrationsAssembly("HRMS.Infrastructure.MySqlCatalogMigrations"))
    .Options;
await using (var catalog = new HrmsCatalogDbContext(options))
{
    await catalog.Database.MigrateAsync();
}

await using (var catalogConnection = new MySqlConnection(catalogConnectionText))
{
    await catalogConnection.OpenAsync();
    await using var check = catalogConnection.CreateCommand();
    check.CommandText = "SELECT Id, TenantCode, Host, ShardKey, DatabaseProvider, TenantName, Status FROM Tenants WHERE Id=@id OR TenantCode=@code OR Host=@host OR ShardKey=@shard";
    check.Parameters.AddWithValue("@id", tenantId);
    check.Parameters.AddWithValue("@code", "ANEVRA01");
    check.Parameters.AddWithValue("@host", "anevra01.localhost");
    check.Parameters.AddWithValue("@shard", "anevra01");
    await using var reader = await check.ExecuteReaderAsync();
    if (await reader.ReadAsync())
    {
        var exact = reader.GetString(0).Equals(tenantId, StringComparison.OrdinalIgnoreCase)
            && reader.GetString(1) == "ANEVRA01" && reader.GetString(2) == "anevra01.localhost"
            && reader.GetString(3) == "anevra01" && reader.GetString(4) == "MySql"
            && reader.GetString(5) == "Anevra Technology" && reader.GetInt32(6) == 1;
        if (!exact || await reader.ReadAsync()) throw new InvalidOperationException("Conflicting or ambiguous tenant route exists. No route was changed.");
        Console.WriteLine("Existing approved route verified.");
    }
    else
    {
        await reader.DisposeAsync();
        await using var insert = catalogConnection.CreateCommand();
        insert.CommandText = "INSERT INTO Tenants (Id,TenantCode,Host,ShardKey,DatabaseProvider,TenantName,Status,CreatedDate,ModifiedDate) VALUES (@id,@code,@host,@shard,'MySql',@name,1,UTC_TIMESTAMP(6),NULL)";
        insert.Parameters.AddWithValue("@id", tenantId);
        insert.Parameters.AddWithValue("@code", "ANEVRA01");
        insert.Parameters.AddWithValue("@host", "anevra01.localhost");
        insert.Parameters.AddWithValue("@shard", "anevra01");
        insert.Parameters.AddWithValue("@name", "Anevra Technology");
        await insert.ExecuteNonQueryAsync();
        Console.WriteLine("Approved tenant route registered.");
    }
}

await using (var tenant = new MySqlConnection(tenantConnectionText))
{
    await tenant.OpenAsync();
    await using var verify = tenant.CreateCommand();
    verify.CommandText = "SELECT (SELECT COUNT(*) FROM Employees), (SELECT COUNT(*) FROM __EFMigrationsHistory), @@server_uuid, DATABASE()";
    await using var result = await verify.ExecuteReaderAsync();
    await result.ReadAsync();
    var employees = result.GetInt64(0);
    var migrations = result.GetInt64(1);
    if (employees != 5 || migrations != 22 || result.GetString(2) != expectedUuid || result.GetString(3) != tenantDatabase)
        throw new InvalidOperationException("Tenant read-only preservation check did not match the approved baseline.");
    Console.WriteLine($"Verified tenant database, server UUID, employees={employees}, migrations={migrations}.");
}
