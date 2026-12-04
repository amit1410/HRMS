using HRMS.Application.Abstractions;
using HRMS.Domain.Common;
using HRMS.Domain.Entities;
using HRMS.Domain.Entities.Separation;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence.Conversions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using MySql.EntityFrameworkCore.Extensions;
using RoleEntity = HRMS.Domain.Entities.Role;
using System.Data;

namespace HRMS.Infrastructure.Persistence;

/// <summary>
/// EF Core database context for the HRMS. Enforces tenant isolation in two independent ways:
/// (1) global query filters on tenant-scoped entities keyed to the request's <see cref="ITenantContext"/>,
/// and (2) a SaveChanges guard that stamps the server-resolved TenantId onto new rows and treats
/// TenantId as immutable on update, so a client-supplied TenantId can neither place new data in, nor
/// move existing data into, another tenant.
/// </summary>
public class HrmsDbContext : DbContext, IHrmsDbContext
{
    public bool IsMySql => Database.IsMySql();
    public IExecutionStrategy CreateExecutionStrategy() => Database.CreateExecutionStrategy();
    /// <summary>
    /// Configurations under this namespace belong to the catalog database and are excluded from this
    /// model. Both contexts live in one assembly, so the split has to be stated somewhere; stating it
    /// as a namespace means a new catalog configuration is excluded by where it is placed rather than
    /// by someone remembering to add it to a list.
    /// </summary>
    private const string CatalogConfigurationsNamespace = "HRMS.Infrastructure.Persistence.Catalog.Configurations";

    private readonly ITenantContext _tenantContext;

    private readonly IHrmsCatalogDbContext? _catalog;

    public HrmsDbContext(DbContextOptions<HrmsDbContext> options, ITenantContext tenantContext,
        IShardContext? routing = null, IConfiguration? configuration = null, IHrmsCatalogDbContext? catalog = null)
        : base(options)
    {
        _tenantContext = tenantContext;
        _catalog = catalog;
        SupportsTenantRoles = routing?.Current is not { } shard ||
            configuration?.GetSection("Database:LegacyRoleSchemaShardKeys").Get<string[]>()
                ?.Contains(shard.ShardKey, StringComparer.OrdinalIgnoreCase) != true;
    }

    public bool SupportsTenantRoles { get; }

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AccountEmployeeCurrentLink> AccountEmployeeCurrentLinks => Set<AccountEmployeeCurrentLink>();
    public DbSet<AccountEmployeeLinkEvent> AccountEmployeeLinkEvents => Set<AccountEmployeeLinkEvent>();
    public DbSet<RoleEntity> Roles => Set<RoleEntity>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<UserRoleAssignmentEvent> UserRoleAssignmentEvents => Set<UserRoleAssignmentEvent>();
    public DbSet<UserRoleAssignmentScope> UserRoleAssignmentScopes => Set<UserRoleAssignmentScope>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<AuthorizationConfigurationEvent> AuthorizationConfigurationEvents => Set<AuthorizationConfigurationEvent>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserInvitation> UserInvitations => Set<UserInvitation>();
    public DbSet<WelcomeInvitationBatch> WelcomeInvitationBatches => Set<WelcomeInvitationBatch>();
    public DbSet<WelcomeInvitationAttempt> WelcomeInvitationAttempts => Set<WelcomeInvitationAttempt>();
    public DbSet<PasswordResetOtp> PasswordResetOtps => Set<PasswordResetOtp>();
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Designation> Designations => Set<Designation>();
    public DbSet<Bank> Banks => Set<Bank>();
    public DbSet<Country> Countries => Set<Country>();
    public DbSet<State> States => Set<State>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<Employee> Employees => Set<Employee>();

    // Organizational hierarchy masters
    public DbSet<HoldingCompany> HoldingCompanies => Set<HoldingCompany>();
    public DbSet<Lob> LinesOfBusiness => Set<Lob>();
    public DbSet<Organisation> Organisations => Set<Organisation>();
    public DbSet<SubDepartment> SubDepartments => Set<SubDepartment>();
    public DbSet<Section> Sections => Set<Section>();
    public DbSet<SubSection> SubSections => Set<SubSection>();
    public DbSet<Function> Functions => Set<Function>();
    public DbSet<SubFunction> SubFunctions => Set<SubFunction>();
    public DbSet<Grade> Grades => Set<Grade>();
    public DbSet<EmployeeType> EmployeeTypes => Set<EmployeeType>();
    public DbSet<WorkLocation> WorkLocations => Set<WorkLocation>();
    public DbSet<CostCenter> CostCenters => Set<CostCenter>();
    public DbSet<PositionChangeReason> PositionChangeReasons => Set<PositionChangeReason>();
    public DbSet<EmployeeCodeConfig> EmployeeCodeConfigs => Set<EmployeeCodeConfig>();
    public DbSet<EmployeeCodeRule> EmployeeCodeRules => Set<EmployeeCodeRule>();
    public DbSet<EmployeeCodeConfigVersion> EmployeeCodeConfigVersions => Set<EmployeeCodeConfigVersion>();
    public DbSet<EmployeeCodeConfigurationAuditEvent> EmployeeCodeConfigurationAuditEvents => Set<EmployeeCodeConfigurationAuditEvent>();
    public DbSet<EmployeeCodeRuleCondition> EmployeeCodeRuleConditions => Set<EmployeeCodeRuleCondition>();
    public DbSet<EmployeeCodeSegment> EmployeeCodeSegments => Set<EmployeeCodeSegment>();
    public DbSet<EmployeeCodeSequence> EmployeeCodeSequences => Set<EmployeeCodeSequence>();

