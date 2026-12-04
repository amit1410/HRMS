# ANEVRA01 HR Admin Welcome Invitation activation review

**Owner-approved. Live activation is pending.** Approval `ANEVRA01-HRADMIN-WELCOME-INVITATION-20261128-0A6B1338` covers the exact 15 inserts described below.

A CA-verified read-only MySQL transaction captured the role and grant snapshot at `2026-11-28T16:55:58.040817Z`. It verified server UUID `b67ecfdc-ea69-11f1-883e-a82bdd4e8222`, endpoint `127.0.0.1:54198`, and database `hrms_anevra01`. The recovery catalog routes `anevra01.localhost` to shard `anevra01` using MySQL. The shard has one tenant, ANEVRA01 (`f92b6b9a-512a-42b2-b653-907cc2c1f70e`), and zero role assignments under another tenant ID.

## Exact permission delta

| Catalog ID | Permission code | Definition now | HR Admin now | Proposed |
|---:|---|---|---|---|
| 305 | `WelcomeInvitation.View` | Missing, ID free | Absent | Insert definition and grant to role 3 |
| 306 | `WelcomeInvitation.Send` | Missing, ID free | Absent | Insert definition and grant to role 3 |
| 307 | `WelcomeInvitation.Resend` | Missing, ID free | Absent | Insert definition and grant to role 3 |
| 308 | `WelcomeInvitation.Retry` | Missing, ID free | Absent | Insert definition and grant to role 3 |
| 309 | `WelcomeInvitation.ViewHistory` | Missing, ID free | Absent | Insert definition and grant to role 3 |

| Record set | Current | Proposed |
|---|---:|---:|
| Permission definitions | 67 | 72 |
| HRAdmin (role 3) direct grants | 38 | 43 |
| Manager (role 5) direct grants | 6 | 6 |
| Employee (role 6) direct grants | 8 | 8 |
| Welcome Invitation grants for Manager / Employee | 0 / 0 | 0 / 0 |
| New grant audit events | 0 | 5 |

The scoped history query found zero explicit role-permission revocations for ANEVRA01. The five proposed names and catalog IDs have no collision. A newly observed revocation or other scope drift stops the proposal for review.

## Approval and safe activation

1. Use the recorded owner approval for this exact delta. The approval file binds the sole active ANEVRA01 TenantAdmin candidate, review reference `bf52da3291d5`, for private audit attribution. The normal-account launcher requires the operator to confirm that attribution and checks the TenantAdmin assignment again before writing.
2. Use a separately authorized administrator transaction on the exact recovery endpoint. Reverify the CA and server UUID, the recovery catalog route, the single-tenant scope, the role names and IDs, all three baseline grant sets below, the free permission names and IDs, and the audit state. Keep other authorization changes paused for the short operation. Compare the baseline inside a serializable transaction with locking reads before inserting. The live tables involved use InnoDB.
3. Insert exactly five `Permissions` rows. Use the IDs and codes in the table and these seed-style descriptions:
   - `305` — `WelcomeInvitation View`
   - `306` — `WelcomeInvitation Send`
   - `307` — `WelcomeInvitation Resend`
   - `308` — `WelcomeInvitation Retry`
   - `309` — `WelcomeInvitation ViewHistory`
4. Add exactly the five `RolePermissions` pairs `(3,305)` through `(3,309)`. Write five grant events to `AuthorizationConfigurationEvents` using the verified tenant ID, role `3`, the corresponding permission ID and code, `RolePermissionGranted` (`0`), entity type `RolePermission`, action and new value `Granted`, UTC time, the actual approved actor, and the approval reference. No existing rows or role assignments are edited by this proposed delta.
5. Before commit, verify permission count 72, role 3's exact grant set equals the recorded 38 plus the five above, roles 5 and 6 match their complete existing sets, and exactly the five intended audit rows were written. Roll back on any mismatch. After commit, confirm effective access using a fresh sign-in or Preview User Access once Page Access is available. Keep the invitation worker and external delivery disabled during verification.

Page Access Management cannot apply this change on the current tenant. `PageAccess.View` and `PageAccess.Manage` are missing from the catalog and zero active tenant users hold both. The normal save may provision every missing permission definition. The default-reconciliation endpoint only accepts `TenantAdmin` and `SuperAdmin`. If activation must go through the UI, review and approve a scoped Page Access bootstrap separately. Once an authenticated Page Access operator and the five definitions are available, select HR Admin (`3`), review History, and save the complete current grant set plus the five approved codes. Compare the full matrix and both lower-role baselines after saving.

HR Admin currently has **zero active holders**. Assigning the role to a named tenant account requires a separate authorization. The captured active-holder counts for Manager and Employee are one and four, respectively.

## Prepared transaction and approval

The `2026-11-28T17:19:24.831839Z` read-only refresh verified all 8 role identities, 67 permission definitions, and 194 role-permission pairs. It found zero ANEVRA01 authorization configuration events and verified the sole active TenantAdmin candidate. The [baseline and approved rows](../../tools/AnevraCutoverRehearsal/AnevraHrAdminPermissionPlan.json) capture the complete reference state.

