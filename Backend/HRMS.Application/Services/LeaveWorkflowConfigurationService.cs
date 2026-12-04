using System.Data;
using System.Text.Json;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Leave;
using HRMS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace HRMS.Application.Services;

public sealed class LeaveWorkflowConfigurationService(IHrmsDbContext db, ITenantContext tenant, TimeProvider clock,
    LeaveWorkflowRoleResolver roles)
{
    public async Task<Result<LeaveWorkflowSettingsDto>> GetSettingsAsync(CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId)
            return Result<LeaveWorkflowSettingsDto>.Unauthorized("An authenticated tenant is required.");

        var versions = await db.LeaveWorkflowVersions.AsNoTracking().Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.Code).ThenByDescending(x => x.VersionNumber).ToListAsync(ct);
        var assignments = await db.LeaveWorkflowAssignments.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var policies = await db.LeavePolicies.AsNoTracking().Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.Name).Select(x => new { x.Id, x.Code, x.Name }).ToListAsync(ct);
        var types = await db.LeaveTypes.AsNoTracking().Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.Name).Select(x => new { x.Id, x.Code, x.Name }).ToListAsync(ct);
        var byTarget = assignments.Where(x => x.Slot == "").ToDictionary(x => (x.Target, x.TargetId), x => (Guid?)x.VersionId);
        return Result<LeaveWorkflowSettingsDto>.Success(new(versions.Where(IsPublished).Select(ToDto).ToArray(),
            policies.Select(x => new LeaveWorkflowTargetDto(x.Id, x.Code, x.Name, byTarget.GetValueOrDefault((LeaveWorkflowTarget.Policy, x.Id)))).ToArray(),
            types.Select(x => new LeaveWorkflowTargetDto(x.Id, x.Code, x.Name, byTarget.GetValueOrDefault((LeaveWorkflowTarget.LeaveType, x.Id)))).ToArray())
        {
            Assignments = assignments.Select(x => new LeaveWorkflowAssignmentDto(x.Id, x.Target, x.TargetId, x.VersionId, x.Priority)).ToArray(),
            Drafts = versions.Where(x => !IsPublished(x)).Select(ReadDraft).ToArray(),
            Roles = await roles.CatalogAsync(tenantId, ct)
        });
    }

    public Task<Result<LeaveWorkflowVersionDto>> PublishAsync(PublishLeaveWorkflow input, CancellationToken ct) =>
        BuildVersionAsync(input, null, false, ct);

    public Task<Result<LeaveWorkflowVersionDto>> PublishAssignedAsync(PublishAssignedLeaveWorkflow input, bool review, CancellationToken ct) =>
        BuildVersionAsync(input.Workflow, input, review, ct);

    public async Task<Result<LeaveWorkflowDraftDto>> SaveDraftAsync(SaveLeaveWorkflowDraft input, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is null)
            return Result<LeaveWorkflowDraftDto>.Unauthorized("An authenticated tenant and account are required.");
        var configuration = input.Configuration;
        var code = configuration.Workflow.Code.Trim().ToUpperInvariant();
        var name = configuration.Workflow.Name.Trim();
        if (!IsValidCode(code) || name.Length is < 1 or > 120)
            return Result<LeaveWorkflowDraftDto>.Invalid("name", "Enter a workflow name of at most 120 characters and a valid workflow code.");
        if (!Enum.IsDefined(configuration.Target) || configuration.TargetId != Guid.Empty &&
            !await TargetExistsAsync(tenantId, configuration.Target, configuration.TargetId, ct))
            return Result<LeaveWorkflowDraftDto>.NotFound("The leave policy or leave type was not found.");

        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var versions = db.LeaveWorkflowVersions.Where(x => x.TenantId == tenantId && x.Code == code);
        var entity = await versions.SingleOrDefaultAsync(x => x.VersionNumber == LeaveWorkflowVersion.DraftVersionNumber, ct);
        var saved = entity is null ? null : ReadDraft(entity);
        if (saved?.Revision != input.Revision)
            return Result<LeaveWorkflowDraftDto>.Conflict("The draft changed. Reload the workflow before saving again.");

        var sourceId = saved is null ? input.SourceVersionId : saved.SourceVersionId;
        var assignmentId = saved is null ? configuration.ReplaceAssignmentId : saved.Configuration.ReplaceAssignmentId;
        if (entity is null)
        {
            if (sourceId is Guid source)
            {
                if (!await versions.AnyAsync(x => x.Id == source && x.VersionNumber > LeaveWorkflowVersion.DraftVersionNumber, ct) ||
                    assignmentId is Guid assignment && !await db.LeaveWorkflowAssignments.AnyAsync(
                        x => x.TenantId == tenantId && x.Id == assignment && x.VersionId == source, ct))
                    return Result<LeaveWorkflowDraftDto>.Conflict("The published workflow or assignment changed. Reopen it from the list.");
            }
            else if (assignmentId.HasValue || await versions.AnyAsync(ct))
                return Result<LeaveWorkflowDraftDto>.Conflict("A workflow with this code already exists. Reopen it from the list.");

            entity = new() { Id = Guid.NewGuid(), TenantId = tenantId, Code = code, VersionNumber = LeaveWorkflowVersion.DraftVersionNumber };
            db.LeaveWorkflowVersions.Add(entity);
        }
        entity.Name = name;
        var draft = new LeaveWorkflowDraftDto(entity.Id, Guid.NewGuid(),
            configuration with { Workflow = configuration.Workflow with { Code = code, Name = name }, ReplaceAssignmentId = assignmentId }, sourceId);
        // Version zero reserves one editable draft per workflow. Only positive versions can be assigned.
        entity.Sequence = JsonSerializer.Serialize(draft);
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Result<LeaveWorkflowDraftDto>.Conflict("The draft changed. Reload the workflow before saving again.");
        }
        return Result<LeaveWorkflowDraftDto>.Success(draft);
    }

    public async Task<Result<LeaveWorkflowVersionDto>> PublishDraftAsync(Guid draftId, Guid revision, bool review, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is null)
            return Result<LeaveWorkflowVersionDto>.Unauthorized("An authenticated tenant and account are required.");
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var entity = await db.LeaveWorkflowVersions.SingleOrDefaultAsync(x =>
            x.TenantId == tenantId && x.Id == draftId && x.VersionNumber == LeaveWorkflowVersion.DraftVersionNumber, ct);
        if (entity is null) return Result<LeaveWorkflowVersionDto>.NotFound("The workflow draft was not found.");
        var draft = ReadDraft(entity);
        if (draft.Revision != revision)
            return Result<LeaveWorkflowVersionDto>.Conflict("The draft changed. Reload it before reviewing or publishing.");

        var source = draft.SourceVersionId is Guid sourceId
            ? await db.LeaveWorkflowVersions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == sourceId, ct)
            : null;
        var config = draft.Configuration;
        if (config.ReplaceAssignmentId is Guid assignmentId && !await db.LeaveWorkflowAssignments.AnyAsync(x =>
            x.TenantId == tenantId && x.Id == assignmentId && x.VersionId == draft.SourceVersionId, ct))
            return Result<LeaveWorkflowVersionDto>.Conflict("The active assignment changed. Review the published workflow before updating it.");
        if (config.ReplaceAssignmentId is null &&
            (await db.LeaveWorkflowVersions.AnyAsync(x => x.TenantId == tenantId && x.Code == entity.Code &&
                x.VersionNumber > (source == null ? 0 : source.VersionNumber), ct) ||
             source != null && await db.LeaveWorkflowAssignments.AnyAsync(x => x.TenantId == tenantId && x.VersionId == source.Id, ct)))
            return Result<LeaveWorkflowVersionDto>.Conflict("A version was published or assigned while this draft was open.");

        var result = await BuildVersionAsync(config.Workflow, config, review, ct, entity, source);
        if (result.Succeeded && !review) await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<Result<LeaveWorkflowVersionDto>> BuildVersionAsync(PublishLeaveWorkflow input,
        PublishAssignedLeaveWorkflow? assignment, bool review, CancellationToken ct,
        LeaveWorkflowVersion? draft = null, LeaveWorkflowVersion? source = null)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is not Guid userId)
            return Result<LeaveWorkflowVersionDto>.Unauthorized("An authenticated tenant and account are required.");
        var code = input.Code?.Trim().ToUpperInvariant() ?? "";
        var name = input.Name?.Trim() ?? "";
        if (!IsValidCode(code))
            return Result<LeaveWorkflowVersionDto>.Invalid("code", "Use 1 to 40 letters, numbers, hyphens, or underscores.");
        if (name.Length is < 1 or > 120)
            return Result<LeaveWorkflowVersionDto>.Invalid("name", "Enter a workflow name of at most 120 characters.");
        var definitions = new List<LeaveWorkflowApprover>();
        if (input.ApproverSteps is not null)
        {
            if (input.Steps?.Count > 0 || input.ApproverSteps.Count == 0)
                return Result<LeaveWorkflowVersionDto>.Invalid("approverSteps", "Select at least one approver step using one input format.");

            var catalog = (await roles.CatalogAsync(tenantId, ct)).ToDictionary(x => x.Id);
            var legacyKinds = source is null ? [] : Steps(source).Select(x => x.Kind).ToHashSet();
            foreach (var step in input.ApproverSteps)
            {
                if (step is null)
                    return Result<LeaveWorkflowVersionDto>.Invalid("approverSteps", "Every step needs an approver source.");
                if (step.Kind <= LeaveApproverKind.SuperAdmin && legacyKinds.Contains(step.Kind) &&
                    step == new LeaveWorkflowApprover(step.Kind))
                {
                    definitions.Add(step);
                    continue;
                }
                if (step.Kind == LeaveApproverKind.ReportingManagerLevel && step.ManagerLevel is >= 1 and <= 5 && step.RoleId is null &&
                    step.Mode is null && step.NamedUserId is null)
                {
                    definitions.Add(new(step.Kind, ManagerLevel: step.ManagerLevel));
                    continue;
                }
                if (step.Kind != LeaveApproverKind.TenantRole || step.ManagerLevel is not null || step.RoleId is not int roleId ||
                    !catalog.TryGetValue(roleId, out var role) || !ValidRoleSelection(step, role))
                    return Result<LeaveWorkflowVersionDto>.Invalid("approverSteps", "Choose a reporting level or a visible tenant role with a valid approver selection.");
                definitions.Add(step with { RoleName = role.Name });
            }
        }
        else
        {
            if (input.Steps is null || input.Steps.Count is < 1 or > 6 ||
                input.Steps.Any(x => !Enum.IsDefined(x) || x > LeaveApproverKind.SuperAdmin) ||
                input.Steps.Distinct().Count() != input.Steps.Count)
                return Result<LeaveWorkflowVersionDto>.Invalid("steps", "Select a valid legacy sequence or provide configurable approver steps.");
            definitions.AddRange(input.Steps.Select(x => new LeaveWorkflowApprover(x)));
        }

        await using var transaction = assignment is not null && !review && draft is null
            ? await db.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        IReadOnlyList<LeaveApplicability> groups = [];
        LeaveWorkflowAssignment? current = null;
        if (assignment is not null)
        {
            if (!await TargetExistsAsync(tenantId, assignment.Target, assignment.TargetId, ct))
                return Result<LeaveWorkflowVersionDto>.NotFound("The leave policy or leave type was not found.");

            var errors = LeaveApplicability.ValidateRequests(assignment.Groups);
            if (errors.Count == 0)
            {
                groups = assignment.Groups.Select(LeaveApplicability.FromRequest).ToArray();
                errors = await LeaveApplicability.ValidateGroupsAsync(db, groups, tenantId, ct);
            }
            if (errors.Count > 0)
                return Result<LeaveWorkflowVersionDto>.Invalid(errors[0].Message, errors);
            if (groups.Any(group => group.Specificity == 0)) groups = [];

            var assigned = await TargetAssignments(tenantId, assignment.Target, assignment.TargetId)
                .Include(x => x.Version).ToListAsync(ct);
            current = assignment.ReplaceAssignmentId is Guid replaceId
                ? await db.LeaveWorkflowAssignments.Include(x => x.Version).SingleOrDefaultAsync(x =>
                    x.TenantId == tenantId && x.Id == replaceId && x.Version.Code == code, ct)
                : assigned.SingleOrDefault(x => x.Slot == code);
            if (assignment.ReplaceAssignmentId.HasValue && current is null)
                return Result<LeaveWorkflowVersionDto>.Conflict("The assignment changed. Reload and copy its current version before trying again.");
            if (current is not null && (current.Target != assignment.Target || current.TargetId != assignment.TargetId) &&
                assigned.Any(x => x.Slot == code))
                return Result<LeaveWorkflowVersionDto>.Conflict("This workflow already has an assignment for the selected target.");

            var conflict = FindConflict(assigned, current, assignment.Priority ?? 0, groups);
            if (conflict is not null)
                return Result<LeaveWorkflowVersionDto>.Conflict(conflict);
        }

        var number = await db.LeaveWorkflowVersions.Where(x => x.TenantId == tenantId && x.Code == code)
            .MaxAsync(x => (int?)x.VersionNumber, ct) ?? 0;
        var version = new LeaveWorkflowVersion
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Code = code, Name = name, VersionNumber = number + 1,
            Sequence = JsonSerializer.Serialize(definitions), PublishedByUserId = userId, CreatedDate = clock.GetUtcNow().UtcDateTime,
            ApplicabilityJson = assignment is null ? null : JsonSerializer.Serialize(groups.Select(ToGroupRequest))
        };
        if (review) return Result<LeaveWorkflowVersionDto>.Success(ToDto(version));

        db.LeaveWorkflowVersions.Add(version);
        if (draft is not null) db.LeaveWorkflowVersions.Remove(draft);
        if (assignment is not null)
        {
            if (current is null)
            {
                current = new() { Id = Guid.NewGuid(), TenantId = tenantId, Target = assignment.Target, TargetId = assignment.TargetId, Slot = code };
                db.LeaveWorkflowAssignments.Add(current);
            }
            if (current.Target != assignment.Target || current.TargetId != assignment.TargetId)
            {
                current.Target = assignment.Target;
                current.TargetId = assignment.TargetId;
                current.Slot = code;
            }
            current.Priority = assignment.Priority ?? 0;
            current.Version = version;
            current.VersionId = version.Id;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Result<LeaveWorkflowVersionDto>.Conflict("The workflow changed while publishing. Reload and review it before retrying.");
        }
        return Result<LeaveWorkflowVersionDto>.Success(ToDto(version));
    }

    public async Task<Result<bool>> AssignAsync(AssignLeaveWorkflow input, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenant.UserId is null)
            return Result<bool>.Unauthorized("An authenticated tenant and account are required.");
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await TargetExistsAsync(tenantId, input.Target, input.TargetId, ct))
            return Result<bool>.NotFound("The leave policy or leave type was not found.");

        var assignments = await TargetAssignments(tenantId, input.Target, input.TargetId)
            .Include(x => x.Version).ToListAsync(ct);
        var assignment = assignments.SingleOrDefault(x => input.AssignmentId is Guid id ? x.Id == id : x.Slot == "");
        if (input.AssignmentId.HasValue && assignment is null)
            return Result<bool>.NotFound("The assignment was not found.");

        if (input.VersionId is not Guid selected)
        {
            if (assignment is not null) db.LeaveWorkflowAssignments.Remove(assignment);
        }
        else
        {
            var version = await db.LeaveWorkflowVersions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == selected &&
                x.VersionNumber > LeaveWorkflowVersion.DraftVersionNumber, ct);
            if (version is null)
                return Result<bool>.NotFound("The published workflow version was not found.");
            if (version.ApplicabilityJson is not null && (assignment is null || assignment.Slot == ""))
                return Result<bool>.Invalid("versionId", "Use the workflow editor to publish and assign a version with employee applicability.");
            var conflict = FindConflict(assignments, assignment, assignment?.Priority ?? 0, Groups(version));
            if (conflict is not null) return Result<bool>.Conflict(conflict);
            if (assignment is null)
            {
                assignment = new() { Id = Guid.NewGuid(), TenantId = tenantId, Target = input.Target, TargetId = input.TargetId };
                db.LeaveWorkflowAssignments.Add(assignment);
            }
            assignment.Version = version;
            assignment.VersionId = selected;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Result<bool>.Conflict("The workflow assignment changed. Reload it before retrying.");
        }
        return Result<bool>.Success(true);
    }

    private Task<bool> TargetExistsAsync(Guid tenantId, LeaveWorkflowTarget target, Guid targetId, CancellationToken ct) => target switch
    {
        LeaveWorkflowTarget.Policy => db.LeavePolicies.AnyAsync(x => x.TenantId == tenantId && x.Id == targetId, ct),
        LeaveWorkflowTarget.LeaveType => db.LeaveTypes.AnyAsync(x => x.TenantId == tenantId && x.Id == targetId, ct),
        _ => Task.FromResult(false)
    };

    private IQueryable<LeaveWorkflowAssignment> TargetAssignments(Guid tenantId, LeaveWorkflowTarget target, Guid targetId) =>
        db.LeaveWorkflowAssignments.Where(x => x.TenantId == tenantId && x.Target == target && x.TargetId == targetId);

    private static string? FindConflict(IEnumerable<LeaveWorkflowAssignment> assignments, LeaveWorkflowAssignment? current,
        int priority, IReadOnlyList<LeaveApplicability> groups)
    {
        foreach (var assigned in assignments.Where(x => x.Id != current?.Id && x.Priority == priority))
        {
            var other = Groups(assigned.Version);
            if (groups.Count == 0 || other.Count == 0 || groups.Any(group => other.Any(candidate =>
                group.Values.All(field => !candidate.Values.TryGetValue(field.Key, out var ids) || field.Value.Intersect(ids).Any()) &&
                (!group.Gender.HasValue || !candidate.Gender.HasValue || group.Gender == candidate.Gender))))
                return $"This selection overlaps '{assigned.Version.Name}' at priority {priority}. Change the filters or set a different priority.";
        }
        return null;
    }

    internal static IReadOnlyList<LeaveApplicability> Groups(LeaveWorkflowVersion version) =>
        version.ApplicabilityJson is null ? [] :
            (JsonSerializer.Deserialize<LeaveApplicabilityGroupRequest[]>(version.ApplicabilityJson) ?? [])
                .Select(LeaveApplicability.FromRequest).ToArray();

    private static LeaveApplicabilityGroupRequest ToGroupRequest(LeaveApplicability group) =>
        new() { SelectedValues = group.Values.ToDictionary(), Gender = group.Gender };

    private static bool IsValidCode(string code) =>
        code.Length is >= 1 and <= 40 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool IsPublished(LeaveWorkflowVersion version) => version.VersionNumber > LeaveWorkflowVersion.DraftVersionNumber;

    private static LeaveWorkflowDraftDto ReadDraft(LeaveWorkflowVersion version) =>
        JsonSerializer.Deserialize<LeaveWorkflowDraftDto>(version.Sequence) ??
        throw new InvalidOperationException("The saved workflow draft is invalid.");

    private static bool ValidRoleSelection(LeaveWorkflowApprover step, LeaveWorkflowRoleDto role) =>
        step.Mode switch
        {
            LeaveRoleApproverMode.AnyEligible => step.NamedUserId is null,
            LeaveRoleApproverMode.NamedApprover => role.NamedApprovers.Any(x => x.UserId == step.NamedUserId),
            _ => false
        };

    internal static IReadOnlyList<LeaveWorkflowApprover> Steps(LeaveWorkflowVersion version) =>
        version.Sequence.StartsWith('[')
            ? JsonSerializer.Deserialize<LeaveWorkflowApprover[]>(version.Sequence) ?? throw new InvalidOperationException("Workflow steps are missing.")
            : version.Sequence.Split(',').Select(x => new LeaveWorkflowApprover(Enum.Parse<LeaveApproverKind>(x))).ToArray();

    internal static LeaveWorkflowApprover DescribeLegacy(LeaveApproverKind kind) => kind switch
    {
        LeaveApproverKind.L1Manager => new(LeaveApproverKind.ReportingManagerLevel, ManagerLevel: 1),
        LeaveApproverKind.L2Manager => new(LeaveApproverKind.ReportingManagerLevel, ManagerLevel: 2),
        _ => new(kind)
    };

    private static LeaveWorkflowVersionDto ToDto(LeaveWorkflowVersion x)
    {
        var definitions = Steps(x);
        return new(x.Id, x.Code, x.Name, x.VersionNumber,
            definitions.Select(step => step.Kind).Where(kind => kind <= LeaveApproverKind.SuperAdmin).ToArray())
        {
            Groups = Groups(x).Select(ToGroupRequest).ToArray(),
            ApproverSteps = definitions.Select(step => step.Kind <= LeaveApproverKind.SuperAdmin ? DescribeLegacy(step.Kind) : step).ToArray()
        };
    }
}
