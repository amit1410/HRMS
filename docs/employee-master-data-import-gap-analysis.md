# Employee master-data import gap analysis

Reviewed on 2026-11-19. This inventory covers the employee create/edit surface and bulk-import pipeline. Verification uses synthetic data.

## Employee sections at the start of Phase 6

| Employee field/section | Existing master | Database entity | Existing API/service | Current Excel coverage | Validation | Gap |
|---|---|---|---|---|---|---|
| Personal/statutory details | Country/State/City; Gender, Blood Group, Marital Status are enums | `Employee` | `EmployeesController`, `EmployeeService` | `Employees` | FluentValidation, tenant geography, sensitive-field permission | Add explicit template version/mode metadata; enums remain fixed values |
| Contact details | None (emails/phones are employee contact data) | `EmployeeContact` | `EmployeeSubResourcesController`, `EmployeeContactService` | `Employees` on creation | Contact validator | Existing-employee contact updates were unavailable |
| Address details | Address type enum and shared geographic codes | `EmployeeAddress` | `EmployeeSubResourcesController`, `EmployeeAddressService` | `EmployeeAddresses` in Create Only and Update Only | Hierarchy, address type, address form validator | Update Only supports insert, update by ID and nullable clears |
| Family details | Free-text relationship and Gender/Blood Group enums | `EmployeeFamily` | `EmployeeSubResourcesController`, `EmployeeFamilyService` | `EmployeeFamily` in Create Only and Update Only | Family form validator and duplicate member check | Update Only supports insert, update by ID and nullable clears |
| Bank details | Tenant Bank master and Account Type/Purpose/Status enums | `EmployeeBankDetail` | `EmployeeSubResourcesController`, `EmployeeBankDetailService` | `EmployeeBankDetails` in Create Only and Update Only | Tenant bank ownership, bank form validator and active-purpose rules | Update Only supports insert, current record updates and selected nullable clears |
| Previous employment | Employment Type enum | `EmployeePreviousEmployment` | `EmployeeSubResourcesController`, `EmployeePreviousEmploymentService` | Not covered | Service validation | Child-sheet import missing |
| Employment/position | Holding Company, LOB, Organization, Department hierarchy, Function hierarchy, Grade, Designation, Employee Type, Country/Work Location, Cost Center, Position Change Reason | `EmployeeEmployment`, `EmployeeEmploymentHistory` | `EmployeeSubResourcesController`, `EmployeeEmploymentService` | Initial position fields are in `Employees` | Parent-child tenant validation and effective-date rules | Update-mode workbook/history import missing |
| Supervisors | Employee directory; supervisor roles are model fields, not a separate master | `EmployeeSupervisor` | `EmployeeSubResourcesController`, `EmployeeSupervisorService` | Manager Employee Code only for initial employment | Same-tenant active manager and hierarchy validation | Dedicated child sheet/history import missing |
| Job status | Job status is employee/history data; status enum is fixed | `Employee`, employment history/audit | `EmployeeService`, `JobStatusService` | Initial `Job Status` text only | Transition/source rules | Dedicated status-history import missing |

## Master/reference inventory

The current template already uses tenant-scoped active records for Holding Companies, LOBs, Organizations, Departments/Sub Departments, Sections/Sub Sections, Functions/Sub Functions, Grades, Designations, Employee Types, Work Locations, Cost Centers and Position Change Reasons. Country/State/City are shared geographic references. Banks are emitted through the existing tenant-scoped bank master lookup and bank-master maintenance APIs.

Enums (`Gender`, `BloodGroup`, `MaritalStatus`, `EmploymentType`, `EmployeeStatus`, `EmploymentChangeReason`, address/account/status enums) are fixed system values and must not be duplicated as configurable masters. Relationship and salutation are currently free-text in the domain/request model; no duplicate master is introduced by this enhancement.

## Import pipeline baseline and compatibility

`EmployeeBulkUploadTemplateService` generates the workbook; `EmployeeBulkUploadValidationService` validates `Employees` and supported child sheets; `EmployeeBulkImportExecutionService` prepares/queues the encrypted artifact; and the worker calls `CreateOnboardingWithinTransactionAsync` followed by service-backed child persistence in the same transaction. Existing workbooks remain valid. Unsupported populated child sheets are rejected rather than silently ignored.

## Phase 2 slice completed

- Preview DTOs now expose `CreateRows`, `UpdateRows`, and `UnchangedRows`; current create-only validation reports valid rows as creates and reports zero updates/unchanged rows.
- The frontend preview renders those counts.
- Populated child sheets initially returned `workbook.child_sheet_not_supported`. Header-only sheets remained compatible.

## Phase 3 implementation status (Create Only slice)

- `EmployeeImportOperation.ImportMode` is persisted as an integer with a `CreateOnly` default. Existing callers and rows remain Create Only. SQL Server and MySQL migration files are present but have not been applied to live databases.
- The preparation API persists `CreateOnly` and reports the mode in preparation, status and history. Preparation, confirmation and worker execution reject the disabled modes. The UI displays the two disabled choices.
- Create Only now parses and persists `EmployeeAddresses`, `EmployeeFamily`, and `EmployeeBankDetails`. Writes are delegated to existing child services inside the employee transaction, retaining tenant filters, service validation, uniqueness, audit, and rollback behavior.
- Child rows require a manual parent Employee Code. The validator checks bank codes against the tenant's active bank master, checks address geography against active shared records, and rejects duplicate child rows and invalid enum values. Child record IDs and explicit clears are disabled.
- `EmployeePreviousEmployment`, `EmployeeSupervisors`, and `EmployeeJobStatusHistory` remain explicitly rejected and are not silently skipped.

