namespace HRMS.Tests.TestSupport;

/// <summary>Canonical identity used by the disposable F1 tenant across catalog, HTTP and worker paths.</summary>
internal static class EmployeeImportF1TenantIdentity
{
    public static string TenantCode(Guid tenantId) => $"F1{tenantId:N}"[..12].ToUpperInvariant();
}
