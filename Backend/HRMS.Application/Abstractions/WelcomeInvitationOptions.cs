namespace HRMS.Application.Abstractions;

public sealed class WelcomeInvitationOptions
{
    public const string SectionName = "WelcomeInvitations";
    public bool Enabled { get; init; } = true;
    public string? TargetTenantCode { get; init; }
    public Guid? TargetAttemptId { get; init; }
    public DateTimeOffset? RequestedFromUtc { get; init; }
    public int WorkerIntervalSeconds { get; init; } = 10;
    public int BatchSize { get; init; } = 50;
    public int MaxConcurrency { get; init; } = 4;
    public int MaxAttempts { get; init; } = 3;
    public int LeaseSeconds { get; init; } = 300;
    public int RetryBaseSeconds { get; init; } = 30;

    public string? Validate()
    {
        if (TargetAttemptId == Guid.Empty || (TargetAttemptId.HasValue && RequestedFromUtc.HasValue))
            return "Configure either one non-empty Welcome Invitation attempt ID or a cutoff for new attempts.";
        if ((TargetAttemptId.HasValue || RequestedFromUtc.HasValue) && string.IsNullOrWhiteSpace(TargetTenantCode))
            return "A scoped Welcome Invitation worker requires a tenant code.";
        return null;
    }
}
