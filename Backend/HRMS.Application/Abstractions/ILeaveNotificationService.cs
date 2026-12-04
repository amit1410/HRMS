using HRMS.Domain.Enums;

namespace HRMS.Application.Abstractions;

public interface ILeaveNotificationService
{
    Task NotifyAsync(Guid requestId, LeaveRequestEventType eventType, CancellationToken cancellationToken = default);
    Task NotifyWorkflowActivationAsync(Guid requestId, Guid stepId, CancellationToken cancellationToken = default) =>
        NotifyAsync(requestId, LeaveRequestEventType.ApprovalStepActivated, cancellationToken);
    Task<LeaveNotificationDeliveryResult> NotifyApprovalReminderAsync(Guid requestId, CancellationToken cancellationToken = default);
    Task<LeaveNotificationDeliveryResult> NotifyWorkflowReminderAsync(Guid requestId, Guid expectedStep, CancellationToken cancellationToken = default) =>
        Task.FromResult(LeaveNotificationDeliveryResult.Skipped);
}

public enum LeaveNotificationDeliveryResult
{
    Sent,
    Skipped,
    Failed
}
