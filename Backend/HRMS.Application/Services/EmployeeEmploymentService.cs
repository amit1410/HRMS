using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Employees;
using HRMS.Application.EmployeeCodes;
using HRMS.Application.Validators.Common;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data;
using System.Text.RegularExpressions;

namespace HRMS.Application.Services;

/// <summary>
/// Employment details (joining information) and effective-dated position history.
/// Every position change creates a new record rather than overwriting the previous one.
/// The current position is derived from the record whose inclusive effective date range covers the business date.
/// Tenant timezone configuration is not currently available, so the established UTC business-date fallback is used.
/// </summary>
public class EmployeeEmploymentService : IEmployeeEmploymentService
{
    private const string NoTenantMessage = "No authenticated tenant.";
    private const string NotFoundMessage = "Employee not found.";

    private readonly IHrmsDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<EmployeeEmploymentService> _logger;
    private readonly EmployeeCodeRuleMatcher? _codeRuleMatcher;
    private readonly EmployeeCodeRenderer? _codeRenderer;
    private readonly IEmployeeCodeSequenceService? _codeSequence;
    private readonly TimeProvider _timeProvider;
    private readonly IManagerRoleProvisioningService _managerRoleProvisioning;
    private readonly IConfirmationPolicyResolver _confirmationResolver;
    private readonly IJobStatusService _jobStatusService;
    private readonly ICurrentAuthorizationContext? _authorization;

    public EmployeeEmploymentService(
        IHrmsDbContext db,
        ITenantContext tenantContext,
        ICurrentAuthorizationContext authorization,
        ILogger<EmployeeEmploymentService> logger,
        EmployeeCodeRuleMatcher? codeRuleMatcher = null,
        EmployeeCodeRenderer? codeRenderer = null,
        IEmployeeCodeSequenceService? codeSequence = null,
        TimeProvider? timeProvider = null,
        IManagerRoleProvisioningService? managerRoleProvisioning = null,
        IConfirmationPolicyResolver? confirmationResolver = null,
        IJobStatusService? jobStatusService = null)
    {
        _db = db;
        _tenantContext = tenantContext;
        _logger = logger;
        _codeRuleMatcher = codeRuleMatcher;
        _codeRenderer = codeRenderer;
        _codeSequence = codeSequence;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _authorization = authorization;
        _managerRoleProvisioning = managerRoleProvisioning ??
            new ManagerRoleProvisioningService(db, NullLogger<ManagerRoleProvisioningService>.Instance, _timeProvider);
        _confirmationResolver = confirmationResolver ?? new ConfirmationPolicyResolver(db, tenantContext: tenantContext);
        _jobStatusService = jobStatusService ?? new JobStatusService(
            db, tenantContext, authorization, _timeProvider);
    }

    /// <summary>
    /// Resolves whether an employee's confirmation date is owned by an applicable confirmation policy. Returns
    /// (isPolicyManaged, probationEndDate, policyName). Falls back to "not managed" whenever no policy resolves
    /// (including employees with no effective employment history), so existing behaviour is unchanged.
    /// </summary>
    private async Task<(bool Managed, DateOnly? ProbationEnd, string? PolicyName, string? Problem)> ResolveConfirmationPolicyAsync(
        Guid tenantId, Guid employeeId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var resolution = await _confirmationResolver.ResolveAsync(tenantId, employeeId, today, cancellationToken);
        if (resolution.Status == ConfirmationPolicyResolutionStatus.NoPolicy)
            return (false, null, null, null);
        if (resolution.Status != ConfirmationPolicyResolutionStatus.Resolved)
            return (false, null, null, resolution.Message);
        var name = await _db.ConfirmationPolicies.AsNoTracking()
            .Where(x => x.Id == resolution.ConfirmationPolicyId)
            .Select(x => x.Name)
            .FirstOrDefaultAsync(cancellationToken);
        return (true, resolution.ProbationEndDate, name, null);
    }

    // ── Joining Information (EmployeeEmployment — 1:1 with Employee) ──────────

    public async Task<Result<EmployeeEmploymentDto>> GetEmploymentAsync(
        Guid employeeId, CancellationToken cancellationToken = default)
    {
        if (_tenantContext.TenantId is null)
            return Result<EmployeeEmploymentDto>.Unauthorized(NoTenantMessage);

        if (!await EmployeeExistsAsync(employeeId, cancellationToken))
            return Result<EmployeeEmploymentDto>.NotFound(NotFoundMessage);

        var emp = await _db.EmployeeEmployments.AsNoTracking()
            .FirstOrDefaultAsync(e => e.EmployeeId == employeeId, cancellationToken);

        if (emp is null)
            return Result<EmployeeEmploymentDto>.NotFound("No employment record found for this employee.");

        string? referredByName = null;
        if (emp.ReferredByEmployeeId.HasValue)
        {
            var refEmp = await _db.Employees.AsNoTracking()
                .FirstOrDefaultAsync(
                    e => e.Id == emp.ReferredByEmployeeId.Value && e.TenantId == _tenantContext.TenantId,
                    cancellationToken);
            referredByName = refEmp is not null ? $"{refEmp.FirstName} {refEmp.LastName}" : null;
        }

        var (managed, probationEnd, policyName, policyProblem) = await ResolveConfirmationPolicyAsync(
            _tenantContext.TenantId!.Value, employeeId, cancellationToken);
        if (policyProblem is not null)
            return Result<EmployeeEmploymentDto>.Conflict(policyProblem);

        var dto = new EmployeeEmploymentDto(
            emp.Id, emp.EmployeeId,
            emp.ConfirmationDate, emp.JobStatus,
            emp.ReferredByEmployeeId, referredByName,
            emp.NoticePeriod, emp.NoticePeriodUnit,
            emp.NoticeStartDate, emp.NoticeEndDate, emp.NoticeStatus,
            emp.CreatedDate, emp.ModifiedDate,
            managed, probationEnd, policyName);

        return Result<EmployeeEmploymentDto>.Success(dto);
    }

