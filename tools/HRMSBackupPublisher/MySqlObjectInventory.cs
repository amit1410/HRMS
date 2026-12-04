namespace HRMSBackupPublisher;

internal enum MySqlObjectKind { DatabaseSettings, Table, Data, Index, PrimaryKey, ForeignKey, Constraint, View, Trigger, Procedure, Function, Event, Column }

// Definitions and data fingerprints must come from the same controlled snapshot.
internal sealed record MySqlInventoryObject(MySqlObjectKind Kind, string Name, string Sha256);
internal sealed record MySqlObjectInventory(string Database, string ServerUuid,
    string SnapshotId, IReadOnlyList<MySqlInventoryObject> Objects);

internal static class MySqlInventoryComparison
{
    internal static void Validate(MySqlObjectInventory inventory)
    {
        if (string.IsNullOrWhiteSpace(inventory.Database) || string.IsNullOrWhiteSpace(inventory.ServerUuid) ||
            string.IsNullOrWhiteSpace(inventory.SnapshotId))
            throw new InvalidDataException("Inventory identity or snapshot binding is missing.");
        var names = new HashSet<(MySqlObjectKind, string)>();
        foreach (var item in inventory.Objects)
            if (!Enum.IsDefined(item.Kind) || string.IsNullOrWhiteSpace(item.Name) ||
                item.Sha256.Length != 64 || item.Sha256.Any(c => !Uri.IsHexDigit(c)) ||
                !names.Add((item.Kind, item.Name)))
                throw new InvalidDataException("Inventory contains unsupported, duplicate or invalid objects.");
        if (inventory.Objects.Count(x => x.Kind == MySqlObjectKind.DatabaseSettings) != 1)
            throw new InvalidDataException("Database settings must be inventoried exactly once.");
        var tables = inventory.Objects.Where(x => x.Kind == MySqlObjectKind.Table).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var data = inventory.Objects.Where(x => x.Kind == MySqlObjectKind.Data).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        if (!tables.SetEquals(data)) throw new InvalidDataException("Every table requires a data fingerprint, including empty tables.");
    }

    internal static void RequireExact(MySqlObjectInventory source, MySqlObjectInventory observed, bool restored)
    {
        Validate(source); Validate(observed);
        if (source.Database != observed.Database ||
            (!restored && (source.ServerUuid != observed.ServerUuid || source.SnapshotId != observed.SnapshotId)) ||
            (restored && source.ServerUuid == observed.ServerUuid))
            throw new InvalidDataException("Inventory source/snapshot or isolated restore identity mismatch.");
        var expected = source.Objects.ToDictionary(x => (x.Kind, x.Name), x => x.Sha256);
        if (expected.Count != observed.Objects.Count || observed.Objects.Any(x =>
            !expected.TryGetValue((x.Kind, x.Name), out var hash) || !hash.Equals(x.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Missing, extra or altered backup objects.");
    }
}