## Phase 3B verification

- The Create Only slice passed integration verification for Addresses, Family and Bank Details. The final backend regression run passed 311 tests with zero failures and two skips. The skipped tests are the opt-in MySQL/MinIO acceptance and cleanup entry points. The separate 10,000-row test passed. The backend solution build, frontend TypeScript and production build, and all 20 bulk-upload frontend tests passed.
- `dotnet restore` and `dotnet build` used a separate `.phase3b-verification` artifacts directory. The isolated VSTest diagnostic showed that `testhost` found its runtime configuration and dependencies and launched. Windows then denied the localhost TCP connection with socket error 10013. The controller timed out after 90 seconds and returned exit code 1. An approved run with localhost access reached xUnit. No API process or live tenant database was touched.
- The first rebuilt baseline found a duplicate workbook-level defined name shared by Employees and Addresses. The template now gives the second map a unique name. Address parsing resolves state and city codes within their parent hierarchy and stores the geographic names used by the address form. Family dates of birth and bank account strings are preserved. The parser reuses the form validators and reports child sheet coordinates.
- The integration tests verified same-tenant child persistence, invalid and cross-tenant bank rejection, duplicate rejection on all three child sheets, and explicit errors for unsupported sheets and operations. The bank service rejected a closed account and rolled back the parent, address and family writes. The next employee committed and the failed-row CSV contained one failure.
- Both provider migrations now carry EF discovery metadata and align the default with their model snapshots. The provider checks generated the SQL for `20261118120000_AddEmployeeImportMode` and applied its additive operation to a legacy row in disposable SQLite. The generated DDL also backfilled a legacy row to `CreateOnly` on a dedicated SQL Server 2025 LocalDB instance and a separate MySQL 8.0.46 instance with TCP disabled. Both scratch instances were stopped after verification.
- The isolated 10,000-row SQLite test generated one address, one family member and one bank detail per employee. It interrupted the second bank write, verified that the first employee remained committed and the second rolled back, then reclaimed the expired lease with a fresh context. The final result was 10,000 succeeded, 0 failed and 0 skipped. Terminal replay acquired no lease. The database contained 10,000 distinct imported employee codes and one linked record per employee in each of the three child tables.
- The workbook was 1,410,577 bytes. Generation, preparation and queueing took 16.81 seconds. Worker processing including the interruption and restart took 146.93 seconds. The measured interval through database verification was 163.99 seconds. The isolated test-host process peaked at 634.8 MiB of working set. This measurement includes ClosedXML, EF Core and the in-memory database and is specific to this test environment.
- Build logs, VSTest diagnostics and TRX results are under `artifacts/phase3b-verification-20261118`.

## Phase 4 Update Only workbook contract

- Enter the existing employee code in `Employees` → `Manual Employee Code`. Matching is case-insensitive within the authenticated tenant. The worker can only update those employees. The upload can include just the headers used for this update. Unused columns in the full template should be blank.
- Supported personal fields are salutation, first and last name, middle name, date of birth, gender, blood group, marital status, religion and caste. Use the individual employee forms for contact, employment, birth geography and statutory changes.
- Addresses, Family and Bank Details use the corresponding record ID column for updates. Obtain the IDs through the authorized employee read APIs at `/api/employees/{id}/addresses`, `/family` and `/bank-details`. A blank ID requests an insert. Existing address types, matching family identities and active bank purposes are checked for duplicates. The worker applies parent and child changes together.
- Leave a cell blank to retain its current value. Enter `#CLEAR` in a supported nullable field to clear it. The `Clear Optional Fields` column is reserved in Update Only. Use individual fields to clear a geographic hierarchy and the employee bank form for account lifecycle changes. Existing bank account numbers and address types are immutable in the workbook.
- The API checks Import, Edit and Sensitive Edit for Update Only. Create Only continues to require Import, Create and Sensitive Edit. The worker checks the initiating user's effective roles again when claiming an Update Only operation. The preparation timestamp and record versions fence concurrent changes, and the worker commits row completion and audit records with the data.
- Preview shows field names and child insert actions. It classifies child-only changes as Update. Status labels successful rows as Updated or Unchanged using their audit records. Both count toward the durable success total. Failed rows use the existing server-generated CSV.
- Automatic lease recovery uses the original encrypted workbook and skips committed rows. The legacy operator recovery command is scoped to Create Only. Update Only requires the existing `20261118120000_AddEmployeeImportMode` migration. Phase 4 adds no migration.

### Phase 4 verification

