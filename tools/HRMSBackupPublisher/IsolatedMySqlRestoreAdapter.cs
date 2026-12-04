namespace HRMSBackupPublisher;

public sealed record IsolatedTargetIdentity(string InstanceId, string Host, int Port, string Database,
    string ServerUuid, string DataDirectory, string OwnerId, bool Disposable, bool EventSchedulerDisabled,
    bool ApplicationWorkersDisabled);

public sealed record IsolatedRestorePolicy(string ExpectedInstanceId, string ExpectedHost, int ExpectedPort,
    string ExpectedDatabase, string ExpectedOwnerId, string LiveServerUuid, string LiveDataDirectory);

public sealed record MySqlRestoreSqlPolicy(string ExpectedDatabase);

public interface IIsolatedMySqlRestoreTarget
{
    Task<IsolatedTargetIdentity> InspectAsync(CancellationToken cancellationToken);
    Task<Stream> StartImportAsync(CancellationToken cancellationToken);
    Task<int> CompleteImportAsync(CancellationToken cancellationToken);
    Task AbortAndCleanupAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Restores only to a pre-provisioned, explicitly identified disposable target.
/// The target process is not started until a complete artifact authentication pass succeeds.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class IsolatedMySqlRestoreAdapter
{
    private readonly IsolatedRestorePolicy policy;
    private readonly MySqlRestoreSqlPolicy sqlPolicy;

    public IsolatedMySqlRestoreAdapter(IsolatedRestorePolicy policy, MySqlRestoreSqlPolicy? sqlPolicy = null)
    {
        this.policy = policy;
        this.sqlPolicy = sqlPolicy ?? new MySqlRestoreSqlPolicy(policy.ExpectedDatabase);
    }

    public async Task<BackupArchive.Verification> RestoreAsync(string artifactPath, IKeyWrapper wrapper,
        string expectedBackupId, IIsolatedMySqlRestoreTarget target, CancellationToken cancellationToken = default)
    {
        var identity = await target.InspectAsync(cancellationToken);
        ValidateTarget(identity);

        // This pass reads and authenticates the complete artifact before StartImportAsync is called.
        var verified = await BackupArchive.VerifyAsync(artifactPath, wrapper, expectedBackupId, cancellationToken);
        await using (var validator = new MySqlRestoreSafetyValidatorStream(sqlPolicy.ExpectedDatabase))
        {
            var validated = await BackupArchive.VerifyAndDecryptAsync(artifactPath, validator, wrapper, expectedBackupId, cancellationToken);
            if (validated.PlaintextLength != verified.PlaintextLength || validated.ChunkCount != verified.ChunkCount)
                throw new InvalidDataException("Restore SQL validation changed the authenticated artifact.");
        }
        Stream? import = null;
        try
        {
            import = await target.StartImportAsync(cancellationToken);
            // The second pass prevents emitting any bytes from a changed artifact and streams directly to the target.
            var restored = await BackupArchive.VerifyAndDecryptAsync(artifactPath, import, wrapper, expectedBackupId, cancellationToken);
            // The restore target owns the returned import stream and closes it as part of
            // CompleteImportAsync. Disposing it here closes mysql.exe StandardInput before
            // the target can perform its final process completion sequence.
            import = null;
            if (await target.CompleteImportAsync(cancellationToken) != 0) throw new InvalidOperationException("Isolated MySQL import failed.");
            if (restored.PlaintextLength != verified.PlaintextLength || restored.ChunkCount != verified.ChunkCount) throw new InvalidDataException("Restore verification changed between passes.");
            return verified;
        }
        catch
        {
            await target.AbortAndCleanupAsync(CancellationToken.None);
            throw;
        }
    }

    private void ValidateTarget(IsolatedTargetIdentity target)
    {
        if (target.InstanceId != policy.ExpectedInstanceId || target.Host != policy.ExpectedHost || target.Port != policy.ExpectedPort ||
            target.Database != policy.ExpectedDatabase || target.OwnerId != policy.ExpectedOwnerId || !target.Disposable ||
            !target.EventSchedulerDisabled || !target.ApplicationWorkersDisabled || string.IsNullOrWhiteSpace(target.ServerUuid) ||
            target.ServerUuid == policy.LiveServerUuid || string.IsNullOrWhiteSpace(target.DataDirectory) ||
            Path.GetFullPath(target.DataDirectory).Equals(Path.GetFullPath(policy.LiveDataDirectory), StringComparison.OrdinalIgnoreCase) ||
            target.Database.Equals("hrms_web1", StringComparison.OrdinalIgnoreCase) || target.Database.Equals("hrms_catalog", StringComparison.OrdinalIgnoreCase) ||
            !System.Net.IPAddress.TryParse(target.Host, out var address) || !System.Net.IPAddress.IsLoopback(address))
            throw new InvalidOperationException("Restore target identity is missing, ambiguous, production-like, or outside the explicit disposable allowlist.");
    }
}
