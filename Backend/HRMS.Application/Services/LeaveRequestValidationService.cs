using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HRMS.Application.Services;

public static class LeaveRequestValidationErrorCodes
{
    public const string UnsupportedConfiguration = "UnsupportedConfiguration";
    public const string MinimumRequestQuantityNotMet = "MinimumRequestQuantityNotMet";
    public const string MaximumRequestQuantityExceeded = "MaximumRequestQuantityExceeded";
    public const string MaximumConsecutiveLeaveExceeded = "MaximumConsecutiveLeaveExceeded";
    public const string RequestCountLimitExceeded = "RequestCountLimitExceeded";
    public const string RequestQuantityLimitExceeded = "RequestQuantityLimitExceeded";
    public const string AdvanceNoticeNotMet = "AdvanceNoticeNotMet";
    public const string BackdatedRequestNotAllowed = "BackdatedRequestNotAllowed";
    public const string BackdateLimitExceeded = "BackdateLimitExceeded";
    public const string MinimumServiceNotMet = "MinimumServiceNotMet";
    public const string ProbationNotAllowed = "ProbationNotAllowed";
    public const string ConfirmationNotMet = "ConfirmationNotMet";
    public const string NoticePeriodNotAllowed = "NoticePeriodNotAllowed";
    public const string InactiveEmployment = "InactiveEmployment";
}

/// <summary>
/// Side-effect-free orchestration for the deliberately restricted Leave request MVP.
/// This service reads identity and policy context, but never creates request, event, balance,
/// or ledger rows.
/// </summary>
public sealed class LeaveRequestValidationService : ILeaveRequestValidationService
{
    private const int MaxIdempotencyKeyLength = 200;
    private readonly IHrmsDbContext _db;
    private readonly IEmployeeIdentityResolver _identityResolver;
    private readonly IEffectiveEmploymentResolver _employmentResolver;
    private readonly ILeavePeriodResolver _periodResolver;
    private readonly ILeavePolicyResolver _policyResolver;
    private readonly IWorkingDayCalendarResolver? _workingDayCalendarResolver;
    private readonly TimeProvider _timeProvider;
    private readonly IHostEnvironment? _environment;
    private readonly ILogger<LeaveRequestValidationService>? _logger;

    public LeaveRequestValidationService(
        IHrmsDbContext db,
        IEmployeeIdentityResolver identityResolver,
        IEffectiveEmploymentResolver employmentResolver,
        ILeavePeriodResolver periodResolver,
        ILeavePolicyResolver policyResolver,
        IWorkingDayCalendarResolver? workingDayCalendarResolver = null,
        TimeProvider? timeProvider = null,
        IHostEnvironment? environment = null,
        ILogger<LeaveRequestValidationService>? logger = null)
    {
        _db = db;
        _identityResolver = identityResolver;
        _employmentResolver = employmentResolver;
        _periodResolver = periodResolver;
        _policyResolver = policyResolver;
        _workingDayCalendarResolver = workingDayCalendarResolver;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environment = environment;
        _logger = logger;
    }

    public async Task<Result<LeaveRequestValidationResult>> ValidateAsync(
        LeaveRequestValidationInput input,
        CancellationToken cancellationToken = default)
    {
        var shape = ValidateShape(input);
        if (shape is not null)
            return Result<LeaveRequestValidationResult>.Invalid(shape.Value.Field, shape.Value.Message);
        var identity = await _identityResolver.ResolveCurrentAsync(cancellationToken);
        if (!identity.Succeeded || identity.Value is null)
            return Result<LeaveRequestValidationResult>.Failure(identity.Status, identity.Message, identity.Errors);
        return await ValidateForEmployeeAsync(input, identity.Value, cancellationToken);
    }

