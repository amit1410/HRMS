using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

/// <summary>
/// Single-step direct-manager approval and rejection. The employee lock is deliberately shared with
/// submission because rejection changes whether the request blocks future overlap checks.
/// </summary>
public sealed class LeaveRequestApprovalService : ILeaveRequestApprovalService
{
    private readonly IHrmsDbContext _db;
    private readonly IEmployeeIdentityResolver _identityResolver;
    private readonly IEmployeeManagerResolver _managerResolver;
    private readonly IEmployeeSerializationLock _employeeLock;
    private readonly TimeProvider _timeProvider;
    private readonly ILeaveRequestSubmissionRetryPolicy? _retryPolicy;
    private readonly IDatabaseTransientErrorClassifier? _deadlockClassifier;
    private readonly ILeaveBalanceAccountingService? _balanceAccountingService;
    private readonly ICompOffService? _compOffService;
    private readonly ILeaveNotificationService? _notificationService;
    private readonly ILeaveAuthorizationService? _authorization;
    private readonly IAttendanceDayProcessor? _attendanceProcessor;
    private readonly LeaveWorkflowService? _workflow;

    public LeaveRequestApprovalService(
        IHrmsDbContext db,
        IEmployeeIdentityResolver identityResolver,
        IEmployeeManagerResolver managerResolver,
        IEmployeeSerializationLock employeeLock,
        TimeProvider timeProvider,
        ILeaveRequestSubmissionRetryPolicy? retryPolicy = null,
        IDatabaseTransientErrorClassifier? deadlockClassifier = null,
        ILeaveBalanceAccountingService? balanceAccountingService = null,
        ICompOffService? compOffService = null,
        ILeaveNotificationService? notificationService = null,
        ILeaveAuthorizationService? authorization = null,
        IAttendanceDayProcessor? attendanceProcessor = null,
        LeaveWorkflowService? workflow = null)
    {
        _db = db;
        _identityResolver = identityResolver;
        _managerResolver = managerResolver;
        _employeeLock = employeeLock;
        _timeProvider = timeProvider;
        _retryPolicy = retryPolicy;
        _deadlockClassifier = deadlockClassifier;
        _balanceAccountingService = balanceAccountingService;
        _compOffService = compOffService;
        _notificationService = notificationService;
        _authorization = authorization;
        _attendanceProcessor = attendanceProcessor;
        _workflow = workflow;
    }

    public Task<Result<LeaveRequestApprovalResult>> ApproveAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        TransitionAsync(requestId, LeaveRequestStatus.Approved, LeaveRequestEventType.Approved, cancellationToken);

    public Task<Result<LeaveRequestApprovalResult>> RejectAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        TransitionAsync(requestId, LeaveRequestStatus.Rejected, LeaveRequestEventType.Rejected, cancellationToken);

    public Task<Result<LeaveRequestApprovalResult>> DecideAsync(Guid requestId, LeaveWorkflowDecision decision, bool approve,
        bool isOverride, CancellationToken ct)
    {
        var reason = decision.Reason?.Trim();
        if (reason?.Length > 500 || (!approve || isOverride) && string.IsNullOrWhiteSpace(reason))
            return Task.FromResult(Result<LeaveRequestApprovalResult>.Invalid("reason", "Enter a reason of at most 500 characters."));
        if (!isOverride && decision.StepId is null)
            return Task.FromResult(Result<LeaveRequestApprovalResult>.Invalid("stepId", "The expected approval step is required."));
        return TransitionAsync(requestId, approve ? LeaveRequestStatus.Approved : LeaveRequestStatus.Rejected,
            approve ? LeaveRequestEventType.Approved : LeaveRequestEventType.Rejected, ct, decision with { Reason = reason }, isOverride);
    }

