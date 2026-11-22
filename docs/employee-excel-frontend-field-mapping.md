# Employee frontend and Excel field mapping

This audit uses the forms mounted by Employee Create, Edit and Details. It follows their request builders and the section APIs. The generated version 4 workbook exposes the fields below. Version 3 and older unversioned layouts remain readable by the current API and worker.

- [Personal Details and request builder](../Frontend/HRMS.Web/src/pages/employees/PersonalDetailsForm.tsx) · [Personal state and API mapping](../Frontend/HRMS.Web/src/pages/employees/personalDetailsValues.ts)
- [Contact](../Frontend/HRMS.Web/src/pages/employees/ContactDetailsForm.tsx) · [Address](../Frontend/HRMS.Web/src/pages/employees/AddressDetailsForm.tsx) · [Section API client](../Frontend/HRMS.Web/src/api/employeeSubsections.ts)
- [Family](../Frontend/HRMS.Web/src/pages/employees/FamilyDetailsForm.tsx) · [Bank](../Frontend/HRMS.Web/src/pages/employees/BankDetailsForm.tsx) · [Previous Employment](../Frontend/HRMS.Web/src/pages/employees/PreviousEmploymentForm.tsx)
- [Employment](../Frontend/HRMS.Web/src/pages/employees/EmploymentSectionForm.tsx) · [Supervisors](../Frontend/HRMS.Web/src/pages/employees/SupervisorSectionForm.tsx) · [Create/Edit tabs](../Frontend/HRMS.Web/src/pages/employees/EmployeeFormPage.tsx) · [Details tabs](../Frontend/HRMS.Web/src/pages/employees/EmployeeDetailPage.tsx)

In the tables, **C / U / P** means Create Only / Update Only / Upsert. Upsert uses the Create contract for a new code and the Update contract for an existing code. `C/U/P` means all three are supported. `Clear` applies to existing rows and means `#CLEAR`. Blank cells preserve existing values. Request names are JSON names. Where form state and request names agree, the table gives that name once. Required status refers to the field when its section is supplied. Scalar personal fields are on `Employees`. Technically required workbook headers can be present with blank values on updates.

## Personal Details, statutory details and job status

JSON fields below belong to `EmployeePersonalDetailsRequest` and persist on `Employee`. The hire composite also initializes the effective-dated `EmployeeEmploymentHistory` record.

