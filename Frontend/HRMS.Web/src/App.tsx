import { type ReactNode } from 'react'
import { Navigate, Route, Routes, useLocation, useParams } from 'react-router-dom'
import { AuthProvider } from './auth/AuthProvider.tsx'
import { Permissions } from './auth/permissions.ts'
import { RequireAuth } from './auth/RequireAuth.tsx'
import { RequirePermission } from './auth/RequirePermission.tsx'
import { useAuth } from './auth/useAuth.ts'
import { ErrorBoundary } from './components/ErrorBoundary.tsx'
import { AppLayout } from './layout/AppLayout.tsx'
import { DashboardPage } from './pages/DashboardPage.tsx'
import { EmployeeDetailPage } from './pages/employees/EmployeeDetailPage.tsx'
import { EmployeeFormPage } from './pages/employees/EmployeeFormPage.tsx'
import { EmployeesPage } from './pages/employees/EmployeesPage.tsx'
import { EmployeeBulkUploadPage } from './pages/employees/EmployeeBulkUploadPage.tsx'
import { ForbiddenPage } from './pages/ForbiddenPage.tsx'
import { LoginPage } from './pages/LoginPage.tsx'
import { SetPasswordPage } from './pages/SetPasswordPage.tsx'
import { WorkspacePickerPage } from './pages/WorkspacePickerPage.tsx'
import { NotFoundPage } from './pages/NotFoundPage.tsx'
import { EmployeeCodeConfigurationPage } from './pages/EmployeeCodeConfigurationPage.tsx'
import { MyProfilePage } from './pages/MyProfilePage.tsx'
import { TenantLoginSettingsPage } from './pages/TenantLoginSettingsPage.tsx'
import { ForgotPasswordPage } from './pages/ForgotPasswordPage.tsx'
import { ChangePasswordPage } from './pages/ChangePasswordPage.tsx'
import { TenantPasswordRecoverySettingsPage } from './pages/TenantPasswordRecoverySettingsPage.tsx'
import { ConfigurationCenterPage } from './pages/ConfigurationCenterPage.tsx'
import { WelcomeInvitationsPage } from './pages/communication/WelcomeInvitationsPage.tsx'
import { isApexHost } from './lib/isApexHost.ts'
import { isPlatformHost } from './lib/isPlatformHost.ts'
import { MasterManagementPage } from './pages/masters/MasterManagementPage.tsx'
import { AccountEmployeeLinksPage } from './pages/administration/AccountEmployeeLinksPage.tsx'
import { RoleManagementPage } from './pages/administration/RoleManagementPage.tsx'
import { PageAccessManagementPage } from './pages/administration/PageAccessManagementPage.tsx'
import { LeaveTypesPage } from './pages/leave/LeaveTypesPage.tsx'
import { LeavePeriodsPage } from './pages/leave/LeavePeriodsPage.tsx'
import { LeavePoliciesPage } from './pages/leave/LeavePoliciesPage.tsx'
import { LeavePolicyEditorPage } from './pages/leave/LeavePolicyEditorPage.tsx'
import { ConfirmationPoliciesPage } from './pages/confirmation/ConfirmationPoliciesPage.tsx'
import { ConfirmationPolicyEditorPage } from './pages/confirmation/ConfirmationPolicyEditorPage.tsx'
import { ConfirmationSchedulerPage } from './pages/confirmation/ConfirmationSchedulerPage.tsx'
import { RatingScalesPage } from './pages/confirmation/RatingScalesPage.tsx'
import { RatingScaleEditorPage } from './pages/confirmation/RatingScaleEditorPage.tsx'
import { ReviewQuestionsPage } from './pages/confirmation/ReviewQuestionsPage.tsx'
import { ReviewQuestionEditorPage } from './pages/confirmation/ReviewQuestionEditorPage.tsx'
import { ConfirmationReviewCasesPage } from './pages/confirmation/ConfirmationReviewCasesPage.tsx'
import { ConfirmationReviewCaseDetailPage } from './pages/confirmation/ConfirmationReviewCaseDetailPage.tsx'
import { ConfirmationDashboardPage } from './pages/confirmation/ConfirmationDashboardPage.tsx'
import { LeaveRequestPreviewPage } from './pages/leave/LeaveRequestPreviewPage.tsx'
import { LeaveWorkingDayCalendarPage } from './pages/leave/LeaveWorkingDayCalendarPage.tsx'
import { MyLeaveRequestDetailPage, MyLeaveRequestsPage } from './pages/leave/MyLeaveRequestsPage.tsx'
import { LeaveApprovalDetailPage, LeaveApprovalsPage } from './pages/leave/LeaveApprovalsPage.tsx'
import { LeaveWorkflowSettingsPage } from './pages/leave/LeaveWorkflowSettingsPage.tsx'
import { LeaveWorkflowAdminPage } from './pages/leave/LeaveWorkflowAdminPage.tsx'
import { TeamLeaveCalendarPage } from './pages/leave/TeamLeaveCalendarPage.tsx'
import { LeaveBalanceImportPage } from './pages/leave/LeaveBalanceImportPage.tsx'
import { LeaveDashboardPage } from './pages/leave/LeaveDashboardPage.tsx'
import { LeaveReportsPage } from './pages/leave/LeaveReportsPage.tsx'
import { AttendanceFoundationPage } from './pages/attendance/AttendanceFoundationPage.tsx'
import { ShiftPatternsPage } from './pages/attendance/ShiftPatternsPage.tsx'
import { MyAttendancePage } from './pages/attendance/MyAttendancePage.tsx'
import { ManagerAttendancePage } from './pages/attendance/ManagerAttendancePage.tsx'
import { AttendanceRequestsPage } from './pages/attendance/AttendanceRequestsPage.tsx'
import { AttendanceReportPage, AttendanceReportsLandingPage } from './pages/attendance/AttendanceReportsPage.tsx'
import { AttendanceMonthlyFinalizationPage } from './pages/attendance/AttendanceMonthlyFinalizationPage.tsx'
import { AttendanceOperationsPage } from './pages/attendance/AttendanceOperationsPage.tsx'
import { MyAttendanceExceptionsPage } from './pages/attendance/MyAttendanceExceptionsPage.tsx'
import { MyMonthlyAttendancePage } from './pages/attendance/MyMonthlyAttendancePage.tsx'
import { OvertimePage } from './pages/attendance/OvertimePage.tsx'
import { CompOffPage } from './pages/attendance/CompOffPage.tsx'
import { CompOffOperationsPage } from './pages/attendance/CompOffOperationsPage.tsx'
import { AttendanceDevicesPage } from './pages/attendance/AttendanceDevicesPage.tsx'
import { PlatformTenantsPage } from './pages/platform/PlatformTenantsPage.tsx'
import { PlatformLoginPage } from './pages/platform/PlatformLoginPage.tsx'
import { PlatformRecoveryPage } from './pages/platform/PlatformRecoveryPage.tsx'
import { PlatformAuthProvider, usePlatformAuth } from './auth/PlatformAuthProvider.tsx'
import { RequirePlatformAuth } from './auth/RequirePlatformAuth.tsx'
import { SalaryComponentsPage } from './pages/payroll/SalaryComponentsPage.tsx'
import { StatutoryConfigurationsPage } from './pages/payroll/StatutoryConfigurationsPage.tsx'
import { SalaryStructuresPage } from './pages/payroll/SalaryStructuresPage.tsx'
import { EmployeeSalaryAssignmentsPage } from './pages/payroll/EmployeeSalaryAssignmentsPage.tsx'
import { PayrollPeriodsRunsPage } from './pages/payroll/PayrollPeriodsRunsPage.tsx'
import { MyPayslipsPage } from './pages/payroll/MyPayslipsPage.tsx'
import { BankAdvicePage } from './pages/payroll/BankAdvicePage.tsx'
import { PayrollAccountingPage } from './pages/payroll/PayrollAccountingPage.tsx'
import { PayrollAccountingConfigurationPage } from './pages/payroll/PayrollAccountingConfigurationPage.tsx'
import { PayrollRetroPage } from './pages/payroll/PayrollRetroPage.tsx'
import { FinalSettlementPage } from './pages/payroll/FinalSettlementPage.tsx'
import { StatutoryCompliancePage } from './pages/payroll/StatutoryCompliancePage.tsx'
import { PayrollConfigurationHealthPage } from './pages/payroll/PayrollConfigurationHealthPage.tsx'
import { PayrollOperationsDashboardPage } from './pages/payroll/PayrollOperationsDashboardPage.tsx'
import { PayrollProductionHealthPage } from './pages/payroll/PayrollProductionHealthPage.tsx'
import { MyLoansPage, PayrollLoansPage } from './pages/payroll/PayrollLoansPage.tsx'
import { ReimbursementsPage } from './pages/payroll/ReimbursementsPage.tsx'
import { MyReimbursementsPage } from './pages/payroll/MyReimbursementsPage.tsx'
import { MySeparationBenefitsPage, SeparationBenefitsPage } from './pages/payroll/SeparationBenefitsPage.tsx'
import { MyVariablePayPage, VariablePayPage } from './pages/payroll/VariablePayPage.tsx'
import { PayrollAdjustmentsPage } from './pages/payroll/PayrollAdjustmentsPage.tsx'
import { MyPayrollAdjustmentsPage } from './pages/payroll/MyPayrollAdjustmentsPage.tsx'
import { MyTaxDeclarationsPage } from './pages/payroll/MyTaxDeclarationsPage.tsx'
import { PayrollOffCyclePage } from './pages/payroll/PayrollOffCyclePage.tsx'
import { PayrollAnalyticsPage } from './pages/payroll/PayrollAnalyticsPage.tsx'
import { PayrollReportsPage } from './pages/payroll/PayrollReportsPage.tsx'
import { PayrollInputsPage } from './pages/payroll/PayrollInputsPage.tsx'
import { YearEndTaxPage } from './pages/payroll/YearEndTaxPage.tsx'
import { StatutoryFilingsPage } from './pages/payroll/StatutoryFilingsPage.tsx'
import { MySeparationPage } from './pages/separation/MySeparationPage.tsx'
import { SeparationInboxPage } from './pages/separation/SeparationInboxPage.tsx'
import { MyExitInterviewPage } from './pages/separation/MyExitInterviewPage.tsx'
import { ExitInterviewHrInboxPage } from './pages/separation/ExitInterviewHrInboxPage.tsx'
import { ExitInterviewHrDetailPage } from './pages/separation/ExitInterviewHrDetailPage.tsx'
import { ExitInterviewConfigurationPage } from './pages/separation/ExitInterviewConfigurationPage.tsx'
import { ClearanceOperationsPage } from './pages/separation/ClearanceOperationsPage.tsx'
import { SettlementDashboardPage } from './pages/separation/SettlementDashboardPage.tsx'
import { MySeparationDocumentsPage, SeparationDocumentsPage } from './pages/separation/SeparationDocumentsPage.tsx'
import { SeparationDocumentTemplateConfigurationPage } from './pages/separation/SeparationDocumentTemplateConfigurationPage.tsx'
import { SeparationExitClosurePage } from './pages/separation/SeparationExitClosurePage.tsx'