- The isolated backend solution build passed. The bulk-import and migration regression suite reported 317 passed, 0 failed and 2 skipped. The skipped entries are the opt-in MySQL/MinIO acceptance and cleanup tests. Frontend bulk-upload and navigation tests reported 45 passed, 0 failed and 0 skipped, and the production build passed.
- The eight focused SQLite-backed tests passed. They cover the HTTP workflow and mode-specific permissions, update and insert paths for all three child types, stale record rejection, rollback, worker restart and replay.
- The SQLite scale test passed with 5,000 Create Only rows in 69.51 seconds and 5,000 Update Only rows in 48.49 seconds, including workbook generation and preparation. All rows succeeded. The test checked record counts and terminal replay and observed a peak test-host working set of 590.9 MiB. The two operations are the mixed workload for this slice. A single mixed workbook requires Upsert.
- The MySQL 8.0.46 runtime test passed with the real worker, new disposable schema, synthetic employee and three child records. The test instance had TCP disabled. No live tenant was accessed.
- The SQL Server 2025 LocalDB runtime test passed with the real worker and a disposable schema. SQL Server initially rejected an unrelated welcome-invitation foreign key because it created multiple cascade paths. The test changed that one foreign key's delete action in the scratch schema for the retry. The application model, employee-import constraints and production migrations were unchanged. Both native test instances were stopped.

### Phase 4 files

- Application behavior is in `EmployeeBulkUpdateService.cs`, `EmployeeBulkUpdateService.Children.cs`, `EmployeeBulkUploadValidationService.cs`, `EmployeeBulkImportExecutionService.cs`, `EmployeeImportPersistenceService.cs`, `EmployeeAuditService.cs` and `EmployeeImportRecoveryService.cs`.
- The import and validation abstractions, preview and execution DTOs, dependency registration and the two bulk-upload controllers carry the mode and result contract.
- The web changes are in `App.tsx`, `layout/navigation.ts`, `api/employeeBulkUpload.ts` and `EmployeeBulkUploadPage.tsx`. Regression coverage is in the bulk-import execution and HTTP test classes and the corresponding page and navigation tests.
- Build logs and test results are under `artifacts/employee-import-phase4`.

## Phase 5 Upsert workbook contract

- Choose **Create or Update** and enter `Manual Employee Code` as text for every employee row. The code is matched case-insensitively within the authenticated tenant. A workbook can contain new codes, existing codes with changes, and existing codes with no changes. Codes must be unique within the workbook. Preview and results display Create, Update, and Unchanged actions.
- New-code rows follow the full Create Only onboarding contract, including required employment and statutory fields and the tenant's manual-code assignment rules. Use Create Only for automatic code generation. Existing-code rows follow the sparse Update Only contract. Leave a cell blank to keep its value and use `#CLEAR` in a supported optional cell to clear it.
- `EmployeeAddresses`, `EmployeeFamily`, and `EmployeeBankDetails` can contain rows for both new and existing employees. Use the parent employee code to link each child row. For an existing employee, enter the child record ID to patch that record or leave the ID blank to insert. For a new employee, leave record IDs and clear markers blank. Duplicate child identities, cross-employee references, inactive or foreign banks, and changes to immutable or historical fields are subject to the existing import rules.
- Validation, preparation, and confirmation require Employee Import, Create, Edit, and Sensitive Edit. The worker checks the initiating account and effective permissions again when it claims the operation.
- Preparation saves the target employee ID on each update row beside its durable row checkpoint. A null target identifies a prepared create. Revalidation retains the original route on recovery. A renamed or replaced update target, a stale employee or child, or a newly occupied create code produces a row failure. A serializable transaction contains the parent, its children, import audit entries, and the row checkpoint. Claim recovery skips committed rows and the existing tenant/workbook hash prevents duplicate submission.
- The create path writes batch-linked, value-free creation audit entries for the employee and the imported children. Updates retain the Phase 4 field and child audit history. The failed-row CSV includes row failures from either route.

### Phase 5 verification

- The isolated backend solution build passed. The employee-import and migration regression run reported 328 passed, zero failed and two skipped. The skipped entries are the separately gated MySQL/MinIO acceptance and cleanup tests. The Phase 5 MySQL and SQL Server regressions ran and passed. The historical Phase 3 and Phase 4 scale workloads and Phase 4 native runtime test were outside this run.
- The bulk-upload page and navigation suite passed all 47 tests. TypeScript and the production build passed. The changed frontend files completed lint with five warnings from existing patterns and zero errors.
- The final SQLite workload used one 1,556,230-byte workbook containing 5,000 creates and 5,000 updates. A bank-write interruption rolled back the in-flight update, including earlier writes to its parent and children. A fresh context reclaimed the lease and completed all 10,000 rows with zero failures or skips. The test verified 10,000 distinct employees, exactly one record per employee in each child table, and the original audit IDs for the committed create. A terminal replay acquired no lease.
- The final SQLite test took 3 minutes 2 seconds including creation of the 5,000 existing employees. After that setup, building and preparing the mixed workbook took 4.70 seconds. The mixed workload, including the interruption, restart, and consistency checks, took 103.33 seconds. Peak test-host working set was 673.6 MiB.
- The focused SQLite, MySQL, and SQL Server mixed-workbook suite passed all three tests with zero failures or skips. The native tests use dedicated opt-in scratch instances. MySQL 8.0.46 uses the `hrms_phase5_upsert_test` named pipe with TCP disabled (`HRMS_PHASE5_TEST_MYSQL=1`). SQL Server 2025 LocalDB uses `HRMS_Phase5_Upsert_Test` (`HRMS_PHASE5_TEST_SQLSERVER=1`). Each native run creates its own disposable schema, applies the Phase 5 additive column operation, and verifies two creates, one update, one unchanged row, exactly one record per imported employee in each child table, and terminal replay. The LocalDB fixture uses the Phase 4 scratch-only adjustment to the unrelated welcome-invitation foreign key's delete action. Both instances were stopped after verification.
- The initial backend regression run recorded two failures. The persistence fixture needed to supply the new prepared target, and the sparse HTTP fixture needed the existing employee's required statutory fields and job status. Both fixtures were corrected.
- TRX results are under `artifacts/employee-import-phase5/results`. After the regression checks passed, the isolated Upsert-enabled bundle built successfully under `artifacts/employee-import-phase5/frontend-upsert-enabled`. Verification was isolated from the running API and live tenant databases.

