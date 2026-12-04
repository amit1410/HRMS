using System.Text.Json;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HRMS.Application.Services;

public sealed class LeaveWorkflowService(
    IHrmsDbContext db, ITenantContext tenant, IEmployeeManagerResolver managers, IEffectiveEmploymentResolver employment,
    IEmployeeSerializationLock employeeLock, TimeProvider clock, LeaveWorkflowRoleResolver roleResolver,
    IOptions<LeaveWorkflowOptions>? options = null)
{
    public bool IsEnabled => db.SupportsTenantRoles && tenant.TenantId is Guid tenantId &&
        (options is null || options.Value.EnabledTenantIds.Length == 0 || options.Value.EnabledTenantIds.Contains(tenantId));

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private DateOnly Today => DateOnly.FromDateTime(Now);

    public async Task CaptureAsync(LeaveRequest request, CancellationToken ct)
    {
        var policyId = await db.LeavePolicyVersions.Where(x => x.TenantId == request.TenantId && x.Id == request.LeavePolicyVersionId)
            .Select(x => x.LeavePolicyId).SingleAsync(ct);
        var assignments = await db.LeaveWorkflowAssignments.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId &&
                (x.Target == LeaveWorkflowTarget.Policy && x.TargetId == policyId ||
                 x.Target == LeaveWorkflowTarget.LeaveType && x.TargetId == request.LeaveTypeId))
            .Include(x => x.Version).OrderBy(x => x.Target).ThenByDescending(x => x.Priority).ToListAsync(ct);
        if (assignments.Count == 0) return;

        EffectiveEmploymentSnapshot? snapshot = null;
        LeaveWorkflowVersion? version = null;
        foreach (var assignment in assignments)
        {
            var groups = LeaveWorkflowConfigurationService.Groups(assignment.Version);
            if (groups.Count > 0)
            {
                snapshot ??= (await employment.ResolveAsync(request.TenantId, request.EmployeeId, request.StartDate, ct)).Employment;
                if (snapshot is null || !groups.Any(group => group.Matches(snapshot))) continue;
            }
            version = assignment.Version;
            break;
        }
        if (version is null) return;

        var assigned = new HashSet<Guid>();
        foreach (var definition in LeaveWorkflowConfigurationService.Steps(version))
        {
            var step = new LeaveRequestApprovalStep
            {
                Id = Guid.NewGuid(), TenantId = request.TenantId, RequestId = request.Id, VersionId = version.Id,
                Position = request.ApprovalSteps.Count + 1, Kind = definition.Kind,
                DefinitionJson = JsonSerializer.Serialize(definition)
            };
            var candidates = await CandidatesAsync(request, step, ct);
            if (definition.Kind == LeaveApproverKind.TenantRole && definition.Mode == LeaveRoleApproverMode.NamedApprover)
                candidates = candidates.Where(x => x.UserId == definition.NamedUserId).ToArray();

            if (definition.Mode == LeaveRoleApproverMode.AnyEligible && candidates.Count > 0)
            {
                foreach (var candidate in candidates)
                    step.EligibleApprovers.Add(new() { TenantId = request.TenantId, StepId = step.Id, UserId = candidate.UserId, EmployeeId = candidate.EmployeeId });
            }
            else if (candidates.Count != 1)
                step.Issue = candidates.Count == 0 ? "No eligible approver. Verify the relationship, account, role and scope." : "Multiple eligible approvers. An administrator must select one.";
            else if (!assigned.Add(candidates[0].UserId))
                step.Issue = "This approver already appears in another step. An administrator must explicitly resolve the repeat.";
            else
                Assign(step, candidates[0]);

            if (step.Position == 1)
                SetActive(step);
            request.ApprovalSteps.Add(step);
        }
    }

    public async Task<bool> IsSuperAdminAsync(Guid tenantId, Guid userId, CancellationToken ct) =>
        await EffectiveRoles(tenantId, RoleNames.SuperAdmin)
            .AnyAsync(x => x.UserId == userId && !x.Scopes.Any() && x.User!.IsActive, ct);

    internal async Task<bool> IsPeriodOpenAsync(Guid tenantId, Guid employeeId, Guid leaveTypeId, Guid periodId, CancellationToken ct) =>
        await db.LeavePeriods.AnyAsync(x => x.TenantId == tenantId && x.Id == periodId && x.IsActive, ct) &&
        !await db.LeavePeriodCloseOccurrences.AnyAsync(x => x.TenantId == tenantId && x.EmployeeId == employeeId &&
            x.LeaveTypeId == leaveTypeId && x.SourceLeavePeriodId == periodId && (x.Status == "Processing" || x.Status == "Processed"), ct);

    public async Task<RuntimeEmployeeIdentity?> CurrentActorAsync(CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is not Guid userId ||
            !await db.Users.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == userId && x.IsActive, ct))
            return null;
        var employeeId = await db.AccountEmployeeCurrentLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.UserId == userId)
            .Select(x => (Guid?)x.EmployeeId).SingleOrDefaultAsync(ct);
        return new(tenantId, userId, employeeId ?? Guid.Empty);
    }

    internal static bool IsRecordedApprover(LeaveRequestApprovalStep step, Guid userId) =>
        step.ApproverUserId is Guid assigned ? assigned == userId : step.EligibleApprovers.Any(x => x.UserId == userId);

    public async Task<bool> CanActAsync(LeaveRequest request, LeaveRequestApprovalStep step, Guid userId, CancellationToken ct) =>
        step.Status == LeaveApprovalStepStatus.Active && IsRecordedApprover(step, userId) &&
        (await CandidatesAsync(request, step, ct)).Any(x => x.UserId == userId && IsRecordedCandidate(step, x));

    internal async Task<IReadOnlyList<WorkflowCandidate>> ActiveRecipientsAsync(LeaveRequestApprovalStep step, CancellationToken ct) =>
        step.Status == LeaveApprovalStepStatus.Active
            ? (await CandidatesAsync(step.Request, step, ct)).Where(x => IsRecordedCandidate(step, x)).ToArray()
            : [];

    private static bool IsRecordedCandidate(LeaveRequestApprovalStep step, WorkflowCandidate candidate) =>
        step.ApproverUserId is Guid assigned ? assigned == candidate.UserId && step.ApproverEmployeeId == candidate.EmployeeId
            : step.EligibleApprovers.Any(x => x.UserId == candidate.UserId && x.EmployeeId == candidate.EmployeeId);

    public async Task<Result<bool>> PrepareDecisionAsync(LeaveRequest request, RuntimeEmployeeIdentity actor, Guid? stepId,
        bool approve, bool isOverride, string? reason, CancellationToken ct)
    {
        if (actor.EmployeeId == request.EmployeeId)
            return Result<bool>.Forbidden("Employees cannot act on their own leave requests.");
        var steps = request.ApprovalSteps.OrderBy(x => x.Position).ToList();
        var before = Snapshot(request);
        if (isOverride)
        {
            if (!await IsSuperAdminAsync(actor.TenantId, actor.UserId, ct))
                return Result<bool>.Forbidden("The tenant Super Admin role is required.");
            EndSteps(steps);
            Audit(request, actor.UserId, approve ? "OverrideApprove" : "OverrideReject", reason!, before,
                Snapshot(request, approve ? LeaveRequestStatus.Approved : LeaveRequestStatus.Rejected));
            return Result<bool>.Success(true);
        }

        if (steps.Count == 0)
            return Result<bool>.Conflict("This request uses the single-level approval endpoint.");

        var current = steps.FirstOrDefault(x => x.Status == LeaveApprovalStepStatus.Active);
        if (current is null || current.Id != stepId)
            return Result<bool>.Conflict("The expected approval step is no longer active.");
        if (!await CanActAsync(request, current, actor.UserId, ct))
            return Result<bool>.Forbidden("You are not the authorized approver for the active step.");

        current.Status = approve ? LeaveApprovalStepStatus.Approved : LeaveApprovalStepStatus.Rejected;
        current.DecidedAtUtc = Now;
        current.DecidedByUserId = actor.UserId;
        current.Reason = reason;
        var next = steps.FirstOrDefault(x => x.Status == LeaveApprovalStepStatus.Waiting);
        if (!approve)
            EndSteps(steps);
        else if (next is not null)
        {
            var prior = steps.Where(x => x.DecidedByUserId.HasValue).Select(x => x.DecidedByUserId!.Value).ToHashSet();
            if (next.ApproverUserId is null)
            {
                foreach (var candidate in next.EligibleApprovers.Where(x => prior.Contains(x.UserId)).ToArray())
                    next.EligibleApprovers.Remove(candidate);
            }
            else if (next.Kind > LeaveApproverKind.SuperAdmin && !next.AllowRepeatApprover && prior.Contains(next.ApproverUserId.Value))
            {
                next.Issue = "This approver already decided an earlier step. An administrator must explicitly resolve the repeat.";
            }
            if (next.Issue is null && !(await CandidatesAsync(request, next, ct)).Any(x => IsRecordedCandidate(next, x)))
            {
                next.Issue = "The recorded approver is no longer eligible. An administrator must resolve this step.";
            }
            SetActive(next);
        }

        var terminal = !approve || next is null;
        var status = !terminal ? LeaveRequestStatus.PendingApproval : approve ? LeaveRequestStatus.Approved : LeaveRequestStatus.Rejected;
        Audit(request, actor.UserId, approve ? "StepApprove" : "StepReject", reason ?? "", before, Snapshot(request, status));
        return Result<bool>.Success(terminal);
    }

    public async Task<Result<IReadOnlyList<LeaveWorkflowIssue>>> GetIssuesAsync(CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId)
            return Result<IReadOnlyList<LeaveWorkflowIssue>>.Unauthorized("An authenticated tenant is required.");
        var steps = await db.LeaveRequestApprovalSteps.AsNoTracking().Include(x => x.Request)
            .Where(x => x.TenantId == tenantId && x.Request.Status == LeaveRequestStatus.PendingApproval &&
                (x.Status == LeaveApprovalStepStatus.Active || x.Status == LeaveApprovalStepStatus.Unresolved ||
                 x.Status == LeaveApprovalStepStatus.Waiting && x.Issue != null))
            .OrderBy(x => x.RequestId).ThenBy(x => x.Position).ToListAsync(ct);
        var issues = new List<LeaveWorkflowIssue>();
        foreach (var step in steps)
        {
            var candidates = await CandidatesAsync(step.Request, step, ct);
            var issue = step.Issue;
            if (step.Status == LeaveApprovalStepStatus.Active && !candidates.Any(x => IsRecordedCandidate(step, x)))
                issue = "The recorded approver is no longer eligible.";
            if (issue is not null)
                issues.Add(new(step.RequestId, step.Id, step.Position, step.Kind, issue,
                    candidates.Select(x => new LeaveWorkflowCandidate(x.UserId, x.Name)).ToArray()) { Approver = DescribeApprover(step) });
        }
        return Result<IReadOnlyList<LeaveWorkflowIssue>>.Success(issues);
    }

    public async Task<Result<bool>> ResolveAsync(Guid requestId, Guid stepId, ResolveLeaveWorkflowStep input, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is not Guid actorId)
            return Result<bool>.Unauthorized("An authenticated tenant and account are required.");
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 500)
            return Result<bool>.Invalid("reason", "Enter a reason of at most 500 characters.");
        var employeeId = await db.LeaveRequests.Where(x => x.TenantId == tenantId && x.Id == requestId)
            .Select(x => (Guid?)x.EmployeeId).SingleOrDefaultAsync(ct);
        if (employeeId is null) return Result<bool>.NotFound("Leave request was not found.");

        await using var tx = await db.BeginTransactionAsync(ct);
        await employeeLock.AcquireAsync(tenantId, employeeId.Value, ct);
        var request = await db.LeaveRequests.Include(x => x.ApprovalSteps)
            .SingleAsync(x => x.TenantId == tenantId && x.Id == requestId, ct);
        var step = request.ApprovalSteps.SingleOrDefault(x => x.Id == stepId);
        if (request.Status != LeaveRequestStatus.PendingApproval || step is null)
            return Result<bool>.NotFound("Pending workflow step was not found.");

        var candidates = await CandidatesAsync(request, step, ct);
        var canResolve = step.Status == LeaveApprovalStepStatus.Unresolved ||
            step.Status == LeaveApprovalStepStatus.Waiting && step.Issue is not null ||
            step.Status == LeaveApprovalStepStatus.Active && !candidates.Any(x => IsRecordedCandidate(step, x));
        if (!canResolve) return Result<bool>.Conflict("This step is already resolved or complete.");
        var selected = candidates.SingleOrDefault(x => x.UserId == input.UserId);
        if (selected is null) return Result<bool>.Invalid("userId", "The selected account is not eligible for this step.");
        if (!input.AllowRepeatApprover && request.ApprovalSteps.Any(x => x.Id != step.Id &&
                (x.ApproverUserId == input.UserId || x.DecidedByUserId == input.UserId)))
            return Result<bool>.Invalid("allowRepeatApprover", "Confirm explicitly that this approver may act at multiple steps.");

        var before = Snapshot(request);
        var activate = step.Status != LeaveApprovalStepStatus.Waiting;
        Assign(step, selected);
        step.AllowRepeatApprover = input.AllowRepeatApprover;
        if (activate) SetActive(step);
        Audit(request, actorId, "ResolveStep", input.Reason.Trim(), before, Snapshot(request));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Result<bool>.Success(activate);
    }

    private async Task<IReadOnlyList<WorkflowCandidate>> CandidatesAsync(LeaveRequest request, LeaveRequestApprovalStep step, CancellationToken ct)
    {
        var tenantId = request.TenantId;
        if (tenant.TenantId != tenantId) return [];
        var kind = step.Kind;
        var definition = DescribeApprover(step);
        if (kind == LeaveApproverKind.TenantRole && definition.RoleId is int roleId)
            return await roleResolver.ResolveAsync(request, roleId, ct);

        if (kind == LeaveApproverKind.SuperAdmin)
        {
            var candidates = await EffectiveRoles(tenantId, RoleNames.SuperAdmin).Where(x => !x.Scopes.Any() && x.User!.IsActive)
                .Select(x => new { x.UserId, Name = x.User!.FirstName + " " + x.User.LastName }).Distinct().ToListAsync(ct);
            var links = await db.AccountEmployeeCurrentLinks.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(ct);
            var byUser = links.ToDictionary(x => x.UserId, x => x.EmployeeId);
            return candidates.Where(x => byUser.GetValueOrDefault(x.UserId) != request.EmployeeId)
                .Select(x => new WorkflowCandidate(x.UserId, byUser.TryGetValue(x.UserId, out var id) ? id : null, x.Name)).ToArray();
        }

        if (kind is LeaveApproverKind.HRBP or LeaveApproverKind.ERO)
        {
            var effective = await employment.ResolveAsync(tenantId, request.EmployeeId, Today, ct);
            if (effective.Employment is null) return [];
            var ero = kind == LeaveApproverKind.ERO ? await SupervisorAsync(request, kind, ct) : null;
            if (kind == LeaveApproverKind.ERO && ero is null) return [];
            var role = kind == LeaveApproverKind.HRBP ? RoleNames.HRBP : RoleNames.EmployeeRelationshipOfficer;
            var assignments = await EffectiveRoles(tenantId, role).Include(x => x.Scopes).ToListAsync(ct);
            var scoped = assignments.Where(x => ConfirmationHrbpResolver.ScopesCover(x.Scopes, effective.Employment)).ToList();
            var candidates = new List<(WorkflowCandidate Actor, int Specificity)>();
            foreach (var assignment in scoped)
            {
                var link = await db.AccountEmployeeCurrentLinks.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.TenantId == tenantId && x.UserId == assignment.UserId, ct);
                if (link is null || (ero is Guid eroId && link.EmployeeId != eroId)) continue;
                var actor = await LinkedCandidateAsync(request, link.EmployeeId, ct);
                if (actor is not null) candidates.Add((actor, assignment.Scopes.Select(x => x.ScopeType).Distinct().Count()));
            }
            return candidates.Count == 0 ? [] : candidates.Where(x => x.Specificity == candidates.Max(y => y.Specificity))
                .Select(x => x.Actor).DistinctBy(x => x.UserId).ToArray();
        }

        Guid? employeeId;
        if (definition.ManagerLevel == 1)
        {
            var manager = (await managers.ResolveAsync(request.EmployeeId, Today, ct)).Value;
            employeeId = manager?.Status == EmployeeManagerResolutionStatus.Resolved ? manager.ManagerId : null;
        }
        else if (definition.ManagerLevel is int level and >= 2 and <= 5)
        {
            var supervisors = db.EmployeeSupervisors.AsNoTracking()
                .Where(x => x.TenantId == request.TenantId && x.EmployeeId == request.EmployeeId);
            employeeId = await supervisors.Select(x => level == 2 ? x.L2ManagerId : level == 3 ? x.L3ManagerId :
                level == 4 ? x.L4ManagerId : x.L5ManagerId).SingleOrDefaultAsync(ct);
        }
        else
        {
            employeeId = kind == LeaveApproverKind.CHRO ? await SupervisorAsync(request, kind, ct) : null;
        }
        if (employeeId is not Guid idToCheck) return [];
        var candidate = await LinkedCandidateAsync(request, idToCheck, ct);
        return candidate is null ? [] : [candidate];
    }

    private Task<Guid?> SupervisorAsync(LeaveRequest request, LeaveApproverKind kind, CancellationToken ct) =>
        db.EmployeeSupervisors.AsNoTracking().Where(x => x.TenantId == request.TenantId && x.EmployeeId == request.EmployeeId)
            .Select(x => kind == LeaveApproverKind.L2Manager ? x.L2ManagerId : kind == LeaveApproverKind.ERO ? x.EroId : x.ChroManagerId)
            .SingleOrDefaultAsync(ct);

    private async Task<WorkflowCandidate?> LinkedCandidateAsync(LeaveRequest request, Guid employeeId, CancellationToken ct)
    {
        if (employeeId == request.EmployeeId) return null;
        var effective = await employment.ResolveAsync(request.TenantId, employeeId, Today, ct);
        if (effective.Employment?.EmploymentStatus != EmployeeStatus.Active) return null;
        return await db.AccountEmployeeCurrentLinks.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.EmployeeId == employeeId && x.User!.IsActive)
            .Select(x => new WorkflowCandidate(x.UserId, employeeId, x.User!.FirstName + " " + x.User.LastName)).SingleOrDefaultAsync(ct);
    }

    private IQueryable<UserRole> EffectiveRoles(Guid tenantId, string role)
    {
        var date = Today;
        return db.UserRoles.AsNoTracking().Where(x => x.TenantId == tenantId && x.Role!.TenantId == null && x.Role.Name == role &&
            x.EffectiveFrom <= date && (x.EffectiveTo == null || x.EffectiveTo >= date));
    }

    private static void Assign(LeaveRequestApprovalStep step, WorkflowCandidate candidate)
    {
        step.ApproverUserId = candidate.UserId;
        step.ApproverEmployeeId = candidate.EmployeeId;
        step.Issue = null;
    }

    private void SetActive(LeaveRequestApprovalStep step)
    {
        step.Status = step.Issue is null && (step.ApproverUserId.HasValue || step.EligibleApprovers.Count > 0)
            ? LeaveApprovalStepStatus.Active : LeaveApprovalStepStatus.Unresolved;
        step.ActivatedAtUtc = Now;
    }

    internal static void EndSteps(IEnumerable<LeaveRequestApprovalStep> steps)
    {
        foreach (var step in steps.Where(x => x.Status is LeaveApprovalStepStatus.Waiting or LeaveApprovalStepStatus.Active or LeaveApprovalStepStatus.Unresolved))
            step.Status = LeaveApprovalStepStatus.Ended;
    }

    internal static string Snapshot(LeaveRequest request, LeaveRequestStatus? status = null, Guid? replacementRequestId = null) => JsonSerializer.Serialize(new
    {
        request.Id, Status = (status ?? request.Status).ToString(), request.LeaveTypeId, request.LeavePeriodId, ReplacementRequestId = replacementRequestId,
        request.StartDate, request.EndDate, request.RequestedQuantity, request.ChargeableQuantity,
        Steps = request.ApprovalSteps.OrderBy(x => x.Position).Select(x => new { x.Id, x.Position, Kind = x.Kind.ToString(), Approver = DescribeApprover(x),
            Status = x.Status.ToString(), x.ApproverUserId, Candidates = x.EligibleApprovers.Select(a => a.UserId),
            x.AllowRepeatApprover, x.Issue, x.DecidedByUserId, x.DecidedAtUtc })
    });

    internal void Audit(LeaveRequest request, Guid actor, string action, string reason, string before, string after) =>
        db.LeaveWorkflowAudits.Add(new()
        {
            Id = Guid.NewGuid(), TenantId = request.TenantId, RequestId = request.Id, ActorUserId = actor,
            Action = action, Reason = reason, Before = before, After = after, OccurredAtUtc = Now
        });

    internal static LeaveWorkflowStepDto Describe(LeaveRequestApprovalStep x) =>
        new(x.Id, x.VersionId, x.Position, x.Kind, x.Status, x.ActivatedAtUtc, x.DecidedAtUtc, x.Reason) { Approver = DescribeApprover(x) };

    private static LeaveWorkflowApprover DescribeApprover(LeaveRequestApprovalStep step) =>
        step.Kind <= LeaveApproverKind.SuperAdmin ? LeaveWorkflowConfigurationService.DescribeLegacy(step.Kind)
            : JsonSerializer.Deserialize<LeaveWorkflowApprover>(step.DefinitionJson!) ?? throw new InvalidOperationException("Workflow step source is missing.");
}
