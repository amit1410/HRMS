using HRMS.Application.Abstractions;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HRMS.Application.Services;

public sealed class LeaveApprovalReminderProcessor : ILeaveApprovalReminderProcessor
{
    private const string NotificationType = "LeaveApprovalReminder";
    private const string Sent = "Sent";
    private const string Claimed = "Claimed";
    private const string Failed = "Failed";
    private const string Skipped = "Skipped";
    private readonly IHrmsDbContext _db;
    private readonly IEmployeeManagerResolver _managerResolver;
    private readonly ILeaveNotificationService _notifications;
    private readonly LeaveReminderOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<LeaveApprovalReminderProcessor> _logger;
    private readonly LeaveWorkflowService? _workflow;

    public LeaveApprovalReminderProcessor(
        IHrmsDbContext db,
        IEmployeeManagerResolver managerResolver,
        ILeaveNotificationService notifications,
        LeaveReminderOptions options,
        TimeProvider clock,
        ILogger<LeaveApprovalReminderProcessor> logger,
        LeaveWorkflowService? workflow = null)
    {
        _db = db;
        _managerResolver = managerResolver;
        _notifications = notifications;
        _options = options;
        _clock = clock;
        _logger = logger;
        _workflow = workflow;
    }

    public async Task<LeaveReminderProcessingResult> ProcessAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var threshold = now.AddHours(-_options.InitialDelayHours);
        var pending = _db.LeaveRequests.AsNoTracking().Where(x => x.Status == LeaveRequestStatus.PendingApproval && x.SubmittedAtUtc != null);
        var candidates = _workflow?.IsEnabled == true
            ? pending.Where(x => x.ApprovalSteps.Any(s => s.Status == LeaveApprovalStepStatus.Active && s.ActivatedAtUtc <= threshold &&
                    (s.ApproverEmployeeId != null || s.ApproverUserId == null && s.EligibleApprovers.Any(a => a.EmployeeId != null)))
                    || !x.ApprovalSteps.Any() && x.SubmittedAtUtc <= threshold)
                .OrderBy(x => x.SubmittedAtUtc).Take(_options.BatchSize)
                .Select(x => new ReminderCandidate(x.Id, x.TenantId, x.EmployeeId, x.StartDate, x.SubmittedAtUtc!.Value,
                    x.ApprovalSteps.Where(s => s.Status == LeaveApprovalStepStatus.Active).Select(s => (Guid?)s.Id).FirstOrDefault(),
                    x.ApprovalSteps.Where(s => s.Status == LeaveApprovalStepStatus.Active)
                        .Select(s => s.ApproverEmployeeId ?? s.EligibleApprovers.Where(a => a.EmployeeId != null)
                            .OrderBy(a => a.UserId).Select(a => a.EmployeeId).FirstOrDefault()).FirstOrDefault(),
                    x.ApprovalSteps.Where(s => s.Status == LeaveApprovalStepStatus.Active).Select(s => s.ActivatedAtUtc).FirstOrDefault()))
            : pending.Where(x => x.SubmittedAtUtc <= threshold).OrderBy(x => x.SubmittedAtUtc).Take(_options.BatchSize)
                .Select(x => new ReminderCandidate(x.Id, x.TenantId, x.EmployeeId, x.StartDate, x.SubmittedAtUtc!.Value, null, null, null));
        var requests = await candidates.ToListAsync(cancellationToken);

        var sent = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = request.StepId is null
                ? (await _managerResolver.ResolveAsync(request.EmployeeId, request.StartDate, cancellationToken)).Value?.ManagerId
                : request.ApproverEmployeeId;
            if (resolved is not Guid managerId)
            {
                skipped++;
                _logger.LogWarning("Skipping Leave approval reminder for request {LeaveRequestId}: no effective manager.", request.Id);
                continue;
            }

            var elapsed = now - (request.StepActivatedAtUtc ?? request.SubmittedAtUtc).AddHours(_options.InitialDelayHours);
            var occurrence = elapsed.Ticks / TimeSpan.FromHours(_options.RepeatIntervalHours).Ticks;
            var occurrenceKey = request.StepId is Guid stepId
                ? $"{request.Id:N}:{stepId:N}:{request.StepActivatedAtUtc?.Ticks}:{occurrence}"
                : $"{request.Id:N}:{occurrence}";
            var claimToken = Guid.NewGuid();
            var claim = await TryClaimAsync(request, managerId, occurrenceKey, claimToken, now, cancellationToken);
            if (!claim) { skipped++; continue; }

