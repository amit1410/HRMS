namespace HRMS.Application.Services;

public sealed class LeaveWorkflowOptions
{
    // An empty allowlist assumes all tenant shards have been migrated.
    public Guid[] EnabledTenantIds { get; set; } = [];
}
