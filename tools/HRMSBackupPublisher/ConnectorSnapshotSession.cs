using MySql.Data.MySqlClient;
using System.Security.Cryptography;
using System.Text;

namespace HRMSBackupPublisher;

// Disposable-only transport. Production dispatch must never construct this type.
internal sealed class ConnectorSnapshotSession : IMySqlSnapshotSession
{
    private readonly MySqlConnection connection;
    private readonly SnapshotIdentity expected;
    private bool fenced, transaction;
    private bool metadataVisibility;
    private ConnectorSnapshotSession(MySqlConnection connection, SnapshotIdentity expected)
        => (this.connection, this.expected) = (connection, expected);

    internal static async Task<ConnectorSnapshotSession> OpenAsync(string connectionString, string uuid,
        string authorizationId, CancellationToken token)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString);
        ValidateOptions(builder, uuid, authorizationId);
        builder.Pooling = false; builder.ConnectionTimeout = 5; builder.DefaultCommandTimeout = 10;
        var connection = new MySqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(token);
            var provisional = new SnapshotIdentity(builder.Database, uuid, "", authorizationId, true, true);
            var session = new ConnectorSnapshotSession(connection, provisional);
            var rows = await session.QueryAsync("SELECT DATABASE(), @@server_uuid, CONNECTION_ID(), CURRENT_ROLE()", token);
            if (rows.Count != 1 || rows[0][0] != builder.Database || rows[0][1] != uuid || rows[0][3] != "NONE")
                throw new UnauthorizedAccessException("Disposable source identity or active role mismatch.");
            var cipher = await session.QueryAsync("SHOW SESSION STATUS LIKE 'Ssl_cipher'", token);
            if (cipher.Count != 1 || string.IsNullOrWhiteSpace(cipher[0][1])) throw new UnauthorizedAccessException("TLS is absent.");
            var grants = await session.QueryAsync("SHOW GRANTS FOR CURRENT_USER()", token);
            ValidateGrants(grants.Select(x => x[0]), builder.Database);
            var completeVisibility = grants.Any(x => x[0].Contains("SHOW_ROUTINE", StringComparison.Ordinal)) &&
                new[] { "SELECT", "SHOW VIEW", "TRIGGER", "EVENT" }.All(p => grants.Any(x => x[0].Contains(p, StringComparison.Ordinal) && x[0].Contains($"ON `{builder.Database}`.*", StringComparison.Ordinal)));
            return new ConnectorSnapshotSession(connection, provisional with { ConnectionId = rows[0][2] }) { metadataVisibility = completeVisibility };
        }
        catch { await connection.DisposeAsync(); throw new InvalidOperationException("Disposable MySQL connection or validation failed; credential diagnostics suppressed."); }
    }

    internal static void ValidateOptions(MySqlConnectionStringBuilder builder, string uuid, string authorizationId)
    {
        if (builder.Server != "127.0.0.1" || builder.Port is < 34060 or > 34063 ||
            !builder.Database.StartsWith("hrms_restore_synthetic_", StringComparison.Ordinal) ||
            builder.Database.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')) ||
            builder.SslMode != MySqlSslMode.VerifyFull || string.IsNullOrWhiteSpace(builder.SslCa) ||
            !File.Exists(builder.SslCa) || string.IsNullOrWhiteSpace(uuid) || !Guid.TryParse(authorizationId, out _))
            throw new UnauthorizedAccessException("Disposable transport requires loopback scope, CA-validated VerifyFull and authorization binding.");
    }

    internal static void ValidateGrants(IEnumerable<string> grants, string database)
    {
        var select = false; var backup = false;
        foreach (var grant in grants)
        {
            if (grant.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Grant authority is forbidden.");
            var on = grant.IndexOf(" ON ", StringComparison.Ordinal); var to = grant.IndexOf(" TO ", StringComparison.Ordinal);
            if (!grant.StartsWith("GRANT ", StringComparison.Ordinal) || on < 0 || to <= on) throw new UnauthorizedAccessException("Unrecognized grant.");
            var scope = grant[(on + 4)..to];
            foreach (var privilege in grant[6..on].Split(',', StringSplitOptions.TrimEntries))
            {
                if (privilege == "USAGE" && scope == "*.*") continue;
                if (privilege == "BACKUP_ADMIN" && scope == "*.*") { backup = true; continue; }
                if (privilege == "SHOW_ROUTINE" && scope == "*.*") continue;
                if (scope != $"`{database}`.*" || privilege is not ("SELECT" or "SHOW VIEW" or "TRIGGER" or "EVENT")) throw new UnauthorizedAccessException("Source privilege outside disposable inventory policy.");
                if (privilege == "SELECT") select = true;
            }
        }
        if (!select || !backup) throw new UnauthorizedAccessException("SELECT and explicit disposable BACKUP_ADMIN fence privilege required.");
    }

    public async Task<SnapshotIdentity> InspectAsync(CancellationToken token)
    {
        var rows = await QueryAsync("SELECT DATABASE(), @@server_uuid, CONNECTION_ID()", token);
        if (rows.Count != 1) throw new InvalidDataException("Ambiguous connection identity.");
        return expected with { Database = rows[0][0], ServerUuid = rows[0][1], ConnectionId = rows[0][2] };
    }
    public async Task BeginFencedSnapshotAsync(CancellationToken token)
    {
        await ExecuteAsync("LOCK INSTANCE FOR BACKUP", token); fenced = true;
        await ExecuteAsync("SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ", token);
        await ExecuteAsync("START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY", token); transaction = true;
    }
    public async Task VerifyFenceAsync(CancellationToken token)
    {
        if (!fenced || !transaction || await InspectAsync(token) != expected) throw new InvalidDataException("Snapshot connection or lifecycle lost.");
        // LOCK INSTANCE FOR BACKUP does not freeze every programmable object/setting.
        // Full-object production consistency remains blocked.
    }
    public async Task<MySqlObjectInventory> ReadInventoryAsync(string id, CancellationToken token)
    {
        await VerifyFenceAsync(token);
        if (!metadataVisibility) throw new UnauthorizedAccessException("Complete metadata visibility requires SELECT, SHOW VIEW, TRIGGER, EVENT and SHOW_ROUTINE evidence.");
        var objects = new List<MySqlInventoryObject>();
        var settings = await QueryAsync("SELECT DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=DATABASE()", token);
        if (settings.Count != 1) throw new InvalidDataException("Database metadata invisible.");
        objects.Add(new(MySqlObjectKind.DatabaseSettings, "settings", Hash(settings[0])));
        var tables = await QueryAsync("SELECT TABLE_NAME, ENGINE, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() ORDER BY TABLE_NAME", token);
        var programmable = false;
        foreach (var table in tables)
        {
            if (table[2] == "VIEW")
            {
                await Definition(MySqlObjectKind.View, table[0], "VIEW"); programmable = true; continue;
            }
            if (table[1] != "InnoDB" || table[2] != "BASE TABLE") throw new InvalidDataException("Only InnoDB base tables supported.");
            var name = "`" + table[0].Replace("`", "``") + "`";
            var definition = await QueryAsync("SHOW CREATE TABLE " + name, token);
            if (definition.Count != 1) throw new InvalidDataException("Table definition unavailable.");
            objects.Add(new(MySqlObjectKind.Table, table[0], Hash(definition[0])));
            var rows = await QueryAsync("SELECT * FROM " + name, token, typed: true);
            // Bounded fixture fingerprint: binary values are base64 and NULL is distinct.
            var rowHashes = rows.Select(Hash).Order(StringComparer.Ordinal).ToArray();
            objects.Add(new(MySqlObjectKind.Data, table[0], Hash(rowHashes)));
        }
        await Metadata(MySqlObjectKind.Column, "COLUMNS", "TABLE_NAME, COLUMN_NAME", "TABLE_SCHEMA");
        await Metadata(MySqlObjectKind.Index, "STATISTICS", "TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX", "TABLE_SCHEMA");
        await Metadata(MySqlObjectKind.Constraint, "TABLE_CONSTRAINTS", "TABLE_NAME, CONSTRAINT_NAME", "CONSTRAINT_SCHEMA");
        await Metadata(MySqlObjectKind.ForeignKey, "KEY_COLUMN_USAGE", "TABLE_NAME, CONSTRAINT_NAME, ORDINAL_POSITION", "CONSTRAINT_SCHEMA");
        await Metadata(MySqlObjectKind.ForeignKey, "REFERENTIAL_CONSTRAINTS", "TABLE_NAME, CONSTRAINT_NAME", "CONSTRAINT_SCHEMA");
        await Metadata(MySqlObjectKind.PrimaryKey, "TABLE_CONSTRAINTS", "TABLE_NAME, CONSTRAINT_NAME", "CONSTRAINT_SCHEMA");
        foreach (var row in await QueryAsync("SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE() ORDER BY TRIGGER_NAME", token))
        { await Definition(MySqlObjectKind.Trigger, row[0], "TRIGGER"); programmable = true; }
        foreach (var row in await QueryAsync("SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=DATABASE() ORDER BY ROUTINE_NAME", token))
        { await Definition(row[1] == "PROCEDURE" ? MySqlObjectKind.Procedure : MySqlObjectKind.Function, row[0], row[1]); programmable = true; }
        foreach (var row in await QueryAsync("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE() ORDER BY EVENT_NAME", token))
        { await Definition(MySqlObjectKind.Event, row[0], "EVENT"); programmable = true; }
        if (programmable) throw new NotSupportedException("Programmable objects/views acquired but their DDL consistency cannot be certified by backup lock alone.");
        var result = new MySqlObjectInventory(expected.Database, expected.ServerUuid, id, objects);
        MySqlInventoryComparison.Validate(result); await VerifyFenceAsync(token); return result;

        async Task Definition(MySqlObjectKind kind, string objectName, string type)
        {
            if (type is not ("VIEW" or "TRIGGER" or "PROCEDURE" or "FUNCTION" or "EVENT")) throw new InvalidDataException();
            var rows = await QueryAsync("SHOW CREATE " + type + " `" + objectName.Replace("`", "``") + "`", token);
            if (rows.Count != 1 || rows[0].Any(x => x == "<NULL>")) throw new InvalidDataException("Object definition invisible.");
            objects.Add(new(kind, objectName, Hash(rows[0])));
        }
        async Task Metadata(MySqlObjectKind kind, string table, string order, string schema)
        {
            var rows = await QueryAsync($"SELECT * FROM information_schema.{table} WHERE {schema}=DATABASE() ORDER BY {order}", token);
            objects.Add(new(kind, "$" + table, Hash(rows.Select(Hash).ToArray())));
        }
    }
    public Task ExportAsync(string id, CancellationToken token) => throw new NotSupportedException("Complete export remains blocked.");
    public async Task RollbackAndReleaseAsync(CancellationToken token)
    {
        try { if (transaction) await ExecuteAsync("ROLLBACK", token); }
        finally { transaction = false; if (fenced) { await ExecuteAsync("UNLOCK INSTANCE", token); fenced = false; } }
    }
    public ValueTask DisposeAsync() => connection.DisposeAsync();
    private static string Hash(string[] fields) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(fields))));
    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        using var command = new MySqlCommand(sql, connection) { CommandTimeout = 10 };
        try { await command.ExecuteNonQueryAsync(token); } catch { throw new IOException("Disposable session command failed; details suppressed."); }
    }
    private async Task<List<string[]>> QueryAsync(string sql, CancellationToken token, bool typed = false)
    {
        using var command = new MySqlCommand(sql, connection) { CommandTimeout = 10 };
        try
        {
            using var reader = await command.ExecuteReaderAsync(token); var rows = new List<string[]>();
            while (await reader.ReadAsync(token))
            {
                if (rows.Count >= 10000) throw new InvalidDataException("Metadata safety limit exceeded.");
                var fields = new string[reader.FieldCount];
                for (var i = 0; i < fields.Length; i++) fields[i] = reader.IsDBNull(i) ? "<NULL>" : reader.GetValue(i) is byte[] bytes ? "binary:" + Convert.ToBase64String(bytes) : (typed ? "value:" : "") + Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
                rows.Add(fields);
            }
            return rows;
        }
        catch { throw new IOException("Disposable metadata query failed; details suppressed."); }
    }
}