            try
            {
                var delivery = request.StepId is Guid expectedStep
                    ? await _notifications.NotifyWorkflowReminderAsync(request.Id, expectedStep, cancellationToken)
                    : await _notifications.NotifyApprovalReminderAsync(request.Id, cancellationToken);
                if (delivery == LeaveNotificationDeliveryResult.Failed)
                {
                    failed++;
                    await FailAsync(request.TenantId, occurrenceKey, claimToken, new InvalidOperationException("Notification provider failure."), now, cancellationToken);
                }
                else
                {
                    await CompleteAsync(request.TenantId, occurrenceKey, claimToken, delivery == LeaveNotificationDeliveryResult.Sent, now, cancellationToken);
                    if (delivery == LeaveNotificationDeliveryResult.Sent) sent++; else skipped++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failed++;
                await FailAsync(request.TenantId, occurrenceKey, claimToken, exception, now, cancellationToken);
                _logger.LogWarning(exception, "Leave approval reminder failed for request {LeaveRequestId}.", request.Id);
            }
        }

        return new(requests.Count, sent, skipped, failed);
    }

    private async Task<bool> TryClaimAsync(ReminderCandidate request, Guid managerId, string occurrenceKey, Guid claimToken, DateTime now, CancellationToken ct)
    {
        var existing = await _db.LeaveReminderDeliveries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == request.TenantId && x.OccurrenceKey == occurrenceKey, ct);
        if (existing is not null)
        {
            if (existing.Status == Sent || existing.Status == Skipped || existing.AttemptCount >= _options.MaxAttempts)
                return false;
            if (existing.Status == Claimed && existing.LeaseExpiresAtUtc > now)
                return false;
            if (existing.Status == Failed && existing.NextAttemptAtUtc > now)
                return false;

            // The predicate is the claim. This prevents two workers that both observed an
            // expired lease from both acquiring it and sending the same email.
            var updated = await _db.LeaveReminderDeliveries
                .Where(x => x.TenantId == request.TenantId && x.Id == existing.Id
                    && x.Status != Sent && x.Status != Skipped
                    && x.AttemptCount < _options.MaxAttempts
                    && (x.Status != Claimed || x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= now)
                    && (x.Status != Failed || x.NextAttemptAtUtc == null || x.NextAttemptAtUtc <= now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, Claimed)
                    .SetProperty(x => x.RecipientEmployeeId, managerId)
                    .SetProperty(x => x.ClaimedAtUtc, now)
                    .SetProperty(x => x.LeaseExpiresAtUtc, now.AddMinutes(_options.ClaimLeaseMinutes))
                    .SetProperty(x => x.ClaimToken, claimToken)
                    .SetProperty(x => x.AttemptCount, x => x.AttemptCount + 1)
                    .SetProperty(x => x.LastError, (string?)null), ct);
            return updated == 1;
        }

        await using var transaction = await _db.BeginTransactionAsync(ct);
        try
        {
            _db.LeaveReminderDeliveries.Add(new LeaveReminderDelivery
            {
                Id = Guid.NewGuid(), TenantId = request.TenantId, LeaveRequestId = request.Id,
                RecipientEmployeeId = managerId, OccurrenceKey = occurrenceKey, NotificationType = NotificationType,
                Status = Claimed, DueAtUtc = request.SubmittedAtUtc.AddHours(_options.InitialDelayHours),
                ClaimedAtUtc = now, LeaseExpiresAtUtc = now.AddMinutes(_options.ClaimLeaseMinutes),
                ClaimToken = claimToken, AttemptCount = 1
            });
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    private async Task CompleteAsync(Guid tenantId, string occurrenceKey, Guid claimToken, bool delivered, DateTime now, CancellationToken ct)
    {
        await _db.LeaveReminderDeliveries
            .Where(x => x.TenantId == tenantId && x.OccurrenceKey == occurrenceKey && x.ClaimToken == claimToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, delivered ? Sent : Skipped)
                .SetProperty(x => x.SentAtUtc, delivered ? now : (DateTime?)null)
                .SetProperty(x => x.ClaimedAtUtc, (DateTime?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                .SetProperty(x => x.ClaimToken, (Guid?)null)
                .SetProperty(x => x.NextAttemptAtUtc, (DateTime?)null), ct);
    }

    private async Task FailAsync(Guid tenantId, string occurrenceKey, Guid claimToken, Exception exception, DateTime now, CancellationToken ct)
    {
        await _db.LeaveReminderDeliveries
            .Where(x => x.TenantId == tenantId && x.OccurrenceKey == occurrenceKey && x.ClaimToken == claimToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, Failed)
                .SetProperty(x => x.LastError, exception.GetType().Name)
                .SetProperty(x => x.ClaimedAtUtc, (DateTime?)null)
                .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                .SetProperty(x => x.ClaimToken, (Guid?)null)
                .SetProperty(x => x.NextAttemptAtUtc, now.AddHours(_options.RepeatIntervalHours)), ct);
    }

    private sealed record ReminderCandidate(Guid Id, Guid TenantId, Guid EmployeeId, DateOnly StartDate, DateTime SubmittedAtUtc,
        Guid? StepId, Guid? ApproverEmployeeId, DateTime? StepActivatedAtUtc);
}