| Frontend label | State / request → DTO and entity | Excel column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Title | `salutation` → `Salutation` | Title | Frontend titles / optional | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Salutation |
| First name | `firstName` → `FirstName` | First Name * | Text / required at create | C/U/P | MATCHED |
| Middle name | `middleName` → `MiddleName` | Middle Name | Text / optional | C/U/P · Clear | MATCHED |
| Last name | `lastName` → `LastName` | Last Name * | Text / required at create | C/U/P | MATCHED |
| Date of birth | `dateOfBirth` → `DateOfBirth` | Date of Birth | Date / optional | C/U/P · Clear | MATCHED |
| Gender | `gender` → `Gender` | Gender | Gender enum / optional | C/U/P · Unspecified option | MATCHED |
| Blood group | `bloodGroup` → `BloodGroup` | Blood Group | BloodGroup enum / optional | C/U/P · Unspecified option | MATCHED |
| Marital status | `maritalStatus` → `MaritalStatus` | Marital Status | MaritalStatus enum / optional | C/U/P · Unspecified option | MATCHED |
| Birth country | `birthCountryId` → `BirthCountryId` | Birth Country Code | Active Countries / optional | C/U/P · Clear | MATCHED |
| Birth state | `birthStateId` → `BirthStateId` | Birth State Code | States under birth country / optional | C/U/P · Clear | MATCHED |
| Birth city | `birthCityId` → `BirthCityId` | Birth City Code | Cities under birth country and state / optional | C/U/P · Clear | MATCHED, dropdown parent scope corrected |
| Citizenship country | `citizenship` → `Citizenship` | Citizenship Country | Active country names / optional, legacy labels supported | C/U/P · Clear | INCORRECTLY MAPPED label corrected |
| Religion | `religion` → `Religion` | Religion | Text / optional | C/U/P · Clear | MATCHED |
| Caste | `caste` → `Caste` | Caste | Text / optional | C/U/P · Clear | MATCHED |
| Aadhaar Number | `aadhaarNumber` → `AadhaarNumber` | Aadhaar Number * | 12-digit text / create required | C/U/P · Replacement | MATCHED |
| PAN Number | `panNumber` → `PanNumber` | PAN Number * | PAN-format text / create required | C/U/P · Replacement | INCORRECTLY MAPPED label corrected |
| UAN Number | `uanNumber` → `UanNumber` | UAN Number | 12-digit text if supplied / optional | C/U/P · Clear | MATCHED |
| ESIC applicable | `esicApplicable` → `EsicApplicable` | ESIC Applicable | Yes/No / optional | C/U/P · No | MATCHED |
| ESIC Number | `esicNumber` → `EsicNumber` | ESIC Number | Text / required when applicable | C/U/P · Clear with applicable set to No | MATCHED |
| Gratuity applicable | `gratuity` → `Gratuity` | Gratuity | Yes/No / optional | C/U/P · No | MATCHED |
| Pension applicable | `pension` → `Pension` | Pension | Yes/No / optional | C/U/P · No | MATCHED |
| PF Number | `pfNumber` → `PfNumber` | PF Number | Text / optional | C/U/P · Clear | MATCHED |
| Mediclaim Number | `mediclaimNumber` → `MediclaimNumber` | Mediclaim Number | Text / optional | C/U/P · Clear | MATCHED |
| Date of joining | `dateOfJoining` → `DateOfJoining` | Date of Joining * | Date / required | C and new P. Existing corrections use Personal Details | MATCHED for onboarding, NOT SUPPORTED BY IMPORT for corrections |
| Job status | `jobStatus` → `JobStatus` and status history | Job Status * | Frontend status choices / create required | C/U/P, employment permission and rules apply on update | MATCHED, dropdown added. Historic status text remains readable |

## Contact and addresses

`EmployeeContactRequest` persists on `EmployeeContact`. Address groups call `upsertAddress` with `EmployeeAddressRequest`. The address DTO and entity store Country, State and City as strings. Excel resolves country and state codes to their names within the active geography hierarchy. A recognized city code must belong to the selected country and state. The City / Town cell also accepts a free-text locality, matching the frontend control.