/**
 * Resets the ErrorBoundary on every route change. Without this, a render-time crash on
 * /employees would leave the "Something went wrong" fallback stuck on screen even after
 * the user navigates to /dashboard — because ErrorBoundary only clears its state when it
 * receives new *props*, and a route change inside <Routes> does not re-render <ErrorBoundary>
 * itself.
 *
 * This component exists only to hold `useLocation`, which requires being inside a Router
 * context. It cannot live inside <Routes>, so we key the ErrorBoundary from here instead.
 */
function KeyedErrorBoundary({ children }: { children: ReactNode }) {
  const location = useLocation()
  return <ErrorBoundary key={location.pathname}>{children}</ErrorBoundary>
}

/**
 * The route table.
 *
 * `RequireAuth` is a layout route rather than a wrapper repeated on each element, so a screen added
 * inside it is protected by where it sits — forgetting the guard is not a mistake that can be made one
 * route at a time. Each module then sits behind `RequirePermission` for the *specific* permission its
 * screen needs: a create form requires `Create`, not `View`, so a URL typed by someone who can only read
 * lands on the "no access" page instead of a form whose submit was always going to be refused.
 *
 * Departments and designations share one list component and one form component, configured by a module
 * object. The `key` on each element is what makes that safe: without it React would reuse the mounted
 * `LookupListPage` when moving between the two routes, and its state — including the search box — would
 * carry across from one resource to the other.
 *
 * The catch-all lives *inside* the shell so a mistyped URL keeps the navigation, letting the user click
 * their way out instead of landing on a bare page.
 */