    // Employee sub-entities
    public DbSet<EmployeeContact> EmployeeContacts => Set<EmployeeContact>();
    public DbSet<EmployeeAddress> EmployeeAddresses => Set<EmployeeAddress>();
    public DbSet<EmployeeFamily> EmployeeFamilyMembers => Set<EmployeeFamily>();
    public DbSet<EmployeeEducation> EmployeeEducationRecords => Set<EmployeeEducation>();
    public DbSet<EmployeeEmploymentHistory> EmployeeEmploymentHistory => Set<EmployeeEmploymentHistory>();
    public DbSet<EmployeePreviousEmployment> EmployeePreviousEmployments => Set<EmployeePreviousEmployment>();
    public DbSet<EmployeeBankDetail> EmployeeBankDetails => Set<EmployeeBankDetail>();
    public DbSet<EmployeeDocument> EmployeeDocuments => Set<EmployeeDocument>();
    public DbSet<EmployeeSupervisor> EmployeeSupervisors => Set<EmployeeSupervisor>();
    public DbSet<EmployeeAdditionalInfo> EmployeeAdditionalInfo => Set<EmployeeAdditionalInfo>();
    public DbSet<EmployeeAuditLog> EmployeeAuditLogs => Set<EmployeeAuditLog>();
    public DbSet<TaxDeclarationCycle> TaxDeclarationCycles => Set<TaxDeclarationCycle>();
    public DbSet<TaxDeclarationCategory> TaxDeclarationCategories => Set<TaxDeclarationCategory>();
    public DbSet<TaxDeclarationItem> TaxDeclarationItems => Set<TaxDeclarationItem>();
    public DbSet<EmployeeTaxDeclaration> EmployeeTaxDeclarations => Set<EmployeeTaxDeclaration>();
    public DbSet<EmployeeTaxDeclarationLine> EmployeeTaxDeclarationLines => Set<EmployeeTaxDeclarationLine>();
    public DbSet<TaxDeclarationProof> TaxDeclarationProofs => Set<TaxDeclarationProof>();
    public DbSet<TaxDeclarationAuditEvent> TaxDeclarationAuditEvents => Set<TaxDeclarationAuditEvent>();
    public DbSet<EmployeeEmployment> EmployeeEmployments => Set<EmployeeEmployment>();
    public DbSet<HRMS.Domain.Entities.Separation.SeparationReason> SeparationReasons => Set<HRMS.Domain.Entities.Separation.SeparationReason>();
    public DbSet<EmployeeSeparation> EmployeeSeparations => Set<EmployeeSeparation>();
    public DbSet<EmployeeSeparationEvent> EmployeeSeparationEvents => Set<EmployeeSeparationEvent>();
    public DbSet<SeparationClearanceTemplate> SeparationClearanceTemplates => Set<SeparationClearanceTemplate>();
    public DbSet<SeparationClearanceTemplateItem> SeparationClearanceTemplateItems => Set<SeparationClearanceTemplateItem>();
    public DbSet<SeparationClearance> SeparationClearances => Set<SeparationClearance>();
    public DbSet<SeparationClearanceTask> SeparationClearanceTasks => Set<SeparationClearanceTask>();
    public DbSet<SeparationAssetReturn> SeparationAssetReturns => Set<SeparationAssetReturn>();
    public DbSet<SeparationClearanceEvent> SeparationClearanceEvents => Set<SeparationClearanceEvent>();
    public DbSet<SeparationExitInterviewTemplate> SeparationExitInterviewTemplates => Set<SeparationExitInterviewTemplate>();
    public DbSet<SeparationExitInterviewTemplateVersion> SeparationExitInterviewTemplateVersions => Set<SeparationExitInterviewTemplateVersion>();
    public DbSet<SeparationExitInterviewQuestion> SeparationExitInterviewQuestions => Set<SeparationExitInterviewQuestion>();
    public DbSet<SeparationExitInterviewQuestionOption> SeparationExitInterviewQuestionOptions => Set<SeparationExitInterviewQuestionOption>();
    public DbSet<SeparationExitInterview> SeparationExitInterviews => Set<SeparationExitInterview>();
    public DbSet<SeparationExitInterviewResponse> SeparationExitInterviewResponses => Set<SeparationExitInterviewResponse>();
    public DbSet<SeparationExitInterviewResponseRevision> SeparationExitInterviewResponseRevisions => Set<SeparationExitInterviewResponseRevision>();
    public DbSet<SeparationExitInterviewHrNote> SeparationExitInterviewHrNotes => Set<SeparationExitInterviewHrNote>();
    public DbSet<SeparationExitInterviewEvent> SeparationExitInterviewEvents => Set<SeparationExitInterviewEvent>();
    public DbSet<ImportBatch> ImportBatches => Set<ImportBatch>();
    public DbSet<EmployeeImportOperation> EmployeeImportOperations => Set<EmployeeImportOperation>();
    public DbSet<EmployeeImportRow> EmployeeImportRows => Set<EmployeeImportRow>();
    public DbSet<EmployeeImportRecoveryAudit> EmployeeImportRecoveryAudits => Set<EmployeeImportRecoveryAudit>();
    public DbSet<LeaveType> LeaveTypes => Set<LeaveType>();
    public DbSet<LeavePeriod> LeavePeriods => Set<LeavePeriod>();
    public DbSet<LeavePolicy> LeavePolicies => Set<LeavePolicy>();
    public DbSet<LeavePolicyVersion> LeavePolicyVersions => Set<LeavePolicyVersion>();
    public DbSet<LeavePolicyVersionAuditEvent> LeavePolicyVersionAuditEvents => Set<LeavePolicyVersionAuditEvent>();
    public DbSet<LeavePolicyRule> LeavePolicyRules => Set<LeavePolicyRule>();
    public DbSet<LeavePolicyEligibilityRule> LeavePolicyEligibilityRules => Set<LeavePolicyEligibilityRule>();
    public DbSet<LeavePolicyEntitlementRule> LeavePolicyEntitlementRules => Set<LeavePolicyEntitlementRule>();
    public DbSet<LeavePolicyRequestRule> LeavePolicyRequestRules => Set<LeavePolicyRequestRule>();
    public DbSet<LeavePolicyCalendarRule> LeavePolicyCalendarRules => Set<LeavePolicyCalendarRule>();
    public DbSet<LeavePolicyAttachmentRule> LeavePolicyAttachmentRules => Set<LeavePolicyAttachmentRule>();
    public DbSet<LeavePolicyClubbingRule> LeavePolicyClubbingRules => Set<LeavePolicyClubbingRule>();
    public DbSet<LeavePolicyCancellationRule> LeavePolicyCancellationRules => Set<LeavePolicyCancellationRule>();
    public DbSet<LeavePolicyApplicabilitySet> LeavePolicyApplicabilitySets => Set<LeavePolicyApplicabilitySet>();
    public DbSet<ConfirmationPolicy> ConfirmationPolicies => Set<ConfirmationPolicy>();
    public DbSet<ConfirmationPolicyVersion> ConfirmationPolicyVersions => Set<ConfirmationPolicyVersion>();
    public DbSet<ConfirmationPolicyRule> ConfirmationPolicyRules => Set<ConfirmationPolicyRule>();
    public DbSet<ConfirmationPolicyApplicabilitySet> ConfirmationPolicyApplicabilitySets => Set<ConfirmationPolicyApplicabilitySet>();
    public DbSet<ConfirmationReminderDelivery> ConfirmationReminderDeliveries => Set<ConfirmationReminderDelivery>();
    public DbSet<ConfirmationSchedulerSetting> ConfirmationSchedulerSettings => Set<ConfirmationSchedulerSetting>();
    public DbSet<ConfirmationRatingScale> ConfirmationRatingScales => Set<ConfirmationRatingScale>();
    public DbSet<ConfirmationRatingScaleValue> ConfirmationRatingScaleValues => Set<ConfirmationRatingScaleValue>();
    public DbSet<ConfirmationReviewQuestion> ConfirmationReviewQuestions => Set<ConfirmationReviewQuestion>();
    public DbSet<ConfirmationReviewQuestionOption> ConfirmationReviewQuestionOptions => Set<ConfirmationReviewQuestionOption>();
    public DbSet<ConfirmationReviewQuestionApplicabilitySet> ConfirmationReviewQuestionApplicabilitySets => Set<ConfirmationReviewQuestionApplicabilitySet>();
    public DbSet<ConfirmationReviewCase> ConfirmationReviewCases => Set<ConfirmationReviewCase>();
    public DbSet<ConfirmationReviewCaseQuestion> ConfirmationReviewCaseQuestions => Set<ConfirmationReviewCaseQuestion>();
    public DbSet<ConfirmationReviewCaseQuestionOption> ConfirmationReviewCaseQuestionOptions => Set<ConfirmationReviewCaseQuestionOption>();
    public DbSet<ConfirmationReviewCaseRatingValue> ConfirmationReviewCaseRatingValues => Set<ConfirmationReviewCaseRatingValue>();
    public DbSet<ConfirmationReviewerReview> ConfirmationReviewerReviews => Set<ConfirmationReviewerReview>();
    public DbSet<ConfirmationReviewResponse> ConfirmationReviewResponses => Set<ConfirmationReviewResponse>();
    public DbSet<ConfirmationReviewResponseOption> ConfirmationReviewResponseOptions => Set<ConfirmationReviewResponseOption>();
    public DbSet<ConfirmationReviewCaseEvent> ConfirmationReviewCaseEvents => Set<ConfirmationReviewCaseEvent>();
    public DbSet<ConfirmationDecisionRule> ConfirmationDecisionRules => Set<ConfirmationDecisionRule>();
    public DbSet<ConfirmationDecisionCalculation> ConfirmationDecisionCalculations => Set<ConfirmationDecisionCalculation>();
    public DbSet<ConfirmationDecision> ConfirmationDecisions => Set<ConfirmationDecision>();
    public DbSet<ConfirmationProbationCycle> ConfirmationProbationCycles => Set<ConfirmationProbationCycle>();
    public DbSet<ConfirmationProbationExtension> ConfirmationProbationExtensions => Set<ConfirmationProbationExtension>();
    public DbSet<EmployeeLeaveBalance> EmployeeLeaveBalances => Set<EmployeeLeaveBalance>();
    public DbSet<LeaveBalanceTransaction> LeaveBalanceTransactions => Set<LeaveBalanceTransaction>();
    public DbSet<LeaveEntitlementGrant> LeaveEntitlementGrants => Set<LeaveEntitlementGrant>();
    public DbSet<LeaveBalanceReservationAllocation> LeaveBalanceReservationAllocations => Set<LeaveBalanceReservationAllocation>();
    public DbSet<LeaveAccrualOccurrence> LeaveAccrualOccurrences => Set<LeaveAccrualOccurrence>();
    public DbSet<LeavePeriodCloseOccurrence> LeavePeriodCloseOccurrences => Set<LeavePeriodCloseOccurrence>();
    public DbSet<LeaveRequest> LeaveRequests => Set<LeaveRequest>();
    public DbSet<LeaveWorkflowVersion> LeaveWorkflowVersions => Set<LeaveWorkflowVersion>();
    public DbSet<LeaveWorkflowAssignment> LeaveWorkflowAssignments => Set<LeaveWorkflowAssignment>();
    public DbSet<LeaveRequestApprovalStep> LeaveRequestApprovalSteps => Set<LeaveRequestApprovalStep>();
    public DbSet<LeaveWorkflowAudit> LeaveWorkflowAudits => Set<LeaveWorkflowAudit>();
    public DbSet<LeaveRequestDay> LeaveRequestDays => Set<LeaveRequestDay>();
    public DbSet<LeaveRequestEvent> LeaveRequestEvents => Set<LeaveRequestEvent>();
    public DbSet<LeaveReminderDelivery> LeaveReminderDeliveries => Set<LeaveReminderDelivery>();
    public DbSet<Holiday> Holidays => Set<Holiday>();
    public DbSet<WeeklyOffConfiguration> WeeklyOffConfigurations => Set<WeeklyOffConfiguration>();
    public DbSet<WeeklyOffDay> WeeklyOffDays => Set<WeeklyOffDay>();
    public DbSet<LeaveBalanceImportBatch> LeaveBalanceImportBatches => Set<LeaveBalanceImportBatch>();
    public DbSet<LeaveBalanceImportRow> LeaveBalanceImportRows => Set<LeaveBalanceImportRow>();
    public DbSet<Shift> Shifts => Set<Shift>();
    public DbSet<ShiftBreak> ShiftBreaks => Set<ShiftBreak>();
    public DbSet<ShiftPattern> ShiftPatterns => Set<ShiftPattern>();
    public DbSet<ShiftPatternDay> ShiftPatternDays => Set<ShiftPatternDay>();
    public DbSet<ShiftApplicabilityRule> ShiftApplicabilityRules => Set<ShiftApplicabilityRule>();
    public DbSet<EmployeeRosterDay> EmployeeRosterDays => Set<EmployeeRosterDay>();
    public DbSet<EmployeeRosterChangeHistory> EmployeeRosterChangeHistories => Set<EmployeeRosterChangeHistory>();
    public DbSet<RosterUploadBatch> RosterUploadBatches => Set<RosterUploadBatch>();
    public DbSet<RosterUploadRow> RosterUploadRows => Set<RosterUploadRow>();
    public DbSet<AttendancePunch> AttendancePunches => Set<AttendancePunch>();
    public DbSet<AttendanceDevice> AttendanceDevices => Set<AttendanceDevice>();
    public DbSet<AttendanceDeviceEmployeeMapping> AttendanceDeviceEmployeeMappings => Set<AttendanceDeviceEmployeeMapping>();
    public DbSet<AttendanceDeviceSyncRun> AttendanceDeviceSyncRuns => Set<AttendanceDeviceSyncRun>();
    public DbSet<AttendanceDeviceSyncLease> AttendanceDeviceSyncLeases => Set<AttendanceDeviceSyncLease>();
    public DbSet<AttendanceDeviceIngestionEvent> AttendanceDeviceIngestionEvents => Set<AttendanceDeviceIngestionEvent>();
    public DbSet<AttendanceDeviceAuditEvent> AttendanceDeviceAuditEvents => Set<AttendanceDeviceAuditEvent>();
    public DbSet<EmployeeAttendanceDay> EmployeeAttendanceDays => Set<EmployeeAttendanceDay>();
    public DbSet<AttendanceExceptionResolution> AttendanceExceptionResolutions => Set<AttendanceExceptionResolution>();
    public DbSet<AttendanceRegularizationRequest> AttendanceRegularizationRequests => Set<AttendanceRegularizationRequest>();
    public DbSet<AttendanceRegularizationEvent> AttendanceRegularizationEvents => Set<AttendanceRegularizationEvent>();
    public DbSet<AttendanceAdjustment> AttendanceAdjustments => Set<AttendanceAdjustment>();
    public DbSet<AttendanceAdminCorrection> AttendanceAdminCorrections => Set<AttendanceAdminCorrection>();
    public DbSet<AttendanceOnDutyRequest> AttendanceOnDutyRequests => Set<AttendanceOnDutyRequest>();
    public DbSet<AttendanceOnDutyEvent> AttendanceOnDutyEvents => Set<AttendanceOnDutyEvent>();
    public DbSet<AttendancePeriod> AttendancePeriods => Set<AttendancePeriod>();
    public DbSet<AttendancePeriodEvent> AttendancePeriodEvents => Set<AttendancePeriodEvent>();
    public DbSet<EmployeeAttendanceMonthlySummary> EmployeeAttendanceMonthlySummaries => Set<EmployeeAttendanceMonthlySummary>();
    public DbSet<PayrollAttendanceSnapshot> PayrollAttendanceSnapshots => Set<PayrollAttendanceSnapshot>();
    public DbSet<OvertimePolicy> OvertimePolicies => Set<OvertimePolicy>();
    public DbSet<OvertimeRequest> OvertimeRequests => Set<OvertimeRequest>();
    public DbSet<EmployeeMonthlyOvertime> EmployeeMonthlyOvertimes => Set<EmployeeMonthlyOvertime>();
    public DbSet<PayrollOvertimeSnapshot> PayrollOvertimeSnapshots => Set<PayrollOvertimeSnapshot>();
    public DbSet<CompOffPolicy> CompOffPolicies => Set<CompOffPolicy>();
    public DbSet<CompOffEarning> CompOffEarnings => Set<CompOffEarning>();
    public DbSet<CompOffLedgerEntry> CompOffLedgerEntries => Set<CompOffLedgerEntry>();
    public DbSet<CompOffLeaveAllocation> CompOffLeaveAllocations => Set<CompOffLeaveAllocation>();
    public DbSet<SalaryComponent> SalaryComponents => Set<SalaryComponent>();
    public DbSet<SalaryComponentHistory> SalaryComponentHistories => Set<SalaryComponentHistory>();
    public DbSet<SalaryStructure> SalaryStructures => Set<SalaryStructure>();
    public DbSet<SalaryStructureVersion> SalaryStructureVersions => Set<SalaryStructureVersion>();
    public DbSet<SalaryStructureComponent> SalaryStructureComponents => Set<SalaryStructureComponent>();
    public DbSet<SalaryStructureHistory> SalaryStructureHistories => Set<SalaryStructureHistory>();
    public DbSet<EmployeeSalaryAssignment> EmployeeSalaryAssignments => Set<EmployeeSalaryAssignment>();
    public DbSet<EmployeeSalaryComponent> EmployeeSalaryComponents => Set<EmployeeSalaryComponent>();
    public DbSet<EmployeeSalaryAssignmentHistory> EmployeeSalaryAssignmentHistories => Set<EmployeeSalaryAssignmentHistory>();
    public DbSet<PayrollPeriod> PayrollPeriods => Set<PayrollPeriod>();
    public DbSet<PayrollControlConfiguration> PayrollControlConfigurations => Set<PayrollControlConfiguration>();
    public DbSet<PayrollPeriodHistory> PayrollPeriodHistories => Set<PayrollPeriodHistory>();
    public DbSet<PayrollRun> PayrollRuns => Set<PayrollRun>();
    public DbSet<PayrollRunEmployee> PayrollRunEmployees => Set<PayrollRunEmployee>();
    public DbSet<PayrollRunHistory> PayrollRunHistories => Set<PayrollRunHistory>();
    public DbSet<PayrollResult> PayrollResults => Set<PayrollResult>();
    public DbSet<PayrollResultComponent> PayrollResultComponents => Set<PayrollResultComponent>();
    public DbSet<PayrollCalculationError> PayrollCalculationErrors => Set<PayrollCalculationError>();
    public DbSet<PayrollCalculationHistory> PayrollCalculationHistories => Set<PayrollCalculationHistory>();
    public DbSet<StatutoryConfiguration> StatutoryConfigurations => Set<StatutoryConfiguration>();
    public DbSet<StatutoryConfigurationVersion> StatutoryConfigurationVersions => Set<StatutoryConfigurationVersion>();
    public DbSet<StatutoryComponentBasis> StatutoryComponentBasis => Set<StatutoryComponentBasis>();
    public DbSet<StatutorySlab> StatutorySlabs => Set<StatutorySlab>();
    public DbSet<EmployeeStatutoryProfile> EmployeeStatutoryProfiles => Set<EmployeeStatutoryProfile>();
    public DbSet<EmployeeStatutoryProfileHistory> EmployeeStatutoryProfileHistories => Set<EmployeeStatutoryProfileHistory>();
    public DbSet<StatutoryConfigurationHistory> StatutoryConfigurationHistories => Set<StatutoryConfigurationHistory>();
    public DbSet<PayrollStatutoryResult> PayrollStatutoryResults => Set<PayrollStatutoryResult>();
    public DbSet<PayrollCompliancePeriod> PayrollCompliancePeriods => Set<PayrollCompliancePeriod>();
    public DbSet<PayrollStatutoryReturnBatch> PayrollStatutoryReturnBatches => Set<PayrollStatutoryReturnBatch>();
    public DbSet<PayrollStatutoryReturnEmployee> PayrollStatutoryReturnEmployees => Set<PayrollStatutoryReturnEmployee>();
    public DbSet<PayrollStatutoryReturnSource> PayrollStatutoryReturnSources => Set<PayrollStatutoryReturnSource>();
    public DbSet<PayrollStatutoryComplianceHistory> PayrollStatutoryComplianceHistories => Set<PayrollStatutoryComplianceHistory>();
    public DbSet<PayrollStatutoryChallan> PayrollStatutoryChallans => Set<PayrollStatutoryChallan>();
    public DbSet<Payslip> Payslips => Set<Payslip>();
    public DbSet<PayslipLine> PayslipLines => Set<PayslipLine>();
    public DbSet<PayslipHistory> PayslipHistories => Set<PayslipHistory>();
    public DbSet<BankAdviceBatch> BankAdviceBatches => Set<BankAdviceBatch>();
    public DbSet<BankAdvicePayment> BankAdvicePayments => Set<BankAdvicePayment>();
    public DbSet<BankAdviceHistory> BankAdviceHistories => Set<BankAdviceHistory>();
    public DbSet<PayrollGLAccount> PayrollGLAccounts => Set<PayrollGLAccount>();
    public DbSet<PayrollAccountingConfiguration> PayrollAccountingConfigurations => Set<PayrollAccountingConfiguration>();
    public DbSet<PayrollAccountingConfigurationVersion> PayrollAccountingConfigurationVersions => Set<PayrollAccountingConfigurationVersion>();
    public DbSet<PayrollGLMapping> PayrollGLMappings => Set<PayrollGLMapping>();
    public DbSet<PayrollJournalBatch> PayrollJournalBatches => Set<PayrollJournalBatch>();
    public DbSet<PayrollJournalLine> PayrollJournalLines => Set<PayrollJournalLine>();
    public DbSet<PayrollJournalLineSource> PayrollJournalLineSources => Set<PayrollJournalLineSource>();
    public DbSet<PayrollJournalHistory> PayrollJournalHistories => Set<PayrollJournalHistory>();
    public DbSet<PayrollRetroCase> PayrollRetroCases => Set<PayrollRetroCase>();
    public DbSet<PayrollRetroResult> PayrollRetroResults => Set<PayrollRetroResult>();
    public DbSet<PayrollRetroComponent> PayrollRetroComponents => Set<PayrollRetroComponent>();
    public DbSet<PayrollAdjustment> PayrollAdjustments => Set<PayrollAdjustment>();
    public DbSet<PayrollAdjustmentReason> PayrollAdjustmentReasons => Set<PayrollAdjustmentReason>();
    public DbSet<PayrollAdjustmentApplication> PayrollAdjustmentApplications => Set<PayrollAdjustmentApplication>();
    public DbSet<PayrollCorrectionSnapshot> PayrollCorrectionSnapshots => Set<PayrollCorrectionSnapshot>();
    public DbSet<PayrollReversal> PayrollReversals => Set<PayrollReversal>();
    public DbSet<PayrollAdjustmentHistory> PayrollAdjustmentHistories => Set<PayrollAdjustmentHistory>();
    public DbSet<PayrollAdjustmentNumberSequence> PayrollAdjustmentNumberSequences => Set<PayrollAdjustmentNumberSequence>();
    public DbSet<PayrollInputBatch> PayrollInputBatches => Set<PayrollInputBatch>();
    public DbSet<PayrollInputLine> PayrollInputLines => Set<PayrollInputLine>();
    public DbSet<PayrollInputTemplate> PayrollInputTemplates => Set<PayrollInputTemplate>();
    public DbSet<PayrollInputTemplateColumn> PayrollInputTemplateColumns => Set<PayrollInputTemplateColumn>();
    public DbSet<PayrollInputValidationIssue> PayrollInputValidationIssues => Set<PayrollInputValidationIssue>();
    public DbSet<PayrollInputHistory> PayrollInputHistories => Set<PayrollInputHistory>();
    public DbSet<PayrollRetroHistory> PayrollRetroHistories => Set<PayrollRetroHistory>();
    public DbSet<FinalSettlementCase> FinalSettlementCases => Set<FinalSettlementCase>();
    public DbSet<FinalSettlementLine> FinalSettlementLines => Set<FinalSettlementLine>();
    public DbSet<FinalSettlementHistory> FinalSettlementHistories => Set<FinalSettlementHistory>();
    public DbSet<LoanProduct> LoanProducts => Set<LoanProduct>();
    public DbSet<LoanProductVersion> LoanProductVersions => Set<LoanProductVersion>();
    public DbSet<EmployeeLoan> EmployeeLoans => Set<EmployeeLoan>();
    public DbSet<LoanInstallment> LoanInstallments => Set<LoanInstallment>();
    public DbSet<LoanRepayment> LoanRepayments => Set<LoanRepayment>();
    public DbSet<LoanHistory> LoanHistories => Set<LoanHistory>();
    public DbSet<ReimbursementCategory> ReimbursementCategories => Set<ReimbursementCategory>();
    public DbSet<ReimbursementPolicyVersion> ReimbursementPolicyVersions => Set<ReimbursementPolicyVersion>();
    public DbSet<ReimbursementClaim> ReimbursementClaims => Set<ReimbursementClaim>();
    public DbSet<ReimbursementClaimLine> ReimbursementClaimLines => Set<ReimbursementClaimLine>();
    public DbSet<ReimbursementAttachment> ReimbursementAttachments => Set<ReimbursementAttachment>();
    public DbSet<ReimbursementSettlement> ReimbursementSettlements => Set<ReimbursementSettlement>();
    public DbSet<ReimbursementHistory> ReimbursementHistories => Set<ReimbursementHistory>();
    public DbSet<GratuityPolicy> GratuityPolicies => Set<GratuityPolicy>();
    public DbSet<GratuityPolicyVersion> GratuityPolicyVersions => Set<GratuityPolicyVersion>();
    public DbSet<GratuityCalculation> GratuityCalculations => Set<GratuityCalculation>();
    public DbSet<GratuityOverride> GratuityOverrides => Set<GratuityOverride>();
    public DbSet<LeaveEncashmentCalculation> LeaveEncashmentCalculations => Set<LeaveEncashmentCalculation>();
    public DbSet<NoticeSettlementCalculation> NoticeSettlementCalculations => Set<NoticeSettlementCalculation>();
    public DbSet<SeparationBenefitHistory> SeparationBenefitHistories => Set<SeparationBenefitHistory>();
    public DbSet<VariablePayPlan> VariablePayPlans => Set<VariablePayPlan>();
    public DbSet<VariablePayPlanVersion> VariablePayPlanVersions => Set<VariablePayPlanVersion>();
    public DbSet<VariablePayAward> VariablePayAwards => Set<VariablePayAward>();
    public DbSet<VariablePaySettlement> VariablePaySettlements => Set<VariablePaySettlement>();
    public DbSet<VariablePayAwardHistory> VariablePayAwardHistories => Set<VariablePayAwardHistory>();
    public DbSet<VariablePayNumberSequence> VariablePayNumberSequences => Set<VariablePayNumberSequence>();
    public DbSet<PayrollVarianceControl> PayrollVarianceControls => Set<PayrollVarianceControl>();
    public DbSet<PayrollAnalyticsSnapshot> PayrollAnalyticsSnapshots => Set<PayrollAnalyticsSnapshot>();
    public DbSet<PayrollReconciliation> PayrollReconciliations => Set<PayrollReconciliation>();
    public DbSet<PayrollReconciliationFinding> PayrollReconciliationFindings => Set<PayrollReconciliationFinding>();
    public DbSet<PayrollAnomalyFlag> PayrollAnomalyFlags => Set<PayrollAnomalyFlag>();
    public DbSet<YearEndTaxRun> YearEndTaxRuns => Set<YearEndTaxRun>();
    public DbSet<YearEndTaxEmployee> YearEndTaxEmployees => Set<YearEndTaxEmployee>();
    public DbSet<YearEndTaxPreviousEmployerInput> YearEndTaxPreviousEmployerInputs => Set<YearEndTaxPreviousEmployerInput>();
    public DbSet<YearEndTaxAdjustment> YearEndTaxAdjustments => Set<YearEndTaxAdjustment>();
    public DbSet<YearEndTaxStatement> YearEndTaxStatements => Set<YearEndTaxStatement>();
    public DbSet<YearEndTaxHistory> YearEndTaxHistories => Set<YearEndTaxHistory>();
    public DbSet<StatutoryFilingDefinition> StatutoryFilingDefinitions => Set<StatutoryFilingDefinition>();
    public DbSet<StatutoryFilingConnectionProfile> StatutoryFilingConnectionProfiles => Set<StatutoryFilingConnectionProfile>();
    public DbSet<StatutoryFilingDefinitionVersion> StatutoryFilingDefinitionVersions => Set<StatutoryFilingDefinitionVersion>();
    public DbSet<StatutoryFilingFieldMapping> StatutoryFilingFieldMappings => Set<StatutoryFilingFieldMapping>();
    public DbSet<StatutoryFilingRun> StatutoryFilingRuns => Set<StatutoryFilingRun>();
    public DbSet<StatutoryFilingRunItem> StatutoryFilingRunItems => Set<StatutoryFilingRunItem>();
    public DbSet<StatutoryFilingValidationIssue> StatutoryFilingValidationIssues => Set<StatutoryFilingValidationIssue>();
    public DbSet<StatutoryFilingPackage> StatutoryFilingPackages => Set<StatutoryFilingPackage>();
    public DbSet<StatutoryFilingSubmission> StatutoryFilingSubmissions => Set<StatutoryFilingSubmission>();
    public DbSet<StatutoryFilingSubmissionAttempt> StatutoryFilingSubmissionAttempts => Set<StatutoryFilingSubmissionAttempt>();
    public DbSet<StatutoryFilingAcknowledgement> StatutoryFilingAcknowledgements => Set<StatutoryFilingAcknowledgement>();
    public DbSet<StatutoryFilingHistory> StatutoryFilingHistories => Set<StatutoryFilingHistory>();
    public DbSet<SeparationSettlementOrchestration> SeparationSettlementOrchestrations => Set<SeparationSettlementOrchestration>();
    public DbSet<SeparationSettlementEvent> SeparationSettlementEvents => Set<SeparationSettlementEvent>();
    public DbSet<SeparationDocumentTemplate> SeparationDocumentTemplates => Set<SeparationDocumentTemplate>();
    public DbSet<SeparationDocumentTemplateVersion> SeparationDocumentTemplateVersions => Set<SeparationDocumentTemplateVersion>();
    public DbSet<SeparationGeneratedDocument> SeparationGeneratedDocuments => Set<SeparationGeneratedDocument>();
    public DbSet<SeparationDocumentEvent> SeparationDocumentEvents => Set<SeparationDocumentEvent>();
    public DbSet<SeparationDocumentNumberSequence> SeparationDocumentNumberSequences => Set<SeparationDocumentNumberSequence>();
    public DbSet<SeparationExitExecution> SeparationExitExecutions => Set<SeparationExitExecution>();
    public DbSet<SeparationExitExecutionEvent> SeparationExitExecutionEvents => Set<SeparationExitExecutionEvent>();
    public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? CurrentTransaction => Database.CurrentTransaction;