### Phase 5 deployment requirements

- Use the approved tenant migration path to apply the changes in order on each MySQL or SQL Server shard before deploying the new API and worker. Phase 5 adds `20261119120000_AddEmployeeImportPreparedTarget` after `20261118120000_AddEmployeeImportMode`. The new nullable `EmployeeImportRows.PreparedTargetEmployeeId` column preserves existing rows without a backfill. The catalog needs no Phase 5 migration. The existing WEB1 recovery-specific migration plans retain their original scope.
- Roll out the API and worker together so a Phase 4 worker cannot claim an Upsert job. Keep the existing encrypted workbook storage and key access in place. The hosted worker still requires the exact `TargetTenantCode` and `TargetOperationId` for each run. The web build exposes **Create or Update** when `VITE_ENABLE_EMPLOYEE_IMPORT_UPSERT=true` and the user has the required permissions. Set the flag for the verified release after the shard migrations and backend rollout.
- For a rollback, stop admitting new Upsert jobs and finish or resolve queued Upsert operations with the Phase 5 worker before reverting it. Retain the additive column until Upsert recovery is no longer needed. The legacy operator recovery command handles Create Only. Upsert uses the durable lease and original workbook for automatic restart.

## Phase 6 coverage

Upsert applies the Create Only contract to new employee codes and the Update Only contract to prepared existing targets. Matching uses the tenant's case-insensitive Manual Employee Code. Blank cells preserve stored values on updates. The original onboarding headers still work. The new employment and additional-information columns are optional.

| Section | Create Only and new Upsert rows | Update Only and existing Upsert rows |
|---|---|---|
| Personal and statutory | Existing name, demographics, birth location, citizenship, statutory identifiers, benefit flags, and Date of Joining | Adds birth country/state/city, citizenship, ESIC applicability and number, PF, Mediclaim, UAN, gratuity, pension, Aadhaar and PAN. Use `#CLEAR` for nullable identifiers and geography. Aadhaar and PAN take replacement values. Clearing ESIC Number requires ESIC Applicable to be No. Clear dependent geographic values explicitly when changing their parent. |
| Contact | Existing official, personal and alternate emails, official and personal phones, emergency number and same-as-current-address flag | Adds sparse updates for the same fields. Optional personal/alternate emails and phone numbers accept `#CLEAR`. Official Email accepts a replacement and keeps the employee directory projection synchronized. |
| Joining and contractual details | Optional confirmation date, referred-by employee code, notice value/unit, start/end dates and notice status | The same fields are patchable. The employment service enforces confirmation policy, the authoritative Date of Joining, active same-tenant referrers and notice rules. Clear nullable fields with `#CLEAR`, subject to those rules. |
| Position and organization | Existing initial employment snapshot uses NewJoining, the existing Date of Joining, all organizational/classification/location codes, status, and the initial L1 manager | The same position assignments can be changed through a dated position command. Enter Employment Effective From and Employment Change Reason. Blank assignment cells carry forward from the snapshot effective on that date. The employment service validates hierarchy, manager eligibility and cycles, current/future state, and revisions. Manager clear requires ManagerChange. An existing date accepts a Correction under the normal revision rules. Grade level uses the grade default while a grade is assigned. |
| Job status | Existing initial Job Status | The Job Status column changes current status through the existing Employment mutation source and its audit. |
| Addresses, family and banks | Existing child inserts | Existing ID-based patch and insert contract, including the Phase 4 clear and immutability rules. |
| Previous employment | `EmployeePreviousEmployment` stores company, designation, location, employment type, tenure dates and proof reference | Stable Previous Employment ID patches a record owned by the employee. Blank ID inserts. Company and tenure form the duplicate key. Nullable values support `#CLEAR`. |
| Education | `EmployeeEducation` stores level, qualification, university, institute, type, specialization, year, score and proof reference | Stable Education Record ID patches an owned record. Blank ID inserts. Level, qualification, institute and year form the duplicate key. Nullable values support `#CLEAR`. |
| Supervisors | `EmployeeSupervisors` stores L2–L5, Time, ERO and CHRO assignments by existing employee code | One row per employee patches the same assignments. An optional Supervisor Record ID must identify that employee's record. `#CLEAR` unassigns an optional role. L1 belongs to the effective-dated position command on Employees. |
| Additional information | Optional Division, PA/PSA, Additional Employee Code and Contract ID on Employees | Sparse patch with nullable clears. Additional Employee Code is supplementary data. Manual Employee Code remains the matching key. |