    internal async Task<Result<LeaveRequestValidationResult>> ValidateForEmployeeAsync(
        LeaveRequestValidationInput input, RuntimeEmployeeIdentity subject, CancellationToken cancellationToken)
    {
        var shape = ValidateShape(input);
        if (shape is not null)
            return Result<LeaveRequestValidationResult>.Invalid(shape.Value.Field, shape.Value.Message);

        var employee = await _db.Employees.AsNoTracking()
            .Include(x => x.Employment)
            .SingleOrDefaultAsync(x => x.TenantId == subject.TenantId && x.Id == subject.EmployeeId, cancellationToken);
        if (employee is null)
            return Result<LeaveRequestValidationResult>.NotFound("The authenticated Employee was not found in the tenant.");
        if (employee.Status != EmployeeStatus.Active)
            return Result<LeaveRequestValidationResult>.Forbidden("The authenticated Employee is not active.");

        var leaveType = await _db.LeaveTypes.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == subject.TenantId && x.Id == input.LeaveTypeId, cancellationToken);
        if (leaveType is null)
            return Result<LeaveRequestValidationResult>.NotFound("The requested LeaveType was not found.");
        if (!leaveType.IsActive)
            return Result<LeaveRequestValidationResult>.Invalid("leaveTypeId", "The requested LeaveType is inactive.");
        if (leaveType.DefaultUnit != LeaveUnit.Day)
            return LeaveRequestValidationFailures.Unsupported("Hourly or non-day LeaveTypes are not supported by the current request runtime.");

        var startContext = await ResolveContextAsync(subject, input.LeaveTypeId, input.StartDate, cancellationToken);
        if (!startContext.Succeeded)
            return Result<LeaveRequestValidationResult>.Failure(startContext.Status, startContext.Message, startContext.Errors);

        var rule = await _db.LeavePolicyRules.AsNoTracking()
            .Include(x => x.EligibilityRule)
            .Include(x => x.EntitlementRule)
            .Include(x => x.RequestRule)
            .Include(x => x.CalendarRule)
            .Include(x => x.AttachmentRule)
            .SingleOrDefaultAsync(x => x.TenantId == subject.TenantId &&
                x.Id == startContext.Value!.PolicyRuleId &&
                x.LeavePolicyVersionId == startContext.Value.PolicyVersionId &&
                x.LeaveTypeId == input.LeaveTypeId && x.IsActive, cancellationToken);
        if (rule is null)
            return Result<LeaveRequestValidationResult>.NotFound("The resolved Leave Policy rule was not found.");

        if (_environment?.EnvironmentName == Environments.Development && _logger is not null)
        {
            var version = await _db.LeavePolicyVersions.AsNoTracking()
                .Include(x => x.LeavePolicy)
                .SingleOrDefaultAsync(x => x.TenantId == subject.TenantId && x.Id == startContext.Value!.PolicyVersionId, cancellationToken);
            _logger.LogInformation(
                "Resolved Leave policy: TenantId={TenantId}, EmployeeId={EmployeeId}, LeaveType={LeaveTypeCode} ({LeaveTypeId}), StartDate={StartDate}, PolicyId={PolicyId}, PolicyVersionId={PolicyVersionId}, VersionNumber={VersionNumber}, PolicyName={PolicyName}, PolicyStatus={PolicyStatus}, EffectiveFrom={EffectiveFrom}, EffectiveTo={EffectiveTo}, RuleId={RuleId}, PartialDayMode={PartialDayMode}",
                subject.TenantId,
                subject.EmployeeId,
                leaveType.Code,
                input.LeaveTypeId,
                input.StartDate,
                version?.LeavePolicyId,
                version?.Id,
                version?.VersionNumber,
                version?.LeavePolicy?.Name,
                version?.Status,
                version?.EffectiveFrom,
                version?.EffectiveTo,
                rule.Id,
                rule.RequestRule?.PartialDayMode);
        }

        var employmentFailure = ValidateEmploymentContext(startContext.Value!, input.StartDate);
        if (employmentFailure is not null)
            return employmentFailure;