export function App() {
  if (isPlatformHost(window.location.hostname)) return <PlatformApplication />
  return <TenantApplication />
}

function PlatformApplication() {
  return <ErrorBoundary><PlatformAuthProvider><PlatformRoutes /></PlatformAuthProvider></ErrorBoundary>
}

function PlatformRoutes() {
  const { status } = usePlatformAuth()
  return <KeyedErrorBoundary><Routes><Route path="/platform/login" element={<PlatformLoginPage />} /><Route path="/platform/forgot-username" element={<PlatformRecoveryPage mode="username" />} /><Route path="/platform/forgot-password" element={<PlatformRecoveryPage mode="password" />} /><Route path="/platform/reset-password" element={<PlatformRecoveryPage mode="reset" />} /><Route element={<RequirePlatformAuth />}><Route path="/platform/tenants" element={<PlatformTenantsPage />} /><Route path="*" element={<Navigate to={status === 'authenticated' ? '/platform/tenants' : '/platform/login'} replace />} /></Route></Routes></KeyedErrorBoundary>
}

function TenantApplication() {
  const apex = isApexHost(window.location.hostname)

  return (
    <ErrorBoundary>
      <AuthProvider>
        <KeyedErrorBoundary>
        <Routes>
          {apex ? (
            <Route path="/" element={<WorkspacePickerPage />} />
          ) : (
            <>
              <Route path="/login" element={<LoginPage />} />
              <Route path="/set-password" element={<SetPasswordPage />} />
              <Route path="/forgot-password" element={<ForgotPasswordPage />} />

              <Route element={<RequireAuth />}>
                <Route element={<AppLayout />}>
                  <Route index element={<Navigate to="/dashboard" replace />} />
                  <Route path="dashboard" element={<DashboardPage />} />
                  <Route path="configuration" element={<ConfigurationCenterPage />} />
                  <Route path="my-profile" element={<MyProfilePage />} />
                  <Route path="change-password" element={<ChangePasswordPage />} />
                  <Route path="configuration/login-settings" element={<RequirePermission permission={Permissions.user.edit}><TenantLoginSettingsPage /></RequirePermission>} />
                  <Route path="configuration/password-recovery" element={<RequirePermission permission={Permissions.user.edit}><TenantPasswordRecoverySettingsPage /></RequirePermission>} />
                  <Route path="administration/account-employee-links" element={<RequirePermission permission={Permissions.accountEmployeeLink.view}><AccountEmployeeLinksPage /></RequirePermission>} />
                  <Route path="role-management" element={<RequirePermission permission={Permissions.roleManagement.assignmentView}><RoleManagementPage /></RequirePermission>} />
                  <Route path="page-access-management" element={<RequirePermission permission={Permissions.pageAccess.view}><PageAccessManagementPage /></RequirePermission>} />
                  <Route path="payroll/salary-components" element={<RequirePermission permission={Permissions.payroll.salaryComponentView}><SalaryComponentsPage /></RequirePermission>} />
                  <Route path="payroll/statutory" element={<RequirePermission permission={Permissions.payroll.statutoryView}><StatutoryConfigurationsPage /></RequirePermission>} />
                  <Route path="payroll/salary-structures" element={<RequirePermission permission={Permissions.payroll.salaryStructureView}><SalaryStructuresPage /></RequirePermission>} />
                  <Route path="payroll/employee-salary" element={<RequirePermission permission={Permissions.payroll.employeeSalaryView}><EmployeeSalaryAssignmentsPage /></RequirePermission>} />
                  <Route path="payroll/periods" element={<RequirePermission permission={Permissions.payroll.periodView}><PayrollPeriodsRunsPage mode="periods" /></RequirePermission>} />
                  <Route path="payroll/runs" element={<RequirePermission permission={Permissions.payroll.runView}><PayrollPeriodsRunsPage mode="runs" /></RequirePermission>} />
                  <Route path="payroll/my-payslips" element={<RequirePermission permission={Permissions.payroll.payslipViewOwn}><RequireEmployeeIdentity><MyPayslipsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/bank-advice" element={<RequirePermission permission={Permissions.payroll.bankAdviceView}><BankAdvicePage /></RequirePermission>} />
                  <Route path="payroll/accounting" element={<RequirePermission permission={Permissions.payroll.accountingView}><PayrollAccountingPage /></RequirePermission>} />
                  <Route path="payroll/accounting/configuration" element={<RequirePermission permission={Permissions.payroll.accountingManageConfiguration}><PayrollAccountingConfigurationPage /></RequirePermission>} />
                  <Route path="payroll/retro" element={<RequirePermission permission={Permissions.payroll.retroView}><PayrollRetroPage /></RequirePermission>} />
                  <Route path="payroll/final-settlements" element={<RequirePermission permission={Permissions.payroll.finalSettlementView}><FinalSettlementPage /></RequirePermission>} />
                  <Route path="payroll/statutory-compliance" element={<RequirePermission permission={Permissions.payroll.statutoryComplianceView}><StatutoryCompliancePage /></RequirePermission>} />
                  <Route path="payroll/configuration-health" element={<RequirePermission permission={Permissions.payroll.controlsView}><PayrollConfigurationHealthPage /></RequirePermission>} />
                  <Route path="payroll/operations" element={<RequirePermission permission={Permissions.payroll.runView}><PayrollOperationsDashboardPage /></RequirePermission>} />
                  <Route path="payroll/production-health" element={<RequirePermission permission={Permissions.payroll.controlsView}><PayrollProductionHealthPage /></RequirePermission>} />
                  <Route path="payroll/loans" element={<RequirePermission permission={Permissions.payroll.loansView}><PayrollLoansPage /></RequirePermission>} />
                  <Route path="payroll/loan-products" element={<RequirePermission permission={Permissions.payroll.loansManageProducts}><PayrollLoansPage /></RequirePermission>} />
                  <Route path="payroll/my-loans" element={<RequirePermission permission={Permissions.payroll.loansRequest}><RequireEmployeeIdentity><MyLoansPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/reimbursements" element={<RequirePermission permission={Permissions.payroll.reimbursementsView}><ReimbursementsPage /></RequirePermission>} />
                  <Route path="payroll/my-reimbursements" element={<RequirePermission permission={Permissions.payroll.reimbursementsRequest}><RequireEmployeeIdentity><MyReimbursementsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/separation-benefits" element={<RequirePermission permission={Permissions.payroll.separationBenefitsView}><SeparationBenefitsPage /></RequirePermission>} />
                  <Route path="payroll/my-separation-benefits" element={<RequirePermission permission={Permissions.payroll.separationBenefitsView}><RequireEmployeeIdentity><MySeparationBenefitsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/variable-pay" element={<RequirePermission permission={Permissions.payroll.variablePayView}><VariablePayPage /></RequirePermission>} />
                  <Route path="payroll/my-variable-pay" element={<RequirePermission permission={Permissions.payroll.variablePayView}><RequireEmployeeIdentity><MyVariablePayPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/adjustments" element={<RequirePermission permission={Permissions.payroll.adjustmentsView}><PayrollAdjustmentsPage /></RequirePermission>} />
                  <Route path="payroll/inputs" element={<RequirePermission permission={Permissions.payroll.inputView}><PayrollInputsPage /></RequirePermission>} />
                  <Route path="payroll/year-end-tax" element={<RequirePermission permission={Permissions.payroll.yearEndTaxView}><YearEndTaxPage /></RequirePermission>} />
                  <Route path="payroll/statutory-filings" element={<RequirePermission permission={Permissions.payroll.statutoryFilingView}><StatutoryFilingsPage /></RequirePermission>} />
                  <Route path="separation/my-request" element={<RequirePermission permission={Permissions.separation.viewSelf}><RequireEmployeeIdentity><MySeparationPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="separation/my-exit-interview" element={<RequirePermission permission={Permissions.separation.viewSelf}><RequireEmployeeIdentity><MyExitInterviewPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="separation/hr-exit-interviews" element={<RequirePermission permission={Permissions.separation.hrReview}><ExitInterviewHrInboxPage /></RequirePermission>} />
                  <Route path="separation/hr-exit-interviews/:separationId" element={<RequirePermission permission={Permissions.separation.hrReview}><ExitInterviewHrDetailPage /></RequirePermission>} />
                  <Route path="separation/exit-interview-configuration" element={<RequirePermission permission={Permissions.separation.clearanceConfigure}><ExitInterviewConfigurationPage /></RequirePermission>} />
                  <Route path="separation/manager-inbox" element={<RequirePermission permission={Permissions.separation.managerReview}><SeparationInboxPage kind="manager" /></RequirePermission>} />
                  <Route path="separation/hr-inbox" element={<RequirePermission permission={Permissions.separation.hrReview}><SeparationInboxPage kind="hr" /></RequirePermission>} />
                  <Route path="separation/clearance/manager" element={<RequirePermission permission={Permissions.separation.clearanceViewTeam}><ClearanceOperationsPage mode="manager" /></RequirePermission>} />
                  <Route path="separation/clearance/functional" element={<RequirePermission permission={Permissions.separation.clearanceViewAll}><ClearanceOperationsPage mode="functional" /></RequirePermission>} />
                  <Route path="separation/clearance/hr" element={<RequirePermission permission={Permissions.separation.clearanceViewAll}><ClearanceOperationsPage mode="hr" /></RequirePermission>} />
                  <Route path="separation/settlement" element={<RequirePermission permission={Permissions.separation.viewAll}><SettlementDashboardPage /></RequirePermission>} />
                  <Route path="separation/documents" element={<RequirePermission permission={Permissions.separation.viewAll}><SeparationDocumentsPage /></RequirePermission>} />
                  <Route path="separation/document-templates" element={<RequirePermission permission={Permissions.separation.viewAll}><SeparationDocumentTemplateConfigurationPage /></RequirePermission>} />
                  <Route path="separation/exit-closure" element={<RequirePermission permission={Permissions.separation.manage}><SeparationExitClosurePage /></RequirePermission>} />
                  <Route path="separation/my-documents" element={<RequirePermission permission={Permissions.separation.viewSelf}><RequireEmployeeIdentity><MySeparationDocumentsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/off-cycle" element={<RequirePermission permission={Permissions.payroll.offCycleView}><PayrollOffCyclePage /></RequirePermission>} />
                  <Route path="payroll/analytics" element={<RequirePermission permission={Permissions.payroll.analyticsView}><PayrollAnalyticsPage /></RequirePermission>} />
                  <Route path="payroll/reports" element={<RequirePermission permission={Permissions.payroll.analyticsView}><PayrollReportsPage /></RequirePermission>} />
                  <Route path="payroll/my-adjustments" element={<RequirePermission permission={Permissions.payroll.adjustmentsView}><RequireEmployeeIdentity><MyPayrollAdjustmentsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="payroll/my-tax-declarations" element={<RequirePermission permission={Permissions.payroll.taxDeclarationViewOwn}><RequireEmployeeIdentity><MyTaxDeclarationsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="masters/:kind" element={<MasterRouteGuard />} />
                  <Route
                    path="configuration/employee-code"
                    element={
                      <RequirePermission permission={Permissions.employeeCodeConfiguration.view}>
                        <EmployeeCodeConfigurationPage />
                      </RequirePermission>
                    }
                  />
                  <Route path="communication/welcome-invitations" element={<RequirePermission permission={Permissions.welcomeInvitation.view}><WelcomeInvitationsPage /></RequirePermission>} />
                  <Route path="leave-management/types" element={<RequirePermission permission={Permissions.leave.typeManage}><LeaveTypesPage /></RequirePermission>} />
                  <Route path="leave-management/working-day-calendar" element={<RequirePermission permission={Permissions.leave.policyView}><LeaveWorkingDayCalendarPage /></RequirePermission>} />
                  <Route path="leave-management" element={<RequirePermission anyOf={[Permissions.leave.requestViewOwn, Permissions.leave.dashboardViewAll, Permissions.leave.approve]}><LeaveDashboardPage /></RequirePermission>} />
                  <Route path="leave-management/reports" element={<RequirePermission permission={Permissions.leave.reportsView}><LeaveReportsPage /></RequirePermission>} />
                  <Route path="leave-management/periods" element={<RequirePermission permission={Permissions.leave.periodManage}><LeavePeriodsPage /></RequirePermission>} />
                  <Route path="leave-management/policies" element={<RequirePermission permission={Permissions.leave.policyView}><LeavePoliciesPage /></RequirePermission>} />
                  <Route path="leave-management/policies/:policyId" element={<RequirePermission permission={Permissions.leave.policyView}><LeavePolicyEditorPage /></RequirePermission>} />
                  <Route path="confirmation/policies" element={<RequirePermission permission={Permissions.confirmation.policyView}><ConfirmationPoliciesPage /></RequirePermission>} />
                  <Route path="confirmation/policies/:policyId" element={<RequirePermission permission={Permissions.confirmation.policyView}><ConfirmationPolicyEditorPage /></RequirePermission>} />
                  <Route path="confirmation/scheduler" element={<RequirePermission permission={Permissions.confirmation.schedulerView}><ConfirmationSchedulerPage /></RequirePermission>} />
                  <Route path="confirmation/rating-scales" element={<RequirePermission permission={Permissions.confirmation.ratingScaleView}><RatingScalesPage /></RequirePermission>} />
                  <Route path="confirmation/rating-scales/new" element={<RequirePermission permission={Permissions.confirmation.ratingScaleManage}><RatingScaleEditorPage /></RequirePermission>} />
                  <Route path="confirmation/rating-scales/:scaleId" element={<RequirePermission permission={Permissions.confirmation.ratingScaleView}><RatingScaleEditorPage /></RequirePermission>} />
                  <Route path="confirmation/review-questions" element={<RequirePermission permission={Permissions.confirmation.reviewQuestionView}><ReviewQuestionsPage /></RequirePermission>} />
                  <Route path="confirmation/review-questions/new" element={<RequirePermission permission={Permissions.confirmation.reviewQuestionManage}><ReviewQuestionEditorPage /></RequirePermission>} />
                  <Route path="confirmation/review-questions/:questionId" element={<RequirePermission permission={Permissions.confirmation.reviewQuestionView}><ReviewQuestionEditorPage /></RequirePermission>} />
                  <Route path="confirmation/review-cases" element={<RequirePermission permission={Permissions.confirmation.reviewCaseView}><ConfirmationReviewCasesPage /></RequirePermission>} />
                  <Route path="confirmation/review-cases/:caseId" element={<RequirePermission permission={Permissions.confirmation.reviewCaseView}><ConfirmationReviewCaseDetailPage /></RequirePermission>} />
                  <Route path="confirmation/dashboard" element={<RequirePermission permission={Permissions.confirmation.dashboardViewAll}><ConfirmationDashboardPage /></RequirePermission>} />
                  <Route path="leave-management/apply" element={<RequirePermission permission={Permissions.leave.requestCreate}><RequireEmployeeIdentity><LeaveRequestPreviewPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="leave-management/my-requests" element={<RequirePermission permission={Permissions.leave.requestViewOwn}><RequireEmployeeIdentity><MyLeaveRequestsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="leave-management/my-requests/:requestId" element={<RequirePermission permission={Permissions.leave.requestViewOwn}><RequireEmployeeIdentity><MyLeaveRequestDetailPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="leave-management/team-calendar" element={<RequirePermission anyOf={[Permissions.leave.requestViewOwn, Permissions.leave.dashboardViewAll, Permissions.leave.approve]}><TeamLeaveCalendarPage /></RequirePermission>} />
                  <Route path="leave-management/balances/import" element={<RequirePermission permission={Permissions.leave.balanceImport}><LeaveBalanceImportPage /></RequirePermission>} />
                  <Route path="leave-management/approvals" element={<LeaveApprovalsPage />} />
                  <Route path="leave-management/approvals/:requestId" element={<LeaveApprovalDetailPage />} />
                  <Route path="leave-management/approval-workflows" element={<RequirePermission permission={Permissions.leave.policyView}><LeaveWorkflowSettingsPage /></RequirePermission>} />
                  <Route path="leave-management/approval-admin" element={<LeaveWorkflowAdminPage />} />
                    <Route path="attendance" element={<RequirePermission permission={Permissions.attendance.view}><AttendanceFoundationPage /></RequirePermission>} />
                    <Route path="attendance/shifts" element={<RequirePermission permission={Permissions.attendance.view}><AttendanceFoundationPage /></RequirePermission>} />
                    <Route path="attendance/applicability" element={<RequirePermission permission={Permissions.attendance.view}><AttendanceFoundationPage /></RequirePermission>} />
                    <Route path="attendance/roster" element={<RequirePermission permission={Permissions.attendance.view}><AttendanceFoundationPage /></RequirePermission>} />
                  <Route path="attendance/roster-upload" element={<RequirePermission permission={Permissions.attendance.view}><AttendanceFoundationPage /></RequirePermission>} />
                  <Route path="attendance/shift-patterns" element={<RequirePermission permission={Permissions.attendance.view}><ShiftPatternsPage /></RequirePermission>} />
                  <Route path="attendance/my-attendance" element={<RequirePermission permission={Permissions.attendance.view}><RequireEmployeeIdentity><MyAttendancePage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="attendance/my-exceptions" element={<RequirePermission permission={Permissions.attendance.view}><RequireEmployeeIdentity><MyAttendanceExceptionsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="attendance/monthly-finalization" element={<RequirePermission permission={Permissions.attendance.monthlyViewAll}><AttendanceMonthlyFinalizationPage /></RequirePermission>} />
                  <Route path="attendance/operations" element={<RequirePermission permission={Permissions.attendance.exceptionView}><AttendanceOperationsPage /></RequirePermission>} />
                  <Route path="attendance/devices" element={<RequirePermission anyOf={[Permissions.attendance.deviceView, Permissions.attendance.deviceManage, Permissions.attendance.deviceMapping, Permissions.attendance.deviceSync, Permissions.attendance.deviceViewHistory]}><AttendanceDevicesPage /></RequirePermission>} />
                  <Route path="attendance/my-monthly" element={<RequirePermission permission={Permissions.attendance.monthlyViewSelf}><RequireEmployeeIdentity><MyMonthlyAttendancePage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="attendance/team" element={<RequirePermission permission={Permissions.attendance.view}><ManagerAttendancePage /></RequirePermission>} />
                  <Route path="attendance/requests" element={<RequirePermission permission={Permissions.attendance.view}><RequireEmployeeIdentity><AttendanceRequestsPage /></RequireEmployeeIdentity></RequirePermission>} />
                  <Route path="attendance/overtime" element={<RequirePermission anyOf={[Permissions.attendance.overtimeRequest, Permissions.attendance.overtimeViewTeam, Permissions.attendance.overtimeViewAll, Permissions.attendance.overtimeApprove, Permissions.attendance.overtimeFinalize, Permissions.attendance.overtimeReopen]}><OvertimePage /></RequirePermission>} />
                  <Route path="attendance/comp-off" element={<RequirePermission permission={Permissions.attendance.compOffViewSelf}><CompOffPage /></RequirePermission>} />
                  <Route path="attendance/comp-off/operations" element={<RequirePermission anyOf={[Permissions.attendance.compOffViewTeam, Permissions.attendance.compOffViewAll, Permissions.attendance.compOffManage, Permissions.attendance.compOffApprove]}><CompOffOperationsPage /></RequirePermission>} />
                  <Route path="attendance/reports" element={<RequirePermission permission={Permissions.attendance.reportView}><AttendanceReportsLandingPage /></RequirePermission>} />
                  <Route path="attendance/reports/daily" element={<RequirePermission permission={Permissions.attendance.reportView}><AttendanceReportPage kind="daily" /></RequirePermission>} />
                  <Route path="attendance/reports/monthly" element={<RequirePermission permission={Permissions.attendance.reportView}><AttendanceReportPage kind="monthly" /></RequirePermission>} />
                  <Route path="attendance/reports/exceptions" element={<RequirePermission permission={Permissions.attendance.reportView}><RequirePermission permission={Permissions.attendance.exceptionView}><AttendanceReportPage kind="exceptions" /></RequirePermission></RequirePermission>} />
              <Route path="employees">
                <Route
                  path="bulk-upload"
                  element={
                    <RequirePermission permission={Permissions.employee.import}>
                      <RequirePermission anyOf={[Permissions.employee.create, Permissions.employee.edit]}>
                        <RequirePermission permission={Permissions.employeeSensitive.edit}>
                          <EmployeeBulkUploadPage />
                        </RequirePermission>
                      </RequirePermission>
                    </RequirePermission>
                  }
                />
                <Route
                  path="bulk-upload/:operationId"
                  element={
                    <RequirePermission permission={Permissions.employee.import}>
                      <EmployeeBulkUploadPage readOnly />
                    </RequirePermission>
                  }
                />
                <Route
                  index
                  element={
                    <RequirePermission permission={Permissions.employee.view}>
                      <EmployeesPage />
                    </RequirePermission>
                  }
                />
                <Route
                  path="new"
                  element={
                    <RequirePermission permission={Permissions.employee.create}>
                      <EmployeeFormPage />
                    </RequirePermission>
                  }
                />
                <Route
                  path=":id"
                  element={
                    <RequirePermission permission={Permissions.employee.view}>
                      <EmployeeDetailPage />
                    </RequirePermission>
                  }
                />
                <Route
                  path=":id/edit"
                  element={
                    <RequirePermission permission={Permissions.employee.edit}>
                      <EmployeeFormPage />
                    </RequirePermission>
                  }
                />
              </Route>

              <Route path="departments/*" element={<LegacyMasterRedirect kind="departments" />} />
              <Route path="designations/*" element={<LegacyMasterRedirect kind="designations" />} />

              <Route path="forbidden" element={<ForbiddenPage />} />
              <Route path="*" element={<NotFoundPage />} />
            </Route>
          </Route>
          </>
          )}
        </Routes>
        </KeyedErrorBoundary>
      </AuthProvider>
    </ErrorBoundary>
  )
}

function LegacyMasterRedirect({ kind }: { kind: 'departments' | 'designations' }) {
  const { '*': suffix = '' } = useParams()
  const location = useLocation()
  const parts = suffix.split('/').filter(Boolean)
  const legacyId = parts[0] ?? ''
  const query = legacyId === 'new' ? '?add=1' : parts.length >= 2 && parts[1] === 'edit' ? `?edit=${encodeURIComponent(legacyId)}` : location.search
  return <Navigate replace to={`/masters/${kind}${query}`} />
}

function MasterRouteGuard() {
  const { kind } = useParams()
  const permission = kind === 'banks'
    ? Permissions.bankMaster.view
    : kind === 'departments'
    ? Permissions.department.view
    : kind === 'designations'
      ? Permissions.designation.view
      : Permissions.geography.view

  return <RequirePermission permission={permission}><MasterManagementPage /></RequirePermission>
}

function RequireEmployeeIdentity({ children }: { children: ReactNode }) {
  const { user } = useAuth()
  return user?.employeeIdentity?.status === 'Linked'
    ? <>{children}</>
    : <Navigate to="/forbidden" replace />
}
