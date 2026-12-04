namespace HRMSBackupPublisher;

internal static class MySqlSnapshotTests
{
    internal static async Task RunAsync()
    {
        foreach (var failure in new[] { "", "identity", "ddl", "engine", "interruption", "expiry" })
        {
            var session = new Fixture(failure);
            var failed = false;
            try { await MySqlSnapshotCoordinator.RunAsync(session, session.Identity, TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException or OperationCanceledException or IOException) { failed = true; }
            if (failed != (failure.Length > 0) || !session.Released || !session.Disposed)
                throw new Exception("Snapshot lifecycle regression failed: " + failure);
        }
    }

    private sealed class Fixture(string failure) : IMySqlSnapshotSession
    {
        internal SnapshotIdentity Identity { get; } = new("hrms_restore_synthetic_fixture", "uuid", "connection", Guid.NewGuid().ToString(), true, true);
        internal bool Released, Disposed;
        private int inspections;
        public Task<SnapshotIdentity> InspectAsync(CancellationToken token) => Task.FromResult(
            failure == "identity" && inspections++ > 0 ? Identity with { ConnectionId = "reconnected" } : Identity);
        public Task BeginFencedSnapshotAsync(CancellationToken token)
        {
            if (failure == "engine") throw new InvalidDataException("Unsupported storage engine.");
            return Task.CompletedTask;
        }
        public Task VerifyFenceAsync(CancellationToken token)
        {
            if (failure == "ddl") throw new InvalidDataException("DDL fence lost.");
            return Task.CompletedTask;
        }
        public Task<MySqlObjectInventory> ReadInventoryAsync(string id, CancellationToken token) => Task.FromResult(
            new MySqlObjectInventory(Identity.Database, Identity.ServerUuid, id,
                new[] { new MySqlInventoryObject(MySqlObjectKind.DatabaseSettings, "settings", new string('A', 64)) }));
        public Task ExportAsync(string id, CancellationToken token)
        {
            if (failure == "interruption") throw new IOException("Connection interrupted.");
            if (failure == "expiry") return Task.Delay(Timeout.Infinite, token);
            return Task.CompletedTask;
        }
        public Task RollbackAndReleaseAsync(CancellationToken token) { Released = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