Organizational references use active tenant master codes. Countries, states and cities use the shared geography hierarchy. Employee references require persisted same-tenant codes and are subject to the business service's eligibility rules. Child rows require a manual parent code on the Employees sheet. Proof fields store the same text reference as the employee form.

Authorized users can obtain existing record IDs from `GET /api/employees/{id}/previous-employment`, `/education`, and `/supervisor`. A row that changes only a child section still counts as an update.

Employment details, existing-employee job status changes, and new effective-dated positions require Employment History Change in addition to the import mode's existing permissions. Preview and preparation enforce the permission. The worker resolves the initiating account's effective grant again when it claims the operation. Changes use the existing employee services and import audit. Audit values are omitted for imported statutory numbers, contact values, and proof references. The serializable row transaction contains the writes, audit entries and durable completion checkpoint. The worker checks the captured employee and child versions and the relevant position timeline before making changes, and lease restart skips committed rows.

### Remaining fields and workflow boundaries

- Date of Joining is set on create and remains on Employee Personal Details. Joining-date corrections for existing employees stay in the employee workflow because they can affect initial history and employee code assignment. The workbook has one Date of Joining and a separate effective date for position commands.
- The importer supports current Job Status and normal forward position changes. Historical job-status backfill, past-effective positions, initialization of a missing timeline for an existing code, and edits by historical position record ID remain outside the workbook contract. Populated legacy `EmployeeJobStatusHistory` sheets are rejected.
- Employee code reassignment, employee deletion, child deletion, bank lifecycle operations, binary document and profile photo upload, and separation/exit processing use their existing workflows. Populated `EmployeeDocuments` sheets are rejected. The position service owns the summary employee status and derived date of leaving.
- Legacy flat fields outside the section forms remain outside the workbook. These include Group Date of Joining, Group ID, Language Known, Payroll Location, the legacy single Address text, and supervisor eligibility categories. The workbook uses structured addresses and master-backed employee type and cost center assignments. System IDs, tenant IDs, audit values, and timestamps are generated by the application.
- The failed-row CSV remains the available results download. A workbook listing all successful and unchanged records remains outside this phase.

### Phase 6 verification

- The isolated backend Release build, frontend TypeScript check, and Upsert-enabled production build passed. The full frontend suite passed all 832 tests across 118 files, and the bulk-upload and navigation regression run passed all 47 tests. Lint reported three existing warnings on the edited page and zero errors.
- The focused backend suite passed 429 tests with zero failures and seven opt-in skips. It covered all three modes, template generation, API authorization, legacy import and employment behavior, and migration discovery. The Phase 6 native tests ran separately.
- The repository-wide backend run finished with 2,604 passed, 116 skipped, and 170 reported failures. The existing Phase 3, 4 and 5 large-workbook regressions passed in that run. Of the 170 reported failures, 166 were provider tests whose dynamic skips were reported as failures after external test database settings were disabled. Three failures in welcome invitations and attendance reproduced against the Phase 5 test assembly. The database-startup configuration test passed when rerun with the expected configuration files copied into the isolated test layout.
- The 2,041,302-byte SQLite workbook contained 5,000 creates and 5,000 updates. It exercised contact and employment details, additional information, previous employment, selected education rows, all three Phase 5 child sheets, and 500 new positions. A synthetic interruption during the first update's previous-employment write rolled back the preceding contact, employment, and position writes for that row. The fresh worker completed all 10,000 rows with zero failures or skips. The committed audit IDs survived recovery. Terminal replay acquired no lease and re-submitting the workbook was rejected. The test verified 10,500 position records and one previous-employment record per imported employee.
- In the SQLite scale run, generation and preparation took 6.79 seconds. The measured interval through interruption, restart, and consistency checks took 375.27 seconds after setup. The complete test took 7 minutes 20 seconds and the test host peaked at 726.8 MiB. Other verification runs were active on the same machine.
- MySQL 8.0.46 and SQL Server 2025 LocalDB each passed the native Phase 6 mixed-workbook regression on a disposable database. Each run verified two creates and two updates, contact and contractual details, position history, education, additional information, previous employment, Phase 5 child coverage, and terminal replay. MySQL used a dedicated named pipe with TCP disabled. SQL Server used the scratch-only welcome-invitation foreign-key adjustment documented in Phase 5. Both scratch servers were stopped.
- Verification logs and TRX files are under `artifacts/employee-import-phase6`. The build and verification used isolated outputs and synthetic records.

### Phase 6 deployment requirements

- Phase 6 uses existing tenant data tables and adds no migration. Confirm that the existing import mode and prepared-target migrations documented in Phase 5 are present on every shard before upgrading the API and worker.
- Roll out the API, worker, and frontend together. Complete existing queued work and keep version 3 template downloads with the Phase 6 worker. Before rolling back, finish or resolve queued work that uses the new columns or child sheets. Keep the encrypted workbook storage and worker targeting configuration described in Phase 5. The existing frontend Upsert release flag controls **Create or Update**.

## Phase 7 final regression and readiness

### Backend failure investigation

