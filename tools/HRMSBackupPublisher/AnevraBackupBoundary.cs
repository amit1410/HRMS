namespace HRMSBackupPublisher;

// Evidence must eventually come from independent runtime inspectors, never CLI assertions.
internal sealed record AnevraBackupEvidence(Guid TenantId, string TenantCode, string Database,
    string ServerUuid, string TlsMode, bool RouteVerified, bool GrantsVerified,
    bool AuthorizationVerified, bool InventoryComplete, bool TablesAndData,
    bool Views, bool Triggers, bool Routines, bool Events, bool Constraints, bool Indexes);

internal static class AnevraBackupBoundary
{
    internal static void Validate(AnevraBackupEvidence evidence)
    {
        if (evidence.TenantId != Guid.Parse("f92b6b9a-512a-42b2-b653-907cc2c1f70e") ||
            evidence.TenantCode != "ANEVRA01" || evidence.Database != "hrms_anevra01" ||
            evidence.ServerUuid != "427ae1f9-8277-11f1-8100-e0d55d3beb5a" ||
            evidence.TlsMode != "VERIFY_IDENTITY" || !evidence.RouteVerified ||
            !evidence.GrantsVerified || !evidence.AuthorizationVerified)
            throw new UnauthorizedAccessException("ANEVRA01 backup identity, TLS, grants or authorization evidence is incomplete.");
        if (!evidence.InventoryComplete || !evidence.TablesAndData || !evidence.Views ||
            !evidence.Triggers || !evidence.Routines || !evidence.Events ||
            !evidence.Constraints || !evidence.Indexes)
            throw new InvalidOperationException("ANEVRA01 backup object coverage is incomplete; omission is forbidden.");
    }

    internal static void RejectUnimplementedExecution() => throw new InvalidOperationException(
        "ANEVRA01 backup is blocked: trusted runtime inventory, production authorization consumption, complete object exporter and isolated restore support are not implemented. CLI assertions cannot authorize execution.");
}
