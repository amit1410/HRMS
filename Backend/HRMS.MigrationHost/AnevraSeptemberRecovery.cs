using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HRMS.Infrastructure.MySqlMigrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using MySql.Data.MySqlClient;

internal sealed class AnevraSeptemberRecovery
{
    internal const string LegacyId = "20260914210000_FixEmployeeEmploymentRevisionSchema";
    internal const string RevisionId = "20260914152734_AddEmploymentHistoryRevisions";
    internal const string OriginalUuid = "427ae1f9-8277-11f1-8100-e0d55d3beb5a";
    internal const string RecoveryUuid = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222";
    private const string RehearsalSha256 = "050E133F5ED0087E7B14184CD58B8F7370B8BDE4B9983EF3882C3C38693DF188";
    private const string LegacyIndex = "IX_EmployeeEmploymentHistory_EffectiveRevision";
    private const string CanonicalIndex = "IX_EmpHist_EffectiveRevision";
    private readonly string[] startingHistory;
    private readonly string[] prerequisites;

    internal AnevraSeptemberRecovery(string[] startingHistory, string[] prerequisites)
    {
        this.startingHistory = startingHistory;
        this.prerequisites = prerequisites;
    }

    internal static AnevraSeptemberRecovery Load(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("An absolute ANEVRA01 rehearsal evidence path is required.");
        using var file = File.OpenRead(path);
        if (file.Length > 128 * 1024)
            throw new InvalidOperationException("ANEVRA01 rehearsal evidence does not match the approved SHA-256.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != RehearsalSha256)
            throw new InvalidOperationException("ANEVRA01 rehearsal evidence does not match the approved SHA-256.");
        var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        using var document = JsonDocument.Parse(bytes.AsMemory(offset));
        var history = ReadIds(document, "appliedMigrations");
        var pending = ReadIds(document, "missingPrerequisiteMigrations");
        if (history.Length != 22 || !history.Contains(LegacyId, StringComparer.Ordinal) || pending.Length != 68
            || pending[0] != RevisionId || pending[^1] != AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId)
            throw new InvalidOperationException("Invalid ANEVRA01 rehearsal migration sequence.");
        return new AnevraSeptemberRecovery(history, pending);
    }

    private static string[] ReadIds(JsonDocument document, string name) =>
        document.RootElement.GetProperty(name).EnumerateArray().Select(item => item.GetString()!).ToArray();

    internal void ValidateStartingHistory(IReadOnlyList<string> applied, IReadOnlyList<string> pending, IReadOnlyList<string> known)
    {
        if (!applied.SequenceEqual(startingHistory, StringComparer.Ordinal)
            || known.Contains(LegacyId, StringComparer.Ordinal)
            || !pending.SequenceEqual(known.Except(startingHistory, StringComparer.Ordinal), StringComparer.Ordinal)
            || !pending.Take(prerequisites.Length + 2).SequenceEqual(prerequisites.Concat(AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds), StringComparer.Ordinal))
            throw new InvalidOperationException("ANEVRA01 recovery requires the exact rehearsed starting history and pending sequence.");
        var canonicalBaseline = startingHistory.Where(id => id != LegacyId).Concat(prerequisites).Order(StringComparer.Ordinal).ToArray();
        AnevraWelcomeInvitationMigrationGuard.ValidatePending(pending.Skip(prerequisites.Length).ToArray(), canonicalBaseline, known);
    }

    internal IReadOnlyList<string> ValidateCompletedHistory(IReadOnlyList<string> applied, bool welcomeApplied)
    {
        var expected = startingHistory.Concat(prerequisites);
        if (welcomeApplied)
            expected = expected.Concat(AnevraWelcomeInvitationMigrationPlan.OrderedMigrationIds);
        if (!applied.SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidOperationException("ANEVRA01 recovery did not record the exact expected migration history.");
        // Only a history already compared in full can enter the ordinary prefix guard.
        return applied.Where(id => id != LegacyId).ToArray();
    }

    internal static void ValidateEndpoint(string? configuredUuid, string requestedUuid, uint port)
    {
        if (!Guid.TryParse(configuredUuid, out var approved) || approved == Guid.Empty
            || !Guid.TryParse(requestedUuid, out var requested) || requested != approved
            || approved == Guid.Parse(OriginalUuid) || port <= 3306)
            throw new InvalidOperationException("ANEVRA01 recovery requires an explicitly allowlisted, separate MySQL endpoint.");
    }

    internal static void ValidateRecoveryServerUuid(string? actualUuid)
    {
        if (!string.Equals(actualUuid, RecoveryUuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ANEVRA01 recovery server UUID is missing or does not match the approved recovery instance.");
    }

    internal static async Task ValidateRecoveryServerUuidAsync(DbContext tenant, CancellationToken token)
    {
        var connection = tenant.Database.GetDbConnection();
        var openHere = connection.State != System.Data.ConnectionState.Open;
        if (openHere) await tenant.Database.OpenConnectionAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT @@server_uuid";
            ValidateRecoveryServerUuid(Convert.ToString(await command.ExecuteScalarAsync(token)));
        }
        finally
        {
            if (openHere) await tenant.Database.CloseConnectionAsync();
        }
    }

    internal static void ValidateConnection(string connectionString)
    {
        var connection = new MySqlConnectionStringBuilder(connectionString);
        if (connection.Server != "127.0.0.1"
            || connection.SslMode is not (MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull)
            || string.IsNullOrWhiteSpace(connection.SslCa))
            throw new InvalidOperationException("ANEVRA01 recovery requires loopback with CA-verified TLS.");
    }

    internal static async Task ValidateStartingSchemaAsync(DbContext tenant, CancellationToken token, bool requireOpenConnection = false)
    {
        var connection = tenant.Database.GetDbConnection();
        var openHere = connection.State != System.Data.ConnectionState.Open;
        if (openHere && requireOpenConnection)
            throw new InvalidOperationException("ANEVRA01 schema validation requires the original open maintenance connection.");
        if (openHere) await tenant.Database.OpenConnectionAsync(token);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM __EFMigrationsHistory
                    WHERE MigrationId='20260914210000_FixEmployeeEmploymentRevisionSchema' AND ProductVersion='10.0.11'),
                  (SELECT COUNT(*) FROM Tenants
                    WHERE Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e' AND BINARY TenantCode='ANEVRA01'
                      AND BINARY Host='anevra01.localhost' AND BINARY ShardKey='anevra01' AND Status=1),
                  (SELECT COUNT(*) FROM Tenants),
                  (SELECT COUNT(*) FROM Employees),
                  (SELECT COUNT(*) FROM information_schema.COLUMNS
                    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='employeeemploymenthistory' AND (
                      (COLUMN_NAME='RevisionNumber' AND COLUMN_TYPE='int' AND IS_NULLABLE='NO' AND COLUMN_DEFAULT='1')
                      OR (COLUMN_NAME='IsSuperseded' AND COLUMN_TYPE='tinyint(1)' AND IS_NULLABLE='NO' AND COLUMN_DEFAULT='0')
                      OR (COLUMN_NAME='SupersededAtUtc' AND COLUMN_TYPE='datetime(6)' AND IS_NULLABLE='YES' AND COLUMN_DEFAULT IS NULL))),
                  (SELECT COUNT(*) FROM information_schema.STATISTICS
                    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='employeeemploymenthistory'
                      AND INDEX_NAME='IX_EmpHist_EffectiveRevision'),
                  (SELECT IF(COUNT(*)=4 AND COUNT(SUB_PART)=0 AND MAX(NON_UNIQUE)=0,
                      GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX), '')
                    FROM information_schema.STATISTICS
                    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='employeeemploymenthistory'
                      AND INDEX_NAME='IX_EmployeeEmploymentHistory_EffectiveRevision'),
                  (SELECT COUNT(*) FROM EmployeeEmploymentHistory WHERE RevisionNumber < 1
                    OR IsSuperseded NOT IN (0,1) OR (IsSuperseded=1 AND SupersededAtUtc IS NULL));
                """;
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token) || reader.GetInt64(0) != 1 || reader.GetInt64(1) != 1
                || reader.GetInt64(2) != 1 || reader.GetInt64(3) != 5 || reader.GetInt64(4) != 3 || reader.GetInt64(5) != 0
                || reader.GetString(6) != "TenantId,EmployeeId,EffectiveFrom,RevisionNumber" || reader.GetInt64(7) != 0)
                throw new InvalidOperationException("ANEVRA01 recovery schema or tenant data does not match the rehearsed starting state.");
        }
        finally
        {
            if (openHere) await tenant.Database.CloseConnectionAsync();
        }
    }

    internal static Task ApplyPrerequisitesAsync(DbContext tenant, CancellationToken token) =>
        tenant.GetService<IMigrator>().MigrateAsync(AnevraWelcomeInvitationMigrationPlan.RequiredBaselineMigrationId, token);

    // This service is installed only after opting into the hash-bound recovery path.
    // EF still writes the canonical record for the real schema change.
#pragma warning disable EF1001
    internal sealed class RecoveryMigrationsAssembly(
        ICurrentDbContext context, IDbContextOptions options, IMigrationsIdGenerator ids,
        IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
        : MigrationsAssembly(context, options, ids, logger)
    {
        public override Migration CreateMigration(TypeInfo migrationClass, string activeProvider) =>
            migrationClass.AsType() == typeof(AddEmploymentHistoryRevisions)
                ? new ReconcileExistingRevisions { ActiveProvider = activeProvider }
                : base.CreateMigration(migrationClass, activeProvider);
    }
#pragma warning restore EF1001

    [Migration(RevisionId)]
    private sealed class ReconcileExistingRevisions : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.RenameIndex(name: LegacyIndex, table: "EmployeeEmploymentHistory", newName: CanonicalIndex);

        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Restore the approved recovery backup instead of downgrading this reconciliation.");
    }
}
