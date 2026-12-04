namespace HRMS.Application.Common;

/// <summary>Restricts recovery for restored local data, with an opt-in tenant for real registered email recovery.</summary>
public sealed record PasswordRecoveryQaScope(Guid? UserId, string? RegisteredEmail = null, string? RealEmailTenantCode = null);