| Frontend label | State / request → DTO and entity | Worksheet and column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Official Email | `officialEmail` → `OfficialEmail` | Employees · Official Email | Email / optional on create | C/U/P · Replacement on update | MATCHED |
| Mobile Number | `officialPhone` → `OfficialPhone` | Employees · Mobile Number | Text / optional | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Official Phone |
| Alternate Mobile Number | `personalPhone` → `PersonalPhone` | Employees · Alternate Mobile Number | Text / optional | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Personal Phone |
| Personal Email | `personalEmail` → `PersonalEmail` | Employees · Personal Email | Email / optional | C/U/P · Clear | MATCHED |
| Alternate Email | `alternateEmail` → `AlternateEmail` | Employees · Alternate Email | Email / optional | C/U/P · Clear | MATCHED |
| Permanent Address same as Current Address | `sameAsCurrent` → `sameAsCurrentAddress` → `EmployeeContact.SameAsCurrentAddress` | Employees · Permanent Address same as Current Address | Yes/No / optional | C/U/P · No disables mirroring | INCORRECTLY MAPPED behavior corrected. Version 4 persists the mirror as well as the flag |
| Current / Permanent · Address Line 1 | `current.addressLine1` / `permanent.addressLine1` → `addressLine1` → `AddressLine1` | Current Address / Permanent Address · Address Line 1 | Text / optional | C/U/P · Clear | MISSING FROM EXCEL as a separate group, added |
| Current / Permanent · Address Line 2 | `current.addressLine2` / `permanent.addressLine2` → `addressLine2` → `AddressLine2` | Current Address / Permanent Address · Address Line 2 | Text / optional | C/U/P · Clear | MISSING FROM EXCEL as a separate group, added |
| Current / Permanent · Country | `current.country` / `permanent.country` → `country` → `Country` | Current Address / Permanent Address · Country | Active Countries, code input / optional | C/U/P · Clear dependent state explicitly | MISSING FROM EXCEL as a separate group, added |
| Current / Permanent · State | `current.state` / `permanent.state` → `state` → `State` | Current Address / Permanent Address · State | Active States under country, code input / optional | C/U/P · Clear | MISSING FROM EXCEL as a separate group, added |
| Current / Permanent · District | `current.district` / `permanent.district` → `district` → `District` | Current Address / Permanent Address · District | Text / optional | C/U/P · Clear | MISSING FROM EXCEL as a separate group, added |
| Current / Permanent · City / Town | `current.city` / `permanent.city` → `city` → `City` | Current Address / Permanent Address · City / Town | Dependent city dropdown or locality text / optional | C/U/P · Clear | INCORRECTLY MAPPED, legacy strict City Code now offered alongside locality text in v4 |
| Current / Permanent · Postal Code / Pincode | `current.zipCode` / `permanent.zipCode` → `zipCode` → `ZipCode` | Current Address / Permanent Address · Postal Code / Pincode | Text preserves leading zeroes / optional | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Zip Code |

`Current Address` always stores `AddressType.Current`. `Permanent Address` always stores `AddressType.Permanent`. Each worksheet has `Employee Code` and optional `Address Record ID`. One row per employee per worksheet is supported. A blank address record ID patches by employee and address type or creates that type when absent. An explicit ID must belong to the same employee and type. For `Yes`, omit the Permanent Address row. A current-address patch with the stored flag still enabled updates the mirror in the same transaction. A blank flag preserves the setting. Uncheck with `No` to patch permanent independently. The legacy worksheet retains its ID-based patch and flag-only behavior.

## Family Details

`EmployeeFamilyRequest` persists on `EmployeeFamily` using `EmployeeFamily`. `Family Record ID` is the update identity.

| Frontend label | State / request → DTO and entity | Excel column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Title | `salutation` → `Salutation` | Title | Frontend titles / optional | C/U/P · Clear | INCORRECTLY MAPPED label corrected |
| First name | `firstName` → `FirstName` | First Name * | Text / required on insert | C/U/P | MATCHED |
| Middle name | `middleName` → `MiddleName` | Middle Name | Text / optional | C/U/P · Clear | MATCHED |
| Last name | `lastName` → `LastName` | Last Name * | Text / required on insert | C/U/P | MATCHED |
| Relationship | `relationship` → `Relationship` | Relationship * | Frontend relationship choices / required on insert | C/U/P | MATCHED, indicator and dropdown added |
| Gender | `gender` → `Gender` | Gender | Enum / optional | C/U/P · Unspecified option | MATCHED |
| Date of birth | `dateOfBirth` → `DateOfBirth` | Date of Birth | Excel date / optional | C/U/P · Clear | MATCHED |
| Blood group | `bloodGroup` → `BloodGroup` | Blood Group | Enum / optional | C/U/P · Unspecified option | MATCHED |
| Occupation | `occupation` → `Occupation` | Occupation | Text / optional | C/U/P · Clear | MATCHED |
| Is Dependent | `isDependent` → `IsDependent` | Is Dependent | Yes/No / optional | C/U/P · No | MATCHED |
| Is Nominee | `isNominee` → `IsNominee` | Is Nominee | Yes/No / optional | C/U/P · No | MATCHED |
| Nominee percentage | `nomineePercentage` → `NomineePercentage` | Nominee Percentage | Decimal / conditional on nominee | C/U/P · Clear when nominee disabled | MATCHED |