    /// <summary>
    /// Applies the UTC treatment to every DateTime property in the model, so a timestamp means the same
    /// thing whether the caller reads it from a freshly saved entity or from a later query.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, HrmsModelCacheKeyFactory>();
        if (optionsBuilder.Options.Extensions.Any(extension => extension.Info.IsDatabaseProvider &&
            extension.GetType().Assembly == typeof(SqlServerMigrationsSqlGenerator).Assembly))
            optionsBuilder.ReplaceService<IMigrationsSqlGenerator, SqlServerTenantMigrationsSqlGenerator>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<SeparationSettlementOrchestration>();
        modelBuilder.Entity<SeparationSettlementEvent>();
        modelBuilder.Entity<SeparationExitExecution>();
        modelBuilder.Entity<SeparationExitExecutionEvent>();
        modelBuilder.Entity<OvertimePolicy>();
        modelBuilder.Entity<OvertimeRequest>();
        modelBuilder.Entity<EmployeeMonthlyOvertime>();
        modelBuilder.Entity<PayrollOvertimeSnapshot>();
        modelBuilder.Entity<CompOffPolicy>();
        modelBuilder.Entity<CompOffEarning>();
        modelBuilder.Entity<CompOffLedgerEntry>();
        modelBuilder.Entity<CompOffLeaveAllocation>();