Phase 6 recorded 170 reported failures. The four fixture corrections retain the original assertions and scope checks.

| Phase 6 result | Root cause | Phase 7 change |
|---|---|---|
| 166 tests across the MySQL, catalog, and cross-provider gates | The connection settings were intentionally absent in the isolated run. xUnit v2 treated the provider guards' dynamic skip exceptions as test failures. | Move the backend test project to xUnit v3 and retain the existing provider guards. Assertions and configured-provider failures still report failures. |
| Database startup configuration | The test inferred the source directory by walking up from the test assembly. Isolated build output invalidated that assumption. | Copy the two configuration files into a designated test output directory at build time and read from that directory. |
| Attendance manager operations scope | The test seeded September attendance and queried the default date range, which depends on the day the suite runs. | Query the seeded date explicitly and retain both the team inclusion and outside-tenant exclusion assertions. |
| Disabled welcome-invitation worker | On .NET 10, BackgroundService starts ExecuteAsync asynchronously. The assertion could run before the worker logged. | Await the disabled worker's execution task with a bounded timeout before reading its logs. |
| Welcome-invitation list status | The test assumed an invitation with a fixed October creation date was still valid at real clock time. | Fix the test clock one day after the seeded request and keep the status, resend, and summary checks. |

The first Phase 7 run also exposed an assumption in the payroll validation versus edit race test. The service allows validation and editing in both Draft and Validated states. If both commands commit, either serial order is valid. The test now checks the version, audit events, counters, final line state, and preservation of a committed edit for either order. Test API hosts place their data-protection key rings in per-fixture temporary directories.

### Workbook and persistence audit

Create Only and existing-employee Update Only are the two contracts used by Upsert. Field and operation boundaries from the Phase 6 matrix continue to apply.

| Sheet or reference | Create / update coverage and audit findings |
|---|---|
| Personal and statutory details on Employees | Salutation and names, date and place of birth, gender, blood group, marital status, religion, caste, citizenship, Aadhaar and PAN, ESIC applicability and number, PF, Mediclaim, UAN, gratuity, and pension use personal details. Citizenship now offers active shared country names and still accepts existing labels. Date of Joining remains on personal details and is writable for onboarding. |
| Contact and employment details on Employees | Official, personal and alternate email, official and personal phone, emergency number, and same-as-current-address use contact details. Confirmation date, referrer, notice value and unit, notice dates and status, and current Job Status use the existing employment rules. |
| Organizational and position assignments on Employees | Holding company, line of business, organization, department, subdepartment, section, subsection, function, subfunction, grade, designation, employee type, country, work location, cost center, and L1 manager use the onboarding or effective-dated position service. Position metadata includes the effective date, change reason and description, tenant position reason, business role, grade level, career group, employment type, and employment status. |

| Additional information on Employees | Division, PA/PSA, Additional Employee Code, and Contract ID use the additional-information service. Manual Employee Code remains the matching key. |
| EmployeeAddresses | Current and permanent types, country/state/city, district, ZIP, address lines, and house number use the existing address service. Dependent Excel dropdowns now allow manual valid codes for sparse updates and supported `#CLEAR` input. Keep or explicitly clear dependent fields when changing a parent. |
| EmployeeFamily | Relationship, salutation and names, gender, birth date, blood group, nationality, occupation, dependent and nominee flags, and nominee percentage use the family service and the same enum and boolean values as the form. The date column uses an Excel date format. |
| EmployeeBankDetails | Active tenant bank codes, account and holder data, purpose, branch, IFSC and effective date use the bank service. The workbook preserves leading zeroes in account numbers and offers Active for new rows. Existing account-number changes and account lifecycle operations use the bank workflow. |
| EmployeePreviousEmployment | Company, title, place, type, tenure and proof reference use the previous-employment service. Stable IDs identify records on updates. |
| EmployeeSupervisors | L2–L5, Time, ERO and CHRO assignments use same-tenant employee codes and the supervisor service. L1 uses dated position history on Employees. Employee-code inputs deliberately use text and the service checks eligibility. The workbook carries no employee directory. |
| EmployeeEducation | Level, qualification, institution, type, specialization, year, score and proof reference use the education service and its fixed type values. Stable IDs identify existing records. |
| Reference lists and Instructions | Tenant organization, department and function hierarchies, grades, designations, employee types, work locations, cost centers, banks and change reasons use active master codes. Countries, states and cities are shared geography. Unsupported historical job-status input is omitted from new templates. Populated copies of the historical sheet still receive a validation error. |

### Department-only hierarchy resolution

Update Only and Upsert position rows now resolve the active organizational hierarchy from the selected tenant-scoped parent. A compatible retained child is preserved. A unique active child is selected automatically. An incompatible optional child is cleared. Multiple valid children remain unselected until the user supplies a code. Explicit child codes are still validated against the selected parent, tenant, and active-master state, so an invalid or cross-tenant code remains an error. The same dependency reset and unique-child selection behavior is applied by the Employee employment form.

The resolver follows the actual relationships `HoldingCompany → LOB`, `Department → SubDepartment → Section → SubSection`, and `Function → SubFunction`. Missing optional children do not invalidate a Department-only change. Automatic changes appear in preview as position-field changes and are persisted through the existing effective-dated employment service in the row transaction. Master state is revalidated when the employment change is committed, and the existing history version check rejects a stale prepared row.