        var supportedPolicy = ValidateSupportedPolicy(rule);
        if (supportedPolicy is not null)
            return LeaveRequestValidationFailures.Unsupported(supportedPolicy);
        var context = startContext.Value!;

        var eligibilityFailure = ValidateEligibility(rule.EligibilityRule, employee, context, input.StartDate);
        if (eligibilityFailure is not null)
            return eligibilityFailure;

        var requestTimingFailure = ValidateRequestTiming(rule.RequestRule, input.StartDate);
        if (requestTimingFailure is not null)
            return requestTimingFailure;

        var clubbingExists = await _db.LeavePolicyClubbingRules.AsNoTracking().AnyAsync(x =>
            x.TenantId == subject.TenantId &&
            x.LeavePolicyVersionId == context.PolicyVersionId &&
            x.Relation == ClubbingRelation.NotAllowed &&
            (x.LowerLeavePolicyRuleId == rule.Id || x.HigherLeavePolicyRuleId == rule.Id), cancellationToken);
        if (clubbingExists)
            return LeaveRequestValidationFailures.Unsupported("A configured Clubbing rule requires adjacency evaluation, which is not supported by the MVP.");

        var span = await ValidateSingleContextAsync(subject, input.LeaveTypeId, input.StartDate, input.EndDate, context, cancellationToken);
        if (!span.Succeeded)
            return span.Error!;

        var calendar = _workingDayCalendarResolver is null
            ? Result<WorkingDayCalculationResult>.Success(new(input.StartDate, input.EndDate, BuildBaselineCalendarDetails(input.StartDate, input.EndDate)))
            : await _workingDayCalendarResolver.CalculateAsync(subject.EmployeeId, input.StartDate, input.EndDate, cancellationToken);
        if (!calendar.Succeeded || calendar.Value is null)
            return Result<LeaveRequestValidationResult>.Failure(calendar.Status, calendar.Message, calendar.Errors);

        var days = BuildDayResults(calendar.Value, rule.CalendarRule);
        var quantity = days.Sum(x => x.ChargeableQuantity);
        if (quantity == 0)
            return Result<LeaveRequestValidationResult>.Invalid("dateRange", "The selected date range contains no working days.");
        var requestRule = rule.RequestRule;
        if (requestRule?.MinimumRequestQuantity is decimal min && quantity < min)
            return LimitFailure(LeaveRequestValidationErrorCodes.MinimumRequestQuantityNotMet, "The request is below the configured minimum quantity.");
        if (requestRule?.MaximumRequestQuantity is decimal max && quantity > max)
            return LimitFailure(LeaveRequestValidationErrorCodes.MaximumRequestQuantityExceeded, "The request exceeds the configured maximum quantity.");
        if (requestRule?.MaximumConsecutiveQuantity is decimal consecutive && MaximumConsecutiveQuantity(days) > consecutive)
            return LimitFailure(LeaveRequestValidationErrorCodes.MaximumConsecutiveLeaveExceeded, "The request exceeds the configured maximum consecutive quantity.");

        var limitFailure = await ValidatePeriodLimitsAsync(
            subject.TenantId,
            subject.EmployeeId,
            input.LeaveTypeId,
            context.LeavePeriodId,
            input.IdempotencyKey.Trim(),
            days,
            quantity,
            requestRule,
            cancellationToken);
        if (limitFailure is not null)
            return limitFailure;