The [guarded transaction](../../tools/AnevraCutoverRehearsal/AnevraHrAdminPermissionTransaction.py) verifies the exact server and tenant, InnoDB table engines and absence of triggers on the three written tables. It uses locking reads within a serializable transaction to check the full baseline, audit state, and approved actor’s effective tenant administrator role. Before committing, it verifies that the only differences are five permission rows, five grants to HR Admin, and five audit rows. It also checks that role assignments and all prior audit rows match their pre-transaction state.

Disposable MySQL testing verified rollback of all 15 staged rows using a separate session. A deliberately failed audit insert also rolled back the five definitions and five grants. Checks rejected catalog drift, same-count unrelated grant drift, a revocation, an unqualified actor, and a second application after a successful disposable commit. A fresh read-only connection verified the exact committed grants and five audit rows on the disposable instance.

The protected owner approval record is at `D:\HRMS\.anevra01-september-recovery\anevra-hradmin-permission-activation.approval.json`. It contains the approved reference and the privately verified tenant `actorUserId`, which must match `actorReviewReference` `bf52da3291d5`.

| Field | Required value |
|---|---|
| `status` | `APPROVED` after owner approval |
| `action` | `ANEVRA01-HRADMIN-WELCOME-INVITATION-PERMISSIONS` |
| `tenantId` | `f92b6b9a-512a-42b2-b653-907cc2c1f70e` |
| `serverUuid` | `b67ecfdc-ea69-11f1-883e-a82bdd4e8222` |
| `planSha256` | `795F2C9EF1C68E419F921E7C61508743D9098B6A721279CD5776A3951E1816C0` |
| `transactionSha256` | `D7764DDB131E6C50896427065DFDD00C10EB7AF67102F917CCBC197EE14459B3` |

Run from the normal `amitk` PowerShell session. Confirm audit attribution only as the approved TenantAdmin. A separate read-only session verifies the persisted delta after commit.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "D:\HRMS\tools\AnevraCutoverRehearsal\Invoke-AnevraHrAdminPermissionActivation.ps1" -Apply -ApprovalFile "D:\HRMS\.anevra01-september-recovery\anevra-hradmin-permission-activation.approval.json"
```

Expect `VERIFIED_HRADMIN_43_MANAGER_6_EMPLOYEE_8_AUDIT_5`. If the commit outcome is uncertain or the post-commit check fails, inspect the live permission and audit rows before considering a retry.

## Active account candidates

The references are derived review labels. The owner can identify the accounts privately in the tenant directory. All five are active in ANEVRA01 and had no overlapping HR Admin assignment at the snapshot.

| Review reference | Current effective roles | Use in this review |
|---|---|---|
| `856eb1f93ff9` | Manager and Employee | Employee-linked candidate for a separately authorized assignment |
| `1e7dad53a97c`, `85f16e512e51`, `a085bc9b8f5e` | Employee only | Employee-linked candidates if HR duties are confirmed |
| `bf52da3291d5` | TenantAdmin | Sole active administrator candidate for audit attribution |

The snapshot verifies account eligibility and assignment overlap. Confirm the intended HR duties privately before assigning the tenant-wide HR Admin role. The existing Role Assignments UI requires `RoleAssignment.Manage`, which is absent from the current catalog. The permission activation leaves role assignments unchanged.

## Complete baseline grant sets

The proposed after-state adds only the five codes in the delta to the HR Admin set below. Manager and Employee retain their recorded sets.

### HRAdmin (3)

```text
Attendance.Exception.View
Attendance.Monthly.Close
Attendance.Monthly.Process
Attendance.Monthly.Reopen
Attendance.Monthly.ViewAll
Attendance.PatternManage
Attendance.Report.Export
Attendance.Report.View
Attendance.RosterManage
Attendance.RosterUpload
Attendance.ShiftManage
Attendance.View
Department.Create
Department.Delete
Department.Edit
Department.View
Designation.Create
Designation.Delete
Designation.Edit
Designation.View
Employee.Create
Employee.Delete
Employee.Edit
Employee.Export
Employee.Import
Employee.View
EmployeeSensitive.Edit
EmployeeSensitive.View
EmploymentHistory.Change
EmploymentHistory.View
Geography.Manage
Geography.View
LeaveDashboard.ViewAll
LeaveReports.Export
LeaveReports.View
User.Create
User.Edit
User.View
```

### Manager (5)

```text
Attendance.Monthly.ViewTeam
Department.View
Designation.View
Employee.View
Geography.View
Leave.Approve
```

### Employee (6)

```text
Attendance.Monthly.ViewSelf
Geography.View
Leave.BalanceViewOwn
Leave.RequestCancelOwn
Leave.RequestCreate
Leave.RequestViewOwn
Leave.RequestWithdrawOwn
Leave.TypeViewAvailable
```
