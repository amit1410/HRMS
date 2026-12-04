using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Auth;
using HRMS.Application.DTOs.Leave;
using HRMS.Application.DTOs.Roles;
using HRMS.Application.Security;
using HRMS.Application.Services;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.Tests;

public sealed class LeaveWorkflowHttpTests(HrmsApiFactory factory) : IClassFixture<HrmsApiFactory>
{
    private const string TestPassword = "Local-Test-Leave-Workflow!42";
    private const string Routes = "/api/leave-approval-workflows";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Real_http_submission_hands_off_L1_to_explicit_L2_and_final_approval_consumes_once()
    {
        var f = await SetupAsync();
        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        using var l1 = await SignInAsync(f, "l1");
        using var l2 = await SignInAsync(f, "l2");
        var type = await PublishAsync(admin, "TYPE", [LeaveApproverKind.HRBP]);
        await AssignAsync(admin, LeaveWorkflowTarget.LeaveType, f.Type, type.Id);
        var policy = await PublishAsync(admin, "MANAGERS", [LeaveApproverKind.L1Manager, LeaveApproverKind.L2Manager]);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            (await db.LeaveWorkflowVersions.SingleAsync(x => x.Id == policy.Id)).Sequence = "L1Manager,L2Manager";
            await db.SaveChangesAsync();
        });
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, policy.Id);
        var settings = await ReadAsync<LeaveWorkflowSettingsDto>(await admin.GetAsync($"{Routes}/settings"));
        Assert.Equal(policy.Id, Assert.Single(settings.Policies, x => x.Id == f.Policy).VersionId);
        Assert.Equal(new[] { LeaveApproverKind.L1Manager, LeaveApproverKind.L2Manager },
            Assert.Single(settings.Versions, x => x.Id == policy.Id).Steps);
        Assert.Empty(await ReadAsync<List<LeaveWorkflowIssue>>(await admin.GetAsync($"{Routes}/issues")));
        var id = await SubmitAsync(owner, f, f.Start);
        var submitted = await OwnAsync(owner, id);
        Assert.All(submitted.ApprovalSteps, step => Assert.Equal(policy.Id, step.VersionId));
        var first = submitted.ApprovalSteps[0];
        var second = submitted.ApprovalSteps[1];
        Assert.Equal(LeaveApprovalStepStatus.Active, first.Status);
        Assert.Empty((await InboxAsync(l2)).Items);
        Assert.Equal(HttpStatusCode.NotFound, (await l2.GetAsync($"{Routes}/inbox/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(l2, id, second.Id, "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(owner, id, first.Id, "approve")).StatusCode);

        var newer = await PublishAsync(admin, "MANAGERS", [LeaveApproverKind.HRBP, LeaveApproverKind.CHRO]);
        Assert.Equal(2, newer.Version);
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, newer.Id);
        Assert.Equal(id, Assert.Single((await InboxAsync(l1)).Items).RequestId);
        var concurrent = await Task.WhenAll(DecideAsync(l1, id, first.Id, "approve"), DecideAsync(l1, id, first.Id, "approve"));
        Assert.Single(concurrent, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(concurrent, x => x.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(LeaveRequestStatus.PendingApproval, (await OwnAsync(owner, id)).Status);
        Assert.Empty((await InboxAsync(l1)).Items);
        Assert.Equal(id, Assert.Single((await InboxAsync(l2)).Items).RequestId);
        var l2Detail = await ReadAsync<LeaveApprovalDetailDto>(await l2.GetAsync($"{Routes}/inbox/{id}"));
        Assert.Equal(LeaveApprovalStepStatus.Active, l2Detail.ApprovalSteps[1].Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(l2, id, second.Id, "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(l2, id, second.Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(owner, id)).Status);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            Assert.Single(await db.LeaveBalanceTransactions.Where(x => x.LeaveRequestId == id && x.TransactionType == LeaveBalanceTransactionType.Consumption).ToListAsync());
        });

        var other = await SetupAsync();
        using var otherAdmin = await SignInAsync(other, "admin");
        Assert.Equal(HttpStatusCode.NotFound, (await otherAdmin.GetAsync($"{Routes}/admin/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAdmin.PostAsJsonAsync($"{Routes}/admin/{id}/approve", new LeaveWorkflowDecision(null, "Other tenant"))).StatusCode);
    }

    [Fact]
    public async Task Saved_workflows_publish_independently_and_update_without_rerouting_requests()
    {
        var f = await SetupAsync();
        var finance = Guid.NewGuid();
        var operations = Guid.NewGuid();
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            db.Departments.AddRange(
                new Department { Id = finance, TenantId = f.Tenant, Code = "FIN", Name = "Finance" },
                new Department { Id = operations, TenantId = f.Tenant, Code = "OPS", Name = "Operations" });
            (await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == f.Employees["owner"])).DepartmentId = finance;
            var operationsEmployee = await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == f.Employees["l2"]);
            operationsEmployee.DepartmentId = operations;
            operationsEmployee.ManagerId = f.Employees["l1"];
            db.EmployeeLeaveBalances.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, EmployeeId = operationsEmployee.EmployeeId,
                LeaveTypeId = f.Type, LeavePeriodId = await db.LeavePeriods.Select(x => x.Id).SingleAsync(), GrantedQuantity = 40 });
            await db.SaveChangesAsync();
        });

        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        using var opsOwner = await SignInAsync(f, "l2");
        using var originalApprover = await SignInAsync(f, "l1");
        var financeConfiguration = Configuration("FIN", "Finance Leave Approval", finance);
        var operationsConfiguration = Configuration("OPS", "Operations Leave Approval", operations);
        var financeDraft = await SaveAsync(financeConfiguration);
        var operationsDraft = await SaveAsync(operationsConfiguration);
        var initialSettings = await SettingsAsync();
        Assert.Empty(initialSettings.Versions);
        Assert.Empty(initialSettings.Assignments);
        Assert.Equal(2, initialSettings.Drafts.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"{Routes}/assignments",
            new AssignLeaveWorkflow(LeaveWorkflowTarget.LeaveType, f.Type, financeDraft.Id), Json)).StatusCode);
        var firstFinance = await PublishDraftAsync(financeDraft);
        var firstOperations = await PublishDraftAsync(operationsDraft);
        var original = await SubmitAsync(owner, f, f.Start);
        var originalStep = Assert.Single((await OwnAsync(owner, original)).ApprovalSteps);
        Assert.Equal(firstFinance.Id, originalStep.VersionId);
        var oldOperations = await SubmitAsync(opsOwner, f, f.Start);
        Assert.Equal(firstOperations.Id, Assert.Single((await OwnAsync(opsOwner, oldOperations)).ApprovalSteps).VersionId);

        var oldAssignment = Assert.Single((await SettingsAsync()).Assignments, x => x.VersionId == firstFinance.Id);
        var changes = Configuration("FIN", "Finance Leave Approval Updated", operations, level: 2) with
        {
            ReplaceAssignmentId = oldAssignment.Id
        };
        var edit = await SaveAsync(changes, sourceId: firstFinance.Id);
        var draftSettings = await SettingsAsync();
        Assert.Contains(draftSettings.Assignments, x => x.Id == oldAssignment.Id && x.VersionId == firstFinance.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{Routes}/drafts/{edit.Id}/review",
            new LeaveWorkflowDraftRevision(edit.Revision), Json)).StatusCode);
        edit = await SaveAsync(changes with { Groups = financeConfiguration.Groups }, edit.Revision);
        var updatedFinance = await PublishDraftAsync(edit);
        var settings = await SettingsAsync();
        Assert.Equal(2, settings.Versions.Select(x => x.Code).Distinct().Count());
        Assert.Empty(settings.Drafts);
        Assert.Contains(settings.Assignments, x => x.Id == oldAssignment.Id && x.VersionId == updatedFinance.Id);
        Assert.Contains(settings.Assignments, x => x.VersionId == firstOperations.Id);
        Assert.Equal(2, updatedFinance.Version);
        var currentFinance = await SubmitAsync(owner, f, f.Start.AddDays(1));
        var newFinanceStep = Assert.Single((await OwnAsync(owner, currentFinance)).ApprovalSteps);
        Assert.Equal(updatedFinance.Id, newFinanceStep.VersionId);
        Assert.Equal(2, newFinanceStep.Approver!.ManagerLevel);
        var currentOperations = await SubmitAsync(opsOwner, f, f.Start.AddDays(1));
        Assert.Equal(firstOperations.Id, Assert.Single((await OwnAsync(opsOwner, currentOperations)).ApprovalSteps).VersionId);
        Assert.Equal(firstFinance.Id, Assert.Single((await OwnAsync(owner, original)).ApprovalSteps).VersionId);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(originalApprover, original, originalStep.Id, "approve")).StatusCode);

        PublishAssignedLeaveWorkflow Configuration(string code, string name, Guid department, int level = 1) =>
            new(new(code, name, ApproverSteps: [new(LeaveApproverKind.ReportingManagerLevel, ManagerLevel: level)]),
                LeaveWorkflowTarget.LeaveType, f.Type, [new() { DepartmentId = department }]);
        async Task<LeaveWorkflowDraftDto> SaveAsync(PublishAssignedLeaveWorkflow configuration, Guid? revision = null, Guid? sourceId = null) =>
            await ReadAsync<LeaveWorkflowDraftDto>(await admin.PutAsJsonAsync($"{Routes}/drafts", new SaveLeaveWorkflowDraft(configuration, revision, sourceId), Json));
        async Task<LeaveWorkflowSettingsDto> SettingsAsync() =>
            await ReadAsync<LeaveWorkflowSettingsDto>(await admin.GetAsync($"{Routes}/settings"));
        async Task<LeaveWorkflowVersionDto> PublishDraftAsync(LeaveWorkflowDraftDto draft)
        {
            var revision = new LeaveWorkflowDraftRevision(draft.Revision);
            await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/drafts/{draft.Id}/review", revision, Json));
            return await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/drafts/{draft.Id}/publish", revision, Json));
        }
    }

    [Fact]
    public async Task Employees_eligible_for_the_same_policy_follow_workflow_or_fallback_by_workflow_filters()
    {
        var f = await SetupAsync();
        var finance = Guid.NewGuid();
        var hr = Guid.NewGuid();
        var g5 = Guid.NewGuid();
        var g6 = Guid.NewGuid();
        var holding = Guid.NewGuid();
        var otherHolding = Guid.NewGuid();
        var lob = Guid.NewGuid();
        var tenantAdminId = Guid.NewGuid();
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            db.Users.Add(new() { Id = tenantAdminId, TenantId = f.Tenant, Email = f.Email("tenant-admin"),
                FirstName = "Tenant", LastName = "Admin", IsActive = true,
                PasswordHash = sp.GetRequiredService<IPasswordHasher>().Hash(TestPassword) });
            db.UserRoles.Add(new() { TenantId = f.Tenant, UserId = tenantAdminId, RoleId = SeedData.RoleId(RoleNames.TenantAdmin) });
            db.Departments.AddRange(
                new Department { Id = finance, TenantId = f.Tenant, Code = "FIN", Name = "Finance" },
                new Department { Id = hr, TenantId = f.Tenant, Code = "HR", Name = "HR" });
            db.Grades.AddRange(
                new Grade { Id = g5, TenantId = f.Tenant, Code = "G5", Name = "Grade 5" },
                new Grade { Id = g6, TenantId = f.Tenant, Code = "G6", Name = "Grade 6" });
            db.HoldingCompanies.AddRange(
                new HoldingCompany { Id = holding, TenantId = f.Tenant, Code = "HQ", Name = "Holding Company" },
                new HoldingCompany { Id = otherHolding, TenantId = f.Tenant, Code = "HQ2", Name = "Other Holding Company" });
            db.LinesOfBusiness.Add(new() { Id = lob, TenantId = f.Tenant, Code = "OPS", Name = "Operations", HoldingCompanyId = holding });
            var policyVersion = await db.LeavePolicyVersions.SingleAsync(x => x.LeavePolicyId == f.Policy);
            db.LeavePolicyApplicabilitySets.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant,
                LeavePolicyVersionId = policyVersion.Id, HoldingCompanyId = holding });
            var prior = await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == f.Employees["owner"]);
            prior.HoldingCompanyId = holding;
            prior.DepartmentId = finance;
            prior.GradeId = g5;
            prior.EffectiveTo = f.Start;
            db.EmployeeEmploymentHistory.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, EmployeeId = prior.EmployeeId,
                EffectiveFrom = f.Start.AddDays(1), HoldingCompanyId = holding, DepartmentId = hr,
                GradeId = g6, ManagerId = prior.ManagerId, EmploymentStatus = EmployeeStatus.Active });
            var outsideEmployment = await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == f.Employees["l2"]);
            outsideEmployment.HoldingCompanyId = holding;
            outsideEmployment.DepartmentId = hr;
            outsideEmployment.GradeId = g6;
            outsideEmployment.ManagerId = f.Employees["l1"];
            db.UserRoles.Add(new() { TenantId = f.Tenant, UserId = f.Users["l1"], RoleId = SeedData.RoleId(RoleNames.Manager) });
            var periodId = await db.LeavePeriods.Select(x => x.Id).SingleAsync();
            db.EmployeeLeaveBalances.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant,
                EmployeeId = outsideEmployment.EmployeeId, LeaveTypeId = f.Type, LeavePeriodId = periodId, GrantedQuantity = 40 });
            (await db.EmployeeSupervisors.SingleAsync(x => x.EmployeeId == prior.EmployeeId)).L5ManagerId = f.Employees["chro"];
            await db.SaveChangesAsync();
        });

        using var admin = await SignInAsync(f, "tenant-admin");
        using var owner = await SignInAsync(f, "owner");
        using var level5 = await SignInAsync(f, "chro");
        using var directManager = await SignInAsync(f, "l1");
        var role = await ReadAsync<RoleSummary>(await admin.PostAsJsonAsync("/api/role-assignments/roles",
            new CreateTenantRole("Finance Leave Reviewer", null, GrantLeaveApproval: true), Json));
        var timeRole = SeedData.RoleId(RoleNames.TimeManager);
        await AssignRoleAsync(admin, f.Users["ero"], timeRole, finance);
        await AssignRoleAsync(admin, f.Users["ero"], SeedData.RoleId(RoleNames.HRBP), finance);
        await AssignRoleAsync(admin, f.Users["l2"], role.Id, finance);
        using var time = await SignInAsync(f, "ero");
        using var reviewer = await SignInAsync(f, "l2");
        var settings = await ReadAsync<LeaveWorkflowSettingsDto>(await admin.GetAsync($"{Routes}/settings"));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, settings.ManagerLevels);
        Assert.Contains(settings.Roles, r => r.Id == role.Id);
        Assert.Empty(await ReadAsync<List<LeaveWorkflowIssue>>(await admin.GetAsync($"{Routes}/issues")));

        var steps = new LeaveWorkflowApprover[]
        {
            new(LeaveApproverKind.ReportingManagerLevel, ManagerLevel: 5),
            new(LeaveApproverKind.TenantRole, RoleId: timeRole, Mode: LeaveRoleApproverMode.AnyEligible),
            new(LeaveApproverKind.TenantRole, RoleId: role.Id, Mode: LeaveRoleApproverMode.AnyEligible)
        };
        var workflow = new PublishLeaveWorkflow("FIN-HR", "Finance and HR", ApproverSteps: steps);
        var draft = new PublishAssignedLeaveWorkflow(workflow, LeaveWorkflowTarget.Policy, f.Policy,
            [new() { SelectedValues = new() { ["departmentId"] = [finance, hr], ["gradeId"] = [g5] } }]);
        var dependent = draft with { Groups = [new() { SelectedValues = new() { ["holdingCompanyId"] = [holding, otherHolding], ["lobId"] = [lob] } }] };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{Routes}/review", dependent, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{Routes}/review",
            dependent with { Groups = [new() { HoldingCompanyId = otherHolding, LobId = lob }] }, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{Routes}/review",
            dependent with { Groups = [new() { LobId = lob }] }, Json)).StatusCode);
        var other = await SetupAsync();
        using var otherAdmin = await SignInAsync(other, "admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await otherAdmin.PostAsJsonAsync($"{Routes}/review",
            dependent with { TargetId = other.Policy, Groups = [new() { LobId = lob }] }, Json)).StatusCode);

        var version = await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/publish", draft, Json));
        var savedFilters = Assert.Single(version.Groups).SelectedValues!;
        Assert.Equal(new[] { finance, hr }.Order(), savedFilters["departmentId"]);
        Assert.Equal(new[] { g5 }, savedFilters["gradeId"]);
        Assert.False(savedFilters.ContainsKey("holdingCompanyId"));
        var all = draft with { Workflow = workflow with { Code = "ALL" }, Groups = [new()] };
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{Routes}/review", all, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{Routes}/review", all with { Priority = -1 }, Json)).StatusCode);
        var outside = await SubmitAsync(reviewer, f, f.Start);
        var outsideDetail = await OwnAsync(reviewer, outside);
        Assert.Empty(outsideDetail.ApprovalSteps);
        var future = await SubmitAsync(owner, f, f.Start.AddDays(1));
        Assert.Empty((await OwnAsync(owner, future)).ApprovalSteps);
        var request = await SubmitAsync(owner, f, f.Start);
        var matchingDetail = await OwnAsync(owner, request);
        Assert.Equal(matchingDetail.LeavePolicyVersionId, outsideDetail.LeavePolicyVersionId);
        var snapshot = matchingDetail.ApprovalSteps;
        Assert.Equal(3, snapshot.Count);
        Assert.All(snapshot, step => Assert.Equal(version.Id, step.VersionId));
        Assert.Contains((await InboxAsync(level5)).Items, item => item.RequestId == request);
        Assert.DoesNotContain((await InboxAsync(level5)).Items, item => item.RequestId == outside);
        Assert.DoesNotContain((await InboxAsync(time)).Items, item => item.RequestId == request);
        var fallback = await ReadAsync<PagedResult<LeaveApprovalListItemDto>>(await directManager.GetAsync("/api/leave-approvals"));
        Assert.Contains(fallback.Items, item => item.RequestId == outside);
        Assert.DoesNotContain(fallback.Items, item => item.RequestId == request);
        Assert.Equal(HttpStatusCode.OK, (await directManager.PostAsync($"/api/leave-requests/{outside}/approve", null)).StatusCode);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(reviewer, outside)).Status);

        await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/publish",
            draft with { Workflow = workflow with { ApproverSteps = [steps[2]] } }, Json));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(level5, request, snapshot[0].Id, "approve")).StatusCode);
        Assert.Contains((await InboxAsync(time)).Items, item => item.RequestId == request);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(time, request, snapshot[1].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.PendingApproval, (await OwnAsync(owner, request)).Status);
        Assert.Contains((await InboxAsync(reviewer)).Items, item => item.RequestId == request);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(reviewer, request, snapshot[2].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(owner, request)).Status);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            var policyFilters = await db.LeavePolicyApplicabilitySets.SingleAsync(x => x.LeavePolicyVersionId == matchingDetail.LeavePolicyVersionId);
            Assert.Equal(holding, policyFilters.HoldingCompanyId);
            Assert.Null(policyFilters.DepartmentId);
            Assert.Null(policyFilters.GradeId);
        });
    }

    [Fact]
    public async Task Policy_assigned_to_level_five_time_manager_hrbp_and_new_role_approves_in_order()
    {
        var f = await SetupAsync();
        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        var department = Guid.NewGuid();
        var otherDepartment = Guid.NewGuid();
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            db.Departments.AddRange(
                new Department { Id = department, TenantId = f.Tenant, Code = "WF-TEAM", Name = "Workflow team" },
                new Department { Id = otherDepartment, TenantId = f.Tenant, Code = "WF-OTHER", Name = "Other workflow team" });
            (await db.EmployeeSupervisors.SingleAsync(x => x.EmployeeId == f.Employees["owner"])).L5ManagerId = f.Employees["chro"];
            (await db.EmployeeEmploymentHistory.SingleAsync(x => x.EmployeeId == f.Employees["owner"])).DepartmentId = department;
            await db.SaveChangesAsync();
        });
        var custom = await ReadAsync<RoleSummary>(await admin.PostAsJsonAsync("/api/role-assignments/roles",
            new CreateTenantRole("Leave Duty Reviewer", null, GrantLeaveApproval: true), Json));
        var timeRole = SeedData.RoleId(RoleNames.TimeManager);
        var hrbpRole = SeedData.RoleId(RoleNames.HRBP);
        await AssignRoleAsync(admin, f.Users["ero"], timeRole, department);
        await AssignRoleAsync(admin, f.Users["ero"], hrbpRole, department);
        await AssignRoleAsync(admin, f.Users["chro"], timeRole, department);
        await AssignRoleAsync(admin, f.Users["l2"], timeRole, otherDepartment);
        await AssignRoleAsync(admin, f.Users["l1"], custom.Id, department);
        var namedAssignment = await AssignRoleAsync(admin, f.Users["l2"], custom.Id, department);
        await AssignRoleAsync(admin, f.Users["owner"], custom.Id, department);
        using var level5 = await SignInAsync(f, "chro");
        using var time = await SignInAsync(f, "ero");
        using var hrbp = await SignInAsync(f, "hrbp");
        using var reviewer1 = await SignInAsync(f, "l1");
        using var reviewer2 = await SignInAsync(f, "l2");

        var catalog = await ReadAsync<LeaveWorkflowSettingsDto>(await admin.GetAsync($"{Routes}/settings"));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, catalog.ManagerLevels);
        Assert.Contains(catalog.Roles, x => x.Id == custom.Id && x.Name == custom.Name);
        var selectedTime = Assert.Single(catalog.Roles, x => x.Id == timeRole);
        Assert.Contains(selectedTime.NamedApprovers, x => x.UserId == f.Users["ero"]);
        Assert.DoesNotContain(selectedTime.NamedApprovers, x => x.UserId == f.Users["chro"]);
        var sequence = new LeaveWorkflowApprover[]
        {
            new(LeaveApproverKind.ReportingManagerLevel, ManagerLevel: 5),
            new(LeaveApproverKind.TenantRole, RoleId: timeRole, Mode: LeaveRoleApproverMode.AnyEligible),
            new(LeaveApproverKind.TenantRole, RoleId: hrbpRole, Mode: LeaveRoleApproverMode.NamedApprover, NamedUserId: f.Users["hrbp"]),
            new(LeaveApproverKind.TenantRole, RoleId: custom.Id, Mode: LeaveRoleApproverMode.AnyEligible)
        };
        var version = await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/versions",
            new PublishLeaveWorkflow("FLEX", "Flexible approvals", ApproverSteps: sequence), Json));
        Assert.Equal(custom.Id, version.ApproverSteps[3].RoleId);
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, version.Id);
        var requestId = await SubmitAsync(owner, f, f.Start);
        var snapshot = await OwnAsync(owner, requestId);
        var steps = snapshot.ApprovalSteps;
        Assert.Contains((await InboxAsync(level5)).Items, x => x.RequestId == requestId);
        Assert.DoesNotContain((await InboxAsync(time)).Items, x => x.RequestId == requestId);
        Assert.Empty((await InboxAsync(hrbp)).Items);
        Assert.DoesNotContain((await InboxAsync(reviewer2)).Items, x => x.RequestId == requestId);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(level5, requestId, steps[0].Id, "approve")).StatusCode);
        Assert.Equal(requestId, Assert.Single((await InboxAsync(time)).Items).RequestId);
        Assert.Empty((await InboxAsync(level5)).Items);
        Assert.Empty((await InboxAsync(reviewer2)).Items);
        Assert.Empty((await InboxAsync(hrbp)).Items);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(time, requestId, steps[1].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.PendingApproval, (await OwnAsync(owner, requestId)).Status);
        Assert.Equal(requestId, Assert.Single((await InboxAsync(hrbp)).Items).RequestId);
        Assert.Empty((await InboxAsync(reviewer1)).Items);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(hrbp, requestId, steps[2].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.PendingApproval, (await OwnAsync(owner, requestId)).Status);
        Assert.Equal(requestId, Assert.Single((await InboxAsync(reviewer1)).Items).RequestId);
        Assert.Equal(requestId, Assert.Single((await InboxAsync(reviewer2)).Items).RequestId);
        Assert.DoesNotContain((await InboxAsync(owner)).Items, x => x.RequestId == requestId);
        Assert.Equal(HttpStatusCode.Forbidden, (await OverrideAsync(reviewer1, requestId, "approve", "Not authorized")).StatusCode);
        var responses = await Task.WhenAll(DecideAsync(reviewer1, requestId, steps[3].Id, "approve"), DecideAsync(reviewer2, requestId, steps[3].Id, "approve"));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(owner, requestId)).Status);
        Assert.Empty((await InboxAsync(reviewer2)).Items);

        var named = await ReadAsync<LeaveWorkflowVersionDto>(await admin.PostAsJsonAsync($"{Routes}/versions",
            new PublishLeaveWorkflow("FLEX", "Named role approval", ApproverSteps:
                [new(LeaveApproverKind.TenantRole, RoleId: custom.Id, Mode: LeaveRoleApproverMode.NamedApprover, NamedUserId: f.Users["l2"])]), Json));
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, named.Id);
        var namedRequest = await SubmitAsync(owner, f, f.Start.AddDays(1));
        var namedStep = Assert.Single((await OwnAsync(owner, namedRequest)).ApprovalSteps);
        Assert.DoesNotContain((await InboxAsync(reviewer1)).Items, x => x.RequestId == namedRequest);
        Assert.Contains((await InboxAsync(reviewer2)).Items, x => x.RequestId == namedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(reviewer1, namedRequest, namedStep.Id, "approve")).StatusCode);

        await ReadAsync<RoleAssignmentDto>(await admin.PostAsJsonAsync(
            $"/api/role-assignments/{namedAssignment.AssignmentId}/revoke", new RoleAssignmentRevokeRequest(null, "Coverage ended"), Json));
        Assert.Empty((await InboxAsync(reviewer2)).Items);
        var issue = Assert.Single(await ReadAsync<List<LeaveWorkflowIssue>>(await admin.GetAsync($"{Routes}/issues")),
            x => x.RequestId == namedRequest);
        Assert.Equal(f.Users["l1"], Assert.Single(issue.Candidates).UserId);
        Assert.True(await ReadAsync<bool>(await admin.PutAsJsonAsync($"{Routes}/{namedRequest}/steps/{namedStep.Id}/resolve",
            new ResolveLeaveWorkflowStep(f.Users["l1"], "Reassigned current coverage", false), Json)));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(reviewer1, namedRequest, namedStep.Id, "approve")).StatusCode);
        var review = await ReadAsync<LeaveAdminRequestDto>(await admin.GetAsync($"{Routes}/admin/{namedRequest}"));
        Assert.Contains(review.Audit, x => x.Action == "ResolveStep" && x.Reason == "Reassigned current coverage");

        var other = await SetupAsync();
        using var otherAdmin = await SignInAsync(other, "admin");
        var otherCatalog = await ReadAsync<LeaveWorkflowSettingsDto>(await otherAdmin.GetAsync($"{Routes}/settings"));
        Assert.DoesNotContain(otherCatalog.Roles, x => x.Id == custom.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAdmin.PostAsJsonAsync($"/api/role-assignments/users/{other.Users["l2"]}",
            new RoleAssignmentRequest(custom.Id, new(2025, 1, 1), null, null, []), Json)).StatusCode);
    }

    private static async Task<RoleAssignmentDto> AssignRoleAsync(HttpClient admin, Guid userId, int roleId, Guid department) =>
        await ReadAsync<RoleAssignmentDto>(await admin.PostAsJsonAsync($"/api/role-assignments/users/{userId}",
            new RoleAssignmentRequest(roleId, new(2025, 1, 1), null, "Workflow verification",
                [new(RoleScopeType.Department, department)]), Json));

    [Fact]
    public async Task Unmigrated_shard_keeps_legacy_role_reads_and_sign_in_while_workflows_are_disabled()
    {
        var f = await SetupAsync();
        const string configKey = "Database:LegacyRoleSchemaShardKeys:0";
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var previous = configuration[configKey];
        try
        {
            await factory.ExecuteInTenantScopeAsync(f.Host, sp =>
            {
                configuration[configKey] = sp.GetRequiredService<IShardContext>().Current!.ShardKey;
                return Task.CompletedTask;
            });
            await factory.ExecuteInTenantScopeAsync(f.Host, sp =>
            {
                var db = sp.GetRequiredService<IHrmsDbContext>();
                Assert.False(db.SupportsTenantRoles);
                Assert.DoesNotContain("TenantId", db.Roles.ToQueryString());
                return Task.CompletedTask;
            });
            using var admin = await SignInAsync(f, "admin");
            var roles = await ReadAsync<List<RoleSummary>>(await admin.GetAsync("/api/role-assignments/roles"));
            Assert.Contains(roles, role => role.Name == RoleNames.SuperAdmin && role.IsCustom is null);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.GetAsync($"{Routes}/settings")).StatusCode);
        }
        finally
        {
            configuration[configKey] = previous;
        }
    }

    [Fact]
    public async Task HRBP_ERO_CHRO_sequence_honors_intermediate_rejection_and_requires_a_reason()
    {
        var f = await SetupAsync();
        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        using var hrbp = await SignInAsync(f, "hrbp");
        using var ero = await SignInAsync(f, "ero");
        using var chro = await SignInAsync(f, "chro");
        var sequence = new[] { LeaveApproverKind.HRBP, LeaveApproverKind.ERO, LeaveApproverKind.CHRO, LeaveApproverKind.SuperAdmin };
        var version = await PublishAsync(admin, "HR", sequence);
        await AssignAsync(admin, LeaveWorkflowTarget.LeaveType, f.Type, version.Id);
        var request = await SubmitAsync(owner, f, f.Start);
        var steps = (await OwnAsync(owner, request)).ApprovalSteps;
        Assert.Equal(sequence, steps.Select(x => x.Kind));
        Assert.Equal(request, Assert.Single((await InboxAsync(hrbp)).Items).RequestId);
        Assert.Empty((await InboxAsync(ero)).Items);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(hrbp, request, steps[0].Id, "approve")).StatusCode);
        Assert.Equal(request, Assert.Single((await InboxAsync(ero)).Items).RequestId);
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(ero, request, steps[1].Id, "reject")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(ero, request, steps[1].Id, "reject", "Scheduling conflict")).StatusCode);
        var rejected = await OwnAsync(owner, request);
        Assert.Equal(LeaveRequestStatus.Rejected, rejected.Status);
        Assert.Equal("Scheduling conflict", rejected.ApprovalSteps[1].Reason);
        Assert.All(rejected.ApprovalSteps.Skip(2), x => Assert.Equal(LeaveApprovalStepStatus.Ended, x.Status));
        Assert.Empty((await InboxAsync(chro)).Items);

        var second = await SubmitAsync(owner, f, f.Start.AddDays(1));
        var next = (await OwnAsync(owner, second)).ApprovalSteps;
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(hrbp, second, next[0].Id, "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(ero, second, next[1].Id, "approve")).StatusCode);
        Assert.Equal(second, Assert.Single((await InboxAsync(chro)).Items).RequestId);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(chro, second, next[2].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.PendingApproval, (await OwnAsync(owner, second)).Status);
        Assert.Equal(second, Assert.Single((await InboxAsync(admin)).Items).RequestId);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(admin, second, next[3].Id, "approve")).StatusCode);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(owner, second)).Status);
    }

    [Fact]
    public async Task Missing_self_and_repeat_approvers_require_explicit_resolution_and_legacy_pending_stays_legacy()
    {
        var f = await SetupAsync();
        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        using var l1 = await SignInAsync(f, "l1");
        var legacy = await SubmitAsync(owner, f, f.Start);
        var version = await PublishAsync(admin, "BLOCKED", [LeaveApproverKind.L1Manager, LeaveApproverKind.L2Manager, LeaveApproverKind.CHRO]);
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, version.Id);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            var supervisor = await db.EmployeeSupervisors.SingleAsync(x => x.EmployeeId == f.Employees["owner"]);
            supervisor.L2ManagerId = f.Employees["l1"];
            supervisor.ChroManagerId = f.Employees["owner"];
            await db.SaveChangesAsync();
        });
        var id = await SubmitAsync(owner, f, f.Start.AddDays(1));
        Assert.Empty((await OwnAsync(owner, legacy)).ApprovalSteps);
        var steps = (await OwnAsync(owner, id)).ApprovalSteps;
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(l1, id, steps[0].Id, "approve")).StatusCode);
        Assert.Equal(LeaveApprovalStepStatus.Unresolved, (await OwnAsync(owner, id)).ApprovalSteps[1].Status);
        Assert.DoesNotContain((await InboxAsync(l1)).Items, x => x.RequestId == id);
        var issues = await ReadAsync<List<LeaveWorkflowIssue>>(await admin.GetAsync($"{Routes}/issues"));
        var issue = Assert.Single(issues, x => x.Kind == LeaveApproverKind.L2Manager);
        Assert.Empty(Assert.Single(issues, x => x.Kind == LeaveApproverKind.CHRO).Candidates);
        var resolvePath = $"{Routes}/{id}/steps/{issue.StepId}/resolve";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync(resolvePath, new ResolveLeaveWorkflowStep(f.Users["l1"], "Only admin", true))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(resolvePath, new ResolveLeaveWorkflowStep(f.Users["l1"], "Reviewed", false))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(resolvePath, new ResolveLeaveWorkflowStep(f.Users["l1"], "Approved repeat in this request", true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(l1, id, steps[0].Id, "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(l1, id, steps[1].Id, "approve")).StatusCode);
        Assert.Equal(LeaveApprovalStepStatus.Unresolved, (await OwnAsync(owner, id)).ApprovalSteps[2].Status);
    }

    [Fact]
    public async Task Super_Admin_override_approve_reject_cancel_and_amend_keep_audit_and_accounting_consistent()
    {
        var f = await SetupAsync();
        using var admin = await SignInAsync(f, "admin");
        using var owner = await SignInAsync(f, "owner");
        using var l1 = await SignInAsync(f, "l1");
        var version = await PublishAsync(admin, "MANAGERS", [LeaveApproverKind.L1Manager, LeaveApproverKind.L2Manager]);
        await AssignAsync(admin, LeaveWorkflowTarget.Policy, f.Policy, version.Id);
        var approved = await SubmitAsync(owner, f, f.Start);
        Assert.Equal(HttpStatusCode.Forbidden, (await OverrideAsync(l1, approved, "approve", "Unprivileged")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await OverrideAsync(admin, approved, "approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OverrideAsync(admin, approved, "approve", "Emergency coverage")).StatusCode);
        var audit = await ReadAsync<LeaveAdminRequestDto>(await admin.GetAsync($"{Routes}/admin/{approved}"));
        var approval = Assert.Single(audit.Audit, x => x.Action == "OverrideApprove");
        Assert.Equal(f.Users["admin"], approval.ActorUserId);
        Assert.Contains("PendingApproval", approval.Before);
        Assert.Contains("Ended", approval.After);
        Assert.Equal(HttpStatusCode.OK, (await OverrideAsync(admin, approved, "cancel", "Employee returned to work")).StatusCode);

        var rejected = await SubmitAsync(owner, f, f.Start.AddDays(1));
        Assert.Equal(HttpStatusCode.OK, (await OverrideAsync(admin, rejected, "reject", "Duplicate application")).StatusCode);
        Assert.Equal(LeaveRequestStatus.Rejected, (await OwnAsync(owner, rejected)).Status);

        var amended = await SubmitAsync(owner, f, f.Start.AddDays(2));
        Assert.Equal(HttpStatusCode.OK, (await OverrideAsync(admin, amended, "approve", "Approved emergency leave")).StatusCode);
        var original = await OwnAsync(owner, amended);
        var newDate = f.Start.AddDays(3);
        var change = new AmendLeaveRequest(f.Type, newDate, newDate, "Correct dates", "correction");
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            var period = await db.LeavePeriods.SingleAsync(x => x.Id == original.LeavePeriodId);
            period.IsActive = false;
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{Routes}/admin/{amended}/amend", change, Json)).StatusCode);
        Assert.Equal(LeaveRequestStatus.Approved, (await OwnAsync(owner, amended)).Status);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            (await db.LeavePeriods.SingleAsync(x => x.Id == original.LeavePeriodId)).IsActive = true;
            await db.SaveChangesAsync();
        });
        var result = await ReadAsync<LeaveAdminChangeResult>(await admin.PostAsJsonAsync($"{Routes}/admin/{amended}/amend", change, Json));
        var replay = await ReadAsync<LeaveAdminChangeResult>(await admin.PostAsJsonAsync($"{Routes}/admin/{amended}/amend", change, Json));
        Assert.Equal(result.ReplacementRequestId, replay.ReplacementRequestId);
        var replacement = await OwnAsync(owner, result.ReplacementRequestId!.Value);
        Assert.Equal(newDate, replacement.StartDate);
        Assert.Equal(LeaveRequestStatus.PendingApproval, replacement.Status);
        Assert.Equal(LeaveApprovalStepStatus.Active, replacement.ApprovalSteps[0].Status);
        await factory.ExecuteInTenantScopeAsync(f.Host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            var balance = await db.EmployeeLeaveBalances.SingleAsync(x => x.EmployeeId == f.Employees["owner"] && x.LeaveTypeId == f.Type);
            Assert.Equal(0, balance.ConsumedQuantity);
            Assert.Equal(1, balance.ReservedQuantity);
            Assert.Equal(2, await db.LeaveBalanceTransactions.CountAsync(x => x.LeaveTypeId == f.Type && x.TransactionType == LeaveBalanceTransactionType.CancellationRestore));
        });
    }

    private async Task<Scope> SetupAsync()
    {
        var tenant = await factory.CreateTestTenantAsync("LWF");
        var host = "http://" + tenant.Host;
        var f = new Scope(host, tenant.TenantId, Guid.NewGuid(), Guid.NewGuid(), NextMonday());
        await factory.ExecuteInTenantScopeAsync(host, async sp =>
        {
            var db = sp.GetRequiredService<IHrmsDbContext>();
            var hasher = sp.GetRequiredService<IPasswordHasher>();
            var passwordHash = hasher.Hash(TestPassword);
            var actors = new[] { "admin", "owner", "l1", "l2", "hrbp", "ero", "chro" };
            foreach (var actor in actors)
            {
                f.Users[actor] = Guid.NewGuid();
                f.Employees[actor] = Guid.NewGuid();
            }

            foreach (var actor in actors)
            {
                var user = f.Users[actor];
                var employee = f.Employees[actor];
                var link = Guid.NewGuid();
                var role = actor switch { "admin" => RoleNames.SuperAdmin, "hrbp" => RoleNames.HRBP, "ero" => RoleNames.EmployeeRelationshipOfficer, _ => RoleNames.Employee };
                db.Users.Add(new() { Id = user, TenantId = f.Tenant, Email = f.Email(actor), PasswordHash = passwordHash, FirstName = actor, LastName = "Workflow", IsActive = true });
                db.UserRoles.Add(new() { UserId = user, RoleId = SeedData.RoleId(role), TenantId = f.Tenant });
                if (actor == "admin") continue;
                db.Employees.Add(new() { Id = employee, TenantId = f.Tenant, EmployeeCode = actor.ToUpperInvariant(), FirstName = actor, LastName = "Workflow", Email = f.Email(actor), DateOfJoining = new(2020, 1, 1), Status = EmployeeStatus.Active, ReportingManagerId = actor == "owner" ? f.Employees["l1"] : null });
                db.EmployeeEmploymentHistory.Add(new() { Id = Guid.NewGuid(), EmployeeId = employee, TenantId = f.Tenant, EffectiveFrom = new(2020, 1, 1), EmploymentStatus = EmployeeStatus.Active, ManagerId = actor == "owner" ? f.Employees["l1"] : null });
                db.AccountEmployeeLinkEvents.Add(new() { Id = link, TenantId = f.Tenant, SubjectUserId = user, ActorUserId = user, Sequence = 1, Operation = "Link", NewLinkId = link, AfterEmployeeId = employee, Reason = "Synthetic workflow actor", CorrelationId = link.ToString() });
                db.AccountEmployeeCurrentLinks.Add(new() { TenantId = f.Tenant, LinkId = link, UserId = user, EmployeeId = employee });
            }

            var period = Guid.NewGuid();
            var version = Guid.NewGuid();
            var rule = Guid.NewGuid();
            db.EmployeeSupervisors.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, EmployeeId = f.Employees["owner"], L1ManagerId = f.Employees["l1"], L2ManagerId = f.Employees["l2"], EroId = f.Employees["ero"], ChroManagerId = f.Employees["chro"] });
            db.LeaveTypes.Add(new() { Id = f.Type, TenantId = f.Tenant, Name = "Workflow Leave", Code = "WFL", DefaultUnit = LeaveUnit.Day });
            db.LeavePeriods.Add(new() { Id = period, TenantId = f.Tenant, Name = "Workflow period", Code = "WFP", StartDate = f.Start.AddDays(-20), EndDate = f.Start.AddMonths(3) });
            db.LeavePolicies.Add(new() { Id = f.Policy, TenantId = f.Tenant, Name = "Workflow Policy", Code = "WFPOL" });
            db.LeavePolicyVersions.Add(new() { Id = version, TenantId = f.Tenant, LeavePolicyId = f.Policy, VersionNumber = 1, EffectiveFrom = f.Start.AddDays(-20), Status = LeavePolicyVersionStatus.Published });
            db.LeavePolicyRules.Add(new() { Id = rule, TenantId = f.Tenant, LeavePolicyVersionId = version, LeaveTypeId = f.Type, IsActive = true });
            db.LeavePolicyEntitlementRules.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, LeavePolicyRuleId = rule, EntitlementMode = EntitlementMode.Allocated, EntitlementSource = EntitlementSource.PolicyAccrual, EntitlementQuantity = 40, AccrualFrequency = AccrualFrequency.None });
            db.LeavePolicyCancellationRules.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, LeavePolicyRuleId = rule, CancelAllowed = true, WithdrawAllowed = true });
            db.EmployeeLeaveBalances.Add(new() { Id = Guid.NewGuid(), TenantId = f.Tenant, EmployeeId = f.Employees["owner"], LeaveTypeId = f.Type, LeavePeriodId = period, GrantedQuantity = 40 });
            await db.SaveChangesAsync();
        });
        return f;
    }

    private async Task<HttpClient> SignInAsync(Scope scope, string actor)
    {
        var client = factory.CreateClientFor(scope.Host);
        var login = await ReadAsync<LoginResponse>(await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest { Identifier = scope.Email(actor), Password = TestPassword }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return client;
    }

    private static DateOnly NextMonday()
    {
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(8);
        return day.AddDays(((int)DayOfWeek.Monday + 7 - (int)day.DayOfWeek) % 7);
    }

    private static async Task<WorkflowVersionResponse> PublishAsync(HttpClient admin, string code, LeaveApproverKind[] sequence) =>
        await ReadAsync<WorkflowVersionResponse>(await admin.PostAsJsonAsync($"{Routes}/versions", new PublishLeaveWorkflow(code, code, sequence), Json));
    private static async Task AssignAsync(HttpClient admin, LeaveWorkflowTarget kind, Guid target, Guid version) =>
        Assert.True(await ReadAsync<bool>(await admin.PutAsJsonAsync($"{Routes}/assignments", new AssignLeaveWorkflow(kind, target, version), Json)));
    private static async Task<Guid> SubmitAsync(HttpClient employee, Scope scope, DateOnly day) =>
        (await ReadAsync<LeaveRequestSubmissionResult>(await employee.PostAsJsonAsync("/api/leave-requests", new LeaveRequestSubmissionInput(scope.Type, day, day, Guid.NewGuid().ToString())))).RequestId;
    private static async Task<LeaveRequestDetailDto> OwnAsync(HttpClient employee, Guid id) =>
        await ReadAsync<LeaveRequestDetailDto>(await employee.GetAsync($"/api/leave-requests/{id}"));
    private static async Task<PagedResult<LeaveApprovalListItemDto>> InboxAsync(HttpClient actor) =>
        await ReadAsync<PagedResult<LeaveApprovalListItemDto>>(await actor.GetAsync($"{Routes}/inbox"));
    private static Task<HttpResponseMessage> DecideAsync(HttpClient actor, Guid request, Guid step, string action, string? reason = null) =>
        actor.PostAsJsonAsync($"{Routes}/{request}/steps/{action}", new LeaveWorkflowDecision(step, reason));
    private static Task<HttpResponseMessage> OverrideAsync(HttpClient actor, Guid request, string action, string? reason) =>
        actor.PostAsJsonAsync($"{Routes}/admin/{request}/{action}", new LeaveWorkflowDecision(null, reason));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"Unexpected {response.StatusCode}: {(response.IsSuccessStatusCode ? "" : await response.Content.ReadAsStringAsync())}");
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>(Json))!.Data!;
    }

    private sealed record WorkflowVersionResponse(Guid Id, int Version);
    private sealed record Scope(string Host, Guid Tenant, Guid Policy, Guid Type, DateOnly Start)
    {
        public Dictionary<string, Guid> Users { get; } = [];
        public Dictionary<string, Guid> Employees { get; } = [];
        public string Email(string actor) => $"{actor}-{Tenant:N}@workflow.test";
    }
}