## Bank Details

`EmployeeBankDetailRequest` persists on `EmployeeBankDetail` using `EmployeeBankDetails`. `Bank Detail ID` is the update identity. Use the existing workflow for account open/close/freeze transitions on a saved record.

| Frontend label | State / request → DTO and entity | Excel column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Bank | `bankId` → `BankId` | Bank Code * | Active tenant Banks / required on insert | C/U/P | MATCHED |
| Account holder name | `accountHolderName` → `AccountHolderName` | Account Holder Name * | Text / required on insert | C/U/P | MATCHED |
| Account number | `accountNumber` → `AccountNumber` | Account Number * | Text / required on insert | C/U/P · Replacement | MATCHED |
| Account type | `accountType` → `AccountType` | Account Type | Enum / optional default | C/U/P | MATCHED |
| Account purpose | `accountPurpose` → `AccountPurpose` | Account Purpose | Enum / optional default | C/U/P · One account per purpose | MATCHED |
| Status | `status` → `Status` | Status | Active on insert | C/new P · Existing lifecycle separate | MATCHED for initial status, NOT SUPPORTED BY IMPORT for transitions |
| IFSC code | `ifscCode` → `IfscCode` | IFSC Code | Validated text / optional | C/U/P · Clear | MATCHED |
| Branch name | `branchName` → `BranchName` | Branch Name | Text / optional | C/U/P · Clear | MATCHED |
| Effective from | `effectiveFrom` → `EffectiveFrom` | Effective From | Date / optional | C/U/P · Clear | MATCHED |

## Previous Employment

`EmployeePreviousEmploymentRequest` persists on `EmployeePreviousEmployment` using `EmployeePreviousEmployment`. `Previous Employment ID` is the update identity.

| Frontend label | State / request → DTO and entity | Excel column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Company | `company` → `Company` | Company * | Text / required on insert | C/U/P | MATCHED |
| Designation | `designation` → `Designation` | Designation | Text / optional | C/U/P · Clear | MATCHED |
| Location | `location` → `Location` | Location | Text / optional | C/U/P · Clear | MATCHED |
| Employment type | `employmentType` → `EmploymentType` | Employment Type | Enum / FullTime default | C/U/P | MATCHED |
| Start date | `tenureFrom` → `TenureFrom` | Start Date | Date / section API accepts blank despite frontend indicator | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Tenure From |
| End date | `tenureTill` → `TenureTill` | End Date | Date on/after start if present / section API accepts blank despite frontend indicator | C/U/P · Clear | INCORRECTLY MAPPED label corrected from Tenure Till |

## Employment and organization

Editable Employment wizard fields map to `EmploymentChangeRequest` and `EmployeeEmploymentHistory` on `Employees`. The effective date must match the authoritative Personal Details joining date for onboarding. Existing changes use the effective snapshot and preserve history. A code that has no initial history must be onboarded in the employee workflow. Country location and work location take valid reference codes.

