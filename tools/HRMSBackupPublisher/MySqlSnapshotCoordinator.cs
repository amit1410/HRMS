namespace HRMSBackupPublisher;

internal sealed record SnapshotIdentity(string Database, string ServerUuid, string ConnectionId,
    string AuthorizationId, bool TlsIdentityVerified, bool ReadOnlyGrantsVerified);

// Implementations must own one connection, acquire a server-enforced DDL fence and
// begin a read-only REPEATABLE READ consistent snapshot before returning inventory.
// A mysqldump subprocess cannot share this transaction.
internal interface IMySqlSnapshotSession : IAsyncDisposable
{
    Task<SnapshotIdentity> InspectAsync(CancellationToken cancellationToken);
    Task BeginFencedSnapshotAsync(CancellationToken cancellationToken);
    Task<MySqlObjectInventory> ReadInventoryAsync(string snapshotId, CancellationToken cancellationToken);
    Task ExportAsync(string snapshotId, CancellationToken cancellationToken);
    Task VerifyFenceAsync(CancellationToken cancellationToken);
    Task RollbackAndReleaseAsync(CancellationToken cancellationToken);
}

internal static class MySqlSnapshotCoordinator
{
    internal static async Task<MySqlObjectInventory> RunAsync(IMySqlSnapshotSession session,
        SnapshotIdentity expected, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        await using var ownedSession = session;
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(15))
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        if (!expected.Database.StartsWith("hrms_restore_synthetic_", StringComparison.Ordinal) ||
            !Guid.TryParse(expected.AuthorizationId, out _) || !expected.TlsIdentityVerified ||
            !expected.ReadOnlyGrantsVerified || string.IsNullOrWhiteSpace(expected.ConnectionId) ||
            string.IsNullOrWhiteSpace(expected.ServerUuid))
            throw new UnauthorizedAccessException("Snapshot requires validated disposable source and authorization.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(lifetime);
        var token = timeout.Token;
        try
        {
            await RequireIdentityAsync();
            await session.BeginFencedSnapshotAsync(token);
            await session.VerifyFenceAsync(token);
            var id = Guid.NewGuid().ToString("N");
            var before = await session.ReadInventoryAsync(id, token);
            RequireBinding(before, id);
            MySqlInventoryComparison.Validate(before);
            await session.ExportAsync(id, token);
            await session.VerifyFenceAsync(token);
            await RequireIdentityAsync();
            var after = await session.ReadInventoryAsync(id, token);
            RequireBinding(after, id);
            MySqlInventoryComparison.RequireExact(before, after, false);
            token.ThrowIfCancellationRequested();
            return before;
        }
        finally
        {
            // Disposal must close the connection even if rollback/fence release fails.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.RollbackAndReleaseAsync(cleanup.Token).WaitAsync(cleanup.Token);
        }

        async Task RequireIdentityAsync()
        {
            if (await session.InspectAsync(token) != expected)
                throw new UnauthorizedAccessException("Snapshot connection, TLS, grants or authorization changed.");
        }
        void RequireBinding(MySqlObjectInventory inventory, string snapshotId)
        {
            if (inventory.Database != expected.Database || inventory.ServerUuid != expected.ServerUuid || inventory.SnapshotId != snapshotId)
                throw new InvalidDataException("Inventory is not bound to the active snapshot.");
        }
    }
}
