using HRMS.Domain.Entities;

namespace HRMS.Application.DTOs.Leave;

public sealed record LeaveWorkflowApprover(LeaveApproverKind Kind, int? ManagerLevel = null, int? RoleId = null,
    LeaveRoleApproverMode? Mode = null, Guid? NamedUserId = null, string? RoleName = null);
public sealed record PublishLeaveWorkflow(string Code, string Name, IReadOnlyList<LeaveApproverKind>? Steps = null,
    IReadOnlyList<LeaveWorkflowApprover>? ApproverSteps = null);
public sealed record PublishAssignedLeaveWorkflow(PublishLeaveWorkflow Workflow, LeaveWorkflowTarget Target, Guid TargetId,
    IReadOnlyList<LeaveApplicabilityGroupRequest> Groups, int? Priority = null, Guid? ReplaceAssignmentId = null);
public sealed record SaveLeaveWorkflowDraft(PublishAssignedLeaveWorkflow Configuration, Guid? Revision = null, Guid? SourceVersionId = null);
public sealed record LeaveWorkflowDraftDto(Guid Id, Guid Revision, PublishAssignedLeaveWorkflow Configuration, Guid? SourceVersionId);
public sealed record LeaveWorkflowDraftRevision(Guid Revision);
public sealed record AssignLeaveWorkflow(LeaveWorkflowTarget Target, Guid TargetId, Guid? VersionId, Guid? AssignmentId = null);
public sealed record LeaveWorkflowAssignmentDto(Guid Id, LeaveWorkflowTarget Target, Guid TargetId, Guid VersionId, int Priority);
public sealed record LeaveWorkflowVersionDto(Guid Id, string Code, string Name, int Version, IReadOnlyList<LeaveApproverKind> Steps)
{
    public IReadOnlyList<LeaveApplicabilityGroupRequest> Groups { get; init; } = [];
    public IReadOnlyList<LeaveWorkflowApprover> ApproverSteps { get; init; } = [];
}
public sealed record LeaveWorkflowTargetDto(Guid Id, string Code, string Name, Guid? VersionId);
public sealed record LeaveWorkflowSettingsDto(IReadOnlyList<LeaveWorkflowVersionDto> Versions,
    IReadOnlyList<LeaveWorkflowTargetDto> Policies, IReadOnlyList<LeaveWorkflowTargetDto> LeaveTypes)
{
    public IReadOnlyList<LeaveWorkflowAssignmentDto> Assignments { get; init; } = [];
    public IReadOnlyList<LeaveWorkflowDraftDto> Drafts { get; init; } = [];
    public IReadOnlyList<int> ManagerLevels { get; init; } = [1, 2, 3, 4, 5];
    public IReadOnlyList<LeaveWorkflowRoleDto> Roles { get; init; } = [];
}
public sealed record LeaveWorkflowRoleDto(int Id, string Name, IReadOnlyList<LeaveWorkflowCandidate> NamedApprovers);
public sealed record LeaveWorkflowDecision(Guid? StepId, string? Reason);
public sealed record ResolveLeaveWorkflowStep(Guid UserId, string Reason, bool AllowRepeatApprover);
public sealed record LeaveWorkflowCandidate(Guid UserId, string Name);
public sealed record LeaveWorkflowIssue(Guid RequestId, Guid StepId, int Position, LeaveApproverKind Kind, string Issue,
    IReadOnlyList<LeaveWorkflowCandidate> Candidates)
{
    public LeaveWorkflowApprover? Approver { get; init; }
}
public sealed record LeaveWorkflowStepDto(Guid Id, Guid VersionId, int Position, LeaveApproverKind Kind,
    LeaveApprovalStepStatus Status, DateTime? ActivatedAtUtc, DateTime? DecidedAtUtc, string? Reason)
{
    public LeaveWorkflowApprover? Approver { get; init; }
}
public sealed record LeaveWorkflowAuditDto(Guid ActorUserId, string Action, string Reason, string Before, string After, DateTime OccurredAtUtc);
public sealed record AmendLeaveRequest(Guid LeaveTypeId, DateOnly StartDate, DateOnly EndDate, string Reason, string IdempotencyKey);
