using HRMS.API.Extensions;
using HRMS.API.Security;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Application.Services;
using HRMS.Domain.Authorization;
using HRMS.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HRMS.API.Controllers;

[ApiController, Authorize, Route("api/leave-approval-workflows")]
[ServiceFilter<LeaveWorkflowTenantFilter>]
public sealed class LeaveApprovalWorkflowsController(
    LeaveWorkflowConfigurationService configuration, LeaveWorkflowService workflow, LeaveRequestApprovalService approval,
    ILeaveApprovalReadService read, LeaveWorkflowAdminService admin, ILeaveNotificationService notifications) : ControllerBase
{
    [HttpGet("settings"), HasPermission(Permissions.Leave.PolicyView)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowSettingsDto>>> GetSettings(CancellationToken ct) =>
        (await configuration.GetSettingsAsync(ct)).ToActionResult();

    [HttpPost("versions"), HasPermission(Permissions.Leave.PolicyPublish)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowVersionDto>>> Publish(PublishLeaveWorkflow input, CancellationToken ct) =>
        (await configuration.PublishAsync(input, ct)).ToActionResult();

    [HttpPut("drafts"), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowDraftDto>>> SaveDraft(SaveLeaveWorkflowDraft input, CancellationToken ct) =>
        (await configuration.SaveDraftAsync(input, ct)).ToActionResult();

    [HttpPost("drafts/{draftId:guid}/review"), HasPermission(Permissions.Leave.PolicyManage), HasPermission(Permissions.Leave.PolicyPublish)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowVersionDto>>> ReviewDraft(Guid draftId, LeaveWorkflowDraftRevision input, CancellationToken ct) =>
        (await configuration.PublishDraftAsync(draftId, input.Revision, review: true, ct)).ToActionResult();

    [HttpPost("drafts/{draftId:guid}/publish"), HasPermission(Permissions.Leave.PolicyManage), HasPermission(Permissions.Leave.PolicyPublish)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowVersionDto>>> PublishDraft(Guid draftId, LeaveWorkflowDraftRevision input, CancellationToken ct) =>
        (await configuration.PublishDraftAsync(draftId, input.Revision, review: false, ct)).ToActionResult();

    [HttpPost("review"), HasPermission(Permissions.Leave.PolicyPublish), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowVersionDto>>> Review(PublishAssignedLeaveWorkflow input, CancellationToken ct) =>
        (await configuration.PublishAssignedAsync(input, review: true, ct)).ToActionResult();

    [HttpPost("publish"), HasPermission(Permissions.Leave.PolicyPublish), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<LeaveWorkflowVersionDto>>> PublishAssigned(PublishAssignedLeaveWorkflow input, CancellationToken ct) =>
        (await configuration.PublishAssignedAsync(input, review: false, ct)).ToActionResult();

    [HttpPut("assignments"), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<bool>>> Assign(AssignLeaveWorkflow input, CancellationToken ct) =>
        (await configuration.AssignAsync(input, ct)).ToActionResult();

    [HttpGet("issues"), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<LeaveWorkflowIssue>>>> Issues(CancellationToken ct) =>
        (await workflow.GetIssuesAsync(ct)).ToActionResult();

    [HttpPut("{requestId:guid}/steps/{stepId:guid}/resolve"), HasPermission(Permissions.Leave.PolicyManage)]
    public async Task<ActionResult<ApiResponse<bool>>> Resolve(Guid requestId, Guid stepId, ResolveLeaveWorkflowStep input, CancellationToken ct)
    {
        var result = await workflow.ResolveAsync(requestId, stepId, input, ct);
        if (result.Succeeded && result.Value)
            await notifications.NotifyWorkflowActivationAsync(requestId, stepId, ct);
        return result.ToActionResult();
    }

    [HttpGet("inbox")]
    public async Task<ActionResult<ApiResponse<PagedResult<LeaveApprovalListItemDto>>>> Inbox(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default) =>
        (await read.GetInboxAsync(page, pageSize, ct)).ToActionResult();

    [HttpGet("inbox/{requestId:guid}")]
    public async Task<ActionResult<ApiResponse<LeaveApprovalDetailDto>>> Detail(Guid requestId, CancellationToken ct) =>
        (await read.GetByIdAsync(requestId, ct)).ToActionResult();

    [HttpPost("{requestId:guid}/steps/approve")]
    public async Task<ActionResult<ApiResponse<LeaveRequestApprovalResult>>> Approve(Guid requestId, LeaveWorkflowDecision input, CancellationToken ct) =>
        (await approval.DecideAsync(requestId, input, approve: true, isOverride: false, ct)).ToActionResult();

    [HttpPost("{requestId:guid}/steps/reject")]
    public async Task<ActionResult<ApiResponse<LeaveRequestApprovalResult>>> Reject(Guid requestId, LeaveWorkflowDecision input, CancellationToken ct) =>
        (await approval.DecideAsync(requestId, input, approve: false, isOverride: false, ct)).ToActionResult();

    [HttpGet("admin/{requestId:guid}")]
    public async Task<ActionResult<ApiResponse<LeaveAdminRequestDto>>> AdminRequest(Guid requestId, CancellationToken ct) =>
        (await admin.GetAsync(requestId, ct)).ToActionResult();

    [HttpPost("admin/{requestId:guid}/approve")]
    public async Task<ActionResult<ApiResponse<LeaveRequestApprovalResult>>> OverrideApprove(Guid requestId, LeaveWorkflowDecision input, CancellationToken ct) =>
        (await approval.DecideAsync(requestId, input, approve: true, isOverride: true, ct)).ToActionResult();

    [HttpPost("admin/{requestId:guid}/reject")]
    public async Task<ActionResult<ApiResponse<LeaveRequestApprovalResult>>> OverrideReject(Guid requestId, LeaveWorkflowDecision input, CancellationToken ct) =>
        (await approval.DecideAsync(requestId, input, approve: false, isOverride: true, ct)).ToActionResult();

    [HttpPost("admin/{requestId:guid}/cancel")]
    public async Task<ActionResult<ApiResponse<LeaveAdminChangeResult>>> Cancel(Guid requestId, LeaveWorkflowDecision input, CancellationToken ct) =>
        (await admin.CancelAsync(requestId, input.Reason, ct)).ToActionResult();

    [HttpPost("admin/{requestId:guid}/amend")]
    public async Task<ActionResult<ApiResponse<LeaveAdminChangeResult>>> Amend(Guid requestId, AmendLeaveRequest input, CancellationToken ct) =>
        (await admin.AmendAsync(requestId, input, ct)).ToActionResult();
}

public sealed class LeaveWorkflowTenantFilter(LeaveWorkflowService workflow) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (workflow.IsEnabled)
        {
            await next();
            return;
        }

        context.Result = new ObjectResult(ApiResponse<object>.Fail("Leave approval workflows are unavailable for this tenant."))
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };
    }
}