    private async Task<Result<LeaveRequestApprovalResult>> TransitionAsync(
        Guid requestId,
        LeaveRequestStatus targetStatus,
        LeaveRequestEventType eventType,
        CancellationToken cancellationToken,
        LeaveWorkflowDecision? decision = null,
        bool isOverride = false)
    {
        var identity = decision is null
            ? await _identityResolver.ResolveCurrentAsync(cancellationToken)
            : (await _workflow!.CurrentActorAsync(cancellationToken)) is { } actor
                ? Result<RuntimeEmployeeIdentity>.Success(actor)
                : Result<RuntimeEmployeeIdentity>.Unauthorized("An active tenant account is required.");
        if (!identity.Succeeded || identity.Value is null)
            return Result<LeaveRequestApprovalResult>.Failure(identity.Status, identity.Message, identity.Errors);

        var requestEmployeeId = await _db.LeaveRequests.AsNoTracking()
            .Where(x => x.TenantId == identity.Value.TenantId && x.Id == requestId)
            .Select(x => (Guid?)x.EmployeeId)
            .SingleOrDefaultAsync(cancellationToken);
        if (requestEmployeeId is null)
            return Result<LeaveRequestApprovalResult>.NotFound("Leave request was not found.");

        try
        {
            var execute = _retryPolicy is null
                ? AttemptAsync(identity.Value, requestId, requestEmployeeId.Value, targetStatus, eventType, decision, isOverride, cancellationToken)
                : _retryPolicy.ExecuteAsync(
                    attemptCancellationToken => AttemptAsync(identity.Value!, requestId, requestEmployeeId.Value, targetStatus, eventType, decision, isOverride, attemptCancellationToken),
                    cancellationToken);
            return await execute;
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            return Result<LeaveRequestApprovalResult>.Conflict(
                "ConcurrencyConflict: The leave request could not be changed after the maximum deadlock retry attempts.");
        }
    }

