using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed class LeaveApprovalReadService : ILeaveApprovalReadService
{
    private readonly IHrmsDbContext _db;
    private readonly IEmployeeIdentityResolver _identity;
    private readonly IEmployeeManagerResolver _managerResolver;
    private readonly ILeaveAuthorizationService? _authorization;
    private readonly TimeProvider _timeProvider;
    private readonly LeaveWorkflowService? _workflow;

    public LeaveApprovalReadService(
        IHrmsDbContext db,
        IEmployeeIdentityResolver identity,
        IEmployeeManagerResolver managerResolver,
        TimeProvider timeProvider,
        ILeaveAuthorizationService? authorization = null,
        LeaveWorkflowService? workflow = null)
    {
        _db = db;
        _identity = identity;
        _managerResolver = managerResolver;
        _authorization = authorization;
        _timeProvider = timeProvider;
        _workflow = workflow;
    }

    public async Task<Result<PagedResult<LeaveApprovalListItemDto>>> GetInboxAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize is < 1 or > 100)
            return Result<PagedResult<LeaveApprovalListItemDto>>.Invalid("page", "Page must be at least 1 and page size must be between 1 and 100.");

        var asOfDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime);
        var pending = _db.LeaveRequests.AsNoTracking().Where(x => x.Status == LeaveRequestStatus.PendingApproval);
        var workflowsEnabled = _workflow?.IsEnabled == true;
        var legacyPending = workflowsEnabled ? pending.Where(x => !x.ApprovalSteps.Any()) : pending;
        var actor = workflowsEnabled ? await _workflow!.CurrentActorAsync(cancellationToken) : null;
        if (workflowsEnabled && actor is null)
            return Result<PagedResult<LeaveApprovalListItemDto>>.Unauthorized("An active tenant account is required.");
        IQueryable<Guid> authorizedEmployeeIds;
        if (_authorization is not null)
        {
            var predicate = await _authorization.BuildEmployeePredicateAsync(
                Permissions.Leave.Approve, includeManager: true, includeRoleScope: true, asOfDate, cancellationToken,
                managerCandidateEmployeeIds: legacyPending.Select(x => x.EmployeeId));
            if ((!predicate.Succeeded || predicate.Value is null) && (actor is null || predicate.Status != ResultStatus.Forbidden))
                return Result<PagedResult<LeaveApprovalListItemDto>>.Failure(predicate.Status, predicate.Message, predicate.Errors);
            authorizedEmployeeIds = _db.Employees.AsNoTracking().Where(predicate.Value ?? (_ => false)).Select(x => x.Id);
        }
        else
        {
            var identity = await ResolveApproverAsync(cancellationToken);
            if (!identity.Succeeded || identity.Value is null)
                return Result<PagedResult<LeaveApprovalListItemDto>>.Failure(identity.Status, identity.Message, identity.Errors);
            var candidateEmployeeIds = await legacyPending.Where(x => x.TenantId == identity.Value.TenantId)
                .Select(x => x.EmployeeId).Distinct().ToListAsync(cancellationToken);
            var managedEmployeeIds = new List<Guid>();
            foreach (var employeeId in candidateEmployeeIds)
                if (await IsCurrentManagerAsync(identity.Value, employeeId, asOfDate, cancellationToken)) managedEmployeeIds.Add(employeeId);
            authorizedEmployeeIds = managedEmployeeIds.AsQueryable();
        }

        var query = legacyPending.Where(x => authorizedEmployeeIds.Contains(x.EmployeeId));
        if (_workflow is not null && actor is not null)
        {
            var candidateSteps = await _db.LeaveRequestApprovalSteps.AsNoTracking().Include(x => x.Request)
                .Where(x => x.TenantId == actor.TenantId && x.Request.Status == LeaveRequestStatus.PendingApproval &&
                    x.Status == LeaveApprovalStepStatus.Active && (x.ApproverUserId == actor.UserId ||
                        x.ApproverUserId == null && x.EligibleApprovers.Any(a => a.UserId == actor.UserId)))
                .ToListAsync(cancellationToken);
            var ids = new List<Guid>();
            foreach (var step in candidateSteps)
                if (await _workflow.CanActAsync(step.Request, step, actor.UserId, cancellationToken))
                    ids.Add(step.RequestId);
            if (ids.Count > 0)
            {
                var requestIds = ids.ToArray();
                query = pending.Where(x => EF.Constant(requestIds).Contains(x.Id) &&
                    x.ApprovalSteps.Any(step => step.Status == LeaveApprovalStepStatus.Active &&
                        (step.ApproverUserId == actor.UserId || step.ApproverUserId == null && step.EligibleApprovers.Any(a => a.UserId == actor.UserId))) ||
                    (!x.ApprovalSteps.Any() && authorizedEmployeeIds.Contains(x.EmployeeId)));
            }
        }
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.SubmittedAtUtc)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                Request = x,
                Employee = x.Employee!,
                LeaveType = x.LeaveType!
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(x => new LeaveApprovalListItemDto(
            x.Request.Id,
            x.Request.EmployeeId,
            x.Employee.EmployeeCode ?? string.Empty,
            FullName(x.Employee),
            x.Request.LeaveTypeId,
            x.LeaveType.Code,
            x.LeaveType.Name,
            x.Request.StartDate,
            x.Request.EndDate,
            x.Request.RequestedQuantity,
            x.Request.ChargeableQuantity,
            x.Request.Status,
            x.Request.SubmittedAtUtc)).ToList();

        return Result<PagedResult<LeaveApprovalListItemDto>>.Success(new(items, page, pageSize, total));
    }

    public async Task<Result<LeaveApprovalDetailDto>> GetByIdAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        var requests = _db.LeaveRequests.AsNoTracking().Where(x => x.Id == requestId);
        if (_workflow?.IsEnabled == true)
            requests = requests.Include(x => x.ApprovalSteps);
        var request = await requests
            .SingleOrDefaultAsync(cancellationToken);

        if (request is null)
            return Result<LeaveApprovalDetailDto>.NotFound("Leave request was not found.");

        Guid? authorizedStep = null;
        Guid? authorizedApprover = null;
        if (request.ApprovalSteps.Count > 0)
        {
            var actor = _workflow is null ? null : await _workflow.CurrentActorAsync(cancellationToken);
            var step = request.ApprovalSteps.SingleOrDefault(x => x.Status == LeaveApprovalStepStatus.Active);
            if (_workflow is null || actor is null || step is null || request.Status != LeaveRequestStatus.PendingApproval ||
                !await _workflow.CanActAsync(request, step, actor.UserId, cancellationToken))
                return Result<LeaveApprovalDetailDto>.NotFound("Leave request was not found.");
            authorizedStep = step.Id;
            authorizedApprover = actor.UserId;
        }
        else if (_authorization is not null)
        {
            var access = await _authorization.CanAccessEmployeeAsync(
                request.EmployeeId, Permissions.Leave.Approve, includeSelf: false, includeManager: true,
                includeRoleScope: true, DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime), cancellationToken);
            if (!access.Succeeded)
                return Result<LeaveApprovalDetailDto>.Failure(access.Status, access.Message, access.Errors);
            if (!access.Value)
                return Result<LeaveApprovalDetailDto>.NotFound("Leave request was not found.");
        }
        else
        {
            var identity = await ResolveApproverAsync(cancellationToken);
            if (!identity.Succeeded || identity.Value is null ||
                request.EmployeeId == identity.Value.EmployeeId ||
                !await IsCurrentManagerAsync(identity.Value, request.EmployeeId, DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime), cancellationToken))
                return Result<LeaveApprovalDetailDto>.NotFound("Leave request was not found.");
        }

        var details = _db.LeaveRequests.AsNoTracking().Where(x => x.Id == requestId);
        if (authorizedStep is Guid stepId)
            details = details.Where(x => x.Status == LeaveRequestStatus.PendingApproval &&
                x.ApprovalSteps.Any(step => step.Id == stepId && step.Status == LeaveApprovalStepStatus.Active &&
                    (step.ApproverUserId == authorizedApprover ||
                        step.ApproverUserId == null && step.EligibleApprovers.Any(a => a.UserId == authorizedApprover))));
        var detailed = await details
            .Include(x => x.Employee).Include(x => x.LeaveType).Include(x => x.LeavePeriod)
            .Include(x => x.Days).Include(x => x.Events)
            .SingleOrDefaultAsync(cancellationToken);
        if (detailed?.Employee is null)
            return Result<LeaveApprovalDetailDto>.NotFound("Leave request was not found.");

        return Result<LeaveApprovalDetailDto>.Success(new(
            detailed.Id, detailed.EmployeeId, detailed.Employee.EmployeeCode ?? string.Empty, FullName(detailed.Employee),
            detailed.LeaveTypeId, detailed.LeaveType!.Code, detailed.LeaveType.Name, detailed.StartDate, detailed.EndDate,
            detailed.RequestedQuantity, detailed.ChargeableQuantity, detailed.Status, detailed.SubmittedAtUtc,
            detailed.LeavePeriodId, detailed.LeavePeriod!.Code, detailed.LeavePeriod.Name, detailed.LeavePolicyVersionId,
            detailed.Days.OrderBy(x => x.Date).ThenBy(x => x.Id)
                .Select(x => new LeaveRequestDetailDayDto(x.Date, x.RequestedQuantity, x.ChargeableQuantity, x.DayClassification, x.CalculationReason, x.IsEmployeeRequested)).ToList(),
            detailed.Events.OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id)
                .Select(x => new LeaveRequestEventDto(x.EventType, x.OccurredAtUtc)).ToList())
        {
            ApprovalSteps = request.ApprovalSteps.OrderBy(x => x.Position).Select(LeaveWorkflowService.Describe).ToArray()
        });
    }

    private static string FullName(Employee employee) =>
        string.Join(" ", new[] { employee.FirstName, employee.MiddleName, employee.LastName }
            .Where(x => !string.IsNullOrWhiteSpace(x)));

    private async Task<Result<RuntimeEmployeeIdentity>> ResolveApproverAsync(CancellationToken cancellationToken)
    {
        var identity = await _identity.ResolveCurrentAsync(cancellationToken);
        if (!identity.Succeeded || identity.Value is null)
            return identity;
        var businessDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime);
        var hasPermission = await (from userRole in _db.UserRoles join rolePermission in _db.RolePermissions on userRole.RoleId equals rolePermission.RoleId join permission in _db.Permissions on rolePermission.PermissionId equals permission.Id where userRole.TenantId == identity.Value.TenantId && userRole.UserId == identity.Value.UserId && userRole.EffectiveFrom <= businessDate && (userRole.EffectiveTo == null || userRole.EffectiveTo >= businessDate) && permission.Name == Permissions.Leave.Approve select permission.Id).AnyAsync(cancellationToken);
        return hasPermission ? identity : Result<RuntimeEmployeeIdentity>.Forbidden("ApproverNotAuthorized: The authenticated account lacks Leave.Approve.");
    }

    private async Task<bool> IsCurrentManagerAsync(RuntimeEmployeeIdentity identity, Guid employeeId, DateOnly asOfDate, CancellationToken cancellationToken)
    {
        if (employeeId == identity.EmployeeId) return false;
        var manager = await _managerResolver.ResolveAsync(employeeId, asOfDate, cancellationToken);
        return manager.Succeeded && manager.Value?.Status == EmployeeManagerResolutionStatus.Resolved && manager.Value.ManagerId == identity.EmployeeId;
    }
}
