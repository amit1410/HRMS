using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

/// <summary>
/// Atomic, employee-self-service submission orchestration for the Unlimited and NoBalanceRequired MVP.
/// It deliberately has no HTTP or balance-reservation responsibilities.
/// </summary>
public sealed class LeaveRequestSubmissionService : ILeaveRequestSubmissionService
{
    private const string IdempotencyIndexName = "IX_LeaveRequests_TenantId_EmployeeId_IdempotencyKey";
    private readonly IHrmsDbContext _db;
    private readonly IEmployeeIdentityResolver _identityResolver;
    private readonly ILeaveRequestValidationService _validationService;
    private readonly IEmployeeSerializationLock _submissionLock;
    private readonly TimeProvider _timeProvider;
    private readonly Action<Exception>? _diagnosticObserver;
    private readonly ILeaveRequestSubmissionRetryPolicy? _retryPolicy;
    private readonly IDatabaseTransientErrorClassifier? _deadlockClassifier;
    private readonly ILeaveBalanceAccountingService? _balanceAccountingService;
    private readonly ICompOffService? _compOffService;
    private readonly ILeaveNotificationService? _notificationService;
    private readonly LeaveWorkflowService? _workflow;

    public LeaveRequestSubmissionService(
        IHrmsDbContext db,
        IEmployeeIdentityResolver identityResolver,
        ILeaveRequestValidationService validationService,
        IEmployeeSerializationLock submissionLock,
        TimeProvider timeProvider,
        Action<Exception>? diagnosticObserver = null,
        ILeaveRequestSubmissionRetryPolicy? retryPolicy = null,
        IDatabaseTransientErrorClassifier? deadlockClassifier = null,
        ILeaveBalanceAccountingService? balanceAccountingService = null,
        ICompOffService? compOffService = null,
        ILeaveNotificationService? notificationService = null,
        LeaveWorkflowService? workflow = null)
    {
        _db = db;
        _identityResolver = identityResolver;
        _validationService = validationService;
        _submissionLock = submissionLock;
        _timeProvider = timeProvider;
        _diagnosticObserver = diagnosticObserver;
        _retryPolicy = retryPolicy;
        _deadlockClassifier = deadlockClassifier;
        _balanceAccountingService = balanceAccountingService;
        _compOffService = compOffService;
        _notificationService = notificationService;
        _workflow = workflow;
    }

    public async Task<Result<LeaveRequestSubmissionResult>> SubmitAsync(
        LeaveRequestSubmissionInput input,
        CancellationToken cancellationToken = default)
    {
        var identity = await _identityResolver.ResolveCurrentAsync(cancellationToken);
        if (!identity.Succeeded || identity.Value is null)
            return Result<LeaveRequestSubmissionResult>.Failure(identity.Status, identity.Message, identity.Errors);

        if (_retryPolicy is null)
            return await SubmitAttemptAsync(identity.Value, input, cancellationToken);

        try
        {
            return await _retryPolicy.ExecuteAsync(
                attemptCancellationToken => SubmitAttemptAsync(identity.Value!, input, attemptCancellationToken),
                cancellationToken);
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            return Result<LeaveRequestSubmissionResult>.Conflict(
                $"{LeaveRequestSubmissionErrorCodes.ConcurrencyConflict}: The request could not be submitted after the maximum deadlock retry attempts.");
        }
    }

    internal Task<Result<LeaveRequestSubmissionResult>> SubmitReplacementAsync(
        RuntimeEmployeeIdentity actor, Guid employeeId, LeaveRequestSubmissionInput input, CancellationToken ct)
    {
        if (_db.CurrentTransaction is null)
            throw new InvalidOperationException("Replacement submission requires the existing employee transaction.");
        return SubmitAttemptAsync(new(actor.TenantId, actor.UserId, employeeId), input, ct, actor);
    }

    private async Task<Result<LeaveRequestSubmissionResult>> SubmitAttemptAsync(
        RuntimeEmployeeIdentity identity,
        LeaveRequestSubmissionInput input,
        CancellationToken cancellationToken, RuntimeEmployeeIdentity? replacementActor = null)
    {

        var validation = await ValidateAsync(input, identity, replacementActor is not null, cancellationToken);
        if (!validation.Succeeded || validation.Value is null)
            return Convert(validation);

        var employee = await _db.Employees.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == identity.TenantId && x.Id == identity.EmployeeId, cancellationToken);
        if (employee is null || employee.Status != EmployeeStatus.Active)
            return Result<LeaveRequestSubmissionResult>.Forbidden("Leave cannot be submitted for an inactive employee.");
        if (employee.DateOfLeaving is DateOnly leavingDate && validation.Value.RequestDays.Any(x => x.Date > leavingDate))
            return Result<LeaveRequestSubmissionResult>.Forbidden("Leave cannot be submitted beyond the employee's date of leaving.");