    public async Task<Result<EmployeeEmploymentDto>> UpsertEmploymentAsync(
        Guid employeeId, EmployeeEmploymentRequest request, CancellationToken cancellationToken = default)
    {
        if (_tenantContext.TenantId is not Guid tenantId)
            return Result<EmployeeEmploymentDto>.Unauthorized(NoTenantMessage);

        if (!HasEmploymentChangePermission())
            return Result<EmployeeEmploymentDto>.Forbidden("This workflow is not authorized to change employment history.");

        var employee = await _db.Employees.FirstOrDefaultAsync(
            e => e.Id == employeeId && e.TenantId == tenantId,
            cancellationToken);
        if (employee is null)
            return Result<EmployeeEmploymentDto>.NotFound(NotFoundMessage);

        var requestValidation = ValidateEmploymentDetailsRequest(request, employee.DateOfJoining);
        if (requestValidation is not null)
            return requestValidation;

        Employee? referredByEmployee = null;
        if (request.ReferredByEmployeeId is Guid referredById)
        {
            if (referredById == employeeId)
            {
                return Result<EmployeeEmploymentDto>.Invalid(
                    "referredByEmployeeId", "An employee cannot refer themselves.");
            }

            referredByEmployee = await _db.Employees.AsNoTracking()
                .FirstOrDefaultAsync(
                    e => e.Id == referredById && e.TenantId == tenantId && e.Status == EmployeeStatus.Active,
                    cancellationToken);

            if (referredByEmployee is null)
            {
                return Result<EmployeeEmploymentDto>.Invalid(
                    "referredByEmployeeId",
                    "Referring employee does not exist, is inactive, or belongs to another tenant.");
            }
        }

        var existing = await _db.EmployeeEmployments
            .FirstOrDefaultAsync(e => e.EmployeeId == employeeId, cancellationToken);

        // When an applicable confirmation policy owns this employee's confirmation, the Confirmation Date is
        // policy-derived (set by the confirmation workflow), never maintained by hand. Reject a manual change
        // to it; everything else on the form still saves. Employees with no applicable policy are unaffected.
        var (managed, probationEnd, policyName, policyProblem) = await ResolveConfirmationPolicyAsync(tenantId, employeeId, cancellationToken);
        if (policyProblem is not null)
            return Result<EmployeeEmploymentDto>.Conflict(policyProblem);
        if (managed && request.ConfirmationDate != existing?.ConfirmationDate)
            return Result<EmployeeEmploymentDto>.Invalid("confirmationDate", "Confirmation date is managed by the applicable confirmation policy and cannot be edited manually.");

        var requestedStatus = Normalize(request.JobStatus);
        async Task<Result<EmployeeEmploymentDto>> PersistAsync(IDbContextTransaction? transaction, bool ownsTransaction)
        {
            try
            {
                employee = await _db.Employees.FirstAsync(x => x.Id == employeeId && x.TenantId == tenantId, cancellationToken);
                existing = await _db.EmployeeEmployments.FirstOrDefaultAsync(x => x.EmployeeId == employeeId, cancellationToken);

                var statusChanged = requestedStatus is not null &&
                    !string.Equals(Normalize(employee.JobStatus), requestedStatus, StringComparison.OrdinalIgnoreCase);
                if (statusChanged)
                {
                    if (transaction is null)
                        return Result<EmployeeEmploymentDto>.Unavailable("Employment changes require an active transaction.");

                    var status = await _jobStatusService.ChangeWithinTransactionAsync(
                        new(employeeId, requestedStatus, JobStatusMutationSource.Employment, "Employment upsert"),
                        transaction, cancellationToken);
                    if (!status.Succeeded)
                        return Result<EmployeeEmploymentDto>.Failure(status.Status, status.Message, status.Errors);

                    existing = await _db.EmployeeEmployments.FirstOrDefaultAsync(x => x.EmployeeId == employeeId, cancellationToken)
                        ?? _db.EmployeeEmployments.Local.FirstOrDefault(x => x.EmployeeId == employeeId);
                }

                existing ??= new EmployeeEmployment
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, EmployeeId = employeeId
                };
                if (!_db.EmployeeEmployments.Local.Contains(existing))
                    _db.EmployeeEmployments.Add(existing);

                existing.ConfirmationDate = request.ConfirmationDate;
                // Employee.JobStatus is authoritative. Blank/omitted employment status never clears it.
                existing.JobStatus = Normalize(employee.JobStatus);
                existing.ReferredByEmployeeId = request.ReferredByEmployeeId;
                existing.NoticePeriod = request.NoticePeriod;
                existing.NoticePeriodUnit = NormalizePeriodUnit(request.NoticePeriodUnit);
                existing.NoticeStartDate = request.NoticeStartDate;
                existing.NoticeEndDate = request.NoticeEndDate;
                existing.NoticeStatus = request.NoticeStatus;
                existing.ModifiedDate = DateTime.UtcNow;
                employee.ModifiedDate = DateTime.UtcNow;

                await _db.SaveChangesAsync(cancellationToken);
                if (ownsTransaction)
                    await transaction!.CommitAsync(cancellationToken);

                return Result<EmployeeEmploymentDto>.Success(MapEmploymentDto(existing, referredByEmployee, managed, probationEnd, policyName));
            }
            catch (DbUpdateConcurrencyException)
            {
                if (ownsTransaction && transaction is not null)
                    await transaction.RollbackAsync(cancellationToken);
                return Result<EmployeeEmploymentDto>.Conflict("Employment was changed concurrently; retry the operation.");
            }
            catch (DbUpdateException)
            {
                if (ownsTransaction && transaction is not null)
                    await transaction.RollbackAsync(cancellationToken);
                return Result<EmployeeEmploymentDto>.Unavailable("Employment could not be saved; retry the operation.");
            }
        }