| Frontend label | State / request → DTO and entity | Excel column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| Employee code | `employeeCode` → `EmployeeCode` → `Employee.EmployeeCode` | Manual Employee Code | Tenant code assignment / conditional on create, required for Update/Upsert | C/U/P · Match only on existing rows | MATCHED, technical identifier |
| Effective date | `effectiveFrom` → `EffectiveFrom` | Employment Effective From * | Date / required for position changes | C/U/P | MATCHED |
| Change type | `changeReason` → `ChangeReason` | Employment Change Reason * | EmploymentChangeReason / required for position commands | C/U/P | MATCHED |
| Change Reason (Optional) | `positionChangeReasonId` → `PositionChangeReasonId` | Position Change Reason Code | Tenant position reason master / optional | C/U/P · Clear | MATCHED |
| Holding company | `holdingCompanyId` → `HoldingCompanyId` | Holding Company Code | Tenant master / optional | C/U/P · Clear | MATCHED |
| Line of business | `lobId` → `LobId` | LOB Code | Tenant master under holding company / optional | C/U/P · Clear | MATCHED |
| Organisation | `organisationId` → `OrganisationId` | Organization Code | Tenant master / optional | C/U/P · Clear | MATCHED |
| Department | `departmentId` → `DepartmentId` | Department Code * | Tenant Departments / create required | C/U/P | MATCHED |
| Sub-department | `subDepartmentId` → `SubDepartmentId` | Sub Department Code | Under department / optional | C/U/P · Clear | MATCHED |
| Section | `sectionId` → `SectionId` | Section Code | Under sub-department / optional | C/U/P · Clear | MATCHED |
| Sub-section | `subSectionId` → `SubSectionId` | Sub Section Code | Under section / optional | C/U/P · Clear | MATCHED |
| Function | `functionId` → `FunctionId` | Function Code | Tenant master / optional | C/U/P · Clear | MATCHED |
| Sub-function | `subFunctionId` → `SubFunctionId` | Sub Function Code | Under function / optional | C/U/P · Clear | MATCHED |
| Grade | `gradeId` → `GradeId` | Grade Code | Tenant Grades / optional | C/U/P · Clear | MATCHED |
| Designation | `designationId` → `DesignationId` | Designation Code * | Tenant master / create required | C/U/P | MATCHED |
| Employee type | `employeeTypeId` → `EmployeeTypeId` | Employee Type Code | Tenant master / optional | C/U/P · Clear | MATCHED |
| Location | `countryLocationId` → `CountryLocationId` | Country Location Code | Countries / required with work location | C/U/P · Clear subject to location | MATCHED |
| Work location | `workLocationId` → `WorkLocationId` | Work Location Code | Active tenant Work Locations / optional | C/U/P · Clear | MATCHED |

## Supervisors

The form holds the selected employee ID, code and name. Excel resolves one active same-tenant employee code to an ID. It does not import display names as independent values. The L1 column remains an effective-dated workflow input on Employees, separate from the child sheet.

| Frontend label | State / request → DTO and entity | Worksheet and column | Source / required | Modes / clear | Audit classification |
|---|---|---|---|---|---|
| L1 manager / Reporting Manager | `l1ManagerId`, `l1ManagerCode`, `l1ManagerName` display projection → `EmploymentChangeRequest.ManagerId` and history `ManagerId` | Employees · Manager Employee Code | Existing eligible employee / optional | C/U/P · ManagerChange clear; history and cycle validation | READ-ONLY / SYSTEM GENERATED in Supervisors UI, retained dated import workflow |
| L2 manager | `l2ManagerId`, `l2ManagerCode`, `l2ManagerName` → `EmployeeSupervisorRequest.L2ManagerId` and entity | EmployeeSupervisors · L2 Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| L3 manager | `l3ManagerId`, `l3ManagerCode`, `l3ManagerName` → `L3ManagerId` | EmployeeSupervisors · L3 Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| L4 manager | `l4ManagerId`, `l4ManagerCode`, `l4ManagerName` → `L4ManagerId` | EmployeeSupervisors · L4 Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| L5 manager | `l5ManagerId`, `l5ManagerCode`, `l5ManagerName` → `L5ManagerId` | EmployeeSupervisors · L5 Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| Time manager | `timeManagerId`, `timeManagerCode`, `timeManagerName` → `TimeManagerId` | EmployeeSupervisors · Time Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| ERO | `eroId`, `eroCode`, `eroName` → `EroId` | EmployeeSupervisors · ERO Code | Eligible employee / optional | C/U/P · Clear | MATCHED |
| CHRO manager | `chroManagerId`, `chroManagerCode`, `chroManagerName` → `ChroManagerId` | EmployeeSupervisors · CHRO Manager Code | Eligible employee / optional | C/U/P · Clear | MATCHED |