        // Allocated entitlement cannot enter the persistence path until balance reservation is implemented.
        // Keep this early gate side-effect free; the same gate is repeated after fresh validation below.
        var initialEntitlementFailure = ValidatePersistableEntitlement(validation.Value);
        if (initialEntitlementFailure is not null)
            return initialEntitlementFailure;

        await using var transaction = replacementActor is null ? await _db.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            if (transaction is not null)
                await _submissionLock.AcquireAsync(identity.TenantId, identity.EmployeeId, cancellationToken);

            var existing = await FindExistingAsync(
                identity.TenantId,
                identity.EmployeeId,
                validation.Value.IdempotencyKey,
                cancellationToken);
            if (existing is not null)
                return await ReplayOrConflictAsync(existing, validation.Value, transaction, cancellationToken);

            // Persistence-sensitive validation is deliberately repeated while the employee scope is held.
            validation = await ValidateAsync(input, identity, replacementActor is not null, cancellationToken);
            if (!validation.Succeeded || validation.Value is null)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Convert(validation);
            }

            var authoritative = validation.Value;
            if (authoritative.EmployeeId != identity.EmployeeId)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Result<LeaveRequestSubmissionResult>.Conflict(
                    $"{LeaveRequestSubmissionErrorCodes.ConcurrencyConflict}: The authenticated Employee context changed during submission.");
            }

            var entitlementFailure = ValidatePersistableEntitlement(authoritative);
            if (entitlementFailure is not null)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return entitlementFailure;
            }

            var overlap = await HasBlockingOverlapAsync(
                identity.TenantId,
                identity.EmployeeId,
                authoritative.RequestDays,
                cancellationToken);
            if (overlap)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Result<LeaveRequestSubmissionResult>.Conflict(
                    $"{LeaveRequestSubmissionErrorCodes.Overlap}: The request overlaps an active Leave request.");
            }

            if (replacementActor is not null && !await _workflow!.IsPeriodOpenAsync(identity.TenantId, identity.EmployeeId,
                    authoritative.LeaveTypeId, authoritative.LeavePeriodId, cancellationToken))
                return Result<LeaveRequestSubmissionResult>.Conflict("The replacement leave period is closed.");

            var submittedAt = _timeProvider.GetUtcNow().UtcDateTime;
            var request = CreateRequest(identity.TenantId, authoritative, submittedAt);
            if (_workflow?.IsEnabled == true)
                await _workflow.CaptureAsync(request, cancellationToken);
            var days = authoritative.RequestDays
                .OrderBy(x => x.Date)
                .Select(x => new LeaveRequestDay
                {
                    Id = Guid.NewGuid(),
                    TenantId = request.TenantId,
                    LeaveRequestId = request.Id,
                    Date = x.Date,
                    RequestedQuantity = x.RequestedQuantity,
                    ChargeableQuantity = x.ChargeableQuantity,
                    DayClassification = x.DayClassification,
                    CalculationReason = x.CalculationReason,
                    IsEmployeeRequested = x.IsEmployeeRequested
                })
                .ToList();
            var submittedEvent = new LeaveRequestEvent
            {
                Id = Guid.NewGuid(),
                TenantId = request.TenantId,
                LeaveRequestId = request.Id,
                EventType = LeaveRequestEventType.Submitted,
                OccurredAtUtc = submittedAt,
                ActorType = LeaveBalanceActorType.User,
                ActorUserId = identity.UserId,
                ActorEmployeeId = replacementActor is null ? identity.EmployeeId : replacementActor.EmployeeId == Guid.Empty ? null : replacementActor.EmployeeId
            };

            _db.LeaveRequests.Add(request);
            _db.LeaveRequestDays.AddRange(days);
            _db.LeaveRequestEvents.Add(submittedEvent);
            var isCompOff = await _db.LeaveTypes.AsNoTracking().Where(x => x.TenantId == identity.TenantId && x.Id == authoritative.LeaveTypeId).Select(x => (bool?)x.IsCompOff).SingleOrDefaultAsync(cancellationToken) == true;
            if (isCompOff)
            {
                if (_compOffService is null)
                {
                    if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                    return Result<LeaveRequestSubmissionResult>.Conflict("Comp-Off accounting is unavailable.");
                }
                var compOffReservation = await _compOffService.ReserveAsync(request.Id, identity.EmployeeId, Math.Max(1, (int)Math.Round(authoritative.ChargeableQuantity * 480m)), cancellationToken);
                if (!compOffReservation.Succeeded)
                {
                    if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                    return Result<LeaveRequestSubmissionResult>.Failure(compOffReservation.Status, compOffReservation.Message, compOffReservation.Errors);
                }
            }
            else if (authoritative.EntitlementMode == EntitlementMode.Allocated)
            {
                if (_balanceAccountingService is null)
                {
                    if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                    return Result<LeaveRequestSubmissionResult>.Invalid(
                        "entitlement",
                        $"{LeaveRequestSubmissionErrorCodes.AllocatedBalanceReservationNotReady}: Allocated leave reservation is not configured.");
                }

                var reservation = await _balanceAccountingService.ReserveAsync(
                    new(
                        identity.TenantId,
                        request.Id,
                        identity.EmployeeId,
                        authoritative.LeaveTypeId,
                        authoritative.LeavePeriodId,
                        authoritative.LeavePolicyVersionId,
                        authoritative.LeavePolicyRuleId,
                        authoritative.ChargeableQuantity,
                        authoritative.StartDate,
                        LeaveBalanceActorType.User,
                        identity.UserId,
                        replacementActor is null ? identity.EmployeeId : replacementActor.EmployeeId == Guid.Empty ? null : replacementActor.EmployeeId,
                        null),
                    cancellationToken);
                if (!reservation.Succeeded)
                {
                    if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                    return Result<LeaveRequestSubmissionResult>.Failure(reservation.Status, reservation.Message, reservation.Errors);
                }
            }

            await _db.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            if (transaction is not null && _notificationService is not null)
                await _notificationService.NotifyAsync(request.Id, LeaveRequestEventType.Submitted, cancellationToken);

            return Result<LeaveRequestSubmissionResult>.Success(ToResult(request, days, false));
        }
        catch (DbUpdateConcurrencyException exception)
        {
            _diagnosticObserver?.Invoke(exception);
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            if (IsDeadlock(exception))
            {
                _db.ClearChangeTracker();
                throw;
            }
            return Result<LeaveRequestSubmissionResult>.Conflict(
                $"{LeaveRequestSubmissionErrorCodes.ConcurrencyConflict}: The request could not be submitted because it conflicted with another change.");
        }
        catch (DbUpdateException exception) when (IsIdempotencyViolation(exception))
        {
            _diagnosticObserver?.Invoke(exception);
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            if (IsDeadlock(exception))
            {
                _db.ClearChangeTracker();
                throw;
            }
            var winner = await FindExistingAsync(
                identity.TenantId,
                identity.EmployeeId,
                validation.Value!.IdempotencyKey,
                cancellationToken);
            if (winner is null)
                return Result<LeaveRequestSubmissionResult>.Conflict(
                    $"{LeaveRequestSubmissionErrorCodes.ConcurrencyConflict}: The idempotency race could not be resolved.");
            return await ReplayOrConflictAsync(winner, validation.Value, null, cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            _diagnosticObserver?.Invoke(exception);
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            if (IsDeadlock(exception))
            {
                _db.ClearChangeTracker();
                throw;
            }
            return Result<LeaveRequestSubmissionResult>.Conflict(
                $"{LeaveRequestSubmissionErrorCodes.ConcurrencyConflict}: The request could not be submitted because of a persistence conflict.");
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            try
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            }
            finally
            {
                _db.ClearChangeTracker();
            }

            throw;
        }
    }

    private bool IsDeadlock(Exception exception) => _deadlockClassifier?.IsDeadlock(exception) == true;

    private Task<Result<LeaveRequestValidationResult>> ValidateAsync(
        LeaveRequestSubmissionInput input, RuntimeEmployeeIdentity identity, bool isReplacement, CancellationToken ct)
    {
        var validation = new LeaveRequestValidationInput(input.LeaveTypeId, input.StartDate, input.EndDate, input.IdempotencyKey);
        if (isReplacement)
            return ((LeaveRequestValidationService)_validationService).ValidateForEmployeeAsync(validation, identity, ct);
        return _validationService.ValidateAsync(validation, ct);
    }

    private static Result<LeaveRequestSubmissionResult> Convert(Result<LeaveRequestValidationResult> result) =>
        Result<LeaveRequestSubmissionResult>.Failure(result.Status, result.Message, result.Errors);

    private static Result<LeaveRequestSubmissionResult>? ValidatePersistableEntitlement(LeaveRequestValidationResult result)
    {
        if (result.EntitlementMode == EntitlementMode.Allocated)
            return null;
        if (result.BalanceReservationRequired)
            return Result<LeaveRequestSubmissionResult>.Invalid(
                "entitlement",
                $"{LeaveRequestSubmissionErrorCodes.AllocatedBalanceReservationNotReady}: Allocated leave cannot be submitted until balance reservation is implemented.");
        if (result.EntitlementMode is not (EntitlementMode.Unlimited or EntitlementMode.NoBalanceRequired))
            return Result<LeaveRequestSubmissionResult>.Invalid(
                "entitlement",
                "UnsupportedConfiguration: The resolved entitlement mode cannot be persisted by this submission foundation.");
        return null;
    }

    private async Task<LeaveRequest?> FindExistingAsync(
        Guid tenantId,
        Guid employeeId,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        await _db.LeaveRequests.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.EmployeeId == employeeId && x.IdempotencyKey == idempotencyKey, cancellationToken);

    private async Task<Result<LeaveRequestSubmissionResult>> ReplayOrConflictAsync(
        LeaveRequest existing,
        LeaveRequestValidationResult validation,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.PayloadFingerprint, validation.PayloadFingerprint, StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Result<LeaveRequestSubmissionResult>.Conflict(
                $"{LeaveRequestSubmissionErrorCodes.IdempotencyConflict}: The idempotency key was already used for a different request.");
        }

        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        var days = await _db.LeaveRequestDays.AsNoTracking()
            .Where(x => x.TenantId == existing.TenantId && x.LeaveRequestId == existing.Id)
            .OrderBy(x => x.Date)
            .ToListAsync(cancellationToken);
        return Result<LeaveRequestSubmissionResult>.Success(ToResult(existing, days, true));
    }

    private async Task<bool> HasBlockingOverlapAsync(
        Guid tenantId,
        Guid employeeId,
        IReadOnlyList<LeaveRequestDayValidationResult> requestedDays,
        CancellationToken cancellationToken)
    {
        var dates = requestedDays.Select(x => x.Date).ToArray();
        return await _db.LeaveRequestDays.AsNoTracking().AnyAsync(x =>
            x.TenantId == tenantId &&
            dates.Contains(x.Date) &&
            x.LeaveRequest!.TenantId == tenantId &&
            x.LeaveRequest.EmployeeId == employeeId &&
            (x.LeaveRequest.Status == LeaveRequestStatus.PendingApproval ||
             x.LeaveRequest.Status == LeaveRequestStatus.Approved), cancellationToken);
    }

    private static LeaveRequest CreateRequest(Guid tenantId, LeaveRequestValidationResult result, DateTime submittedAt) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        EmployeeId = result.EmployeeId,
        LeaveTypeId = result.LeaveTypeId,
        LeavePeriodId = result.LeavePeriodId,
        LeavePolicyVersionId = result.LeavePolicyVersionId,
        LeavePolicyRuleId = result.LeavePolicyRuleId,
        EmployeeEmploymentHistoryId = result.EmployeeEmploymentHistoryId,
        PolicyGenderSnapshot = result.PolicyGenderSnapshot,
        StartDate = result.StartDate,
        EndDate = result.EndDate,
        RequestedQuantity = result.RequestedQuantity,
        ChargeableQuantity = result.ChargeableQuantity,
        Status = LeaveRequestStatus.PendingApproval,
        SubmittedAtUtc = submittedAt,
        IdempotencyKey = result.IdempotencyKey,
        PayloadFingerprint = result.PayloadFingerprint
    };

    private static LeaveRequestSubmissionResult ToResult(LeaveRequest request, IReadOnlyList<LeaveRequestDay> days, bool replay) => new(
        request.Id,
        request.Status,
        request.EmployeeId,
        request.EmployeeEmploymentHistoryId,
        request.LeaveTypeId,
        request.LeavePeriodId,
        request.LeavePolicyVersionId,
        request.LeavePolicyRuleId,
        request.StartDate,
        request.EndDate,
        request.RequestedQuantity,
        request.ChargeableQuantity,
        request.SubmittedAtUtc!.Value,
        days.Select(x => new LeaveRequestSubmissionDay(
            x.Date, x.RequestedQuantity, x.ChargeableQuantity, x.DayClassification, x.CalculationReason, x.IsEmployeeRequested)).ToArray(),
        replay);

    private static bool IsIdempotencyViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(IdempotencyIndexName, StringComparison.OrdinalIgnoreCase))
                return true;
            var number = current.GetType().GetProperty("Number")?.GetValue(current) as int?;
            if (number is (2601 or 2627) && current.Message.Contains("LeaveRequests", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
