using HRMS.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

internal static class EmployeeMailbox
{
    // Anonymous recovery has no authenticated query filter. Every join starts with the resolved tenant.
    public static Task<bool> UsedByAnotherEmployeeAsync(IHrmsDbContext db, Guid tenantId, Guid? employeeId,
        string email, CancellationToken ct)
    {
        var key = email.Trim().ToLowerInvariant();
        return db.Employees.IgnoreQueryFilters().AnyAsync(e => e.TenantId == tenantId && e.Id != employeeId &&
            (e.Email.Trim().ToLower() == key || db.EmployeeContacts.IgnoreQueryFilters().Any(c =>
                c.TenantId == tenantId && c.EmployeeId == e.Id &&
                ((c.OfficialEmail != null && c.OfficialEmail.Trim().ToLower() == key) ||
                 (c.PersonalEmail != null && c.PersonalEmail.Trim().ToLower() == key) ||
                 (c.AlternateEmail != null && c.AlternateEmail.Trim().ToLower() == key)))), ct);
    }

    public static async Task<bool> CanDeliverAsync(IHrmsDbContext db, Guid tenantId, Guid userId, string email, CancellationToken ct)
    {
        var employeeId = await db.AccountEmployeeCurrentLinks.IgnoreQueryFilters()
            .Where(l => l.TenantId == tenantId && l.UserId == userId).Select(l => (Guid?)l.EmployeeId).SingleOrDefaultAsync(ct);
        return !await UsedByAnotherEmployeeAsync(db, tenantId, employeeId, email, ct);
    }
}
