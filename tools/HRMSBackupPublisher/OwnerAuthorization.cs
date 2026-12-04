using System.Security.Principal;
using System.Text.Json;

namespace HRMSBackupPublisher;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed record OwnerAuthorizationRecord(
    bool Approved,
    string AuthorizationId,
    string OwnerSid,
    string MachineName,
    string Purpose,
    string Scope,
    string TestRoot,
    string DataDirectory,
    int Port,
    string InstanceId,
    string Database,
    DateTimeOffset ExpiresUtc,
    string CleanupOwner);

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class OwnerAuthorization
{
    private const string Purpose = "synthetic-disposable-mysql-test";
    private const string Scope = "synthetic-only";
    private const int MaxRecordBytes = 64 * 1024;

    public static OwnerAuthorizationRecord Validate(string path, DisposableIntegrationPlan plan, bool consume)
    {
        if (!Path.IsPathRooted(path)) throw new ArgumentException("Owner authorization path must be absolute.", nameof(path));
        var fullPath = Path.GetFullPath(path); var repo = Path.GetFullPath(Environment.CurrentDirectory);
        if (IsUnder(fullPath, repo)) throw new UnauthorizedAccessException("Owner authorization must be outside the repository.");
        if (!File.Exists(fullPath) || (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) throw new FileNotFoundException("Owner authorization file is missing or reparse-linked.", fullPath);
        WindowsAcl.VerifyFileRestricted(fullPath);
        var info = new FileInfo(fullPath); if (info.Length <= 0 || info.Length > MaxRecordBytes) throw new InvalidDataException("Owner authorization record size is invalid.");
        var record = JsonSerializer.Deserialize<OwnerAuthorizationRecord>(File.ReadAllText(fullPath)) ?? throw new InvalidDataException("Owner authorization record is invalid.");
        var now = DateTimeOffset.UtcNow;
        if (!record.Approved || record.Purpose != Purpose || record.Scope != Scope || !Guid.TryParse(record.AuthorizationId, out _) || record.ExpiresUtc <= now || record.ExpiresUtc > now.AddMinutes(15) || string.IsNullOrWhiteSpace(record.CleanupOwner)) throw new UnauthorizedAccessException("Owner authorization is missing approval, scope, identifier, expiry, cleanup owner, or exceeds the 15-minute window.");
        var currentSid = WindowsIdentity.GetCurrent().User?.Value ?? throw new UnauthorizedAccessException("Current Windows owner SID is unavailable.");
        if (!record.OwnerSid.Equals(currentSid, StringComparison.OrdinalIgnoreCase) || !record.MachineName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Owner authorization does not match the current Windows owner or machine.");
        if (!record.CleanupOwner.Equals(plan.Provisioning.OwnerId, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Owner authorization cleanup owner does not match the disposable plan owner.");
        if (!Path.GetFullPath(record.TestRoot).Equals(plan.TestRoot, StringComparison.OrdinalIgnoreCase) || !Path.GetFullPath(record.DataDirectory).Equals(plan.Provisioning.DataDirectory, StringComparison.OrdinalIgnoreCase) || record.Port != plan.Provisioning.Port || record.InstanceId != plan.Provisioning.InstanceId || record.Database != plan.Provisioning.Database) throw new UnauthorizedAccessException("Owner authorization scope does not match the disposable integration plan.");
        if (!Directory.Exists(plan.TestRoot) || (File.GetAttributes(plan.TestRoot) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Authorized test root is unavailable or reparse-linked.");
        WindowsAcl.VerifyDirectoryRestricted(plan.TestRoot);
        var consumed = Path.Combine(Path.GetDirectoryName(fullPath)!, ".consumed-" + record.AuthorizationId + ".json");
        if (File.Exists(consumed)) throw new UnauthorizedAccessException("Owner authorization has already been consumed.");
        if (consume)
        {
            using var stream = new FileStream(consumed, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough); var evidence = JsonSerializer.Serialize(new { record.AuthorizationId, ConsumedUtc = DateTimeOffset.UtcNow, Outcome = "consumed" }); using var writer = new StreamWriter(stream); writer.Write(evidence); writer.Flush(); stream.Flush(true); WindowsAcl.ProtectFile(consumed);
        }
        return record;
    }

    public static void AppendAudit(DisposableIntegrationPlan plan, string authorizationId, string outcome, string cleanupResult, IReadOnlyDictionary<string, string>? executableHashes = null, string? artifactSha256 = null)
    {
        if (!Guid.TryParse(authorizationId, out _)) throw new ArgumentException("Authorization identifier is invalid.", nameof(authorizationId));
        var path = Path.Combine(plan.TestRoot, "synthetic-integration-audit.jsonl"); using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough)) using (var writer = new StreamWriter(stream)) { writer.WriteLine(JsonSerializer.Serialize(new { authorizationId, plan.Mode, plan.Provisioning.InstanceId, plan.Provisioning.Port, plan.Provisioning.Database, TimestampUtc = DateTimeOffset.UtcNow, outcome, cleanupResult, executableHashes, artifactSha256 })); writer.Flush(); stream.Flush(true); } WindowsAcl.ProtectFile(path);
    }

    private static bool IsUnder(string child, string parent) => child.TrimEnd(Path.DirectorySeparatorChar).StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
