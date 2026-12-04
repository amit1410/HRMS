using HRMS.Domain.Common;

namespace HRMS.Domain.Entities;

public enum LeaveApproverKind { L1Manager, L2Manager, HRBP, ERO, CHRO, SuperAdmin, ReportingManagerLevel, TenantRole }
public enum LeaveRoleApproverMode { AnyEligible, NamedApprover }
public enum LeaveWorkflowTarget { Policy, LeaveType }
public enum LeaveApprovalStepStatus { Waiting, Active, Unresolved, Approved, Rejected, Ended }

public sealed class LeaveWorkflowVersion : BaseEntity, ITenantEntity
{
    public const int DraftVersionNumber = 0;

    public Guid TenantId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int VersionNumber { get; set; }
    public string Sequence { get; set; } = "";
    public string? ApplicabilityJson { get; set; }
    public Guid PublishedByUserId { get; set; }
}

public sealed class LeaveWorkflowAssignment : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }
    public LeaveWorkflowTarget Target { get; set; }
    public Guid TargetId { get; set; }
    public string Slot { get; set; } = "";
    public int Priority { get; set; }
    public Guid VersionId { get; set; }
    public LeaveWorkflowVersion Version { get; set; } = null!;
}

public sealed class LeaveRequestApprovalStep : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }
    public Guid RequestId { get; set; }
    public LeaveRequest Request { get; set; } = null!;
    public Guid VersionId { get; set; }
    public LeaveWorkflowVersion Version { get; set; } = null!;
    public int Position { get; set; }
    public LeaveApproverKind Kind { get; set; }
    public string? DefinitionJson { get; set; }
    public bool AllowRepeatApprover { get; set; }
    public LeaveApprovalStepStatus Status { get; set; }
    public Guid? ApproverUserId { get; set; }
    public Guid? ApproverEmployeeId { get; set; }
    public string? Issue { get; set; }
    public DateTime? ActivatedAtUtc { get; set; }
    public DateTime? DecidedAtUtc { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public string? Reason { get; set; }
    public ICollection<LeaveStepApprover> EligibleApprovers { get; set; } = new List<LeaveStepApprover>();
}

public sealed class LeaveStepApprover : ITenantEntity
{
    public Guid TenantId { get; set; }
    public Guid StepId { get; set; }
    public Guid UserId { get; set; }
    public Guid? EmployeeId { get; set; }
}

public sealed class LeaveWorkflowAudit : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }
    public Guid RequestId { get; set; }
    public Guid ActorUserId { get; set; }
    public string Action { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public DateTime OccurredAtUtc { get; set; }
}
