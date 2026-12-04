using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed record LeaveAdminChangeResult(Guid RequestId, LeaveRequestStatus Status, Guid? ReplacementRequestId);
public sealed record LeaveAdminRequestDto(Guid Id, Guid LeaveTypeId, DateOnly StartDate, DateOnly EndDate,
    decimal RequestedQuantity, LeaveRequestStatus Status, IReadOnlyList<LeaveWorkflowStepDto> Steps,
    IReadOnlyList<LeaveWorkflowAuditDto> Audit);

public sealed class LeaveWorkflowAdminService(
    IHrmsDbContext db, LeaveWorkflowService workflow, LeaveRequestApprovalService approval,
    LeaveRequestCancellationService cancellation, LeaveRequestSubmissionService submission, IEmployeeSerializationLock employeeLock,
    ILeaveNotificationService notifications, TimeProvider clock)
{
    public async Task<Result<LeaveAdminRequestDto>> GetAsync(Guid requestId, CancellationToken ct)
    {
        var actor = await workflow.CurrentActorAsync(ct);
        if (actor is null || !await workflow.IsSuperAdminAsync(actor.TenantId, actor.UserId, ct))
            return Result<LeaveAdminRequestDto>.Forbidden("The tenant Super Admin role is required.");
        var request = await db.LeaveRequests.AsNoTracking().Include(x => x.ApprovalSteps)
            .SingleOrDefaultAsync(x => x.TenantId == actor.TenantId && x.Id == requestId, ct);
        if (request is null) return Result<LeaveAdminRequestDto>.NotFound("Leave request was not found.");
        var audit = await db.LeaveWorkflowAudits.AsNoTracking().Where(x => x.TenantId == actor.TenantId && x.RequestId == requestId)
            .OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id)
            .Select(x => new LeaveWorkflowAuditDto(x.ActorUserId, x.Action, x.Reason, x.Before, x.After, x.OccurredAtUtc)).ToListAsync(ct);
        return Result<LeaveAdminRequestDto>.Success(new(request.Id, request.LeaveTypeId, request.StartDate, request.EndDate,
            request.RequestedQuantity, request.Status, request.ApprovalSteps.OrderBy(x => x.Position).Select(LeaveWorkflowService.Describe).ToArray(), audit));
    }

    public Task<Result<LeaveAdminChangeResult>> CancelAsync(Guid requestId, string? reason, CancellationToken ct) =>
        ChangeAsync(requestId, reason, null, ct);

    public Task<Result<LeaveAdminChangeResult>> AmendAsync(Guid requestId, AmendLeaveRequest input, CancellationToken ct) =>
        ChangeAsync(requestId, input.Reason, input, ct);

    private async Task<Result<LeaveAdminChangeResult>> ChangeAsync(Guid requestId, string? reason, AmendLeaveRequest? change, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
            return Result<LeaveAdminChangeResult>.Invalid("reason", "Enter a reason of at most 500 characters.");
        if (change is not null && (string.IsNullOrWhiteSpace(change.IdempotencyKey) || change.IdempotencyKey.Length > 100))
            return Result<LeaveAdminChangeResult>.Invalid("idempotencyKey", "An amendment idempotency key of at most 100 characters is required.");

        var actor = await workflow.CurrentActorAsync(ct);
        if (actor is null || !await workflow.IsSuperAdminAsync(actor.TenantId, actor.UserId, ct))
            return Result<LeaveAdminChangeResult>.Forbidden("The tenant Super Admin role is required.");
        var employeeId = await db.LeaveRequests.AsNoTracking().Where(x => x.TenantId == actor.TenantId && x.Id == requestId)
            .Select(x => (Guid?)x.EmployeeId).SingleOrDefaultAsync(ct);
        if (employeeId is null) return Result<LeaveAdminChangeResult>.NotFound("Leave request was not found.");

        await using var transaction = await db.BeginTransactionAsync(ct);
        try
        {
            await employeeLock.AcquireAsync(actor.TenantId, employeeId.Value, ct);
            var request = await db.LeaveRequests.Include(x => x.ApprovalSteps)
                .SingleAsync(x => x.TenantId == actor.TenantId && x.Id == requestId, ct);
            var key = change is null ? null : $"amend:{requestId:N}:{change.IdempotencyKey.Trim()}";
            if (key is not null && request.Status == LeaveRequestStatus.Cancelled)
            {
                var existing = await db.LeaveRequests.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.TenantId == actor.TenantId && x.EmployeeId == employeeId && x.IdempotencyKey == key, ct);
                if (existing is not null)
                    return existing.LeaveTypeId == change!.LeaveTypeId && existing.StartDate == change.StartDate && existing.EndDate == change.EndDate
                        ? Result<LeaveAdminChangeResult>.Success(new(request.Id, request.Status, existing.Id))
                        : Result<LeaveAdminChangeResult>.Conflict("The amendment key was already used for different request data.");
            }
            if (request.Status is not (LeaveRequestStatus.PendingApproval or LeaveRequestStatus.Approved))
                return Result<LeaveAdminChangeResult>.Conflict("Only pending or approved requests can be cancelled or amended.");
            if (!await workflow.IsSuperAdminAsync(actor.TenantId, actor.UserId, ct))
                return Result<LeaveAdminChangeResult>.Forbidden("The tenant Super Admin role is required.");
            if (change is not null && request.LeaveTypeId == change.LeaveTypeId && request.StartDate == change.StartDate && request.EndDate == change.EndDate)
                return Result<LeaveAdminChangeResult>.Invalid("change", "Change the leave type or requested dates. Quantity is calculated by the leave policy.");
            if (!await workflow.IsPeriodOpenAsync(actor.TenantId, request.EmployeeId, request.LeaveTypeId, request.LeavePeriodId, ct))
                return Result<LeaveAdminChangeResult>.Conflict("The original leave period is closed. Use the established balance adjustment workflow.");

            var before = LeaveWorkflowService.Snapshot(request);
            if (request.Status == LeaveRequestStatus.Approved)
            {
                var restore = await cancellation.RestoreApprovedLeaveAsync(actor, request, ct);
                if (restore is not null)
                    return Result<LeaveAdminChangeResult>.Failure(restore.Status, restore.Message, restore.Errors);
            }
            else
            {
                var release = await approval.ApplyAllocatedAccountingAsync(actor, request, LeaveRequestEventType.Rejected, ct);
                if (release is not null && !release.Succeeded)
                    return Result<LeaveAdminChangeResult>.Failure(release.Status, release.Message, release.Errors);
            }

            request.Status = LeaveRequestStatus.Cancelled;
            LeaveWorkflowService.EndSteps(request.ApprovalSteps);
            db.LeaveRequestEvents.Add(new()
            {
                Id = Guid.NewGuid(), TenantId = actor.TenantId, LeaveRequestId = request.Id, EventType = LeaveRequestEventType.Cancelled,
                OccurredAtUtc = clock.GetUtcNow().UtcDateTime, ActorType = LeaveBalanceActorType.User, ActorUserId = actor.UserId,
                ActorEmployeeId = actor.EmployeeId == Guid.Empty ? null : actor.EmployeeId
            });
            await db.SaveChangesAsync(ct);

            LeaveRequest? replacement = null;
            if (change is not null)
            {
                var submitted = await submission.SubmitReplacementAsync(actor, request.EmployeeId,
                    new(change.LeaveTypeId, change.StartDate, change.EndDate, key!), ct);
                if (!submitted.Succeeded || submitted.Value is null)
                    return Result<LeaveAdminChangeResult>.Failure(submitted.Status, submitted.Message, submitted.Errors);
                replacement = await db.LeaveRequests.Include(x => x.ApprovalSteps)
                    .SingleAsync(x => x.TenantId == actor.TenantId && x.Id == submitted.Value.RequestId, ct);
                workflow.Audit(replacement, actor.UserId, "Replacement", reason.Trim(), before, LeaveWorkflowService.Snapshot(replacement));
            }

            workflow.Audit(request, actor.UserId, change is null ? "OverrideCancel" : "OverrideAmend",
                reason.Trim(), before, LeaveWorkflowService.Snapshot(request, replacementRequestId: replacement?.Id));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await notifications.NotifyAsync(request.Id, LeaveRequestEventType.Cancelled, ct);
            if (replacement is not null)
                await notifications.NotifyAsync(replacement.Id, LeaveRequestEventType.Submitted, ct);
            return Result<LeaveAdminChangeResult>.Success(new(request.Id, request.Status, replacement?.Id));
        }
        catch (DbUpdateException)
        {
            return Result<LeaveAdminChangeResult>.Conflict("The request changed during the admin action. Reload it before retrying.");
        }
        finally
        {
            db.ClearChangeTracker();
        }
    }
}