        if (Database.IsMySql())
        {
            modelBuilder.Entity<PayrollInputBatch>()
                .HasIndex(x => new { x.TenantId, x.FileHash, x.TemplateId })
                .HasFilter(null);
            modelBuilder.Entity<EmployeeSeparation>()
                .HasIndex(x => new { x.TenantId, x.ActiveEmployeeKey })
                .HasFilter(null);
            modelBuilder.Entity<SeparationSettlementOrchestration>()
                .HasIndex(x => new { x.TenantId, x.PayrollFinalSettlementId })
                .HasFilter(null);
        }

        // Every configuration in this assembly except the catalog's. ApplyConfigurationsFromAssembly scans
        // by type, not by namespace, so without the predicate it would find CatalogTenantBrandingConfiguration
        // and map TenantBranding into every shard's model — a table no shard database has. DatabaseInitializer
        // compares the model's tables against the database's and rebuilds on a mismatch, so that would drop
        // and recreate every tenant's database on every startup.
        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(HrmsDbContext).Assembly,
            type => type.Namespace?.StartsWith(CatalogConfigurationsNamespace, StringComparison.Ordinal) != true);

        var roles = modelBuilder.Entity<RoleEntity>();
        if (SupportsTenantRoles)
        {
            roles.HasIndex(r => new { r.TenantId, r.Name }).IsUnique();
            roles.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            roles.HasQueryFilter(r => r.TenantId == null || r.TenantId == _tenantContext.TenantId);
        }
        else
        {
            roles.Ignore(r => r.TenantId);
            roles.HasIndex(r => r.Name).IsUnique();
        }

        if (Database.IsSqlServer())
        {
            modelBuilder.Entity<WelcomeInvitationBatch>()
                .HasMany(x => x.Attempts).WithOne(x => x.Batch).HasForeignKey(x => x.BatchId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        }

        if (Database.IsMySql())
        {
            modelBuilder.Entity<ConfirmationReviewerReview>()
                .HasIndex(x => new
                {
                    x.TenantId,
                    x.ConfirmationReviewCaseId,
                    x.ReviewRound,
                    x.ReviewerType,
                    x.VersionNumber
                })
                .HasDatabaseName("IX_ConfReviewerReviews_Tenant_Case_Round_Type_Version");

            // MySql.Data returns DateTime for SQL date columns. Apply one provider-wide conversion so every
            // DateOnly property materializes correctly without changing the domain model or SQL date schema.
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateOnly))
                    {
                        modelBuilder.Entity(entityType.ClrType).Property(property.Name)
                            .HasConversion(new MySqlDateOnlyConverter())
                            .HasColumnType("date");
                    }
                    else if (property.ClrType == typeof(DateOnly?))
                    {
                        modelBuilder.Entity(entityType.ClrType).Property(property.Name)
                            .HasConversion(new MySqlNullableDateOnlyConverter())
                            .HasColumnType("date");
                    }
                }
            }

            // Oracle's provider does not consume SQL Server's computed-column expression. Keep the same
            // unordered GUID-pair invariant using MySQL's stored generated-column syntax.
            modelBuilder.Entity<LeavePolicyClubbingRule>()
                .Property<string>("NormalizedPairKey")
                .HasComputedColumnSql(
                    "CASE WHEN CAST(`LowerLeavePolicyRuleId` AS CHAR(36)) < CAST(`HigherLeavePolicyRuleId` AS CHAR(36)) "
                    + "THEN CONCAT(CAST(`LowerLeavePolicyRuleId` AS CHAR(36)), ':', CAST(`HigherLeavePolicyRuleId` AS CHAR(36))) "
                    + "ELSE CONCAT(CAST(`HigherLeavePolicyRuleId` AS CHAR(36)), ':', CAST(`LowerLeavePolicyRuleId` AS CHAR(36))) END",
                    stored: true)
                .HasMaxLength(73);

            // InnoDB's ordinary unique-index NULL semantics provide the same multiple-null behavior as the
            // SQL Server filtered lifecycle index, so no SQL Server filter expression is sent to MySQL.
            modelBuilder.Entity<LeaveBalanceTransaction>()
                .HasIndex(x => new { x.TenantId, x.LeaveRequestId, x.TransactionType })
                .IsUnique()
                .HasFilter(null);

            // Oracle's MySQL provider does not translate SQL Server's square-bracket identifiers in
            // check constraints. Keep the shared SQL Server expressions unchanged and provide the
            // equivalent MySQL-quoted expressions only for the MySQL model.
            modelBuilder.Entity<AccountEmployeeLinkEvent>().ToTable("AccountEmployeeLinkEvents", t => t.HasCheckConstraint(
                "CK_AccountEmployeeLinkEvents_Shape",
                "`Sequence` > 0 AND `Operation` IN ('Link','Unlink','Replace') AND `Reason` <> '' AND `CorrelationId` <> '' AND ((`Operation` = 'Link' AND `PreviousLinkId` IS NULL AND `BeforeEmployeeId` IS NULL AND `NewLinkId` = `Id` AND `AfterEmployeeId` IS NOT NULL) OR (`Operation` = 'Unlink' AND `PreviousLinkId` IS NOT NULL AND `BeforeEmployeeId` IS NOT NULL AND `NewLinkId` IS NULL AND `AfterEmployeeId` IS NULL) OR (`Operation` = 'Replace' AND `PreviousLinkId` IS NOT NULL AND `BeforeEmployeeId` IS NOT NULL AND `NewLinkId` = `Id` AND `AfterEmployeeId` IS NOT NULL AND `BeforeEmployeeId` <> `AfterEmployeeId`))"));
            modelBuilder.Entity<EmployeeLeaveBalance>().ToTable("EmployeeLeaveBalances", t => t.HasCheckConstraint(
                "CK_EmployeeLeaveBalances_NonNegativeAndAvailable",
                "`GrantedQuantity` >= 0 AND `ReservedQuantity` >= 0 AND `ConsumedQuantity` >= 0 AND `ReservedQuantity` + `ConsumedQuantity` <= `GrantedQuantity`"));
            modelBuilder.Entity<LeaveBalanceTransaction>().ToTable("LeaveBalanceTransactions", t => t.HasCheckConstraint(
                "CK_LeaveBalanceTransactions_PositiveQuantity",
                "`Quantity` > 0"));
            modelBuilder.Entity<LeavePolicyClubbingRule>().ToTable("LeavePolicyClubbingRules", t => t.HasCheckConstraint(
                "CK_LeavePolicyClubbingRules_DifferentParticipants",
                "`LowerLeavePolicyRuleId` <> `HigherLeavePolicyRuleId`"));
            modelBuilder.Entity<LeaveRequest>().ToTable("LeaveRequests", t => t.HasCheckConstraint(
                "CK_LeaveRequests_DateAndQuantity",
                "`StartDate` <= `EndDate` AND `RequestedQuantity` >= 0 AND `ChargeableQuantity` >= 0"));
            modelBuilder.Entity<LeaveRequestDay>().ToTable("LeaveRequestDays", t => t.HasCheckConstraint(
                "CK_LeaveRequestDays_NonNegativeQuantity",
                "`RequestedQuantity` >= 0 AND `ChargeableQuantity` >= 0"));

            // Keep the two self-referencing AccountEmployeeLinkEvent foreign-key names distinct within
            // MySQL's identifier-length limit. The shared mappings and SQL Server names remain unchanged.
            modelBuilder.Entity<AccountEmployeeLinkEvent>()
                .HasOne(x => x.PreviousEvent)
                .WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubjectUserId, x.PreviousEventId })
                .HasPrincipalKey(x => new { x.TenantId, x.SubjectUserId, x.Id })
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_AELE_PreviousEvent");

            modelBuilder.Entity<AccountEmployeeLinkEvent>()
                .HasOne(x => x.PreviousLink)
                .WithMany()
                .HasForeignKey(x => new { x.TenantId, x.SubjectUserId, x.PreviousLinkId })
                .HasPrincipalKey(x => new { x.TenantId, x.SubjectUserId, x.Id })
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_AELE_PreviousLink");

            modelBuilder.Entity<LeaveRequest>()
                .Property(x => x.RowVersion)
                .HasColumnType("binary(16)")
                .IsRequired()
                .IsConcurrencyToken()
                .ValueGeneratedNever();
            modelBuilder.Entity<EmployeeLeaveBalance>()
                .Property(x => x.RowVersion)
                .HasColumnType("binary(16)")
                .IsRequired()
                .IsConcurrencyToken()
                .ValueGeneratedNever();
            modelBuilder.Entity<EmployeeCodeSequence>()
                .Property(x => x.RowVersion)
                .HasColumnType("binary(16)")
                .IsRequired()
                .IsConcurrencyToken()
                .ValueGeneratedNever();
        }

        // SQL Server supplies rowversion values, while SQLite (used by the isolated test database) does
        // not have that type. Keep the concurrency column non-null and provider-safe in SQLite so sequence
        // allocation can exercise the same transaction path without a provider-specific insert failure.
        if (Database.IsSqlite())
        {
            modelBuilder.Entity<EmployeeCodeSequence>()
                .Property(e => e.RowVersion)
                .IsRequired()
                .ValueGeneratedNever();
            modelBuilder.Entity<EmployeeLeaveBalance>()
                .Property(e => e.RowVersion)
                .IsRequired()
                .ValueGeneratedNever();
            modelBuilder.Entity<LeaveRequest>()
                .Property(e => e.RowVersion)
                .IsRequired()
                .ValueGeneratedNever();

            // The production computed expression uses SQL Server CONVERT(varchar(36), ...). SQLite stores
            // GUIDs as text and has no CONVERT/varchar function, so keep the same canonical unordered-pair
            // value with SQLite's text comparison/concatenation for the isolated test/development provider.
            modelBuilder.Entity<LeavePolicyClubbingRule>()
                .Property<string>("NormalizedPairKey")
                .HasComputedColumnSql(
                    "CASE WHEN [LowerLeavePolicyRuleId] < [HigherLeavePolicyRuleId] THEN [LowerLeavePolicyRuleId] || ':' || [HigherLeavePolicyRuleId] ELSE [HigherLeavePolicyRuleId] || ':' || [LowerLeavePolicyRuleId] END",
                    stored: true)
                .HasMaxLength(73);
        }

        // Belt and braces for the same exclusion, and it has to come *after* the sweep: an explicit
        // configuration applied later overrides an earlier Ignore, silently. With no catalog configuration
        // in the model TenantBranding is only reachable by convention through Tenant.Branding, which
        // TenantConfiguration ignores — but stating the entity-type ignore here means the shard model stays
        // correct even if someone adds a branding navigation somewhere else, instead of quietly regrowing a
        // table that no shard database has.
        modelBuilder.Ignore<TenantBranding>();

        // Tenant global query filters. The predicate references the DbContext instance member, so EF
        // re-evaluates it per query against the current request's tenant. When no tenant is resolved
        // (TenantId == null) the predicate matches no rows: reads must be tenant-scoped, and bootstrap
        // paths (login lookup, seeding) opt out explicitly with IgnoreQueryFilters().
        modelBuilder.Entity<User>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<UserInvitation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<WelcomeInvitationBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<WelcomeInvitationAttempt>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AccountEmployeeCurrentLink>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AccountEmployeeLinkEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<UserRole>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<UserRoleAssignmentEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<UserRoleAssignmentScope>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AuthorizationConfigurationEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<RefreshToken>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Department>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Designation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Bank>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Employee>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);

        // Employee sub-entity query filters
        modelBuilder.Entity<EmployeeContact>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeAddress>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeFamily>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeEducation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeEmploymentHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeePreviousEmployment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeBankDetail>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeDocument>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeSupervisor>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeAdditionalInfo>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeAuditLog>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeEmployment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationClearanceTemplate>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationClearanceTemplateItem>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationClearance>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationClearanceTask>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationAssetReturn>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationClearanceEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewTemplate>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewTemplateVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewQuestion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewQuestionOption>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterview>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewResponse>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewResponseRevision>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewHrNote>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitInterviewEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitExecution>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationExitExecutionEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ImportBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeImportOperation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeImportRow>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeImportRecoveryAudit>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveType>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePeriod>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicy>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyVersionAuditEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyEligibilityRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyEntitlementRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyRequestRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyCalendarRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyAttachmentRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyClubbingRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyCancellationRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeavePolicyApplicabilitySet>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationPolicy>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationPolicyVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationPolicyRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationPolicyApplicabilitySet>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeLeaveBalance>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveBalanceTransaction>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<CompOffPolicy>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<CompOffEarning>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<CompOffLedgerEntry>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<CompOffLeaveAllocation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveBalanceImportBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveBalanceImportRow>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveRequest>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveRequestDay>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveRequestEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveReminderDelivery>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReminderDelivery>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationSchedulerSetting>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationRatingScale>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationRatingScaleValue>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewQuestion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewQuestionOption>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewQuestionApplicabilitySet>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewCase>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewCaseQuestion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewCaseQuestionOption>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewCaseRatingValue>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewerReview>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewResponse>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewResponseOption>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationReviewCaseEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationDecisionRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationDecisionCalculation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationDecision>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationProbationCycle>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ConfirmationProbationExtension>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Holiday>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<WeeklyOffConfiguration>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<WeeklyOffDay>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Shift>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ShiftBreak>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ShiftPattern>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ShiftPatternDay>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ShiftApplicabilityRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeRosterDay>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeRosterChangeHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<RosterUploadBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<RosterUploadRow>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendancePunch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeAttendanceDay>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceRegularizationRequest>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceRegularizationEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceAdjustment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceAdminCorrection>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceOnDutyRequest>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendanceOnDutyEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendancePeriod>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<AttendancePeriodEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeAttendanceMonthlySummary>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAttendanceSnapshot>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryComponent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryComponentHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryStructure>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryStructureVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryStructureComponent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SalaryStructureHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeSalaryAssignment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeSalaryComponent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeSalaryAssignmentHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollPeriod>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollPeriodHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRun>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRunEmployee>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRunHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollResult>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollResultComponent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollCalculationError>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollCalculationHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryConfiguration>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryConfigurationVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryComponentBasis>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutorySlab>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeStatutoryProfile>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeStatutoryProfileHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryConfigurationHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryResult>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Payslip>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayslipLine>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayslipHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRetroCase>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRetroResult>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRetroComponent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAdjustment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAdjustmentReason>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAdjustmentApplication>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollCorrectionSnapshot>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollReversal>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAdjustmentHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAdjustmentNumberSequence>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputLine>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputTemplate>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputTemplateColumn>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputValidationIssue>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxRun>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxEmployee>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxPreviousEmployerInput>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxAdjustment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxStatement>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<YearEndTaxHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingDefinition>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingConnectionProfile>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingDefinitionVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingFieldMapping>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingRun>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingRunItem>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingValidationIssue>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingPackage>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingSubmission>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingSubmissionAttempt>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingAcknowledgement>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<StatutoryFilingHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollInputHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<OvertimePolicy>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<OvertimeRequest>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeMonthlyOvertime>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollOvertimeSnapshot>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollRetroHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<FinalSettlementCase>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<FinalSettlementLine>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<FinalSettlementHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LoanProduct>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LoanProductVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeLoan>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LoanInstallment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LoanRepayment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LoanHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementCategory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementPolicyVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementClaim>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementClaimLine>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementAttachment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementSettlement>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<ReimbursementHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<GratuityPolicy>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<GratuityPolicyVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<GratuityCalculation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<GratuityOverride>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveEncashmentCalculation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<NoticeSettlementCalculation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SeparationBenefitHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollCompliancePeriod>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryReturnBatch>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryReturnEmployee>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryReturnSource>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryComplianceHistory>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollStatutoryChallan>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollVarianceControl>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAnalyticsSnapshot>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollReconciliation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollReconciliationFinding>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PayrollAnomalyFlag>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);

        // Organizational hierarchy master query filters
        modelBuilder.Entity<HoldingCompany>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Lob>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Organisation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SubDepartment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Section>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SubSection>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Function>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<SubFunction>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<Grade>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeType>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<WorkLocation>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<CostCenter>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<PositionChangeReason>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveWorkflowVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveWorkflowAssignment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveRequestApprovalStep>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<LeaveWorkflowAudit>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeConfig>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeConfigVersion>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeConfigurationAuditEvent>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeRule>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeRuleCondition>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeSegment>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        modelBuilder.Entity<EmployeeCodeSequence>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
    }

    public override int SaveChanges() => SaveChangesAsync().GetAwaiter().GetResult();

    public async Task<bool> RequiresUniqueOfficialEmailAsync(Guid tenantId, CancellationToken ct) =>
        _catalog is null || !await _catalog.TenantBranding.AsNoTracking().AnyAsync(
            b => b.TenantId == tenantId && b.LoginIdentifierMode == TenantLoginIdentifierMode.EmployeeCodeOnly, ct);

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        ApplyAuditAndTenantStamps();
        var changes = ChangeTracker.Entries<Employee>()
            .Where(e => e.State == EntityState.Added || e.Property(x => x.Email).IsModified)
            .Select(e => e.Entity).GroupBy(e => e.TenantId).OrderBy(g => g.Key).ToList();
        if (changes.Count == 0) return await base.SaveChangesAsync(cancellationToken);

        await using var transaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        foreach (var group in changes)
        {
            // Use the same tenant row lock as the login-mode preflight.
            await Tenants.Where(t => t.Id == group.Key).ExecuteUpdateAsync(
                s => s.SetProperty(t => t.Status, t => t.Status), cancellationToken);
            var unique = await RequiresUniqueOfficialEmailAsync(group.Key, cancellationToken);
            foreach (var employee in group)
                employee.OfficialEmailKey = unique ? employee.Email.Trim().ToLowerInvariant() : null;
        }
        var saved = await base.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => Database.BeginTransactionAsync(cancellationToken);

    public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => Database.BeginTransactionAsync(isolationLevel, cancellationToken);

    public void ClearChangeTracker() => ChangeTracker.Clear();

    /// <summary>
    /// Sets audit timestamps and enforces the tenant guard on tenant-scoped rows — stamping the
    /// resolved tenant on insert and freezing TenantId on update. Called on every save so business/
    /// service code never has to remember to do it.
    /// </summary>
    private void ApplyAuditAndTenantStamps()
    {
        var utcNow = DateTime.UtcNow;
        foreach (var entry in ChangeTracker.Entries<AccountEmployeeLinkEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Account employee link events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<EmployeeImportRecoveryAudit>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Employee import recovery audit records are append-only.");
        }
        foreach (var entry in ChangeTracker.Entries<LeaveBalanceTransaction>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Leave balance transactions are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<LeaveRequestEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Leave request events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<LeavePolicyVersionAuditEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Leave policy version audit events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<EmployeeCodeConfigurationAuditEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Employee Code configuration audit events are immutable.");
        }

        foreach (var entry in ChangeTracker.Entries<UserRoleAssignmentEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("User role assignment events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<AuthorizationConfigurationEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Authorization configuration events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<UserRoleAssignmentScope>().Where(x => x.State is EntityState.Added or EntityState.Deleted).ToList())
        {
            var scope = entry.Entity;
            AuthorizationConfigurationEvents.Add(new AuthorizationConfigurationEvent
            {
                Id = Guid.NewGuid(),
                TenantId = scope.TenantId,
                EventType = entry.State == EntityState.Added ? AuthorizationConfigurationEventType.RoleScopeAdded : AuthorizationConfigurationEventType.RoleScopeRemoved,
                EntityType = nameof(UserRoleAssignmentScope),
                EntityId = scope.Id,
                RoleId = scope.Assignment?.RoleId,
                UserRoleAssignmentId = scope.UserRoleAssignmentId,
                UserId = scope.Assignment?.UserId,
                ScopeDimension = scope.ScopeType,
                ScopeValueId = scope.ScopeEntityId,
                Action = entry.State == EntityState.Added ? "Added" : "Removed",
                OldValue = entry.State == EntityState.Deleted ? scope.ScopeEntityId.ToString() : null,
                NewValue = entry.State == EntityState.Added ? scope.ScopeEntityId.ToString() : null,
                Reason = scope.Assignment?.AssignmentReason,
                ActorUserId = _tenantContext.UserId ?? Guid.Empty,
                OccurredAtUtc = utcNow
            });
        }
        foreach (var entry in ChangeTracker.Entries<EmployeeRosterChangeHistory>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Roster change history is immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<AttendancePeriodEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Attendance period events are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries<AttendanceAdminCorrection>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Attendance admin corrections are immutable.");
        }
        foreach (var entry in ChangeTracker.Entries())
        {
            // Defense in depth for tenant-scoped rows (spec: isolate on create AND update).
            if (entry.Entity is ITenantEntity tenantEntity)
            {
                if (entry.State == EntityState.Added && _tenantContext.TenantId is Guid tenantId)
                {
                    // Force new rows onto the server-resolved tenant, ignoring any client-supplied TenantId.
                    tenantEntity.TenantId = tenantId;
                }
                else if (entry.State == EntityState.Modified)
                {
                    // TenantId is immutable after insert: an update can never relocate a row to another tenant.
                    entry.Property(nameof(ITenantEntity.TenantId)).IsModified = false;
                }
            }

            if (entry.Entity is BaseEntity auditable)
            {
                switch (entry.State)
                {
                    case EntityState.Added:
                        if (auditable.CreatedDate == default)
                        {
                            auditable.CreatedDate = utcNow;
                        }
                        break;
                    case EntityState.Modified:
                        auditable.ModifiedDate = utcNow;
                        entry.Property(nameof(BaseEntity.CreatedDate)).IsModified = false;
                        break;
                }
            }
        }
    }
}