        var entitlementRule = rule.EntitlementRule!;
        var entitlement = entitlementRule.EntitlementMode;
        return Result<LeaveRequestValidationResult>.Success(new(
            subject.EmployeeId,
            input.LeaveTypeId,
            context.EmploymentHistoryId,
            context.LeavePeriodId,
            context.PolicyVersionId,
            context.PolicyRuleId,
            context.Gender,
            input.StartDate,
            input.EndDate,
            quantity,
            quantity,
            days,
            entitlement,
            entitlement == EntitlementMode.Allocated,
            false,
            input.IdempotencyKey.Trim(),
            LeaveRequestValidationFingerprint.Create(subject.EmployeeId, input, days),
            context.PolicyPriority,
            context.PolicySpecificity));
    }

    private async Task<Result<ValidationContext>> ResolveContextAsync(
        RuntimeEmployeeIdentity subject,
        Guid leaveTypeId,
        DateOnly date,
        CancellationToken ct)
    {
        var employment = await _employmentResolver.ResolveAsync(subject.TenantId, subject.EmployeeId, date, ct);
        if (employment.Status != EffectiveEmploymentResolutionStatus.Resolved || employment.Employment is null)
        {
            var status = employment.Status switch
            {
                EffectiveEmploymentResolutionStatus.ConfigurationAmbiguity => ResultStatus.Conflict,
                EffectiveEmploymentResolutionStatus.InvalidTenant => ResultStatus.Unauthorized,
                _ => ResultStatus.NotFound
            };
            return Result<ValidationContext>.Failure(status, employment.Message);
        }

        var period = await _periodResolver.ResolveAsync(subject.TenantId, date, ct);
        if (period.Status != LeavePeriodResolutionStatus.Resolved || period.Period is null)
        {
            var status = period.Status switch
            {
                LeavePeriodResolutionStatus.ConfigurationAmbiguity => ResultStatus.Conflict,
                LeavePeriodResolutionStatus.InvalidTenant => ResultStatus.Unauthorized,
                _ => ResultStatus.NotFound
            };
            return Result<ValidationContext>.Failure(status, period.Message);
        }

        var policy = await _policyResolver.ResolveAsync(subject.TenantId, subject.EmployeeId, leaveTypeId, date, ct);
        if (policy.Status != LeavePolicyResolutionStatus.Resolved ||
            policy.LeavePolicyVersionId is not Guid versionId || policy.LeavePolicyRuleId is not Guid ruleId)
        {
            var status = policy.Status switch
            {
                LeavePolicyResolutionStatus.ConfigurationAmbiguity or LeavePolicyResolutionStatus.EffectiveEmploymentAmbiguous => ResultStatus.Conflict,
                LeavePolicyResolutionStatus.InvalidTenant => ResultStatus.Unauthorized,
                _ => ResultStatus.NotFound
            };
            return Result<ValidationContext>.Failure(status, policy.Message);
        }

        return Result<ValidationContext>.Success(new(
            employment.Employment.HistoryId,
            period.Period.Id,
            versionId,
            ruleId,
            employment.Employment.Gender,
            employment.Employment.DateOfJoining,
            employment.Employment.DateOfLeaving,
            employment.Employment.EmploymentStatus,
            employment.Employment.NoticeStartDate,
            employment.Employment.NoticeEndDate,
            employment.Employment.NoticeStatus,
            policy.Priority ?? 0,
            policy.Specificity ?? 0));
    }

    private static Result<LeaveRequestValidationResult>? ValidateEmploymentContext(ValidationContext context, DateOnly requestStart)
    {
        if (context.EmploymentStatus != EmployeeStatus.Active ||
            requestStart < context.DateOfJoining ||
            (context.DateOfLeaving is DateOnly leaving && requestStart > leaving))
            return Result<LeaveRequestValidationResult>.Forbidden(
                $"{LeaveRequestValidationErrorCodes.InactiveEmployment}: The employee is not actively employed on the requested date.");
        return null;
    }

    private static Result<LeaveRequestValidationResult>? ValidateEligibility(
        LeavePolicyEligibilityRule? rule,
        Employee employee,
        ValidationContext context,
        DateOnly requestStart)
    {
        if (rule is null)
            return null;
        if (rule.EligibilityMode == EligibilityMode.MinimumService)
        {
            if (rule.MinimumServiceValue is not int value || rule.MinimumServiceUnit is null)
                return LeaveRequestValidationFailures.Unsupported("Eligibility rule 'MinimumService' is incomplete.");
            var eligibleFrom = rule.MinimumServiceUnit == EligibilityServiceUnit.Months
                ? context.DateOfJoining.AddMonths(value)
                : context.DateOfJoining.AddDays(value);
            if (requestStart < eligibleFrom)
                return Result<LeaveRequestValidationResult>.Invalid(
                    "eligibility",
                    $"{LeaveRequestValidationErrorCodes.MinimumServiceNotMet}: The employee has not completed the minimum service period.");
        }

        var employment = employee.Employment;
        var jobStatus = employee.JobStatus ?? employment?.JobStatus;
        if (rule.ProbationMode == ProbationMode.NotAllowed)
        {
            if (string.Equals(jobStatus, "Probation", StringComparison.OrdinalIgnoreCase))
                return Result<LeaveRequestValidationResult>.Invalid(
                    "eligibility",
                    $"{LeaveRequestValidationErrorCodes.ProbationNotAllowed}: Leave is not available while the employee is on probation.");
            if (string.IsNullOrWhiteSpace(jobStatus) && employment?.ConfirmationDate is null)
                return LeaveRequestValidationFailures.Unsupported(
                    "Eligibility rule 'ProbationMode.NotAllowed' requires an authoritative JobStatus or ConfirmationDate.");
        }

        if (rule.ProbationMode == ProbationMode.AfterConfirmation)
        {
            if (employment?.ConfirmationDate is not DateOnly confirmationDate)
                return LeaveRequestValidationFailures.Unsupported(
                    "Eligibility rule 'ProbationMode.AfterConfirmation' requires an authoritative ConfirmationDate.");
            if (requestStart < confirmationDate)
                return Result<LeaveRequestValidationResult>.Invalid(
                    "eligibility",
                    $"{LeaveRequestValidationErrorCodes.ConfirmationNotMet}: The employee has not reached the configured confirmation date.");
        }

        if (rule.NoticePeriodMode is NoticePeriodMode.NotAllowed or NoticePeriodMode.AllowedWithApproval)
        {
            if (!Enum.IsDefined(context.NoticeStatus))
                return LeaveRequestValidationFailures.Unsupported(
                    $"Eligibility rule 'NoticeStatus' has unsupported value '{context.NoticeStatus}'.");

            if (context.NoticeStatus == NoticePeriodStatus.Active)
            {
                if (context.NoticeStartDate is not DateOnly noticeStart)
                    return LeaveRequestValidationFailures.Unsupported(
                        "Eligibility rule 'NoticeStatus.Active' requires an authoritative NoticeStartDate.");

                var inNoticePeriod = requestStart >= noticeStart &&
                    (context.NoticeEndDate is null || requestStart <= context.NoticeEndDate.Value);
                if (inNoticePeriod && rule.NoticePeriodMode == NoticePeriodMode.NotAllowed)
                    return Result<LeaveRequestValidationResult>.Invalid(
                        "eligibility",
                        $"{LeaveRequestValidationErrorCodes.NoticePeriodNotAllowed}: Leave is not available during the employee's notice period.");
            }
        }

        return null;
    }

    private Result<LeaveRequestValidationResult>? ValidateRequestTiming(
        LeavePolicyRequestRule? rule,
        DateOnly requestStart)
    {
        if (rule is null)
            return null;
        var businessDate = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (requestStart < businessDate)
        {
            if (rule.BackdatedRequestMode == BackdatedRequestMode.NotAllowed)
                return Result<LeaveRequestValidationResult>.Invalid(
                    "startDate",
                    $"{LeaveRequestValidationErrorCodes.BackdatedRequestNotAllowed}: Backdated Leave requests are not allowed by policy.");
            if (rule.BackdatedRequestMode == BackdatedRequestMode.AllowedUpToDays)
            {
                if (rule.MaximumBackdatedDays is not int maximumBackdatedDays)
                    return LeaveRequestValidationFailures.Unsupported("A bounded backdating rule has no configured limit.");
                if (businessDate.DayNumber - requestStart.DayNumber > maximumBackdatedDays)
                    return Result<LeaveRequestValidationResult>.Invalid(
                        "startDate",
                        $"{LeaveRequestValidationErrorCodes.BackdateLimitExceeded}: The request exceeds the configured backdate limit.");
            }
            return null;
        }

        if (rule.MinimumAdvanceNoticeDays > 0 &&
            requestStart.DayNumber - businessDate.DayNumber < rule.MinimumAdvanceNoticeDays)
            return Result<LeaveRequestValidationResult>.Invalid(
                "startDate",
                $"{LeaveRequestValidationErrorCodes.AdvanceNoticeNotMet}: The request does not meet the configured advance notice requirement.");
        return null;
    }

    private async Task<ContextCheck> ValidateSingleContextAsync(
        RuntimeEmployeeIdentity subject,
        Guid leaveTypeId,
        DateOnly start,
        DateOnly end,
        ValidationContext expected,
        CancellationToken ct)
    {
        for (var date = start; ; date = date.AddDays(1))
        {
            if (date != start)
            {
                var current = await ResolveContextAsync(subject, leaveTypeId, date, ct);
                if (!current.Succeeded)
                    return new(Result<LeaveRequestValidationResult>.Failure(current.Status, current.Message, current.Errors));
                var actual = current.Value!;
                if (actual.EmploymentHistoryId != expected.EmploymentHistoryId ||
                    actual.LeavePeriodId != expected.LeavePeriodId ||
                    actual.PolicyVersionId != expected.PolicyVersionId ||
                    actual.PolicyRuleId != expected.PolicyRuleId)
                    return new(Result<LeaveRequestValidationResult>.Invalid("dateRange", "The request crosses an employment, LeavePeriod, or Policy context boundary."));
            }
            if (date == end)
                break;
        }
        return new(null);
    }

    private static (string Field, string Message)? ValidateShape(LeaveRequestValidationInput input)
    {
        if (input.LeaveTypeId == Guid.Empty) return ("leaveTypeId", "LeaveTypeId is required.");
        if (input.StartDate > input.EndDate) return ("dateRange", "StartDate must be on or before EndDate.");
        if (string.IsNullOrWhiteSpace(input.IdempotencyKey) || input.IdempotencyKey.Trim().Length > MaxIdempotencyKeyLength)
            return ("idempotencyKey", "IdempotencyKey is required and must be 200 characters or fewer.");
        return null;
    }

    private static string? ValidateSupportedPolicy(LeavePolicyRule rule)
    {
        var eligibility = rule.EligibilityRule;
        if (eligibility is not null)
        {
            if (eligibility.EligibilityMode is not (EligibilityMode.Immediate or EligibilityMode.MinimumService))
                return $"Eligibility rule 'EligibilityMode' has unsupported value '{eligibility.EligibilityMode}'.";
            if (!Enum.IsDefined(eligibility.ProbationMode))
                return $"Eligibility rule 'ProbationMode' has unsupported value '{eligibility.ProbationMode}'.";
            if (!Enum.IsDefined(eligibility.NoticePeriodMode))
                return $"Eligibility rule 'NoticePeriodMode' has unsupported value '{eligibility.NoticePeriodMode}'.";
        }

        var request = rule.RequestRule;
        if (request is not null && !Enum.IsDefined(request.BackdatedRequestMode))
            return "The resolved Request Rule contains an invalid backdating mode.";
        if (request is not null && request.PartialDayMode != PartialDayMode.FullDayOnly)
            return "The resolved Request Rule requires half-day or partial-day runtime support.";

        var calendar = rule.CalendarRule;
        if (calendar is not null && (calendar.SandwichMode != SandwichMode.Disabled ||
            calendar.ApplyToPrefix || calendar.ApplyToSuffix || calendar.ApplyToBetween))
            return "The resolved Calendar configuration requires an unavailable calendar or Sandwich source.";

        if (rule.AttachmentRule is { AttachmentRequirement: not AttachmentRequirement.None })
            return "The resolved Attachment configuration requires attachment runtime support.";
        if (rule.EntitlementRule is null)
            return "The resolved Policy has no Entitlement configuration.";
        if (!Enum.IsDefined(rule.EntitlementRule.EntitlementMode))
            return "The resolved Policy has an unsupported Entitlement mode.";
        return null;
    }

    private static IReadOnlyList<WorkingDayDetail> BuildBaselineCalendarDetails(DateOnly start, DateOnly end)
    {
        var days = new List<WorkingDayDetail>();
        for (var date = start; ; date = date.AddDays(1))
        {
            days.Add(new(date, true, null, null));
            if (date == end) break;
        }
        return days;
    }

    private static IReadOnlyList<LeaveRequestDayValidationResult> BuildDayResults(
        WorkingDayCalculationResult calendar,
        LeavePolicyCalendarRule? policyCalendar)
    {
        var excludeHoliday = policyCalendar?.HolidayTreatment != HolidayTreatment.Include;
        var excludeWeeklyOff = policyCalendar?.WeekOffTreatment != WeekOffTreatment.Include;
        return calendar.Days.Select(day =>
        {
            var excluded = day.ExclusionReason == WorkingDayExclusionReason.Holiday ? excludeHoliday :
                day.ExclusionReason == WorkingDayExclusionReason.WeeklyOff && excludeWeeklyOff;
            var classification = day.ExclusionReason?.ToString() ?? "WorkingDay";
            var reason = day.ExclusionReason is null ? "Working day" :
                excluded ? day.ExclusionReason == WorkingDayExclusionReason.Holiday ? $"Holiday: {day.HolidayName}" : "Weekly off" :
                "Included by Leave policy";
            return new LeaveRequestDayValidationResult(day.Date, 1.000m, excluded ? 0m : 1.000m, classification, reason, true);
        }).ToList();
    }

    private async Task<Result<LeaveRequestValidationResult>?> ValidatePeriodLimitsAsync(
        Guid tenantId,
        Guid employeeId,
        Guid leaveTypeId,
        Guid leavePeriodId,
        string idempotencyKey,
        IReadOnlyList<LeaveRequestDayValidationResult> candidateDays,
        decimal candidateQuantity,
        LeavePolicyRequestRule? requestRule,
        CancellationToken ct)
    {
        if (requestRule is null ||
            (requestRule.MaximumRequestsPerPeriod is null && requestRule.MaximumQuantityPerPeriod is null))
            return null;

        if (requestRule.RequestLimitPeriod is null)
            return LeaveRequestValidationFailures.Unsupported("A request count or quantity limit has no configured period.");

        if (requestRule.RequestLimitPeriod == RequestLimitPeriod.LeavePeriod)
        {
            var history = await _db.LeaveRequests.AsNoTracking()
                .Where(x => x.TenantId == tenantId &&
                    x.EmployeeId == employeeId &&
                    x.LeaveTypeId == leaveTypeId &&
                    x.LeavePeriodId == leavePeriodId &&
                    x.IdempotencyKey != idempotencyKey &&
                    (x.Status == LeaveRequestStatus.PendingApproval || x.Status == LeaveRequestStatus.Approved))
                .Select(x => x.ChargeableQuantity)
                .ToListAsync(ct);

            return CheckPeriodTotals(
                history.Count + 1,
                history.Sum() + candidateQuantity,
                requestRule);
        }

        var candidateMonths = candidateDays
            .Select(x => (x.Date.Year, x.Date.Month))
            .Distinct()
            .ToArray();
        var historyDays = await _db.LeaveRequestDays.AsNoTracking()
            .Where(x => x.TenantId == tenantId &&
                x.LeaveRequest!.TenantId == tenantId &&
                x.LeaveRequest.EmployeeId == employeeId &&
                x.LeaveRequest.LeaveTypeId == leaveTypeId &&
                x.LeaveRequest.IdempotencyKey != idempotencyKey &&
                (x.LeaveRequest.Status == LeaveRequestStatus.PendingApproval ||
                 x.LeaveRequest.Status == LeaveRequestStatus.Approved))
            .Select(x => new { x.LeaveRequestId, x.Date, x.ChargeableQuantity })
            .ToListAsync(ct);

        foreach (var month in candidateMonths)
        {
            var historical = historyDays
                .Where(x => x.Date.Year == month.Year && x.Date.Month == month.Month)
                .ToList();
            var candidateMonthQuantity = candidateDays
                .Where(x => x.Date.Year == month.Year && x.Date.Month == month.Month)
                .Sum(x => x.ChargeableQuantity);
            var failure = CheckPeriodTotals(
                historical.Select(x => x.LeaveRequestId).Distinct().Count() + 1,
                historical.Sum(x => x.ChargeableQuantity) + candidateMonthQuantity,
                requestRule);
            if (failure is not null)
                return failure;
        }

        return null;
    }

    private static Result<LeaveRequestValidationResult>? CheckPeriodTotals(
        int requestCount,
        decimal quantity,
        LeavePolicyRequestRule requestRule)
    {
        if (requestRule.MaximumRequestsPerPeriod is int maxRequests && requestCount > maxRequests)
            return LimitFailure(LeaveRequestValidationErrorCodes.RequestCountLimitExceeded, "The request count limit for the configured period has been exceeded.");
        if (requestRule.MaximumQuantityPerPeriod is decimal maxQuantity && quantity > maxQuantity)
            return LimitFailure(LeaveRequestValidationErrorCodes.RequestQuantityLimitExceeded, "The request quantity limit for the configured period has been exceeded.");
        return null;
    }

    private static decimal MaximumConsecutiveQuantity(IReadOnlyList<LeaveRequestDayValidationResult> days)
    {
        var maximum = 0m;
        var running = 0m;
        DateOnly? previous = null;
        foreach (var day in days.OrderBy(x => x.Date))
        {
            running = previous is DateOnly prior && day.Date == prior.AddDays(1)
                ? running + day.ChargeableQuantity
                : day.ChargeableQuantity;
            maximum = Math.Max(maximum, running);
            previous = day.Date;
        }
        return maximum;
    }

    private static Result<LeaveRequestValidationResult> LimitFailure(string code, string message) =>
        Result<LeaveRequestValidationResult>.Invalid("quantity", $"{code}: {message}");

    private sealed record ValidationContext(
        Guid EmploymentHistoryId,
        Guid LeavePeriodId,
        Guid PolicyVersionId,
        Guid PolicyRuleId,
        Gender Gender,
        DateOnly DateOfJoining,
        DateOnly? DateOfLeaving,
        EmployeeStatus EmploymentStatus,
        DateOnly? NoticeStartDate,
        DateOnly? NoticeEndDate,
        NoticePeriodStatus NoticeStatus,
        int PolicyPriority,
        int PolicySpecificity);

    private sealed record ContextCheck(Result<LeaveRequestValidationResult>? Error)
    {
        public bool Succeeded => Error is null;
    }

}

public static class LeaveRequestValidationFingerprint
{
    public static string Create(Guid employeeId, LeaveRequestValidationInput input, IReadOnlyList<LeaveRequestDayValidationResult> days)
    {
        var canonical = string.Join('|',
            "leave-request-v1",
            $"employee:{employeeId:D}",
            $"leaveType:{input.LeaveTypeId:D}",
            $"start:{input.StartDate:yyyy-MM-dd}",
            $"end:{input.EndDate:yyyy-MM-dd}",
            $"days:{string.Join(',', days.Select(x => x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}

internal static class LeaveRequestValidationFailures
{
    public static Result<LeaveRequestValidationResult> Unsupported(string detail) =>
        Result<LeaveRequestValidationResult>.Invalid(
            "configuration",
            $"{LeaveRequestValidationErrorCodes.UnsupportedConfiguration}: {detail}");
}