## Extra columns and separate workflows

The following business fields were removed from the generated template. Existing workbook validators and persistence still accept them under their established rules. None of the underlying database columns or records were removed.

| Classification | Removed legacy Excel columns | Backend storage and reason |
|---|---|---|
| EXTRA IN EXCEL | Employees · Emergency Number | `EmployeeContactRequest.EmergencyNumber` → `EmployeeContact.EmergencyNumber`. The Address form preserves the value when saving the flag. Contact Details has no editor for it. |
| EXTRA IN EXCEL | EmployeeAddresses · House Number | `EmployeeAddressRequest.HouseNumber` → `EmployeeAddress.HouseNumber`. No editable form control. Existing stored values are preserved by v4 patches. |
| EXTRA IN EXCEL | EmployeeFamily · Nationality | `EmployeeFamilyRequest.Nationality` → `EmployeeFamily.Nationality`. No Family Details control. |
| EXTRA IN EXCEL | EmployeePreviousEmployment · Document Of Proof | `EmployeePreviousEmploymentRequest.DocumentOfProof` → `DocumentOfProof`. The form echoes stored data, with no input control. |
| EXTRA IN EXCEL | Employees · Cost Center Code, Change Reason Description, Business Role, Grade Level, Career Group, Employment Type *, Employment Status | `EmploymentChangeRequest` → `EmployeeEmploymentHistory.CostCenterId`, `ChangeReasonDescription`, `BusinessRole`, `GradeLevel`, `CareerGroup`, `EmploymentType`, `EmploymentStatus`. The wizard has no editable controls for these fields. The new-template create defaults match the wizard's FullTime and Active. Role, grade level, career group and cost center can be derived or carried forward in existing snapshots according to the service. |
| EXTRA IN EXCEL | Employees · Confirmation Date, Referred By Employee Code, Notice Period, Notice Period Unit, Notice Start Date, Notice End Date, Notice Status | `EmployeeEmploymentRequest` → `EmployeeEmployment.ConfirmationDate`, `ReferredByEmployeeId`, `NoticePeriod`, `NoticePeriodUnit`, `NoticeStartDate`, `NoticeEndDate`, `NoticeStatus`. Current Employment tab exposes a position wizard. Confirmation and separation have separate workflows. |
| EXTRA IN EXCEL | Employees · Division, PA/PSA, Additional Employee Code, Contract ID | `EmployeeAdditionalInfoRequest` → `EmployeeAdditionalInfo.Division`, `PaPsa`, `AdditionalEmployeeCode`, `ContractId`. Section API exists. Create/Edit/Details have no Additional Information tab. |
| EXTRA IN EXCEL | EmployeeEducation · Education Level, Qualification, University, Institute, Education Type, Area Of Specialization, Year Of Passing, Score, Document Of Proof | `EmployeeEducationRequest` → `EmployeeEducation` field of the same name. Section API and legacy import exist. Create/Edit/Details have no Education tab or editable education controls. |
| READ-ONLY / SYSTEM GENERATED | Employee name projections, IDs, date of leaving, timestamps, employment summaries, historical/revision identities, masked sensitive previews | Application projections and audit data remain generated. Employee code is the intentional technical exception used for matching. |
| NOT SUPPORTED BY IMPORT | Account linking and portal access, profile image, binary documents, employee/child deletion, past-effective corrections and job-status history | Use the dedicated authorized workflow. A job status change uses the existing rules. Bulk actions cannot delete child data, change a protected historical identity, or create a portal account. |

Address Type is implicit in each new worksheet. There is no Address Line 3 in the frontend. The existing `EmployeeAddresses` format remains the single legacy representation for Current/Permanent and is rejected when both formats have populated rows. Version 4 can use `#CLEAR` in address cells directly. Other existing legacy technical clear controls and stable record keys remain recognized. The generated template retains `Employee Code`, `Address Record ID`, `Family Record ID`, `Bank Detail ID`, `Previous Employment ID`, `Supervisor Record ID`, and the existing `Clear Optional Fields` columns on legacy-shaped child tabs. Legacy Education Record ID remains recognized when an older workbook carries the historical worksheet.