Disposable regression coverage includes no-child, unique-child, multiple-child, incompatible retained values, explicit invalid and inactive values, cross-tenant references, effective-dated transfers, preview/persistence agreement, rollback, retry, and duplicate prevention. The hierarchy-specific run recorded 2 passed and 0 failed in `artifacts/employee-hierarchy-resolution/focused.xml`. The rebuilt non-scale disposable employment/import regression recorded 157 passed, 0 failed, and 1 native-provider skip in `artifacts/employee-hierarchy-resolution/regression.xml`. The frontend employee regression recorded 30 passed and the production build passed. Native MySQL / SQL Server executions remain separate verification gates when those providers are available.

The Create/Edit page has eight employee tabs. Education and additional information are matched against their existing API contracts and persistence services. Family relationships and titles have suggested choices in the form and remain free text in the data model.

The earlier address, family and bank create parsers now reject a literal `#CLEAR` and require child employee codes stored as text. Update Only now persists the prepared employee ID using the existing checkpoint column. A code reassigned to another employee fails the row even if the replacement has an older version stamp. Previously prepared Update Only rows with null targets retain their original compatibility behavior. Sensitive numbers and proof values retain the existing audit redaction behavior.

### Verification evidence

- The full frontend suite passed 832 tests across 118 files with Upsert enabled. TypeScript and the Upsert-enabled production build passed. Evidence is under `artifacts/employee-import-phase7` in `phase7-frontend.junit.xml`, `frontend-typecheck.log`, and `frontend-production-build.log`. The web build emitted code-splitting and bundle-size warnings.
- The first corrected backend run verified all four originally failing fixtures and the Update Only prepared-target regression. The provider smoke case reported a skip with its absent-settings reason. See `artifacts/employee-import-phase7/phase7-corrected-regressions.xml`.
- All 170 Phase 6 failures have matching results in the first completed Phase 7 full run. Each of the 166 missing-configuration provider gates is recorded as skipped, and the other four passed. The per-test comparison is in `artifacts/employee-import-phase7/phase7-170-failure-reconciliation.csv`. The run counted 2,609 passed, 282 skipped, and two additional failures. The attendance dashboard and branding failures exposed order dependencies in shared test fixtures. The mutating cases now use private fixtures.
- After the fixture isolation fixes, the full backend run reported 2,611 passed, 282 opt-in skips, and zero failures. The retry build repeated the full run with 2,613 passed, 282 opt-in skips, and zero failures, including the two fault-injection tests. Its individual test outcomes match all 170 entries in the Phase 6 reconciliation. See `phase7-backend-verified.trx` and `phase7-backend-retry.trx` in `artifacts/employee-import-phase7/results`. The separate scale runs cover the three `Phase7RuntimeScale` cases.
- The isolated backend Release build passed with zero errors. Its analyzer warnings predominantly flag test calls without the xUnit test cancellation token. See `artifacts/employee-import-phase7/retry-build.log`.
- Template tests passed for active tenant masters, dependent lists, text identifiers, date formats, large reference lists, and download authorization. Frontend tests passed for template download, mode and preview counts, row and column guidance, polling and terminal status, and sanitized failed-row CSV export. Desktop Excel interaction was outside this automated verification.
- The retry build passed a small mixed-workbook runtime probe on each dedicated MySQL and SQL Server instance at the default command timeout. Both also passed before the retry change. These runs cover row processing and persistence. Their TRX files use `Probe` in the filename.

| Integrity check | Automated evidence |
|---|---|
| Create and update behavior | Phase 3–6 execution tests verify historical and future onboarding dates, sparse updates, nullable clears, changes confined to child sheets, and confirmation and job-status rules. The Phase 6 tests persist a future position with a manager and close the preceding position without applying the future assignment to the current employee summary. |
| Row transaction and audit | Injected bank and child-write failures roll back employee, sibling, and audit writes for that row. Other valid rows still commit. The scale workbook verifies persisted child counts and employment history after interruption. Audit tests associate entries with the initiating account and operation and verify masking for sensitive import fields. |
| Concurrency, RBAC, and tenant scope | Tests reject edits made after preparation, stale child versions, and reassigned codes. HTTP tests verify preview and confirmation permissions, tenant-scoped masters, status and history isolation, and the required grants for Update Only and Upsert. Worker tests recheck the initiating account and enforce the tenant and operation target. |
| Recovery and idempotency | Lease recovery tests verify cancellation rollback, expired-lease reclaim, skipping already committed rows, one-use confirmation, artifact hash validation, and identical-workbook conflict. The post-commit acknowledgement test verifies recovery using the durable row outcome. |

#### Initial 10,000-row runtime results

Each provider ran the workbook through preparation, confirmation, and the row worker on synthetic data. The mixed scenario used 5,000 creates and 5,000 updates. After an injected interruption before previous-employment persistence, the fixture let the lease expire and continued with a fresh execution service and database context. Times are elapsed on the verification host with other checks running.

