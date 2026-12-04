using HRMS.Application.Abstractions;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HRMS.Application.Services;

public sealed class LeaveNotificationService : ILeaveNotificationService
{
    private readonly IHrmsDbContext _db;
    private readonly IEmailSender _email;
    private readonly IEmployeeManagerResolver _managerResolver;
    private readonly ILogger<LeaveNotificationService> _logger;
    private readonly LeaveWorkflowService? _workflow;

    public LeaveNotificationService(IHrmsDbContext db, IEmailSender email, IEmployeeManagerResolver managerResolver,
        ILogger<LeaveNotificationService> logger, LeaveWorkflowService? workflow = null)
    { _db = db; _email = email; _managerResolver = managerResolver; _logger = logger; _workflow = workflow; }

    public Task NotifyAsync(Guid requestId, LeaveRequestEventType eventType, CancellationToken cancellationToken = default) =>
        NotifyCoreAsync(requestId, eventType, null, cancellationToken);

    public Task NotifyWorkflowActivationAsync(Guid requestId, Guid stepId, CancellationToken cancellationToken = default) =>
        NotifyCoreAsync(requestId, LeaveRequestEventType.ApprovalStepActivated, stepId, cancellationToken);

    private async Task NotifyCoreAsync(Guid requestId, LeaveRequestEventType eventType, Guid? expectedStep, CancellationToken cancellationToken)
    {
        try
        {
            var request = await _db.LeaveRequests.AsNoTracking()
                .Where(x => x.Id == requestId)
                .Select(x => new { x.TenantId, x.EmployeeId, x.StartDate, x.EndDate, x.ChargeableQuantity, x.Status, EmployeeName = x.Employee!.FirstName + " " + x.Employee.LastName, x.LeaveType!.Name })
                .SingleOrDefaultAsync(cancellationToken);
            if (request is null) return;

            var recipients = new List<(string Email, string Link)>();
            if (eventType is LeaveRequestEventType.Approved or LeaveRequestEventType.Rejected or LeaveRequestEventType.Cancelled)
            {
                var employeeEmail = await ResolveLinkedEmailAsync(request.TenantId, request.EmployeeId, cancellationToken);
                AddRecipient(recipients, employeeEmail, "/leave-management/my-requests/" + requestId);
            }

            if (eventType is LeaveRequestEventType.Submitted or LeaveRequestEventType.ApprovalStepActivated)
            {
                foreach (var address in await ResolveApprovalEmailsAsync(requestId, request.TenantId, request.EmployeeId, request.StartDate, cancellationToken, expectedStep))
                    AddRecipient(recipients, address, "/leave-management/approvals/" + requestId);
            }
            else if ((eventType is LeaveRequestEventType.Withdrawn or LeaveRequestEventType.Cancelled) &&
                (_workflow?.IsEnabled != true ||
                 !await _db.LeaveRequestApprovalSteps.AnyAsync(x => x.TenantId == request.TenantId && x.RequestId == requestId, cancellationToken)))
            {
                var manager = await _managerResolver.ResolveAsync(request.EmployeeId, request.StartDate, cancellationToken);
                if (manager.Succeeded && manager.Value?.ManagerId is Guid managerId)
                {
                    var managerEmail = await ResolveLinkedEmailAsync(request.TenantId, managerId, cancellationToken);
                    AddRecipient(recipients, managerEmail, "/leave-management/approvals/" + requestId);
                }
            }

            var subject = eventType switch
            {
                LeaveRequestEventType.Submitted or LeaveRequestEventType.ApprovalStepActivated => "Leave approval required",
                LeaveRequestEventType.Approved => "Leave request approved",
                LeaveRequestEventType.Rejected => "Leave request rejected",
                LeaveRequestEventType.Withdrawn => "Leave request withdrawn",
                LeaveRequestEventType.Cancelled => "Leave request cancelled",
                _ => null
            };
            if (subject is null) return;
            var body = $"Hello,\n\n{request.EmployeeName}'s {request.Name} request from {request.StartDate:yyyy-MM-dd} to {request.EndDate:yyyy-MM-dd} ({request.ChargeableQuantity} day(s)) is {request.Status}.\n\nPlease review it in HRMS.";
            foreach (var recipient in recipients.DistinctBy(x => x.Email, StringComparer.OrdinalIgnoreCase))
                await _email.SendLeaveNotificationAsync(new(recipient.Email, subject, body), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { _logger.LogWarning("Leave notification delivery timed out for request {LeaveRequestId}.", requestId); }
        catch (Exception exception) { _logger.LogWarning(exception, "Leave notification delivery failed for request {LeaveRequestId} and event {EventType}.", requestId, eventType); }
    }

    public Task<LeaveNotificationDeliveryResult> NotifyApprovalReminderAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        NotifyReminderAsync(requestId, null, cancellationToken);

    public Task<LeaveNotificationDeliveryResult> NotifyWorkflowReminderAsync(Guid requestId, Guid expectedStep, CancellationToken cancellationToken = default) =>
        NotifyReminderAsync(requestId, expectedStep, cancellationToken);

    private async Task<LeaveNotificationDeliveryResult> NotifyReminderAsync(Guid requestId, Guid? expectedStep, CancellationToken cancellationToken)
    {
        try
        {
            var request = await _db.LeaveRequests.AsNoTracking()
                .Where(x => x.Id == requestId && x.Status == LeaveRequestStatus.PendingApproval)
                .Select(x => new { x.TenantId, x.EmployeeId, x.StartDate, x.EndDate, x.ChargeableQuantity, x.Status, EmployeeName = x.Employee!.FirstName + " " + x.Employee.LastName, x.LeaveType!.Name })
                .SingleOrDefaultAsync(cancellationToken);
            if (request is null) return LeaveNotificationDeliveryResult.Skipped;

            var emails = await ResolveApprovalEmailsAsync(requestId, request.TenantId, request.EmployeeId, request.StartDate, cancellationToken, expectedStep);
            if (emails.Count == 0) return LeaveNotificationDeliveryResult.Skipped;

            // A relative link keeps the message bound to the tenant workspace that the manager
            // already uses; it never embeds a database identifier other than the request route.
            var body = $"Hello,\n\n{request.EmployeeName}'s {request.Name} request from {request.StartDate:yyyy-MM-dd} to {request.EndDate:yyyy-MM-dd} ({request.ChargeableQuantity} day(s)) is still Pending Approval.\n\nReview the request: /leave-management/approvals/{requestId}";
            foreach (var address in emails)
                await _email.SendLeaveNotificationAsync(new(address, "Leave approval reminder", body), cancellationToken);
            return LeaveNotificationDeliveryResult.Sent;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Leave approval reminder delivery timed out for request {LeaveRequestId}.", requestId);
            return LeaveNotificationDeliveryResult.Failed;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Leave approval reminder delivery failed for request {LeaveRequestId}.", requestId);
            return LeaveNotificationDeliveryResult.Failed;
        }
    }

    private static void AddRecipient(List<(string Email, string Link)> recipients, string? email, string link)
    { if (!string.IsNullOrWhiteSpace(email)) recipients.Add((email, link)); }

    private async Task<IReadOnlyList<string>> ResolveApprovalEmailsAsync(Guid requestId, Guid tenantId, Guid employeeId, DateOnly startDate,
        CancellationToken ct, Guid? expectedStep = null)
    {
        if (_workflow?.IsEnabled != true)
            return await LegacyEmailsAsync();

        var steps = await _db.LeaveRequestApprovalSteps.AsNoTracking().Include(x => x.Request)
            .Where(x => x.TenantId == tenantId && x.RequestId == requestId).ToListAsync(ct);
        if (steps.Count == 0)
        {
            return await LegacyEmailsAsync();
        }

        var active = steps.SingleOrDefault(x => x.Status == LeaveApprovalStepStatus.Active);
        if (active is null || (expectedStep is not null && active.Id != expectedStep))
            return [];
        var ids = (await _workflow.ActiveRecipientsAsync(active, ct)).Select(x => x.UserId).ToArray();
        if (ids.Length == 0) return [];
        return await _db.Users.AsNoTracking().Where(x => x.TenantId == tenantId && EF.Constant(ids).Contains(x.Id) &&
                x.IsActive && x.Email != "")
            .Select(x => x.Email).Distinct().ToListAsync(ct);

        async Task<IReadOnlyList<string>> LegacyEmailsAsync()
        {
            if (expectedStep is not null) return [];
            var email = await ResolveLegacyManagerEmailAsync(tenantId, employeeId, startDate, ct);
            return string.IsNullOrWhiteSpace(email) ? [] : [email];
        }
    }

    private async Task<string?> ResolveLegacyManagerEmailAsync(Guid tenantId, Guid employeeId, DateOnly startDate, CancellationToken ct)
    {
        var manager = await _managerResolver.ResolveAsync(employeeId, startDate, ct);
        return manager.Value?.ManagerId is Guid managerId ? await ResolveLinkedEmailAsync(tenantId, managerId, ct) : null;
    }

    private Task<string?> ResolveLinkedEmailAsync(Guid tenantId, Guid employeeId, CancellationToken cancellationToken) =>
        _db.AccountEmployeeCurrentLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.EmployeeId == employeeId)
            .Join(_db.Users, link => new { link.TenantId, link.UserId }, user => new { user.TenantId, UserId = user.Id }, (_, user) => user.Email)
            .SingleOrDefaultAsync(cancellationToken);
}