    private async Task<Result<LeaveRequestApprovalResult>> AttemptAsync(
        RuntimeEmployeeIdentity identity,
        Guid requestId,
        Guid requestEmployeeId,
        LeaveRequestStatus targetStatus,
        LeaveRequestEventType eventType,
        LeaveWorkflowDecision? decision,
        bool isOverride,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _db.BeginTransactionAsync(cancellationToken);
        try
        {
            await _employeeLock.AcquireAsync(identity.TenantId, requestEmployeeId, cancellationToken);

            var requests = _db.LeaveRequests.AsQueryable();
            if (_workflow?.IsEnabled == true)
                requests = requests.Include(x => x.ApprovalSteps);
            var request = await requests
                .SingleOrDefaultAsync(x => x.TenantId == identity.TenantId && x.Id == requestId, cancellationToken);
            if (request is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<LeaveRequestApprovalResult>.NotFound("Leave request was not found.");
            }

            if (decision is null)
            {
                if (request.ApprovalSteps.Count > 0)
                    return Result<LeaveRequestApprovalResult>.Forbidden("Use the active workflow step to decide this request.");
                var authorization = await AuthorizeAsync(identity, request, cancellationToken);
                if (authorization is not null)
                    return authorization;
            }
            else if (isOverride && !await _workflow!.IsSuperAdminAsync(identity.TenantId, identity.UserId, cancellationToken))
            {
                return Result<LeaveRequestApprovalResult>.Forbidden("The tenant Super Admin role is required.");
            }
            else if (!isOverride && !request.ApprovalSteps.Any(x => x.Id == decision.StepId && LeaveWorkflowService.IsRecordedApprover(x, identity.UserId)))
            {
                return Result<LeaveRequestApprovalResult>.Forbidden("You are not the recorded approver for this step.");
            }

            if (request.Status != LeaveRequestStatus.PendingApproval)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<LeaveRequestApprovalResult>.Conflict(
                    $"{LeaveRequestApprovalErrorCodes.InvalidStatusTransition}: Only PendingApproval requests can be approved or rejected.");
            }

            if (decision is not null)
            {
                if (isOverride && !await _workflow!.IsPeriodOpenAsync(identity.TenantId, request.EmployeeId,
                        request.LeaveTypeId, request.LeavePeriodId, cancellationToken))
                    return Result<LeaveRequestApprovalResult>.Conflict("This leave period is closed.");
                var prepared = await _workflow!.PrepareDecisionAsync(request, identity, decision.StepId,
                    targetStatus == LeaveRequestStatus.Approved, isOverride, decision.Reason, cancellationToken);
                if (!prepared.Succeeded)
                    return Result<LeaveRequestApprovalResult>.Failure(prepared.Status, prepared.Message, prepared.Errors);
                if (!prepared.Value)
                {
                    var handoffTime = _timeProvider.GetUtcNow().UtcDateTime;
                    await _db.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    var activeStep = request.ApprovalSteps.SingleOrDefault(x => x.Status == LeaveApprovalStepStatus.Active);
                    if (_notificationService is not null && activeStep is not null)
                        await _notificationService.NotifyWorkflowActivationAsync(request.Id, activeStep.Id, cancellationToken);
                    return Result<LeaveRequestApprovalResult>.Success(new(request.Id, request.Status, LeaveRequestEventType.ApprovalStepActivated, handoffTime));
                }
            }

            var allocatedAccounting = await ApplyAllocatedAccountingAsync(identity, request, eventType, cancellationToken);
            if (allocatedAccounting is not null && !allocatedAccounting.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                _db.ClearChangeTracker();
                return allocatedAccounting;
            }

            var occurredAt = _timeProvider.GetUtcNow().UtcDateTime;
            request.Status = targetStatus;
            _db.LeaveRequestEvents.Add(new LeaveRequestEvent
            {
                Id = Guid.NewGuid(),
                TenantId = identity.TenantId,
                LeaveRequestId = request.Id,
                EventType = eventType,
                OccurredAtUtc = occurredAt,
                ActorType = LeaveBalanceActorType.User,
                ActorUserId = identity.UserId,
                ActorEmployeeId = identity.EmployeeId == Guid.Empty ? null : identity.EmployeeId
            });

            await _db.SaveChangesAsync(cancellationToken);
            if (targetStatus == LeaveRequestStatus.Approved && _attendanceProcessor is not null)
            {
                var dates = request.Days.Count > 0
                    ? request.Days.Select(x => x.Date).Distinct().OrderBy(x => x).ToArray()
                    : Enumerable.Range(0, request.EndDate.DayNumber - request.StartDate.DayNumber + 1)
                        .Select(offset => request.StartDate.AddDays(offset)).ToArray();
                foreach (var date in dates)
                {
                    var attendance = await _attendanceProcessor.ProcessAsync(request.EmployeeId, date, cancellationToken);
                    if (attendance.Succeeded) continue;
                    await transaction.RollbackAsync(cancellationToken);
                    _db.ClearChangeTracker();
                    return Result<LeaveRequestApprovalResult>.Failure(attendance.Status, attendance.Message, attendance.Errors);
                }
            }
            await transaction.CommitAsync(cancellationToken);
            if (_notificationService is not null)
                await _notificationService.NotifyAsync(request.Id, eventType, cancellationToken);
            return Result<LeaveRequestApprovalResult>.Success(new(request.Id, request.Status, eventType, occurredAt));
        }
        catch (DbUpdateConcurrencyException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            _db.ClearChangeTracker();
            if (IsDeadlock(exception)) throw;
            return Result<LeaveRequestApprovalResult>.Conflict("ConcurrencyConflict: The leave request changed during approval.");
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            _db.ClearChangeTracker();
            if (IsDeadlock(exception)) throw;
            return Result<LeaveRequestApprovalResult>.Conflict("ConcurrencyConflict: The approval could not be persisted.");
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            finally
            {
                _db.ClearChangeTracker();
            }

            throw;
        }
    }

    internal async Task<Result<LeaveRequestApprovalResult>?> ApplyAllocatedAccountingAsync(
        RuntimeEmployeeIdentity identity,
        LeaveRequest request,
        LeaveRequestEventType eventType,
        CancellationToken cancellationToken)
    {
        var entitlementMode = await _db.LeavePolicyRules
            .Where(x => x.TenantId == identity.TenantId &&
                        x.Id == request.LeavePolicyRuleId &&
                        x.LeavePolicyVersionId == request.LeavePolicyVersionId &&
                        x.LeaveTypeId == request.LeaveTypeId)
            .Select(x => x.EntitlementRule == null ? (EntitlementMode?)null : x.EntitlementRule.EntitlementMode)
            .SingleOrDefaultAsync(cancellationToken);
        var isCompOff = await _db.LeaveTypes.AsNoTracking().Where(x => x.TenantId == identity.TenantId && x.Id == request.LeaveTypeId).Select(x => (bool?)x.IsCompOff).SingleOrDefaultAsync(cancellationToken) == true;
        if (isCompOff)
        {
            if (_compOffService is null) return Result<LeaveRequestApprovalResult>.Conflict("Comp-Off accounting is unavailable.");
            var operation = eventType == LeaveRequestEventType.Approved
                ? await _compOffService.ConsumeAsync(request.Id, cancellationToken)
                : await _compOffService.ReleaseAsync(request.Id, cancellationToken);
            return operation.Succeeded ? null : Result<LeaveRequestApprovalResult>.Conflict(operation.Message);
        }
        if (entitlementMode != EntitlementMode.Allocated)
            return null;

        if (_balanceAccountingService is null)
            return Result<LeaveRequestApprovalResult>.Conflict(
                $"{LeaveRequestApprovalErrorCodes.AllocatedReservationNotFound}: Allocated leave reservation accounting is unavailable.");

        var accounting = eventType == LeaveRequestEventType.Approved
            ? await _balanceAccountingService.ConsumeReservationAsync(AccountingCommand(identity, request), cancellationToken)
            : await _balanceAccountingService.ReleaseReservationAsync(AccountingCommand(identity, request), cancellationToken);
        if (accounting.Succeeded)
            return null;

        return Result<LeaveRequestApprovalResult>.Conflict(
            $"{LeaveRequestApprovalErrorCodes.AllocatedReservationNotFound}: The request does not have a sufficient reservation to complete this transition.");
    }

    private static LeaveBalanceAccountingCommand AccountingCommand(RuntimeEmployeeIdentity identity, LeaveRequest request) => new(
        identity.TenantId, request.Id, request.EmployeeId, request.LeaveTypeId, request.LeavePeriodId,
        request.LeavePolicyVersionId, request.LeavePolicyRuleId, request.ChargeableQuantity, request.StartDate,
        LeaveBalanceActorType.User, identity.UserId, identity.EmployeeId == Guid.Empty ? null : identity.EmployeeId, null);

    private async Task<Result<LeaveRequestApprovalResult>?> AuthorizeAsync(
        RuntimeEmployeeIdentity identity,
        LeaveRequest request,
        CancellationToken cancellationToken)
    {
        if (identity.EmployeeId == request.EmployeeId)
            return Result<LeaveRequestApprovalResult>.Forbidden(
                $"{LeaveRequestApprovalErrorCodes.ApproverNotAuthorized}: An employee cannot approve or reject their own request.");

        if (_authorization is not null)
        {
            var access = await _authorization.CanAccessEmployeeAsync(
                request.EmployeeId, Permissions.Leave.Approve, includeSelf: false, includeManager: true,
                includeRoleScope: true, DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime), cancellationToken);
            if (!access.Succeeded)
                return Result<LeaveRequestApprovalResult>.Failure(access.Status, access.Message, access.Errors);
            if (!access.Value)
                return Result<LeaveRequestApprovalResult>.Forbidden(
                    $"{LeaveRequestApprovalErrorCodes.ApproverNotAuthorized}: The authenticated account cannot access this employee's Leave request.");
            return null;
        }

        var active = await _db.Users.AsNoTracking().AnyAsync(
            x => x.TenantId == identity.TenantId && x.Id == identity.UserId && x.IsActive,
            cancellationToken);
        if (!active)
            return Result<LeaveRequestApprovalResult>.Forbidden("The authenticated account is not active.");

        var businessDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime);
        var hasPermission = await (
            from userRole in _db.UserRoles
            join rolePermission in _db.RolePermissions on userRole.RoleId equals rolePermission.RoleId
            join permission in _db.Permissions on rolePermission.PermissionId equals permission.Id
            where userRole.TenantId == identity.TenantId &&
                  userRole.UserId == identity.UserId &&
                  userRole.EffectiveFrom <= businessDate &&
                  (userRole.EffectiveTo == null || userRole.EffectiveTo >= businessDate) &&
                  permission.Name == Permissions.Leave.Approve
            select permission.Id).AnyAsync(cancellationToken);
        if (!hasPermission)
            return Result<LeaveRequestApprovalResult>.Forbidden(
                $"{LeaveRequestApprovalErrorCodes.ApproverNotAuthorized}: The authenticated account lacks Leave.Approve.");

        var asOfDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime);
        var manager = await _managerResolver.ResolveAsync(request.EmployeeId, asOfDate, cancellationToken);
        if (!manager.Succeeded || manager.Value is null)
            return Result<LeaveRequestApprovalResult>.Failure(manager.Status, manager.Message, manager.Errors);

        if (manager.Value.Status is EmployeeManagerResolutionStatus.LegacyConflict or
            EmployeeManagerResolutionStatus.OverlappingEmployment)
            return Result<LeaveRequestApprovalResult>.Conflict(
                $"{LeaveRequestApprovalErrorCodes.ConfigurationAmbiguity}: The current manager configuration requires reconciliation.");

        if (manager.Value.Status != EmployeeManagerResolutionStatus.Resolved ||
            manager.Value.ManagerId != identity.EmployeeId)
            return Result<LeaveRequestApprovalResult>.Forbidden(
                $"{LeaveRequestApprovalErrorCodes.ApproverNotAuthorized}: The authenticated Employee is not the current direct manager.");

        return null;
    }

    private bool IsDeadlock(Exception exception) => _deadlockClassifier?.IsDeadlock(exception) == true;
}