## Compatibility and isolation

- Download a fresh workbook for version 4. New headers have deliberate legacy aliases such as `Official Phone`, `Personal Phone`, `Salutation`, `PAN *`, `Citizenship`, `Same As Current Address`, `Tenure From` and `Tenure Till`. A file containing both aliases for one field is rejected as a duplicate.
- The version 4 marker is on `Instructions!B1`. Unsupported explicit versions and mixed populated address representations fail validation. Existing prepared workbooks remain readable. Use the same compatible API and worker for validation and processing. Previously deployed workers must drain before receiving version 4 workbooks.
- No schema or live data migration is required. Keep the running DEMO01 API and frontend in place while validating the corrected build against separate SQLite files, storage and ports. Deployment to DEMO01 requires a separate operator action after draining or preserving existing work and verifying the replacement bundle.

## Manual verification and DEMO01 cutover

The new sandbox uses [port 18983 for sign-in](http://demo01.localhost:18983/login), port `18982` for its API, and port `18984` for its operation-scoped worker. It uses new `catalog.db`, `demo01.db`, `demo02.db`, workbook storage and keys in `artifacts/employee-address-audit/manual`. The existing `18883` and `18882` services are separate. Sign in to the new sandbox with `admin@demo01.com` and the generated password in `artifacts/employee-address-audit/manual/test-credentials.json`. The worker starts for one confirmed operation for `DEMO01` at a time. Stop the new sandbox by creating `artifacts/employee-address-audit/stop-local.request` after work finishes.

1. Download version 4 under **Employees → Employee Bulk Upload**. Check `Instructions!B1`, the Current/Permanent tabs and the seven frontend field labels on each. In desktop Excel select a country, select a state, then check the city choices. Use a free-text locality in a separate address row. The workbook accepts both representations in the City / Town cell.
2. Create a new synthetic employee and give them distinct current and permanent addresses. Confirm both appear on the Address Details tab after processing. Create another employee with `Yes` and a current address only. Confirm both saved address types have identical editable fields.
3. Patch only one current field on the second employee and explicitly clear Address Line 2 with `#CLEAR`. Confirm other fields are preserved and permanent follows current. Select `No` and patch only permanent. Confirm the two types are independent.
4. Run Create or Update with one new and one existing code. Check the preview, the result counters on completion, the persisted address values on both employee records, and the operation history. Reuse the exact workbook to confirm it cannot create duplicate records. For negative preflight, use a known city code from a different state, add an explicit permanent row with the mirror flag enabled, or populate both the old and new address formats.

When ready to replace the **existing local** DEMO01 sandbox, use the following sequence. The isolated v4 bundle above already targets different ports. Rebuild its frontend for the existing ports before replacing anything. `manual.py report` is read-only. Require all listed operations to be terminal before stopping the old sandbox. Preserve its database and encrypted workbook files together.

```powershell
$workspace = 'D:\HRMS'
$oldSandbox = "$workspace\artifacts\employee-import-manual"
$audit = "$workspace\artifacts\employee-address-audit"
$python = 'C:\Users\amit\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe'
$ledger = & $python "$oldSandbox\manual.py" report | Out-String | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$ledger) { throw 'Unable to read the isolated operation ledger.' }
if ($ledger.operations | Where-Object State -In 0,1,2,7,8) { throw 'Resolve prepared, claimed, processing or queued operations before switching.' }

$env:VITE_API_BASE_URL = 'http://demo01.localhost:18882'
$env:VITE_API_ORIGIN_TEMPLATE = 'http://{workspace}.localhost:18882'
$env:VITE_API_CSP_CONNECT_SRC = 'http://demo01.localhost:18882'
$env:VITE_ENABLE_EMPLOYEE_IMPORT_UPSERT = 'true'
Push-Location "$workspace\Frontend\HRMS.Web"
try {
    npm.cmd run build -- --outDir "$audit\existing-demo-web"
    if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
} finally { Pop-Location }
```

Stop only the existing local sandbox with `New-Item -ItemType File -Path "$oldSandbox\stop-local.request" -Force`. Wait until its `running.json` shows `Stopped` and its API health check no longer responds. Then perform the local file switch using a unique timestamp. The `manual` directory stays in place for the new binaries and is copied as a local rollback checkpoint.

```powershell
$suffix = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath "$oldSandbox\manual" -Destination "$oldSandbox\manual-backup-$suffix" -Recurse -ErrorAction Stop
Rename-Item -LiteralPath "$oldSandbox\api" -NewName "api-before-v4-$suffix" -ErrorAction Stop
Rename-Item -LiteralPath "$oldSandbox\web\dist" -NewName "dist-before-v4-$suffix" -ErrorAction Stop
Copy-Item -LiteralPath "$audit\api-final" -Destination "$oldSandbox\api" -Recurse -ErrorAction Stop
Copy-Item -LiteralPath "$audit\existing-demo-web" -Destination "$oldSandbox\web\dist" -Recurse -ErrorAction Stop
& $python -u "$oldSandbox\manual.py" serve
```

Open [the existing local import URL](http://demo01.localhost:18883/employees/bulk-upload). Verify `/ready` on port `18882` and download `Instructions!B1 = 4` before confirming any workbook. Keep the old API and web directories until the checks pass. For rollback, finish all v4 operations with the v4 worker, stop the sandbox, rename the v4 `api` and `web\dist` directories out of the active paths, rename the saved directories back, and restart with the same `serve` command. Keep older workers disabled while any version 4 workbook remains queued. The data checkpoint is for a separate data recovery decision. Application rollback preserves subsequent writes.

## Verification evidence

The API exported [the version 4 workbook](../artifacts/employee-address-audit/outputs/employee-address-audit/Employee-Bulk-Import-Template-v4.xlsx) using the isolated tenant. Open XML validation reported zero errors. SHA-256 is `D70443CF9C5E5920BC71E3ADC97C26399F3A45409FC2E36CC13B10328BD3B1C9`.

The disposable verification clone ran the final API and operation-scoped worker. Create Only committed two rows, Update Only committed one, and Upsert committed one create and one update. SQLite retained six addresses for three test employees. The checks verified address types, stable row IDs, omitted-value preservation, explicit clear, mirrored and independent permanent values, a free-text locality, and the dependent Mumbai selection. Family Title/Relationship, bank account and Previous Employment date aliases persisted from the v4 workbook. `integrity_check` passed, no foreign-key violations were found, and identical workbook replays returned HTTP 409. [Worker and database evidence](../artifacts/employee-address-audit/verification-results.json)

For manual verification, the three checked workbooks are in `artifacts/employee-address-audit/smoke-workbooks`. The browser sandbox has its own untouched synthetic seed. Upload those files in Create Only, Update Only, then Create or Update order. The desktop dropdown interaction remains a manual check.

The frontend production build and TypeScript check passed. The employee pages and navigation suite passed all 115 tests. [Frontend regression log](../artifacts/employee-address-audit/frontend-regression.log)

The focused backend run passed 107 tests and skipped five opt-in native-provider cases. Its seven HTTP tests initially failed to start because the isolated copy had an incorrect content-root manifest. After restoring the manifest generated by the standard build, all seven HTTP tests and all nine template tests passed on the final staged application assembly. This gives 114 distinct focused tests passed, five native-provider skips and zero outstanding failures in that scope. The focused run excludes large-workbook scale cases. [Backend regression detail](../artifacts/employee-address-audit/backend-focused-final.xml) · [Final HTTP and template results](../artifacts/employee-address-audit/backend-http-and-template-final.xml)