| Provider | Create Only | Update Only | Upsert |
|---|---|---|---|
| SQLite | 10,000 committed in 637.12 s | 10,000 committed in 163.58 s | 10,000 committed in 890.48 s with restart, rollback checks, and duplicate replay prevention |
| MySQL 8.0.46 | 9,047 of 10,000 committed. The test stopped at its success-count assertion. The original result did not capture row failure reasons. | Unverified in the initial run | Unverified in the initial run |
| SQL Server 2025 LocalDB | 10,000 committed in 946.29 s | 10,000 committed in 767.90 s | Failed during restart. SQL Server timed out saving a row-start checkpoint. |

The native rerun harness retains row outcome summaries and provider exception numbers when a save fails. Its scratch command timeout is two minutes. The application database command timeout is unchanged.

The SQL Server diagnostic rerun passed all three 10,000-row scenarios with zero failed or skipped rows. Create Only took 436.18 seconds, Update Only took 1,595.62 seconds, and Upsert took 893.39 seconds including rollback checks, restart, and terminal replay. This run preceded the database retry change and is recorded in `artifacts/employee-import-phase7/results/phase7-SqlServer-Scale-rerun.trx`.

The diagnostic MySQL rerun committed 6,741 rows and skipped 3,259. It identified a provider exception at transaction commit after writing the row checkpoint. This is an ambiguous acknowledgement: the checkpoint may already be durable even when the client receives an exception. The revised worker retries recognized database errors a bounded number of times and re-reads the checkpoint before attempting any write. A committed checkpoint ends the retry for that row. If retries are exhausted, the worker preserves the pending rows and the expiring lease for recovery. Permanent row validation errors retain their existing failure handling.

The retry build passed its focused template and execution suite with 72 passes and five opt-in skips. Synthetic faults verified that row-start and onboarding timeouts retry, and that a provider exception thrown after a successful commit is resolved from the checkpoint without creating duplicates. See `artifacts/employee-import-phase7/phase7-retry-focused.xml`.

#### Retry build 10,000-row runtime results

| Provider | Create Only | Update Only | Upsert |
|---|---|---|---|
| SQLite | 10,000 committed in 306.19 s | 10,000 committed in 220.24 s | 5,000 creates and 5,000 updates committed in 530.27 s, including rollback, restart, and replay checks |
| MySQL 8.0.46 | 10,000 committed in 1,969.82 s | 10,000 committed in 1,382.60 s | 5,000 creates and 5,000 updates committed in 33,084.70 s, including rollback, restart, and replay checks |
| SQL Server 2025 LocalDB | 10,000 committed in 473.23 s | 10,000 committed in 325.41 s | 5,000 creates and 5,000 updates committed in 1,151.15 s, including rollback, restart, and replay checks |

All three providers passed with zero failed or skipped rows. The tests checked durable results, child counts, position histories, the interrupted row's rollback, lease recovery, and duplicate replay prevention. See `phase7-SQLite-Scale-retry.trx`, `phase7-MySQL-Scale-retry.trx`, and `phase7-SqlServer-Scale-retry.trx` in `artifacts/employee-import-phase7/results`.

The MySQL Upsert elapsed time spans the interval when the verification session was disconnected. Treat these times as run evidence. Establish throughput separately under the intended deployment settings. The original MySQL test finished its terminal assertions. A duplicate started during reconnection was canceled and its test-run abort is recorded in `phase7-MySQL-Scale-canceled-duplicate.trx`.

### Migration and deployment review

- Phase 7 uses the existing import tables. The tenant import migration chain adds persistence, claim leases, recovery audit, the defaulted ImportMode column, then nullable PreparedTargetEmployeeId. The last two migrations have the same identifiers across providers. A legacy operation keeps Create Only semantics. An existing row retains a null prepared target until a new operation is prepared.
- Migration tests generated both providers' additive SQL and checked the default mode and nullable target operations. MySQL uses a `char(36)` target and SQL Server uses `uniqueidentifier`. The test for the default applied the additive operation to a legacy row in disposable SQLite. The native scale fixture separately applied the target-column change to its scratch schema before running workbook operations.
- The model keeps unique tenant/workbook and tenant/token hashes and one checkpoint per tenant/operation/Excel row. Claim queries have tenant/state/time indexes. Checkpoints reference the tenant-qualified operation and use status concurrency. PreparedTargetEmployeeId records the original identity for the application to compare and preserves history without requiring the employee to remain present.
- The SQL Server native fixture adjusts an unrelated welcome-invitation cascade for scratch database creation. This fixture does not establish that a full production migration chain can run against a restored tenant. Rehearse each applicable migration path with a restored backup and record the resulting schema before rollout.
- See the [deployment checklist](employee-import-deployment-readiness.md) for backup and restore evidence, migrations, API/worker cutover, feature enablement, monitoring, smoke tests, and rollback.

### Phase 7 release recommendation

**GO for an isolated staging rehearsal. NO-GO for production enablement.** The regression suites, builds, and disposable runtime workloads passed. Production approval requires backup and restore evidence, a full migration rehearsal on representative restored tenants, coordinated API and worker cutover and rollback checks, and smoke tests using the intended provider and timeout settings. The 10,000-row native suites used a two-minute scratch command timeout. Desktop Excel interaction and the unrelated opt-in provider suites remain unverified. The remaining import exclusions are listed under Phase 6 workflow boundaries. The running API and live data were left in place throughout verification.