        Result<EmployeeEmploymentDto> persisted;
        if (_db.CurrentTransaction is not null)
        {
            persisted = await PersistAsync(_db.CurrentTransaction, ownsTransaction: false);
        }
        else
        {
            var strategy = _db.CreateExecutionStrategy();
            persisted = await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await _db.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                return await PersistAsync(transaction, ownsTransaction: true);
            });
        }
        if (!persisted.Succeeded)
            return persisted;

        existing = await _db.EmployeeEmployments.AsNoTracking().FirstAsync(x => x.EmployeeId == employeeId, cancellationToken);

        var referredByName = referredByEmployee is not null
            ? $"{referredByEmployee.FirstName} {referredByEmployee.LastName}"
            : null;

        var dto = new EmployeeEmploymentDto(
            existing.Id, existing.EmployeeId, existing.ConfirmationDate, existing.JobStatus,
            existing.ReferredByEmployeeId, referredByName, existing.NoticePeriod, existing.NoticePeriodUnit,
            existing.NoticeStartDate, existing.NoticeEndDate, existing.NoticeStatus, existing.CreatedDate,
            existing.ModifiedDate, managed, probationEnd, policyName);

        _logger.LogInformation("Upserted employment record for employee {EmployeeId} in tenant {TenantId}.", employeeId, tenantId);
        return Result<EmployeeEmploymentDto>.Success(dto, existing.CreatedDate == existing.ModifiedDate ? "Employment record created." : "Employment record updated.");
    }

    private static EmployeeEmploymentDto MapEmploymentDto(
        EmployeeEmployment employment, Employee? referredBy, bool managed, DateOnly? probationEnd, string? policyName) =>
        new(employment.Id, employment.EmployeeId, employment.ConfirmationDate, employment.JobStatus,
            employment.ReferredByEmployeeId, referredBy is null ? null : $"{referredBy.FirstName} {referredBy.LastName}",
            employment.NoticePeriod, employment.NoticePeriodUnit, employment.NoticeStartDate, employment.NoticeEndDate,
            employment.NoticeStatus, employment.CreatedDate, employment.ModifiedDate, managed, probationEnd, policyName);

    // ── Effective-dated Position History ──────────────────────────────────────

    public async Task<Result<IReadOnlyList<EmployeeEmploymentHistoryDto>>> GetHistoryAsync(
        Guid employeeId, CancellationToken cancellationToken = default)
    {
        if (_tenantContext.TenantId is null)
            return Result<IReadOnlyList<EmployeeEmploymentHistoryDto>>.Unauthorized(NoTenantMessage);

        if (!await EmployeeExistsAsync(employeeId, cancellationToken))
            return Result<IReadOnlyList<EmployeeEmploymentHistoryDto>>.NotFound(NotFoundMessage);

        var history = await IncludeWithMasters(
            _db.EmployeeEmploymentHistory.AsNoTracking().Where(e => e.EmployeeId == employeeId))
            .OrderByDescending(e => e.EffectiveFrom)
            .ThenByDescending(e => e.RevisionNumber)
            .ThenByDescending(e => e.CreatedDate)
            .ToListAsync(cancellationToken);

        return Result<IReadOnlyList<EmployeeEmploymentHistoryDto>>.Success(history.Select(MapToDto).ToList());
    }

    public async Task<Result<EmployeeEmploymentHistoryDto>> GetCurrentAsync(
        Guid employeeId, CancellationToken cancellationToken = default)
        => await GetAsOfAsync(employeeId, BusinessDateToday(), cancellationToken);

    public async Task<Result<EmployeeEmploymentHistoryDto>> GetAsOfAsync(
        Guid employeeId, DateOnly asOfDate, CancellationToken cancellationToken = default)
    {
        if (_tenantContext.TenantId is null)
            return Result<EmployeeEmploymentHistoryDto>.Unauthorized(NoTenantMessage);

        if (!await EmployeeExistsAsync(employeeId, cancellationToken))
            return Result<EmployeeEmploymentHistoryDto>.NotFound(NotFoundMessage);

        var currentRecords = await IncludeWithMasters(
                _db.EmployeeEmploymentHistory.AsNoTracking().Where(e => e.EmployeeId == employeeId &&
                    !e.IsSuperseded &&
                    e.EffectiveFrom <= asOfDate && (e.EffectiveTo == null || e.EffectiveTo >= asOfDate)))
            .OrderByDescending(e => e.EffectiveFrom)
            .ThenByDescending(e => e.RevisionNumber)
            .Take(2)
            .ToListAsync(cancellationToken);

        if (currentRecords.Count > 1)
        {
            return Result<EmployeeEmploymentHistoryDto>.Conflict(
                "Employment history contains multiple current records.");
        }

        var current = currentRecords.SingleOrDefault();

        return current is null
            ? Result<EmployeeEmploymentHistoryDto>.NotFound("No current employment record found.")
            : Result<EmployeeEmploymentHistoryDto>.Success(MapToDto(current));
    }

    public async Task<Result<EmployeeEmploymentHistoryDto>> CreateChangeAsync(
        Guid employeeId,
        EmploymentChangeRequest request,
        string changedBy,
        CancellationToken cancellationToken = default)
        => await CreateHistoryCoreAsync(employeeId, request, changedBy, initialOnboarding: false, cancellationToken);

    public async Task<Result<EmployeeEmploymentHistoryDto>> CreateInitialHistoryWithinTransactionAsync(
        Guid employeeId, EmploymentChangeRequest request, string changedBy,
        CancellationToken cancellationToken = default)
    {
        if (_db.CurrentTransaction is null)
            return Result<EmployeeEmploymentHistoryDto>.Unavailable("Initial employment history requires an active onboarding transaction.");
        return await CreateHistoryCoreAsync(employeeId, request, changedBy, initialOnboarding: true, cancellationToken);
    }

    private async Task<Result<EmployeeEmploymentHistoryDto>> CreateHistoryCoreAsync(
        Guid employeeId,
        EmploymentChangeRequest request,
        string changedBy,
        bool initialOnboarding,
        CancellationToken cancellationToken)
    {
        if (_tenantContext.TenantId is not Guid tenantId)
            return Result<EmployeeEmploymentHistoryDto>.Unauthorized(NoTenantMessage);

        if (initialOnboarding
                ? _authorization?.HasAnyPermission(Permissions.Employee.Create) != true
                : !HasEmploymentChangePermission())
            return Result<EmployeeEmploymentHistoryDto>.Forbidden("This workflow is not authorized to change employment history.");

        var employee = await _db.Employees.FirstOrDefaultAsync(
            e => e.Id == employeeId && e.TenantId == tenantId,
            cancellationToken);
        if (employee is null)
            return Result<EmployeeEmploymentHistoryDto>.NotFound(NotFoundMessage);

        // A position change is a snapshot.  Optional fields that are not part of the
        // change must carry forward from the effective prior snapshot.  In particular,
        // the Employment form sends null for managerId when the manager control was not
        // touched; treating that as an unassignment would silently sever the hierarchy.
        // ManagerChange is the explicit exception: null means the user cleared the
        // manager, while a value replaces it.
        var existingRecords = await _db.EmployeeEmploymentHistory
            .Where(e => e.TenantId == tenantId && e.EmployeeId == employeeId && !e.IsSuperseded)
            .OrderBy(e => e.EffectiveFrom)
            .ThenBy(e => e.RevisionNumber)
            .ToListAsync(cancellationToken);

        if (initialOnboarding && (existingRecords.Count != 0 || request.ChangeReason != EmploymentChangeReason.NewJoining))
            return Result<EmployeeEmploymentHistoryDto>.Invalid("changeReason", "Initial onboarding requires a new hire history record and no existing employment history.");

        if (request.ChangeReason != EmploymentChangeReason.ManagerChange && request.ManagerId is null)
        {
            request.ManagerId = existingRecords
                .Where(e => e.EffectiveFrom <= request.EffectiveFrom &&
                            (e.EffectiveTo is null || e.EffectiveTo >= request.EffectiveFrom))
                .OrderByDescending(e => e.EffectiveFrom)
                .ThenByDescending(e => e.RevisionNumber)
                .Select(e => e.ManagerId)
                .FirstOrDefault();
        }

        var commandValidation = ValidateEmploymentChangeCommand(request);
        if (commandValidation is not null)
            return commandValidation;

        var validationDate = BusinessDateToday();
        // Initial onboarding records preserve the employee's actual historical start date.
        // Past-effective changes to an existing employee remain prohibited.
        if (!initialOnboarding && request.EffectiveFrom < validationDate)
        {
            return Result<EmployeeEmploymentHistoryDto>.Invalid(
                "effectiveFrom", "Employment changes may not be effective-dated in the past.");
        }

        var referenceValidation = await ValidateEmploymentReferencesAsync(
            employeeId, tenantId, request, cancellationToken);
        if (referenceValidation.Error is not null)
            return referenceValidation.Error;

        var references = referenceValidation.References;

        // ── Validate all master references exist, are active, and belong to the tenant ──

        if (request.DepartmentId.HasValue)
        {
            var valid = await _db.Departments.AnyAsync(
                d => d.Id == request.DepartmentId.Value && d.TenantId == tenantId && d.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("departmentId", "Department does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.DesignationId.HasValue)
        {
            var valid = await _db.Designations.AnyAsync(
                d => d.Id == request.DesignationId.Value && d.TenantId == tenantId && d.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("designationId", "Designation does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.HoldingCompanyId.HasValue)
        {
            var valid = await _db.HoldingCompanies.AnyAsync(
                h => h.Id == request.HoldingCompanyId.Value && h.TenantId == tenantId && h.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("holdingCompanyId", "Holding Company does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.LobId.HasValue)
        {
            var valid = await _db.LinesOfBusiness.AnyAsync(
                l => l.Id == request.LobId.Value && l.TenantId == tenantId && l.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("lobId", "Line of Business does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.OrganisationId.HasValue)
        {
            var valid = await _db.Organisations.AnyAsync(
                o => o.Id == request.OrganisationId.Value && o.TenantId == tenantId && o.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("organisationId", "Organisation does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.SubDepartmentId.HasValue)
        {
            var valid = await _db.SubDepartments.AnyAsync(
                s => s.Id == request.SubDepartmentId.Value && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("subDepartmentId", "Sub Department does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.SectionId.HasValue)
        {
            var valid = await _db.Sections.AnyAsync(
                s => s.Id == request.SectionId.Value && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("sectionId", "Section does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.SubSectionId.HasValue)
        {
            var valid = await _db.SubSections.AnyAsync(
                s => s.Id == request.SubSectionId.Value && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("subSectionId", "Sub Section does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.FunctionId.HasValue)
        {
            var valid = await _db.Functions.AnyAsync(
                f => f.Id == request.FunctionId.Value && f.TenantId == tenantId && f.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("functionId", "Function does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.SubFunctionId.HasValue)
        {
            var valid = await _db.SubFunctions.AnyAsync(
                s => s.Id == request.SubFunctionId.Value && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("subFunctionId", "Sub Function does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.GradeId.HasValue)
        {
            var valid = await _db.Grades.AnyAsync(
                g => g.Id == request.GradeId.Value && g.TenantId == tenantId && g.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("gradeId", "Grade does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.EmployeeTypeId.HasValue)
        {
            var valid = await _db.EmployeeTypes.AnyAsync(
                e => e.Id == request.EmployeeTypeId.Value && e.TenantId == tenantId && e.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeTypeId", "Employee Type does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.WorkLocationId.HasValue)
        {
            var valid = await _db.WorkLocations.AnyAsync(
                w => w.Id == request.WorkLocationId.Value && w.TenantId == tenantId && w.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("workLocationId", "Work Location does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.CostCenterId.HasValue)
        {
            var valid = await _db.CostCenters.AnyAsync(
                c => c.Id == request.CostCenterId.Value && c.TenantId == tenantId && c.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("costCenterId", "Cost Center does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.PositionChangeReasonId.HasValue)
        {
            var valid = await _db.PositionChangeReasons.AnyAsync(
                p => p.Id == request.PositionChangeReasonId.Value && p.TenantId == tenantId && p.IsActive, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("positionChangeReasonId", "Position Change Reason does not exist, is inactive, or belongs to another tenant.");
        }

        if (request.ManagerId.HasValue)
        {
            var valid = await _db.Employees.AnyAsync(
                m => m.Id == request.ManagerId.Value && m.TenantId == tenantId, cancellationToken);
            if (!valid)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("managerId", "Manager employee does not exist or belongs to another tenant.");
        }

        // ── Overlap detection ───────────────────────────────────────────────────

        if (existingRecords.Count == 0 && request.ChangeReason != EmploymentChangeReason.NewJoining)
        {
            return Result<EmployeeEmploymentHistoryDto>.Invalid(
                "changeReason", "The first employment record must use the New Hire/Initial Position reason.");
        }

        var sameDayRecords = existingRecords.Where(e => e.EffectiveFrom == request.EffectiveFrom).ToList();
        if (sameDayRecords.Count > 0 && request.ChangeReason != EmploymentChangeReason.Correction)
        {
            return Result<EmployeeEmploymentHistoryDto>.Invalid(
                "effectiveFrom", "An employment record already exists for the effective date.");
        }

        // A change can split a covering interval or correct an existing start date.

        // ── Close the current open record ──────────────────────────────────────

        var ownsTransaction = _db.CurrentTransaction is null;
        await using var transaction = ownsTransaction ? await _db.BeginTransactionAsync(cancellationToken) : null;
        var activeTransaction = transaction ?? _db.CurrentTransaction;
        var now = DateTime.UtcNow;
        var previousRecord = existingRecords
            .Where(e => e.EffectiveFrom < request.EffectiveFrom)
            .OrderByDescending(e => e.EffectiveFrom)
            .ThenByDescending(e => e.RevisionNumber)
            .FirstOrDefault();
        var nextRecord = existingRecords
            .Where(e => e.EffectiveFrom > request.EffectiveFrom)
            .OrderBy(e => e.EffectiveFrom)
            .ThenBy(e => e.RevisionNumber)
            .FirstOrDefault();

        // Preserve the end of the interval being split or corrected, including any gap after it.
        var replacedEnd = sameDayRecords.Count switch
        {
            0 => previousRecord?.EffectiveTo,
            1 => sameDayRecords[0].EffectiveTo,
            _ => null
        };
        var effectiveTo = nextRecord?.EffectiveFrom.AddDays(-1);
        if (replacedEnd is { } end && end >= request.EffectiveFrom && (effectiveTo is null || end < effectiveTo))
            effectiveTo = end;

        foreach (var revision in sameDayRecords)
        {
            revision.IsSuperseded = true;
            revision.SupersededAtUtc = now;
            revision.ModifiedDate = now;
        }

        if (sameDayRecords.Count == 0 && previousRecord is not null &&
            (previousRecord.EffectiveTo is null || previousRecord.EffectiveTo >= request.EffectiveFrom))
        {
            previousRecord.EffectiveTo = request.EffectiveFrom.AddDays(-1);
            previousRecord.ModifiedDate = now;
        }

        // ── Create the new position record ─────────────────────────────────────

        // Assign a pending Employee Code only after every employment validation has passed. This
        // prevents rejected commands from consuming a sequence number or mutating the employee row.
        if (employee.EmployeeCode is null)
        {
            var codeError = await AssignPendingEmployeeCodeAsync(employee, request, references, cancellationToken);
            if (codeError is not null)
                return codeError;
        }

        var newRecord = new EmployeeEmploymentHistory
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EmployeeId = employeeId,
            EffectiveFrom = request.EffectiveFrom,
            EffectiveTo = effectiveTo,
            RevisionNumber = sameDayRecords.Count == 0 ? 1 : sameDayRecords.Max(e => e.RevisionNumber) + 1,
            IsSuperseded = false,

            // Organizational FK references
            HoldingCompanyId = request.HoldingCompanyId,
            LobId = request.LobId,
            OrganisationId = request.OrganisationId,
            DepartmentId = request.DepartmentId,
            SubDepartmentId = request.SubDepartmentId,
            SectionId = request.SectionId,
            SubSectionId = request.SubSectionId,
            FunctionId = request.FunctionId,
            SubFunctionId = request.SubFunctionId,

            // Job classification
            GradeId = request.GradeId,
            DesignationId = request.DesignationId,
            EmployeeTypeId = request.EmployeeTypeId,

            // Location
            CountryLocationId = request.CountryLocationId,
            WorkLocationId = request.WorkLocationId,

            // Cost center
            CostCenterId = request.CostCenterId,

            // Reporting
            ManagerId = request.ManagerId,

            // Change metadata
            PositionChangeReasonId = request.PositionChangeReasonId,
            ChangeReason = request.ChangeReason,
            ChangeReasonDescription = Normalize(request.ChangeReasonDescription),

            // Snapshot fields
            BusinessRole = Normalize(request.BusinessRole),
            GradeLevel = Normalize(request.GradeLevel) ?? references.Grade?.Code,
            CareerGroup = Normalize(request.CareerGroup),
            EmploymentType = request.EmploymentType,
            EmploymentStatus = request.EmploymentStatus,
            DepartmentName = references.Department?.Name,
            DesignationName = references.Designation?.Name,
            ManagerCode = references.Manager?.EmployeeCode,
            ManagerName = references.Manager is null ? null : EmployeeFullName(references.Manager),
            CreatedBy = Normalize(changedBy),
            CreatedDate = now,
            ModifiedDate = now
        };

        _db.EmployeeEmploymentHistory.Add(newRecord);

        // ── Sync denormalized fields on Employee ───────────────────────────────

        // Scheduled changes remain history-only until their effective date. Updating these summary fields
        // early would make employee lists and dashboards report tomorrow's state as today's state.
        var businessDate = BusinessDateToday();
        var isEffectiveToday = newRecord.EffectiveFrom <= businessDate &&
            (newRecord.EffectiveTo is null || newRecord.EffectiveTo >= businessDate);
        if (isEffectiveToday)
        {
            employee.DepartmentId = request.DepartmentId;
            employee.DesignationId = request.DesignationId;
            employee.ReportingManagerId = request.ManagerId;
            employee.EmployeeTypeId = request.EmployeeTypeId;
            employee.EmployeeType = references.EmployeeType?.Name ?? request.EmploymentType.ToString();
            employee.CostCenterId = request.CostCenterId;
            employee.CostCenterCode = references.CostCenter?.Code;
            employee.Status = request.EmploymentStatus;
            employee.DateOfLeaving = request.EmploymentStatus == EmployeeStatus.Active ? null : request.EffectiveFrom;
            employee.ModifiedDate = now;

            // EmployeeEmploymentHistory is authoritative for direct-manager resolution, while
            // EmployeeSupervisor retains compatibility/display fields used by older consumers.
            // Keep those fields aligned in the same transaction so a current employment change
            // cannot leave the resolver observing two different L1 managers.
            await SynchronizeCurrentSupervisorAsync(
                employeeId,
                tenantId,
                request.ManagerId,
                references.Manager,
                cancellationToken);
        }

        // Persist the relationship before provisioning. The provisioning service deliberately
        // evaluates persisted effective-dated history, so querying before this save would not
        // see the newly-added subordinate record even though it is tracked in this context.
        await _db.SaveChangesAsync(cancellationToken);

        // Provision capability for a linked manager account in the same transaction. The account
        // link remains the only employee-to-user mapping; no email or code lookup is used.
        if (request.ManagerId is Guid managerId)
            await _managerRoleProvisioning.EnsureForManagerEmployeeAsync(tenantId, managerId, cancellationToken);

        // The provisioning service adds the system-managed assignment to this context.
        await _db.SaveChangesAsync(cancellationToken);
        if (ownsTransaction)
            await transaction!.CommitAsync(cancellationToken);

        // Reload the saved record with its master navigations so the response carries the display names
        // (department, designation, grade, …) the client shows in the history table. It is still tracked, so
        // this returns the same instance with the navigations populated.
        var saved = await IncludeWithMasters(
                _db.EmployeeEmploymentHistory.Where(e => e.Id == newRecord.Id))
            .FirstAsync(cancellationToken);

        _logger.LogInformation(
            "Created position change for employee {EmployeeId} effective {EffectiveFrom} in tenant {TenantId}.",
            employeeId, request.EffectiveFrom, tenantId);

        return Result<EmployeeEmploymentHistoryDto>.Success(
            MapToDto(saved), "Position change recorded.");
    }

    private async Task<Result<EmployeeEmploymentHistoryDto>?> AssignPendingEmployeeCodeAsync(
        Employee employee, EmploymentChangeRequest request, EmploymentReferences references, CancellationToken cancellationToken)
    {
        var tenantId = _tenantContext.TenantId!.Value;
        var matchingVersions = await _db.EmployeeCodeConfigVersions
            .Where(v => v.TenantId == tenantId && v.IsActive &&
                        v.EffectiveFrom <= request.EffectiveFrom &&
                        (v.EffectiveTo == null || request.EffectiveFrom <= v.EffectiveTo))
            .OrderBy(v => v.EffectiveFrom)
            .ToListAsync(cancellationToken);
        if (matchingVersions.Count == 0)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", $"No active Employee Code configuration is effective for {request.EffectiveFrom:dd-MMM-yyyy}.");
        if (matchingVersions.Count > 1)
            return Result<EmployeeEmploymentHistoryDto>.Conflict("Multiple active Employee Code configurations are effective for the selected date.");
        var version = matchingVersions[0];

        if (version.AssignmentMode == EmployeeCodeAssignmentMode.Manual)
        {
            var code = request.EmployeeCode?.Trim();
            if (string.IsNullOrWhiteSpace(code))
                return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", "Employee code is required for manual assignment.");
            if (await _db.Employees.AnyAsync(e => e.Id != employee.Id && e.EmployeeCode != null && e.EmployeeCode.ToLower() == code.ToLower(), cancellationToken))
                return Result<EmployeeEmploymentHistoryDto>.Conflict("This employee code is already in use.");
            employee.EmployeeCode = code;
            return null;
        }

        if (version.AssignmentMode != EmployeeCodeAssignmentMode.Auto || version.GenerationMethod is null)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", "Employee Code configuration has an invalid generation method.");

        var values = new Dictionary<EmployeeCodeConditionField, string?>
        {
            [EmployeeCodeConditionField.HoldingCompany] = references.HoldingCompany?.Code,
            [EmployeeCodeConditionField.Lob] = references.Lob?.Code,
            [EmployeeCodeConditionField.Organisation] = references.Organisation?.Code,
            [EmployeeCodeConditionField.Department] = references.Department?.Code,
            [EmployeeCodeConditionField.SubDepartment] = references.SubDepartment?.Code,
            [EmployeeCodeConditionField.Section] = references.Section?.Code,
            [EmployeeCodeConditionField.SubSection] = references.SubSection?.Code,
            [EmployeeCodeConditionField.Function] = references.Function?.Code,
            [EmployeeCodeConditionField.SubFunction] = references.SubFunction?.Code,
            [EmployeeCodeConditionField.Grade] = references.Grade?.Code,
            [EmployeeCodeConditionField.Designation] = references.Designation?.Code,
            [EmployeeCodeConditionField.EmployeeType] = references.EmployeeType?.Code,
            [EmployeeCodeConditionField.Country] = references.Country?.Code,
            [EmployeeCodeConditionField.WorkLocation] = references.WorkLocation?.Code,
            [EmployeeCodeConditionField.CostCenter] = references.CostCenter?.Code
        };
        var referenceIds = new Dictionary<EmployeeCodeConditionField, Guid?>
        {
            [EmployeeCodeConditionField.HoldingCompany] = references.HoldingCompany?.Id,
            [EmployeeCodeConditionField.Lob] = references.Lob?.Id,
            [EmployeeCodeConditionField.Organisation] = references.Organisation?.Id,
            [EmployeeCodeConditionField.Department] = references.Department?.Id,
            [EmployeeCodeConditionField.SubDepartment] = references.SubDepartment?.Id,
            [EmployeeCodeConditionField.Section] = references.Section?.Id,
            [EmployeeCodeConditionField.SubSection] = references.SubSection?.Id,
            [EmployeeCodeConditionField.Function] = references.Function?.Id,
            [EmployeeCodeConditionField.SubFunction] = references.SubFunction?.Id,
            [EmployeeCodeConditionField.Grade] = references.Grade?.Id,
            [EmployeeCodeConditionField.Designation] = references.Designation?.Id,
            [EmployeeCodeConditionField.EmployeeType] = references.EmployeeType?.Id,
            [EmployeeCodeConditionField.Country] = references.Country?.Id,
            [EmployeeCodeConditionField.WorkLocation] = references.WorkLocation?.Id,
            [EmployeeCodeConditionField.CostCenter] = references.CostCenter?.Id
        };
        // These enums intentionally do not share numeric values. Keep the mapping explicit so a
        // condition for Department cannot accidentally render as a different segment type.
        var segmentValues = new Dictionary<EmployeeCodeSegmentType, string?>
        {
            [EmployeeCodeSegmentType.HoldingCompanyCode] = values[EmployeeCodeConditionField.HoldingCompany],
            [EmployeeCodeSegmentType.LobCode] = values[EmployeeCodeConditionField.Lob],
            [EmployeeCodeSegmentType.OrganisationCode] = values[EmployeeCodeConditionField.Organisation],
            [EmployeeCodeSegmentType.DepartmentCode] = values[EmployeeCodeConditionField.Department],
            [EmployeeCodeSegmentType.SubDepartmentCode] = values[EmployeeCodeConditionField.SubDepartment],
            [EmployeeCodeSegmentType.SectionCode] = values[EmployeeCodeConditionField.Section],
            [EmployeeCodeSegmentType.SubSectionCode] = values[EmployeeCodeConditionField.SubSection],
            [EmployeeCodeSegmentType.FunctionCode] = values[EmployeeCodeConditionField.Function],
            [EmployeeCodeSegmentType.SubFunctionCode] = values[EmployeeCodeConditionField.SubFunction],
            [EmployeeCodeSegmentType.GradeCode] = values[EmployeeCodeConditionField.Grade],
            [EmployeeCodeSegmentType.DesignationCode] = values[EmployeeCodeConditionField.Designation],
            [EmployeeCodeSegmentType.EmployeeTypeCode] = values[EmployeeCodeConditionField.EmployeeType],
            [EmployeeCodeSegmentType.CountryCode] = values[EmployeeCodeConditionField.Country],
            [EmployeeCodeSegmentType.WorkLocationCode] = values[EmployeeCodeConditionField.WorkLocation],
            [EmployeeCodeSegmentType.CostCenterCode] = values[EmployeeCodeConditionField.CostCenter]
        };
        var context = new EmployeeCodeGenerationContext(request.EffectiveFrom, values, segmentValues);

        if (version.GenerationMethod == EmployeeCodeGenerationMethod.RuleBased)
        {
            var rules = await _db.EmployeeCodeRules
                .Include(r => r.Conditions)
                .Include(r => r.Segments)
                .Where(r => r.EmployeeCodeConfigVersionId == version.Id && !r.IsDeleted && r.Status == EmployeeCodeRuleStatus.Active)
                .ToListAsync(cancellationToken);
            var rule = _codeRuleMatcher?.Match(rules, values, referenceIds)
                ?? new EmployeeCodeRuleMatcher().Match(rules, values, referenceIds);
            if (rule is null)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", "No valid active Employee Code rule matches the selected Initial Employment values.");
            if (_codeSequence is null || _codeRenderer is null)
                return Result<EmployeeEmploymentHistoryDto>.Conflict("Employee Code generation services are unavailable.");
            var sequence = await _codeSequence.AllocateAsync(rule.Id, EmployeeCodeSequenceScope.Tenant, $"RULE:{rule.Id}", EmployeeCodeResetPeriod.Never, "NONE", cancellationToken: cancellationToken);
            if (!sequence.Succeeded)
                return Result<EmployeeEmploymentHistoryDto>.Conflict(sequence.Message ?? "Unable to allocate an Employee Code sequence.");
            var rendered = _codeRenderer.Render(rule, context, sequence.Value, version.Separator);
            if (rendered.Error is not null)
                return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", rendered.Error);
            if (await _db.Employees.AnyAsync(e => e.Id != employee.Id && e.EmployeeCode == rendered.Code, cancellationToken))
                return Result<EmployeeEmploymentHistoryDto>.Conflict("Generated Employee Code is already in use; please retry.");
            employee.EmployeeCode = rendered.Code;
            return null;
        }

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var number = Math.Max(1, version.NextNumber);
            var prefix = (version.Prefix ?? "EMP").Trim().ToUpperInvariant();
            var padding = Math.Clamp(version.Padding, 0, 10);
            var code = prefix + (version.Separator ?? string.Empty) + number.ToString(padding == 0 ? string.Empty : $"D{padding}");
            var rows = await _db.EmployeeCodeConfigVersions.Where(v => v.Id == version.Id && v.NextNumber == number)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.NextNumber, number + 1), cancellationToken);
            if (rows == 1) { employee.EmployeeCode = code; return null; }
            version = await _db.EmployeeCodeConfigVersions.FirstAsync(v => v.Id == version.Id, cancellationToken);
        }
        return Result<EmployeeEmploymentHistoryDto>.Conflict("Employee Code sequence is busy; please retry.");
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private static Result<EmployeeEmploymentDto>? ValidateEmploymentDetailsRequest(
        EmployeeEmploymentRequest request, DateOnly dateOfJoining)
    {
        if (request.ConfirmationDate < dateOfJoining)
            return Result<EmployeeEmploymentDto>.Invalid("confirmationDate", "Confirmation date cannot be before the date of joining.");

        if (Normalize(request.JobStatus)?.Length > 100)
            return Result<EmployeeEmploymentDto>.Invalid("jobStatus", "Job status must not exceed 100 characters.");

        var noticeUnit = NormalizePeriodUnit(request.NoticePeriodUnit);
        if (request.NoticePeriod is <= 0)
            return Result<EmployeeEmploymentDto>.Invalid("noticePeriod", "Notice period must be greater than zero.");

        if (request.NoticePeriod.HasValue != (noticeUnit is not null))
            return Result<EmployeeEmploymentDto>.Invalid("noticePeriodUnit", "Notice period and unit must be supplied together.");

        if (noticeUnit is not null && noticeUnit is not ("Days" or "Months"))
            return Result<EmployeeEmploymentDto>.Invalid("noticePeriodUnit", "Notice period unit must be Days or Months.");

        if (!Enum.IsDefined(request.NoticeStatus))
            return Result<EmployeeEmploymentDto>.Invalid("noticeStatus", "Notice status is invalid.");

        if (request.NoticeStatus == NoticePeriodStatus.Active && request.NoticeStartDate is null)
            return Result<EmployeeEmploymentDto>.Invalid("noticeStartDate", "Notice start date is required while the employee is serving notice.");

        if (request.NoticeStartDate is DateOnly noticeStart && request.NoticeEndDate is DateOnly noticeEnd && noticeEnd < noticeStart)
            return Result<EmployeeEmploymentDto>.Invalid("noticeEndDate", "Notice end date cannot be before the notice start date.");

        return null;
    }

    private Result<EmployeeEmploymentHistoryDto>? ValidateEmploymentChangeCommand(
        EmploymentChangeRequest request)
    {
        if (request.EffectiveFrom == default)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("effectiveFrom", "Effective date is required.");

        var employeeCode = Normalize(request.EmployeeCode);
        if (employeeCode?.Length > 100)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", "Employee code must not exceed 100 characters.");

        if (employeeCode is not null && !Regex.IsMatch(employeeCode, CodeFormats.Pattern))
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employeeCode", CodeFormats.Message);

        if (!request.DepartmentId.HasValue)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("departmentId", "Department is required.");

        if (!request.DesignationId.HasValue)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("designationId", "Designation is required.");

        if (!Enum.IsDefined(typeof(EmploymentChangeReason), request.ChangeReason) ||
            request.ChangeReason == EmploymentChangeReason.Unspecified)
        {
            return Result<EmployeeEmploymentHistoryDto>.Invalid("changeReason", "Change reason is invalid.");
        }

        if (!Enum.IsDefined(typeof(EmploymentType), request.EmploymentType) ||
            request.EmploymentType == EmploymentType.Unspecified)
        {
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employmentType", "Employment type is invalid.");
        }

        if (!Enum.IsDefined(typeof(EmployeeStatus), request.EmploymentStatus))
            return Result<EmployeeEmploymentHistoryDto>.Invalid("employmentStatus", "Employment status is invalid.");

        if (Normalize(request.BusinessRole)?.Length > 200)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("businessRole", "Business role must not exceed 200 characters.");

        if (Normalize(request.GradeLevel)?.Length > 50)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("gradeLevel", "Grade level must not exceed 50 characters.");

        if (Normalize(request.CareerGroup)?.Length > 100)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("careerGroup", "Career group must not exceed 100 characters.");

        if (Normalize(request.ChangeReasonDescription)?.Length > 500)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("changeReasonDescription", "Change reason description must not exceed 500 characters.");

        if (request.WorkLocationId.HasValue && !request.CountryLocationId.HasValue)
            return Result<EmployeeEmploymentHistoryDto>.Invalid("countryLocationId", "Country is required when a work location is selected.");

        return null;
    }

    private DateOnly BusinessDateToday() => DateOnly.FromDateTime(_timeProvider.GetUtcNow().DateTime);

    private async Task<(Result<EmployeeEmploymentHistoryDto>? Error, EmploymentReferences References)>
        ValidateEmploymentReferencesAsync(
            Guid employeeId,
            Guid tenantId,
            EmploymentChangeRequest request,
            CancellationToken cancellationToken)
    {
        var references = new EmploymentReferences();

        references.Department = await _db.Departments.AsNoTracking().FirstOrDefaultAsync(
            d => d.Id == request.DepartmentId && d.TenantId == tenantId && d.IsActive, cancellationToken);
        if (references.Department is null)
            return (Result<EmployeeEmploymentHistoryDto>.Invalid("departmentId", "Department does not exist, is inactive, or belongs to another tenant."), references);

        references.Designation = await _db.Designations.AsNoTracking().FirstOrDefaultAsync(
            d => d.Id == request.DesignationId && d.TenantId == tenantId && d.IsActive, cancellationToken);
        if (references.Designation is null)
            return (Result<EmployeeEmploymentHistoryDto>.Invalid("designationId", "Designation does not exist, is inactive, or belongs to another tenant."), references);

        if (request.HoldingCompanyId is Guid holdingCompanyId)
        {
            references.HoldingCompany = await _db.HoldingCompanies.AsNoTracking().FirstOrDefaultAsync(
                h => h.Id == holdingCompanyId && h.TenantId == tenantId && h.IsActive, cancellationToken);
            if (references.HoldingCompany is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("holdingCompanyId", "Holding Company does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.LobId is Guid lobId)
        {
            references.Lob = await _db.LinesOfBusiness.AsNoTracking().FirstOrDefaultAsync(
                l => l.Id == lobId && l.TenantId == tenantId && l.IsActive, cancellationToken);
            if (references.Lob is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("lobId", "Line of Business does not exist, is inactive, or belongs to another tenant."), references);

            if (references.Lob.HoldingCompanyId != request.HoldingCompanyId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("lobId", "Line of Business does not belong to the selected Holding Company."), references);
        }

        if (request.OrganisationId is Guid organisationId)
        {
            references.Organisation = await _db.Organisations.AsNoTracking().FirstOrDefaultAsync(
                o => o.Id == organisationId && o.TenantId == tenantId && o.IsActive, cancellationToken);
            if (references.Organisation is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("organisationId", "Organisation does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.SubDepartmentId is Guid subDepartmentId)
        {
            references.SubDepartment = await _db.SubDepartments.AsNoTracking().FirstOrDefaultAsync(
                s => s.Id == subDepartmentId && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (references.SubDepartment is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subDepartmentId", "Sub Department does not exist, is inactive, or belongs to another tenant."), references);

            if (references.SubDepartment.DepartmentId != request.DepartmentId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subDepartmentId", "Sub Department does not belong to the selected Department."), references);
        }

        if (request.SectionId is Guid sectionId)
        {
            references.Section = await _db.Sections.AsNoTracking().FirstOrDefaultAsync(
                s => s.Id == sectionId && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (references.Section is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("sectionId", "Section does not exist, is inactive, or belongs to another tenant."), references);

            if (references.Section.SubDepartmentId != request.SubDepartmentId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("sectionId", "Section does not belong to the selected Sub Department."), references);
        }

        if (request.SubSectionId is Guid subSectionId)
        {
            references.SubSection = await _db.SubSections.AsNoTracking().FirstOrDefaultAsync(
                s => s.Id == subSectionId && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (references.SubSection is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subSectionId", "Sub Section does not exist, is inactive, or belongs to another tenant."), references);

            if (references.SubSection.SectionId != request.SectionId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subSectionId", "Sub Section does not belong to the selected Section."), references);
        }

        if (request.FunctionId is Guid functionId)
        {
            references.Function = await _db.Functions.AsNoTracking().FirstOrDefaultAsync(
                f => f.Id == functionId && f.TenantId == tenantId && f.IsActive, cancellationToken);
            if (references.Function is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("functionId", "Function does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.SubFunctionId is Guid subFunctionId)
        {
            references.SubFunction = await _db.SubFunctions.AsNoTracking().FirstOrDefaultAsync(
                s => s.Id == subFunctionId && s.TenantId == tenantId && s.IsActive, cancellationToken);
            if (references.SubFunction is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subFunctionId", "Sub Function does not exist, is inactive, or belongs to another tenant."), references);

            if (references.SubFunction.FunctionId != request.FunctionId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("subFunctionId", "Sub Function does not belong to the selected Function."), references);
        }

        if (request.GradeId is Guid gradeId)
        {
            references.Grade = await _db.Grades.AsNoTracking().FirstOrDefaultAsync(
                g => g.Id == gradeId && g.TenantId == tenantId && g.IsActive, cancellationToken);
            if (references.Grade is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("gradeId", "Grade does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.EmployeeTypeId is Guid employeeTypeId)
        {
            references.EmployeeType = await _db.EmployeeTypes.AsNoTracking().FirstOrDefaultAsync(
                e => e.Id == employeeTypeId && e.TenantId == tenantId && e.IsActive, cancellationToken);
            if (references.EmployeeType is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("employeeTypeId", "Employee Type does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.CountryLocationId is Guid countryId)
        {
            references.Country = await _db.Countries.AsNoTracking().FirstOrDefaultAsync(
                c => c.Id == countryId && c.IsActive, cancellationToken);
            if (references.Country is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("countryLocationId", "Country does not exist or is inactive."), references);
        }

        if (request.WorkLocationId is Guid workLocationId)
        {
            references.WorkLocation = await _db.WorkLocations.AsNoTracking().FirstOrDefaultAsync(
                w => w.Id == workLocationId && w.TenantId == tenantId && w.IsActive, cancellationToken);
            if (references.WorkLocation is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("workLocationId", "Work Location does not exist, is inactive, or belongs to another tenant."), references);

            // WorkLocation currently has no CountryId in the schema. Country existence and tenant ownership
            // are enforced here; validating the relationship itself requires a separately approved schema change.
        }

        if (request.CostCenterId is Guid costCenterId)
        {
            references.CostCenter = await _db.CostCenters.AsNoTracking().FirstOrDefaultAsync(
                c => c.Id == costCenterId && c.TenantId == tenantId && c.IsActive, cancellationToken);
            if (references.CostCenter is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("costCenterId", "Cost Center does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.PositionChangeReasonId is Guid positionChangeReasonId)
        {
            references.PositionChangeReason = await _db.PositionChangeReasons.AsNoTracking().FirstOrDefaultAsync(
                p => p.Id == positionChangeReasonId && p.TenantId == tenantId && p.IsActive, cancellationToken);
            if (references.PositionChangeReason is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("positionChangeReasonId", "Position Change Reason does not exist, is inactive, or belongs to another tenant."), references);
        }

        if (request.ManagerId is Guid managerId)
        {
            if (managerId == employeeId)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("managerId", "An employee cannot be their own manager."), references);

            references.Manager = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(
                m => m.Id == managerId && m.TenantId == tenantId && m.Status == EmployeeStatus.Active,
                cancellationToken);
            if (references.Manager is null)
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("managerId", "Manager employee does not exist, is inactive, or belongs to another tenant."), references);

            var managerHistory = await _db.EmployeeEmploymentHistory.AsNoTracking()
                .Where(h => h.TenantId == tenantId && h.EmployeeId == managerId && !h.IsSuperseded &&
                            h.EffectiveFrom <= request.EffectiveFrom &&
                            (h.EffectiveTo == null || h.EffectiveTo >= request.EffectiveFrom))
                .ToListAsync(cancellationToken);
            if (managerHistory.Count == 0 || managerHistory.Any(h => h.EmploymentStatus != EmployeeStatus.Active))
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("managerId", "Manager is not actively employed on the effective date."), references);
            if (managerHistory.Count > 1)
                return (Result<EmployeeEmploymentHistoryDto>.Conflict("Manager has overlapping employment records on the effective date."), references);

            if (await WouldCreateManagerCycleAsync(employeeId, managerId, tenantId, request.EffectiveFrom, cancellationToken))
                return (Result<EmployeeEmploymentHistoryDto>.Invalid("managerId", "The selected manager would create a reporting cycle."), references);
        }

        return (null, references);
    }

    private async Task<bool> WouldCreateManagerCycleAsync(
        Guid employeeId,
        Guid managerId,
        Guid tenantId,
        DateOnly asOfDate,
        CancellationToken cancellationToken)
    {
        // A future change can make an otherwise valid graph circular later. Check the proposed date and
        // every known effective-date boundary after it, not just the first date in the command.
        var dates = await _db.EmployeeEmploymentHistory.AsNoTracking()
            .Where(h => h.TenantId == tenantId && !h.IsSuperseded && h.EffectiveFrom >= asOfDate)
            .Select(h => h.EffectiveFrom)
            .Distinct()
            .ToListAsync(cancellationToken);
        dates.Add(asOfDate);

        foreach (var date in dates.Distinct().Order())
        {
            if (await WouldCreateManagerCycleAtDateAsync(employeeId, managerId, tenantId, date, cancellationToken))
                return true;
        }

        return false;
    }

    private async Task<bool> WouldCreateManagerCycleAtDateAsync(
        Guid employeeId,
        Guid managerId,
        Guid tenantId,
        DateOnly asOfDate,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid> { employeeId };
        Guid? currentId = managerId;

        while (currentId.HasValue)
        {
            if (!visited.Add(currentId.Value))
                return true;

            var managerIds = await _db.EmployeeEmploymentHistory.AsNoTracking()
                .Where(h => h.EmployeeId == currentId.Value && h.TenantId == tenantId && !h.IsSuperseded &&
                            h.EffectiveFrom <= asOfDate &&
                            (h.EffectiveTo == null || h.EffectiveTo >= asOfDate))
                .Select(h => h.ManagerId)
                .ToListAsync(cancellationToken);
            if (managerIds.Count > 1)
                return true;
            currentId = managerIds.SingleOrDefault();
        }

        return false;
    }

    /// <summary>
    /// Eager-loads every master / reporting navigation so the code+name display fields in
    /// <see cref="MapToDto"/> resolve. Doing this in the query keeps the projection translatable —
    /// EF cannot translate a custom method call inside <c>Select</c>.
    /// </summary>
    private static IQueryable<EmployeeEmploymentHistory> IncludeWithMasters(
        IQueryable<EmployeeEmploymentHistory> query) =>
        query
            .Include(e => e.HoldingCompany)
            .Include(e => e.Lob)
            .Include(e => e.Organisation)
            .Include(e => e.Department)
            .Include(e => e.SubDepartment)
            .Include(e => e.Section)
            .Include(e => e.SubSection)
            .Include(e => e.Function)
            .Include(e => e.SubFunction)
            .Include(e => e.Grade)
            .Include(e => e.Designation)
            .Include(e => e.EmployeeType)
            .Include(e => e.CountryLocation)
            .Include(e => e.WorkLocation)
            .Include(e => e.CostCenter)
            .Include(e => e.Manager)
            .Include(e => e.PositionChangeReason);

    private async Task<bool> EmployeeExistsAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        return await _db.Employees.AsNoTracking().AnyAsync(e => e.Id == employeeId, cancellationToken);
    }

    private static EmployeeEmploymentHistoryDto MapToDto(EmployeeEmploymentHistory e) =>
        new(e.Id, e.EmployeeId, e.EffectiveFrom, e.EffectiveTo,
            e.RevisionNumber, e.IsSuperseded, e.SupersededAtUtc,

            // Organizational FK references + display names from navigation properties
            e.HoldingCompanyId, e.HoldingCompany?.Code, e.HoldingCompany?.Name,
            e.LobId, e.Lob?.Code, e.Lob?.Name,
            e.OrganisationId, e.Organisation?.Code, e.Organisation?.Name,
            e.DepartmentId, e.Department?.Code, e.DepartmentName ?? e.Department?.Name,
            e.SubDepartmentId, e.SubDepartment?.Code, e.SubDepartment?.Name,
            e.SectionId, e.Section?.Code, e.Section?.Name,
            e.SubSectionId, e.SubSection?.Code, e.SubSection?.Name,
            e.FunctionId, e.Function?.Code, e.Function?.Name,
            e.SubFunctionId, e.SubFunction?.Code, e.SubFunction?.Name,

            // Job classification
            e.GradeId, e.Grade?.Code, e.Grade?.Name,
            e.DesignationId, e.Designation?.Code, e.DesignationName ?? e.Designation?.Name,
            e.EmployeeTypeId, e.EmployeeType?.Code, e.EmployeeType?.Name,

            // Location
            e.CountryLocationId, e.CountryLocation?.Code, e.CountryLocation?.Name,
            e.WorkLocationId, e.WorkLocation?.Code, e.WorkLocation?.Name,

            // Cost center
            e.CostCenterId, e.CostCenter?.Code, e.CostCenter?.Name,

            // Reporting
            e.ManagerId, e.ManagerCode ?? e.Manager?.EmployeeCode,
            e.ManagerName ?? (e.Manager is not null ? EmployeeFullName(e.Manager) : null),

            // Change metadata
            e.PositionChangeReasonId, e.PositionChangeReason?.Code, e.PositionChangeReason?.Name,
            e.ChangeReason, e.ChangeReasonDescription,

            // Snapshot fields
            e.BusinessRole, e.GradeLevel, e.CareerGroup, e.EmploymentType, e.EmploymentStatus,

            // Audit
            e.CreatedBy, e.CreatedDate, e.ModifiedDate);

    private static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? NormalizePeriodUnit(string? value) =>
        Normalize(value)?.ToLowerInvariant() switch
        {
            "day" or "days" => "Days",
            "month" or "months" => "Months",
            "year" or "years" => "Years",
            null => null,
            _ => Normalize(value)
        };

    private static string EmployeeFullName(Employee employee) =>
        string.Join(" ", new[] { employee.FirstName, employee.MiddleName, employee.LastName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));

    private bool HasEmploymentChangePermission() =>
        _authorization?.HasAnyPermission(Permissions.EmploymentHistory.Change) == true;

    private async Task SynchronizeCurrentSupervisorAsync(
        Guid employeeId,
        Guid tenantId,
        Guid? managerId,
        Employee? manager,
        CancellationToken cancellationToken)
    {
        var supervisor = await _db.EmployeeSupervisors.FirstOrDefaultAsync(
            s => s.TenantId == tenantId && s.EmployeeId == employeeId,
            cancellationToken);

        // Do not create a supervisor row as a side effect of an employment change. The
        // employment history remains the source of truth, and Supervisor Details can create
        // its compatibility row through its existing upsert flow when needed.
        if (supervisor is null)
            return;

        supervisor.L1ManagerId = managerId;
        supervisor.L1ManagerCode = manager?.EmployeeCode;
        supervisor.L1ManagerName = manager is null ? null : EmployeeFullName(manager);
        supervisor.ModifiedDate = DateTime.UtcNow;
    }

    private sealed class EmploymentReferences
    {
        public HoldingCompany? HoldingCompany { get; set; }
        public Lob? Lob { get; set; }
        public Organisation? Organisation { get; set; }
        public Department? Department { get; set; }
        public SubDepartment? SubDepartment { get; set; }
        public Section? Section { get; set; }
        public SubSection? SubSection { get; set; }
        public Function? Function { get; set; }
        public SubFunction? SubFunction { get; set; }
        public Grade? Grade { get; set; }
        public Designation? Designation { get; set; }
        public EmployeeType? EmployeeType { get; set; }
        public Country? Country { get; set; }
        public WorkLocation? WorkLocation { get; set; }
        public CostCenter? CostCenter { get; set; }
        public Employee? Manager { get; set; }
        public PositionChangeReason? PositionChangeReason { get; set; }
    }

}
