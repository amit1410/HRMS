# Employee import deletion review

## Final three safety checks — 2026-11-21

### Current FK correction

The deletion script was revised after MySQL reported `ERROR 1451` for `FK_EmployeeEmploymentHistory_Employees_TenantId_EmployeeId`. The live FK inventory identifies `employeeemploymenthistory(TenantId, EmployeeId)` as a restrictive direct child of `Employees`, plus a `ManagerId` self/cross-employee reference with `SET NULL`. The revised script counts that table explicitly, checks manager references outside the target set, deletes target-owned history rows before the parent only when every safety gate is approved, and blocks protected outside-owner references. It does not disable foreign-key checks and remains non-executing with `@approved = 0`, `@protected_reviewed = 0`, and `ROLLBACK`.

### Lock-timeout and metadata-query correction

The reported `ERROR 1205` cannot be assigned to a specific DELETE statement from the supplied output alone; `POST_DELETE_TARGETS_REMAINING=10000` proves no permanent parent deletion, not which statement held the wait. The prior script began `START TRANSACTION` before TSV loading and all validation, so the session retained its transaction context throughout the read-only phase. The corrected script removes that early transaction. It starts a transaction only when `@safe_to_delete=1`, sets a bounded session lock-wait timeout for that destructive phase, and contains no `COMMIT`; an error therefore cannot fall through to an accidental commit.

The enormous repeated FK column output was caused by joining `information_schema.KEY_COLUMN_USAGE` to `Employees` and `hrms_delete_targets` before `GROUP_CONCAT`, multiplying each metadata row by the target population. The corrected metadata query has no target-row joins and uses `GROUP_CONCAT(DISTINCT ...)`. Target-owned dependency counts are generated separately, including `employeeemploymenthistory`.

Validation procedure: verify the target artifact SHA-256 and regenerate the exact target-insert helper; run the SQL through the installed `mysql.exe` client without `--force` (this client does not support `--abort-source-on-error`) with `@approved=0` and `@protected_reviewed=0`; confirm `TARGET_COUNT=10000`, import membership/tenant/operation/success counts all equal 10,000, missing employees are zero, protected-reference output is empty, `VALIDATION_RESULT=PASS`, and `destructive_transaction_not_started=1`. Check the PowerShell exit code and stop on any SQL error. Do not issue `COMMIT`. A future authorized run must capture every nonzero dependency count, obtain written approval, and use an explicit same-session `ROLLBACK` on any timeout or error.

### Latest validation-error corrections

The latest errors were traced to three script defects: protected-reference predicates joined `hrms_delete_targets` and also reopened it in `IN (SELECT ...)`; the dynamic direct-count statement could be NULL/empty before `PREPARE`; and a failed prepared statement could be followed by later output when the client was not run fail-closed. The script now creates a separate temporary `hrms_delete_target_lookup` copy for secondary membership predicates, normalizes empty dynamic SQL to a valid three-column fallback, removes deliberate nonexistent-table failure statements, initializes pass flags to zero, and emits `VALIDATION_RESULT=FAIL_OR_INCOMPLETE` unless every validation pass flag is set. The installed client does not support `--abort-source-on-error`; run without `--force`, check the process exit code, and never continue after an SQL error.

Validation and metadata waits are bounded by session-only `lock_wait_timeout=5` and `innodb_lock_wait_timeout=5`. If `ERROR 1205` recurs, stop and inspect the blocking transaction/metadata lock with a separate DBA diagnostic session; do not retry with `--force`, do not continue to the destructive phase, and do not issue `COMMIT`.

For the installed MySQL 8.0 client, use `--execute`/`SOURCE` without the unsupported `--abort-source-on-error` option:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File D:\HRMS\scripts\Prepare-EmployeeDeletionTargetSql.ps1
if ($LASTEXITCODE -ne 0) { throw 'Target preparation failed.' }
& 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe' --no-defaults --local-infile=0 --login-path=<approved-readonly-login> --host=127.0.0.1 --port=3306 --database=hrms_web1 --batch --binary-mode --execute='SOURCE D:/HRMS/scripts/employee-import-delete.sql'
if ($LASTEXITCODE -ne 0) { throw 'MySQL validation failed; do not continue.' }
```

Expected current output includes `VALIDATION_RESULT=PASS`, `DELETION_RESULT=DELETION_NOT_ATTEMPTED`, `destructive_transaction_started=0`, and `POST_DELETE_TARGETS_REMAINING=10000`. Any SQL error, missing result, or `FAIL_OR_INCOMPLETE` output is a stop condition.

| Check | Result | Verified evidence / remaining operator step |
|---|---|---|
| Backup and isolated restore | **FAIL / NOT CURRENT** | The only successful package is `.db-backups/web1-recovery/web1-20261028-234919/evidence.json`, with recorded and actual SHA-256 `0BF9443C7018E81716CDC8F9E9D53B10828D4A4B93D1A72CEAC6BAD94FE88211` and an isolated restore marked PASS. It predates the November import. The approved `C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe` is absent. An operator/DBA must create a fresh encrypted post-import `hrms_web1` backup with an approved method and independently verify an isolated restore; no backup or restore was run here. |
| Dependencies | **PASS — PRIOR PACKAGE ONLY** | The available verified package contains 69 FK constraint checks and 65 protected-reference checks; all dependent/reference counts are zero. This is not a fresh live recheck. An authorized operator must rerun the exact-ID FK, cascade/restrict, trigger/routine, and non-FK reference queries immediately before any deletion approval and report every nonzero result. |
| Employee protection | **PASS — ARTIFACT / PRIOR LIVE VALIDATION** | The target TSV was rehashed locally as `7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B`; it has exactly 10,000 rows, 10,000 unique IDs, and `Status=2` for all rows. The prior live package tied the IDs to tenant `16313e68-2e72-4a6a-b689-79b271cec295` and operation `4872bc21-fdb4-483a-9db0-9f08151453da`. A fresh live tenant/operation/existing-employee requery remains an operator-only requirement. |

**Overall decision: NO-GO.** No check requiring current live backup, restore, or database access is claimed as freshly passed. `@approved = 0` and `@protected_reviewed = 0` remain unchanged; no DELETE, UPDATE, migration, backup, restore, or employee deletion SQL was executed.

## Final read-only reconciliation — 2026-11-21

This section supersedes earlier provisional statements in this document. It is based on the completed Windows read-only precheck at `D:\HRMS\artifacts\employee-deletion-precheck\20261121-175801`.

### Decision

**Deletion is blocked.** The manifest is `COMPLETED_UNRESOLVED_PROVENANCE`; `candidate_count` is `0`; `deletion_eligibility` is `UNVERIFIED`; `approved` is `0`; and `deletion_executed` is `false`. No DELETE, UPDATE, migration, schema change, or destructive script execution occurred.

The zero candidate count is fail-closed behavior because the live legacy schema lacks both `EmployeeImportOperations.ImportMode` and `EmployeeImportRows.PreparedTargetEmployeeId`. It does **not** prove that no employees were created. Likewise, 10,000 matching IDs does not prove that 10,000 employees are deletable.

### Backup and isolated-restore readiness — prepared, not executed

The existing tooling was reviewed before preparing this procedure:

- `scripts/Invoke-HRMSWeb1BackupRestoreVerification.ps1` supports `-BackupOnly`, `-RestoreOnlyPreflight`, and `-RestoreOnly`, but its restore-only path is pinned to an older November artifact and its legacy backup path uses a custom CBC/HMAC format. It is not evidence of a new post-import backup and was not run.
- `docs/web1-employee-import-backup-setup.md` is explicit that the production source reader, protected option-file loader, encrypted-artifact publisher, isolated-target provisioner, restore adapter, and signing-key custody are incomplete. Its synthetic encryption prototype is not approved for WEB1 data.
- The only successful evidence package found is `.db-backups/web1-recovery/web1-20261028-234919/evidence.json`: `Result=PASS`, `Restore=PASS`, HMAC verified, isolated loopback restore, 296 tables. Its timestamp predates the 2026-11-17/18 import. November directories are failures or incomplete artifacts. A fresh backup and restore therefore remain **unverified**.

The following are operator-review command shapes only. They were not executed, contain no credentials, and must not be run until the DBA, security/key custodian, and maintenance-window owners approve the implementation and protected paths. The live database must remain untouched.

```powershell
# Read-only preflight; use the approved protected login path, never a password argument.
$mysql = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
$dump = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqldump.exe'
& $mysql --login-path=hrms_web1_backup --host=127.0.0.1 --port=3306 --protocol=TCP --ssl-mode=VERIFY_IDENTITY --database=hrms_web1 --batch --skip-column-names -e "SELECT DATABASE(), @@hostname, @@port, @@server_uuid; SELECT TABLE_NAME, ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA='hrms_web1' AND TABLE_TYPE='BASE TABLE' AND (ENGINE IS NULL OR ENGINE <> 'InnoDB');"

# Operator-approved shape: stream directly to the approved authenticated-encryption
# publisher; do not create a plaintext dump and do not substitute the prototype.
& $dump --login-path=hrms_web1_backup --host=127.0.0.1 --port=3306 --protocol=TCP --ssl-mode=VERIFY_IDENTITY --single-transaction --routines --events --triggers --hex-blob --set-gtid-purged=OFF --databases hrms_web1 | & $approvedEncryptor --algorithm AES-256-GCM --output <restricted-backup-root>\WEB1-<backup-id>.db.aes

# Isolated verification shape only: use a new datadir, a new loopback port,
# disabled event scheduler/application workers, and a target name other than
# hrms_web1/hrms_catalog. Never restore to the live instance.
& powershell.exe -NoProfile -File .\scripts\Invoke-HRMSWeb1BackupRestoreVerification.ps1 -RestoreOnlyPreflight -EncryptedBackupPath <approved-encrypted-artifact> -EvidenceRoot <restricted-evidence-root>
```

The approved implementation must record the artifact path, SHA-256, authenticated-integrity result, source `server_uuid`/database/tenant, UTC timestamps, retention reference, and signed evidence. The isolated verifier must independently confirm a distinct datadir, port, process identity, server UUID, schema/table inventory, migration history, operation `4872bc21-fdb4-483a-9db0-9f08151453da`, tenant `16313e68-2e72-4a6a-b689-79b271cec295`, and all 10,000 IDs from the approved manifest. A successful backup without a successful isolated restore is insufficient. No backup or restore completion is claimed in this report.

### Fresh read-only checks required after backup preparation

Before any deletion approval, save fresh output beside the target artifact and compare it with the prior package. At minimum, re-run the database identity, operation-row aggregate, exact-ID/tenant join, duplicate-ID, all 69 FK dependency, all 65 protected-reference, non-FK employee-like-column, trigger, routine, and audit-history queries already recorded below. Also run:

```sql
SELECT TABLE_NAME, ENGINE, TABLE_ROWS
FROM information_schema.TABLES
WHERE TABLE_SCHEMA = 'hrms_web1' AND TABLE_TYPE = 'BASE TABLE'
ORDER BY TABLE_NAME;

SELECT OperationId, TenantId, Status, TotalRows, SuccessfulRows, FailedRows,
       SkippedRows, PreparedAtUtc, StartedAtUtc, CompletedAtUtc
FROM EmployeeImportOperations
WHERE TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da';

SELECT COUNT(*) AS target_rows,
       COUNT(DISTINCT r.EmployeeId) AS target_ids,
       SUM(e.Id IS NULL) AS missing_employees,
       SUM(e.TenantId <> r.TenantId) AS wrong_tenant
FROM EmployeeImportRows r
LEFT JOIN Employees e ON e.Id = r.EmployeeId
WHERE r.TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND r.OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da'
  AND r.Status = 2;

SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE, EVENT_MANIPULATION, ACTION_TIMING,
       ACTION_STATEMENT
FROM information_schema.TRIGGERS
WHERE TRIGGER_SCHEMA = 'hrms_web1';

SELECT ROUTINE_NAME, ROUTINE_TYPE, ROUTINE_DEFINITION
FROM information_schema.ROUTINES
WHERE ROUTINE_SCHEMA = 'hrms_web1';
```

Review external object-storage metadata for the source workbook, import audit/recovery records, payroll/audit retention, legal holds, and any downstream exports. The absence of an FK does not make a denormalized, JSON, text-code, audit, payroll, or external-storage reference safe to remove. Do not delete import history or source artifacts as part of an employee deletion.

### Approval checklist and remaining gate

The decision remains **NO-GO** until the operator supplies all of the following in writing: fresh encrypted backup artifact ID/path and SHA-256; authenticated-integrity result; isolated restore evidence ID, target identity, and successful verification of schema, tenant, operation, and 10,000 IDs; fresh precheck result with no changed dependencies or non-FK references; retention/payroll/HR/legal clearance; an approved execution window; named deletion operator; named rollback owner; named postcheck owner; and confirmation that the exact manifest hash is `7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B`.

The operator must separately authorize the exact database, tenant, operation, target count, artifact hash, backup artifact, execution window, rollback method, and postcheck owner. Until that written approval exists, `@approved = 0`, `@protected_reviewed = 0`, and deletion remains disabled. No DELETE, UPDATE, migration, schema change, service control, backup, or restore was performed for this review.

### Operator execution sheet — commands for separate approval

This is the exact next-step runbook, not evidence that the steps have been completed. Every command below is read-only unless explicitly marked **BACKUP CREATION** or **ISOLATED RESTORE MODIFICATION**. The operator must capture stdout/stderr and exit codes without recording credentials or password prompts.

#### 1. Read-only tool and protected-path preflight

Run in Windows PowerShell 5.1. This command does not connect to MySQL:

```powershell
$ErrorActionPreference = 'Stop'
$mysqlBin = 'C:\Program Files\MySQL\MySQL Server 8.0\bin'
$mysql = Join-Path $mysqlBin 'mysql.exe'
$mysqldump = Join-Path $mysqlBin 'mysqldump.exe'
$backupRoot = 'D:\SecureBackups\Anevra\WEB1'
$evidenceRoot = Join-Path $backupRoot 'evidence'
$encryptor = 'C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe'
foreach ($path in @($mysql,$mysqldump,$encryptor)) { if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required approved tool is missing: $path" } }
foreach ($path in @($backupRoot,$evidenceRoot)) { if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Protected directory is missing: $path" } }
$acl = Get-Acl -LiteralPath $backupRoot
if (-not $acl.AreAccessRulesProtected) { throw 'Backup root ACL is inherited and is not approved.' }
if (@($acl.Access | Where-Object { $_.AccessControlType -eq 'Allow' -and $_.IdentityReference -notin @([Security.Principal.WindowsIdentity]::GetCurrent().Name,'NT AUTHORITY\SYSTEM','BUILTIN\Administrators') }).Count -gt 0) { throw 'Backup root has an unauthorized Allow rule.' }
Get-FileHash -LiteralPath $mysql,$mysqldump,$encryptor -Algorithm SHA256
```

The path `$encryptor` is intentionally a required approved deployment artifact; neither the repository prototype nor `Invoke-HRMSWeb1BackupRestoreVerification.ps1` may be substituted. The current repository does not contain this production publisher, so this preflight is expected to block until Security/Key Custody deploys and approves it.

#### 2. Source identity and engine preflight (read-only)

The following command only reads the live shard and writes no database state:

```powershell
$sourceSql = @"
SELECT DATABASE(), @@hostname, @@port, @@server_uuid;
SELECT TABLE_NAME, ENGINE
FROM information_schema.TABLES
WHERE TABLE_SCHEMA='hrms_web1' AND TABLE_TYPE='BASE TABLE'
  AND (ENGINE IS NULL OR ENGINE <> 'InnoDB');
"@
& $mysql --no-defaults --login-path=hrms_web1_backup --host=127.0.0.1 --port=3306 --protocol=TCP --ssl-mode=VERIFY_IDENTITY --database=hrms_web1 --batch --raw --skip-column-names --execute=$sourceSql 1> (Join-Path $evidenceRoot 'source-identity-and-engine.tsv')
if ($LASTEXITCODE -ne 0) { throw 'Live source preflight failed.' }
```

The engine result must be empty, the identity must be the approved WEB1 shard, and a DDL-free maintenance window must be recorded before the next command.

#### 3. **BACKUP CREATION — not executed in this review**

After the preflight and separate approvals, stream the consistent InnoDB snapshot directly into the approved authenticated-encryption publisher. This creates the encrypted backup artifact and is the only approved backup command shape:

```powershell
$backupId = 'WEB1-<UTC-YYYYMMDD-HHMMSS>-<change-id>'
$encryptedBackup = Join-Path $backupRoot ($backupId + '.hrmsbackup')
$dumpArgs = @('--no-defaults','--login-path=hrms_web1_backup','--host=127.0.0.1','--port=3306','--protocol=TCP','--ssl-mode=VERIFY_IDENTITY','--single-transaction','--routines','--events','--triggers','--hex-blob','--set-gtid-purged=OFF','--databases','hrms_web1')
& $mysqldump @dumpArgs | & $encryptor encrypt --algorithm AES-256-GCM --source 'hrms_web1' --backup-id $backupId --output $encryptedBackup --key-custody 'approved-kms-or-certificate-reference'
if ($LASTEXITCODE -ne 0) { throw 'Encrypted backup creation failed; do not use the artifact.' }
Get-FileHash -LiteralPath $encryptedBackup -Algorithm SHA256 | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $evidenceRoot ($backupId + '-sha256.csv'))
```

The publisher must authenticate the complete stream, reject truncation, use approved key custody, apply a restricted ACL before publication, reject overwrite, and remove staging material on failure. It must also own or otherwise reliably capture the `mysqldump` producer exit status; PowerShell `$LASTEXITCODE` alone reports only the last process in a pipeline and is not sufficient evidence that the dump succeeded. Do not write a plaintext `.sql` file. Record the backup artifact path, SHA-256, encryption/authentication result, source identity, UTC start/end, retention reference, and operator/change ID. Until the deployed publisher provides that producer-status contract, this command is a design shape and must not be executed.

#### 4. **ISOLATED RESTORE MODIFICATION — not executed in this review**

Provision a new disposable MySQL 8 instance with a new datadir and loopback-only port (for example `34062`), with event scheduling and application workers disabled. Never use `hrms_web1`, `hrms_catalog`, port `3306`, or the live datadir. First run the no-start preflight:

```powershell
& powershell.exe -NoProfile -File .\scripts\Invoke-HRMSWeb1BackupRestoreVerification.ps1 `
  -RestoreOnlyPreflight `
  -EncryptedBackupPath $encryptedBackup `
  -EvidenceRoot $evidenceRoot
if ($LASTEXITCODE -ne 0) { throw 'Isolated restore preflight failed.' }
```

Only after the preflight evidence is reviewed may the approved restore adapter decrypt/authenticate the artifact into the disposable target. It must verify the target datadir, port, process identity, and distinct server UUID before import; import must fail if any identity check is ambiguous. Capture restore exit status, authenticated-integrity result, schema/table inventory, and cleanup result. Gracefully stop and remove only the disposable instance after evidence capture; never stop or alter the live service.

#### 5. Restored-data verification (read-only against the isolated port)

Run these queries with an isolated-target login path, never the live login path. The expected result is one tenant, one operation, 10,000 successful rows, 10,000 distinct IDs, and zero missing/wrong-tenant joins. The target-ID comparison must use the immutable `07-import-rows.tsv` manifest, loaded into a temporary table by the verifier without changing permanent schema.

```powershell
$isolatedSql = @"
SELECT DATABASE(), @@hostname, @@port, @@server_uuid;
SELECT COUNT(*) AS tenant_count FROM Tenants WHERE Id='16313e68-2e72-4a6a-b689-79b271cec295';
SELECT OperationId, TenantId, Status, TotalRows, SuccessfulRows, FailedRows, SkippedRows
FROM EmployeeImportOperations
WHERE TenantId='16313e68-2e72-4a6a-b689-79b271cec295'
  AND OperationId='4872bc21-fdb4-483a-9db0-9f08151453da';
SELECT COUNT(*) AS rows_for_operation, COUNT(DISTINCT EmployeeId) AS distinct_ids,
       SUM(Status=2) AS successful_rows, SUM(EmployeeId IS NULL) AS null_ids
FROM EmployeeImportRows
WHERE TenantId='16313e68-2e72-4a6a-b689-79b271cec295'
  AND OperationId='4872bc21-fdb4-483a-9db0-9f08151453da';
"@
& $mysql --no-defaults --login-path=hrms_web1_isolated_restore --host=127.0.0.1 --port=34062 --protocol=TCP --database=hrms_web1 --batch --raw --skip-column-names --execute=$isolatedSql 1> (Join-Path $evidenceRoot ($backupId + '-restored-summary.tsv'))
if ($LASTEXITCODE -ne 0) { throw 'Isolated summary verification failed.' }
```

The verifier must additionally compare the sorted manifest IDs to the sorted restored IDs and fail on any missing, extra, duplicate, tenant-mismatched, or operation-mismatched ID. Preserve the comparison output and its SHA-256 with the restore evidence.

#### 6. Fresh dependency and non-FK checks (read-only)

Against the isolated restore, and again against live WEB1 immediately before any separately approved deletion, run the existing 69-constraint count query and 65 protected-reference query from the precheck package. Also run the following discovery query and review every returned column; absence of an FK is not absence of a dependency:

```sql
SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA=DATABASE()
  AND (COLUMN_NAME LIKE '%Employee%' OR COLUMN_NAME IN
       ('EmployeeId','EmployeeID','ManagerId','ReportingManagerId','ActorEmployeeId',
        'RecipientEmployeeId','ReviewerEmployeeId','ApproverEmployeeId','ReferredByEmployeeId'))
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE, EVENT_MANIPULATION, ACTION_TIMING, ACTION_STATEMENT
FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE();

SELECT ROUTINE_NAME, ROUTINE_TYPE, ROUTINE_DEFINITION
FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=DATABASE();
```

For each returned non-FK employee-like column, count exact target-ID matches using a read-only temporary manifest table. Review JSON/text employee references, audit/import history, payroll records, external object-storage records, retention schedules, and legal holds. The expected deletion approval result is zero unexpected references and documented retention clearance; no audit or import history is deleted by this process.

#### 7. Final approval record — required before any deletion command

The operator must complete and sign this record separately from the technical evidence:

```text
Decision: GO / NO-GO
Database: hrms_web1
TenantId: 16313e68-2e72-4a6a-b689-79b271cec295
OperationId: 4872bc21-fdb4-483a-9db0-9f08151453da
Target count: 10000
Manifest SHA-256: 7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B
Backup artifact path/ID:
Backup SHA-256:
Backup authenticated-integrity evidence:
Isolated restore evidence ID/path:
Restored identity/schema/tenant/operation/ID comparison: PASS / FAIL
Fresh live dependency and non-FK checks: PASS / FAIL
Retention, HR, payroll, audit, records, and legal clearance references:
Approved execution window (UTC):
Deletion operator:
Rollback owner and contact:
Postcheck owner and contact:
Approval authority, date, and signature:
```

Until every field is completed and independently verified, the decision remains **NO-GO** and `@approved = 0`, `@protected_reviewed = 0` must remain unchanged.

### Encryption publisher investigation — 2026-11-21

The exact missing component is:

```text
C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe
```

That path is a documented deployment placeholder, not a repository-backed executable. A repository search found no `hrms-backup-encrypt.exe`, deployment package, installer, PATH registration, or approved production wrapper. The installed MySQL clients do not provide authenticated backup encryption or key custody.

The closest implementation is `tools/BackupEncryptionPrototype`. Its `StreamingBackupArchive` and `StreamingArtifactPublisher` implement useful candidate controls: AES-256-GCM, fresh 256-bit per-package keys, unique per-package/sequence nonces, authenticated metadata/chunks/end record, producer-exit validation, DPAPI-wrapped key metadata, restricted staging ACLs, non-overwriting atomic publication, full-artifact verification, and cleanup on failure. However, its own README marks it **NOT APPROVED FOR PRODUCTION BACKUPS**. It has no concrete MySQL source identity binding, `mysqldump` launcher, protected option-file loader, disposable MySQL provisioner, restore adapter, KMS/HSM or independent custodian, production certificate provisioning, or production evidence signer. It must not receive WEB1 data.

The existing `scripts/Invoke-HRMSWeb1BackupRestoreVerification.ps1` is also not a substitute: its operational path uses the legacy custom CBC/HMAC format and passphrase workflow, which is explicitly outside the selected AES-256-GCM production requirement. The `scripts/backup/Initialize-HRMSWeb1BackupConfiguration.ps1` script only prepares protected configuration and DPAPI credential storage; it does not publish an encrypted database backup. No compatible approved implementation was found.

#### Proposed security-reviewed resolution

Security/key-custody owners should approve and deploy a production wrapper, preferably by hardening and integrating the candidate components rather than inventing a second format. The wrapper must:

1. Bind the dump process to a read-only, TLS-verified `hrms_web1` source identity and reject unexpected host, port, server UUID, tenant route, or schema.
2. Stream `mysqldump --single-transaction --routines --events --triggers --hex-blob --set-gtid-purged=OFF` directly into the encryptor; never write a plaintext dump to disk.
3. Generate one fresh 32-byte AES key per backup, generate a unique 96-bit nonce per authenticated record, and authenticate the backup ID, source identity, tenant, schema, format version, record sequence, lengths, and terminal counts as associated data.
4. Wrap the data key with an approved KMS/HSM or separately governed Windows certificate/key store. DPAPI CurrentUser alone is not sufficient for operational recovery because it couples recovery to one user profile and machine.
5. Reject overwrite, use an ACL-protected local staging directory, publish atomically only after complete authentication and successful producer exit, compute SHA-256, and remove encrypted staging/key metadata on every failure. Cleanup failure must fail the run and preserve no ambiguous artifact.
6. Verify the complete artifact before decryption, then decrypt only into a separately verified disposable restore target. Restore must be bound to a distinct datadir, port, server UUID, and database name; event scheduler and application workers remain disabled.
7. Emit signed, secret-free evidence containing artifact hash, algorithm/version, key reference (not key material), source identity, timestamps, operation/tenant counters, restore identity, schema/table checks, target-ID comparison, cleanup result, and retention reference.

#### Required implementation and operator gates

Before any backup execution, the owner must provide:

- the deployed publisher path and SHA-256, source repository/build or signed release, and security review ID;
- the approved key-custody/KMS or certificate reference, recovery owner, rotation/destruction policy, and independent recovery test;
- the producer-exit and no-plaintext-on-disk test result;
- authenticated tamper, truncation, replay, wrong-key, wrong-backup-ID, nonce-reuse, interrupted-stream, disk-full, and cleanup-failure test results;
- the approved isolated restore adapter and disposable-instance provisioning/cleanup evidence;
- the protected login-path/option-file and backup-root ACL verification;
- the signed evidence schema and retention/legal approval.

Only after those gates pass may the operator replace `$encryptor` in the command at line 137 with the reviewed executable. The operator must then execute the documented read-only preflight, obtain the separate backup approval, create the encrypted artifact, verify its authenticated hash, run the isolated restore procedure, and attach all evidence to the final approval record. No such approved component, approval, backup, or restore currently exists; deletion remains **NO-GO**.

### Backup publisher implementation candidate — not approved

`tools/HRMSBackupPublisher` now contains a separate .NET 8 project candidate. It is synthetic-data-only and does not connect to MySQL. It implements a versioned AES-256-GCM chunk stream, per-artifact random keys, RSA-OAEP-SHA256 certificate wrapping, authenticated scope/chunk/end records, two-pass verify-before-decrypt restore, atomic staging publication, exact Windows ACL enforcement by default, producer/publisher exit-code separation, secret-like producer-argument rejection, chunk-count bounds, and cleanup failure reporting. Its `IsolatedMySqlRestoreAdapter` fail-closes on non-loopback, live-like, ambiguous, wrong-owner, wrong-instance, wrong-port, same-server-UUID, same-datadir, scheduler-enabled, or worker-enabled targets; it authenticates the full artifact before starting import. Its synthetic self-test passes round-trip, wrong key, ciphertext tampering, truncation, reordered chunks, duplicate nonce sequence, malformed header, oversized length, empty stream, partial reads, successful isolated restore, wrong destination, partial artifact, import failure cleanup, cancellation, producer failure, synthetic I/O failure, and cleanup cases.

This candidate is **not production-approved**. It still requires an independent security review, an approved KMS/HSM or certificate key-custody decision, code-signing and hash-pinned deployment, protected certificate provisioning and recovery, a reviewed real MySQL source/restore adapter, isolated-instance lifecycle evidence, signed evidence integration, and retention/destruction approval. The project targets `net8.0`; this environment has only the .NET 10 SDK and only nuget.org plus the Visual Studio offline source, so the native .NET 8 build/test gate could not be completed without installing or obtaining the missing targeting pack. A source build was checked against the available .NET 10 SDK and the expanded synthetic publisher/restore self-test passed with ACL enforcement disabled only for its disposable test directory. No WEB1 data was processed.

The candidate does not replace the missing `C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe`, does not authorize installation, and does not change the operator backup commands above. The deletion decision remains **NO-GO**; `@approved = 0` and `@protected_reviewed = 0` remain unchanged.

### Isolated MySQL provisioning status — not production-accepted

`tools/HRMSBackupPublisher/WindowsMySqlIsolatedInstance.cs` adds a Windows-only disposable-instance lifecycle boundary. It requires explicit instance ID, loopback host, non-production port `34060..34999`, disposable database name, owner ID, new datadir, executable paths, and live server identity. It rejects WEB1/`hrms_web1`/`hrms_catalog`, the live datadir, production port `3306`, reparse-linked paths, existing datadirs, and unexpected executable names. It launches only a direct child `mysqld.exe` against a new marker-owned datadir; it does not call or control the `MySQL80` service. It applies restricted ACLs, provisions a dedicated local restore credential without placing it in process arguments, probes server UUID/event-scheduler state, and requires matching ownership metadata before cleanup.

The existing `IsolatedMySqlRestoreAdapter` now has a synthetic integration path that authenticates the entire artifact before starting the import process, then streams the second verified pass to the target and aborts/cleans up on import failure. Synthetic tests cover successful restore, wrong target, partial artifact before start, completion failure, and cleanup. No real MySQL instance was provisioned or started.

The real adapter remains incomplete for production acceptance: it needs an independently reviewed MySQL process/credential implementation, executable hash approval, target schema/table/migration verification, server process identity monitoring, secure credential-file lifecycle review, signed evidence, and a controlled disposable-instance test. The restore artifact must use a schema-only dump contract; the prior `mysqldump --databases hrms_web1` shape emits a production database creation statement and cannot be sent to the rejected disposable database name without a separately reviewed dump-format change.

Native `.NET 8` validation is still blocked. Only SDK `10.0.401` is installed; no .NET 8 SDK/targeting pack is available from the configured offline sources. The project remains `net8.0`; source/test diagnostics were run only with a .NET 10 target override. Independent security approval, key-custody approval, native .NET 8 build/test, real isolated restore acceptance, and all backup evidence remain blockers. The decision is **NO-GO**.

### Verified facts

| Evidence | Result |
|---|---|
| Database / server | `hrms_web1` on `127.0.0.1:3306`; MySQL `8.0.46`; authenticated as `root@localhost` |
| Tenant | `16313e68-2e72-4a6a-b689-79b271cec295` / `WEB1`; provider `MySql`; active |
| Operation | `4872bc21-fdb4-483a-9db0-9f08151453da`; state `3` |
| Import totals | 10,000 total; 10,000 succeeded; 0 failed; 0 skipped |
| Row status | Status `2` count = 10,000 |
| Matching rows | 10,000 successful import rows with employee IDs/codes; exact list is in `07-import-rows.tsv` |
| Provenance classification | All 10,000 = `UNRESOLVED_LEGACY_SCHEMA_PROVENANCE_REQUIRED` |
| Mode evidence | `ImportMode` absent; report records `LEGACY_SCHEMA_NO_IMPORTMODE_COLUMN` |
| Prepared-target evidence | `PreparedTargetEmployeeId` absent; report records `COLUMN_ABSENT` |
| Created-date window | 10,000 matched employees; all 10,000 `CreatedDate` values fall between `StartedAtUtc` and `CompletedAtUtc`; 0 outside |
| Candidate set | Empty by design because legacy provenance is unresolved |
| FK metadata | 69 installed FK constraints represented by 153 FK column entries; all use live physical metadata |

CreatedDate timing is only temporal correlation. It is not accepted as proof that the import inserted rather than updated the employees.

### Actual dependent-row counts

`dependency-counts.csv` contains 69 constraint-level counts. Every count is **0**, including both restrictive and cascading relationships. The complete table list is:

| Child table(s) | Dependent rows |
|---|---:|
| `accountemployeecurrentlinks`, `accountemployeelinkevents`, `attendanceadjustments`, `attendanceadmincorrections`, `attendancedeviceingestionevents`, `attendanceexceptionresolutions`, `attendanceondutyrequests`, `attendancepunches`, `attendanceregularizationrequests`, `bankadvicepayments`, `compoffearnings`, `confirmationprobationcycles`, `confirmationreminderdeliveries`, `confirmationreviewcases` | 0 each |
| `employeeadditionalinfo`, `employeeaddresses`, `employeeattendancedays`, `employeeauditlogs`, `employeebankdetails`, `employeecontacts`, `employeedocuments`, `employeeeducationrecords`, `employeeemploymenthistory`, `employeeemployments`, `employeefamilymembers`, `employeeleavebalances`, `employeeloans`, `employeemonthlyovertimes`, `employeepreviousemployments`, `employeerosterdays`, `employees`, `employeesalaryassignments`, `employeeseparations`, `employeestatutoryprofiles`, `employeesupervisors`, `employeetaxdeclarations` | 0 each |
| `finalsettlementcases`, `gratuitycalculations`, `leaveaccrualoccurrences`, `leavebalanceimportrows`, `leavebalancetransactions`, `leaveencashmentcalculations`, `leaverequestevents`, `leaverequests`, `noticesettlementcalculations`, `overtimerequests`, `payrolladjustments`, `payrollattendancesnapshots`, `payrollcalculationerrors`, `payrollinputlines`, `payrollovertimesnapshots`, `payrollresults`, `payrollretrocases`, `payrollretroresults`, `payrollrunemployees`, `payrollstatutoryresults`, `payrollstatutoryreturnemployees`, `payslips`, `reimbursementclaims` | 0 each |
| `separationbenefithistories`, `separationgenerateddocuments`, `shiftapplicabilityrules`, `welcomeinvitationattempts`, `yearendtaxadjustments`, `yearendtaxemployees`, `yearendtaxpreviousemployerinputs`, `yearendtaxstatements` | 0 each |

The inventory also includes self-reference and multiple-role FKs such as reporting manager, actor, reviewer, recipient, and referred-by relationships. Their counts are zero in this run, but provenance remains a separate blocker.

### Protected references involving outside employees

`cross-employee-protected-references.csv` contains 65 evaluated protected-reference rows. There are **no nonzero references** to the selected employees and no nonzero `rows_owned_by_outside_employee` values. `protected-or-unresolved-fks.csv` is empty. This is a verified result for the provisional selected-ID set used by the precheck; it is not authorization to delete those IDs.

### Independent provenance investigation

The following evidence was checked:

- **Live operation and row tables:** The operation has complete totals and terminal timestamps, but the physical schema has no mode or prepared-target columns. The row table stores employee IDs/codes and statuses, not whether each ID was newly inserted.
- **Application logs:** `Backend/HRMS.API/logs/hrms-20261117.log` records `INSERT` statements for `ImportBatches`, `EmployeeImportOperations`, and `EmployeeImportRows`, followed by the confirmation request and operation/batch status updates. It does not log `CreateOnly`, `UpdateOnly`, `Upsert`, a target snapshot, the workbook hash value, or employee insert/update statements for this operation. Staging-row inserts are not employee-creation proof.
- **Historical logs:** The repository logs include unrelated older operation activity and parameterized SQL with values redacted. No independent mode snapshot or operation-linked audit record was found for this operation.
- **Source workbook metadata:** The live report does not include `WorkbookSha256`, and no repository workbook/object was matched to this operation. Existing `.hrw`, `storage.json`, and F1 artifacts are test/rehearsal material with different run IDs and cannot establish this operation's mode or source contents.
- **Backups:** Repository backups include WEB1 recovery snapshots through 2026-11-03 and an older 2026-09-16 backup. They predate the 2026-11-17/18 operation and are not tied to this operation's workbook hash or exact target manifest. They therefore do not independently prove that these 10,000 IDs were absent immediately before import. A pre-import backup could be useful only after exact-shard identity, timestamp, integrity, and target-set comparison are established.

**Conclusion:** independent evidence currently cannot establish `CreateOnly`. The operation may have created employees, updated employees, or mixed behavior under an older implementation; the repository does not contain sufficient operation-specific evidence to choose among those possibilities.

### Reconciliation with deletion SQL

The read-only precheck correctly returned no candidates under the legacy-schema gate. `scripts/employee-import-delete.sql` remains fail-closed with `SET @approved = 0`, reports `DELETION_DISABLED`, and stops before any target DML or generated child deletes. It must remain unmodified and disabled. The precheck's zero dependency counts do not remove the provenance gate, and no deletion target should be populated from the 10,000 matching IDs.

### Exact blockers and next actions

Blockers:

1. No operation-specific proof of `CreateOnly`.
2. No per-row create/update provenance because both durable provenance columns are absent.
3. No operation-linked source workbook hash/object or pre-import target manifest.
4. Available backups are not demonstrated to be exact, immediately pre-import snapshots of this shard.
5. The safe deletable employee count is unresolved, not zero and not 10,000.

Next actions, all read-only until separately approved:

1. Obtain the original import request/confirmation payload, UI/API audit record, or DBA/application audit snapshot that explicitly records the mode for this operation.
2. Obtain the operation's `WorkbookSha256` and immutable workbook object, then verify its hash and compare its source rows to the exact `07-import-rows.tsv` set.
3. Identify an exact-shard backup immediately before the import, verify its integrity and timestamp, and compare all 10,000 IDs/codes against that snapshot. Absence before import would be useful evidence; timestamp coincidence alone is insufficient.
4. If no independent CreateOnly evidence can be produced, do not approve deletion. Preserve the current reports and keep `@approved = 0`.
5. If provenance is later proven, rerun the read-only precheck against the unchanged shard immediately before any separately approved deletion review and reconcile target IDs, all FK counts, protected references, backup evidence, and rollback plan again.

### Historical mode determination

The operation was prepared at `2026-11-17 17:08:20.683927` and processed at `2026-11-18 16:07:10.852928` through `2026-11-18 16:42:17.541110`. The following evidence establishes the mode used by the repository's deployed workflow at that time:

1. The latest relevant committed implementation before preparation is commit `e570294fac53076df742feb45d6c997e63580c66`, dated 2026-11-14 15:55:51 +05:30. Its `EmployeeBulkImportExecutionService` has only `PrepareAsync(Stream, string?, CancellationToken)`; it has no `EmployeeImportMode`, `ImportMode`, `PreparedTargetEmployeeId`, or Upsert target preparation.
2. The committed worker at that revision always calls `CreateOnboardingWithinTransactionAsync(...)` for each successful row. It does not branch between create and update behavior. A successful employee row and its import-row success are committed in the same transaction.
3. The committed domain entities at that revision contain no `ImportMode` or `PreparedTargetEmployeeId` properties. The live operation schema matches that legacy shape: both columns are absent.
4. The committed UI at that revision has no mode selector. It says preparation enqueues employee creation, labels the confirmation dialog `Enqueue employee creation?`, and reports successful rows as `Created`. The committed API accepts no mode field.
5. The November 17 application log shows inserts into `EmployeeImportOperations` and `EmployeeImportRows` using the legacy column set, followed by the confirmation request. It does not show a mode value because that deployed schema/API had no mode field.
6. The current `EmployeeImportMode` enum is untracked worktree content created on 2026-11-18, and the `AddEmployeeImportMode` and `AddEmployeeImportPreparedTarget` MySQL migration files are also untracked worktree content with migration IDs `20261118120000` and `20261119120000`. They were not part of the committed implementation available before this operation was prepared.

**Determination:** Within the repository, application-log, UI, and live-schema evidence, this operation was executed by the legacy CreateOnly-only workflow. Upsert functionality did not exist or operate in that deployed workflow when the operation was prepared on November 17. This conclusion does not rely on CreatedDate timing. The only residual caveat is deployment drift: an unrecorded binary/configuration outside this repository would need to be demonstrated to overturn the conclusion. No such evidence is present in the available logs or artifacts.

### Exact employee-ID deletion plan for separate approval

CreateOnly mode is established, but this section is a **plan only**. It was not executed, and it does not authorize deletion. The exact target set is the 10,000 rows in `07-import-rows.tsv` where `Status=2`, tied to the verified tenant and operation; the file contains 10,000 distinct employee IDs and 10,000 distinct employee codes. Its SHA-256 is `7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B`. The plan must use that immutable ID manifest, not employee codes, CreatedDate, or a regenerated timestamp range.

Before approval:

- Hash and retain `07-import-rows.tsv`, `05-operation.tsv`, `06-row-status-counts.tsv`, `11-employee-fk-inventory.tsv`, `dependency-counts.csv`, and `cross-employee-protected-references.csv` as the target-evidence package.
- Obtain an encrypted backup of the exact `hrms_web1` shard after the import and before deletion. Record backup identity, hash, completion time, shard/database identity, and encryption/retention metadata.
- Restore that backup into an isolated MySQL 8 instance. Verify the restored tenant, operation, all 10,000 target IDs, table checks/integrity, and that the restored counts match the live read-only package. Do not restore over the live shard.
- Re-run the read-only precheck immediately before approval and require the same exact target manifest, 10,000 distinct IDs, 0 failed/skipped rows, 0 dependency counts, and 0 protected references. Any mismatch blocks the plan.

The live FK inventory contains 69 constraints across 65 child tables, represented by 153 FK column entries. It includes direct employee-owned tables with `CASCADE` or `RESTRICT`, the `Employees` self-reference on `ReportingManagerId`, and role/reference relationships such as manager, actor, reviewer, recipient, referred-by, and invitation links. The current package reports zero rows for every constraint, so no child-row deletion is presently planned; every count must be rechecked inside the deletion transaction. If any count becomes nonzero, stop and obtain a revised dependency-specific approval.

Approved execution design, if separately authorized:

1. Start an explicit InnoDB transaction at `SERIALIZABLE` isolation using a temporary target table populated only from the approved exact-ID manifest. Include `TenantId` in every key and predicate.
2. Lock and reselect the target employees and import rows. Assert exactly 10,000 distinct target IDs, every row belongs to the verified WEB1 tenant and operation, and no target is absent or duplicated.
3. Recompute all 69 dependency counts and all protected-role/self-reference counts inside the transaction. Require zero for every count; otherwise roll back.
4. Delete only direct child rows that are present and explicitly approved, in live FK dependency order. For the current evidence package this should be zero child deletes, but the transaction must not assume that result.
5. Delete only `Employees` rows whose `(TenantId, Id)` appears in the locked target table. Never delete by employee code, date window, numeric range, or “matching ID count.”
6. Recheck that no FK references remain, that exactly 10,000 employee rows were affected, and that the operation/import history is unchanged. Any count mismatch requires `ROLLBACK`.
7. Commit only after count reconciliation and separate approval. Preserve the transaction output, target manifest, backup/restore evidence, and operator approval record.
8. Run the read-only postcheck against the committed result. Verify zero target employees, zero remaining references, unchanged non-target employee count, and retained import operation/row/audit history unless a separate retention approval exists.

The existing `scripts/employee-import-delete.sql` remains disabled with `@approved = 0` and must not be modified or enabled as part of this investigation. A safe alternative if approval is withheld is to isolate the exact 10,000 IDs in a read-only review package and quarantine them logically outside the database (for example, an access-controlled manifest and manual-review queue) without changing HRMS data.

## Final deletion-readiness gate — NO-GO pending fresh evidence

### Artifact and target identity verification

The verified source artifact was rehashed locally:

- Path: `D:\HRMS\artifacts\employee-deletion-precheck\20261121-175801\07-import-rows.tsv`
- SHA-256: `7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B`
- Rows: 10,000
- Unique nonempty employee IDs: 10,000
- Duplicate employee IDs: 0
- Status values: `2=10000`
- Excel row range: 2–10001

The operation report binds the run to operation `4872bc21-fdb4-483a-9db0-9f08151453da` and tenant `16313e68-2e72-4a6a-b689-79b271cec295`; the precheck's `07-import-rows.tsv` query was filtered by both values. The artifact does not carry a TenantId column per row, so final approval still requires a fresh live query that returns exactly 10,000 rows for the same tenant/operation, with 10,000 distinct IDs, no missing `Employees` join, no duplicate IDs, and an externally compared fresh export/hash.

### Dependency graph and unenforced-reference coverage

The completed live FK inventory found 69 constraints across 65 child tables and 153 FK column entries. It covers direct employee-owned rows, the `Employees` self-reference through `ReportingManagerId`, and employee-role references such as manager, actor, reviewer, recipient, referred-by, and invitation relationships. All 69 dependency counts and all 65 protected-reference checks were zero in the prior run.

That FK result is not a complete data-dependency proof. `EmployeeImportRows.EmployeeId` is a known application reference without an enforced FK; it must be retained as import history and checked separately. Other tables may contain employee-like columns without constraints, legacy tables, denormalized snapshots, JSON payloads, text employee codes, or triggers/stored routines. Before approval, run these read-only discovery queries on the live shard and review every returned column/table:

```sql
SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE, IS_NULLABLE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND (
    COLUMN_NAME REGEXP '(^|_)(EmployeeId|EmployeeID|ReportingManagerId|ManagerId|ActorEmployeeId|RecipientEmployeeId|ReferredByEmployeeId|ReviewerEmployeeId|ApproverEmployeeId)$'
    OR COLUMN_NAME LIKE '%Employee%'
  )
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE, EVENT_MANIPULATION, ACTION_TIMING,
       ACTION_STATEMENT
FROM information_schema.TRIGGERS
WHERE TRIGGER_SCHEMA = DATABASE()
  AND (EVENT_OBJECT_TABLE = 'Employees' OR ACTION_STATEMENT LIKE '%Employee%');

SELECT ROUTINE_NAME, ROUTINE_TYPE, ROUTINE_DEFINITION
FROM information_schema.ROUTINES
WHERE ROUTINE_SCHEMA = DATABASE()
  AND ROUTINE_DEFINITION LIKE '%Employee%';
```

For every non-FK employee-like column returned, generate and review a read-only count against the exact target-ID manifest, using `TenantId` when that table has it. Do not treat absence of an FK as permission to ignore the table. `EmployeeImportOperations`, `EmployeeImportRows`, and `EmployeeImportRecoveryAudits` are retained operation history, not deletion targets.

### Fresh pre-deletion validation package

The following checks must be run immediately before any separate approval; their output must be saved beside the artifact and compared with the prior package:

```sql
SELECT DATABASE() AS target_database, @@hostname AS server_hostname,
       @@port AS server_port;

SELECT COUNT(*) AS operation_rows,
       COUNT(DISTINCT r.EmployeeId) AS distinct_employee_ids,
       SUM(r.Status = 2) AS succeeded_rows,
       SUM(r.EmployeeId IS NULL) AS null_employee_ids,
       SUM(r.Status <> 2) AS non_success_rows
FROM EmployeeImportRows r
WHERE r.TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND r.OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da';

SELECT r.ExcelRowNumber, r.EmployeeId, r.EmployeeCode, r.Status,
       e.TenantId AS employee_tenant_id
FROM EmployeeImportRows r
LEFT JOIN Employees e
  ON e.TenantId = r.TenantId AND e.Id = r.EmployeeId
WHERE r.TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND r.OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da'
  AND (r.Status <> 2 OR r.EmployeeId IS NULL OR e.Id IS NULL
       OR e.TenantId <> '16313e68-2e72-4a6a-b689-79b271cec295')
ORDER BY r.ExcelRowNumber;

SELECT r.EmployeeId, COUNT(*) AS row_count
FROM EmployeeImportRows r
WHERE r.TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND r.OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da'
  AND r.Status = 2 AND r.EmployeeId IS NOT NULL
GROUP BY r.EmployeeId
HAVING COUNT(*) <> 1;

SELECT e.Id, e.TenantId, e.EmployeeCode, e.CreatedDate, e.ModifiedDate
FROM Employees e
JOIN EmployeeImportRows r
  ON r.TenantId = e.TenantId AND r.EmployeeId = e.Id
WHERE r.TenantId = '16313e68-2e72-4a6a-b689-79b271cec295'
  AND r.OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da'
  AND r.Status = 2
ORDER BY r.ExcelRowNumber;
```

The expected results are 10,000 / 10,000 / 10,000 / 0 / 0 for the aggregate query, an empty anomaly result, an empty duplicate result, and exactly 10,000 joined employee rows. Re-export the final ID list and compare its hash to the approved artifact; any difference is an automatic NO-GO.

### Backup and restore status

Backup/restore evidence is **not current enough for deletion approval**. The repository contains a successful encrypted backup evidence package at `.db-backups/web1-recovery/web1-20261028-234919/evidence.json` with `Result=PASS`, `Restore=PASS`, HMAC verification, an isolated loopback restore, 296 tables, and exact restored table row counts. Its source timestamp is 2026-10-28, before this operation was prepared. November recovery directories are failures or incomplete artifacts; no verified post-import backup for `hrms_web1` is present.

Required before approval: create a fresh encrypted full-shard backup after the import and immediately before deletion; record source identity, database, server UUID, timestamp, artifact hash, encryption/integrity result, retention policy, and operator approval; restore it to a newly provisioned isolated MySQL 8 instance on a different port; verify isolated identity, schema/table inventory, migration history, exact target rows, operation counters, FK inventory, and sanitized row counts; capture signed evidence; and retain the backup until post-deletion validation and the retention/legal review are complete. Never restore over `hrms_web1` or `hrms_catalog`.

### Transaction, locking, timeout, and scale review

The current deletion script is not an executable transaction: `START TRANSACTION`, target-table creation, target loading, and all deletes are commented out; `@approved = 0`; and it stops after a safety query. This is correct and must remain unchanged.

If separately approved later, the operator must use InnoDB, an explicit `SERIALIZABLE` transaction, a locked exact-ID target set, and a preflight that rechecks all counts inside the transaction. Set and record conservative session limits such as `innodb_lock_wait_timeout` and `lock_wait_timeout`; MySQL does not provide a universal transaction-wide DML statement timeout, so use an external monitored execution window and a controlled rollback procedure. Do not kill a client blindly while a transaction may remain open.

Risks requiring explicit sign-off include undo/redo and binary-log growth, long-running locks, replication lag, FK cascade amplification, metadata locks, deadlocks, disk exhaustion, and partial operator visibility during a 10,000-row operation. A dry-run count and a small isolated restore rehearsal should be completed first. Any mismatch, timeout, deadlock, connection loss before commit, nonzero unenforced-reference count, or unexpected affected-row count requires rollback and incident review.

### Post-deletion validation and recovery

After a separately approved commit, run only read-only validation first: assert zero target employees for the exact ID manifest; zero remaining enforced-FK references; zero non-FK employee-like references found by the discovery package; unchanged non-target employee count; unchanged tenant/catalog identity; and retained `EmployeeImportOperations`, `EmployeeImportRows`, and `EmployeeImportRecoveryAudits` history. Preserve affected-row counts and the final manifest. Do not clean operation history in the same change.

If rollback is required before commit, issue `ROLLBACK` on the same live connection and verify zero target changes. After commit, transaction rollback is unavailable: recover by restoring the encrypted pre-deletion backup into an isolated database, validating it, and following an approved reconciliation/point-in-time restoration process. Do not restore over production without separate change approval. Preserve audit and backup evidence.

### Retention, audit, payroll, and legal gate

No permanent deletion approval should be issued until HR, payroll, finance, records-management, security, and legal/compliance owners confirm that the employees have no statutory payroll, tax, payslip, attendance, leave, benefits, separation, audit, litigation-hold, investigation, financial-close, or regulatory-retention requirement. The zero current FK counts do not establish that such obligations are absent. Audit/import history should be retained unless a separately approved retention schedule explicitly authorizes its removal.

### Final go/no-go checklist and required approval

Current decision: **NO-GO**.

The operator must provide all of the following before any deletion transaction is even enabled:

1. Fresh precheck output matching the artifact hash and exactly 10,000 tenant/operation-scoped IDs.
2. Complete live FK and non-FK employee-reference discovery results, with every count reviewed and zero unexpected references.
3. Fresh encrypted backup evidence and successful isolated restore evidence from after the import and before deletion.
4. Confirmed InnoDB/space/binlog capacity, maintenance window, lock/timeout plan, replication impact, and rollback owner.
5. Written HR/payroll/legal/records approval confirming no retention or legal hold blocks permanent deletion.
6. Explicit operator approval naming the database, tenant, operation, artifact SHA-256, exact employee count `10,000`, backup evidence identifier/hash, planned execution window, rollback authority, and postcheck owner.

Until those approvals are recorded, keep `@approved = 0`, keep `@protected_reviewed = 0`, keep the transaction disabled, and use the access-controlled exact-ID manifest for manual review/isolation only.

## Historical/provisional context (superseded by the final reconciliation above)

This review was performed against the repository at `D:\HRMS` on 2026-11-21. Earlier sandbox connectivity checks were blocked, but live read-only aggregates have now been supplied by the operator. No DELETE or UPDATE was executed, no migration was run, and the deletion script was not executed.

The user has now supplied live read-only aggregates for database `hrms_web1`: tenant `16313e68-2e72-4a6a-b689-79b271cec295`, operation `4872bc21-fdb4-483a-9db0-9f08151453da`, 10,000 import rows, 10,000 succeeded, zero failed, zero skipped, 10,000 distinct matching employee IDs, and 152 FK column entries referencing employees. These aggregates identify the operation candidate but do not yet prove its mode, created-versus-updated provenance, exact employee ID/code set, or actual dependent row counts.

Earlier Codex-sandbox diagnostics found no MySQL/MariaDB process or listener because `CODEX_SANDBOX_NETWORK_DISABLED=1`; those results do not override the operator’s live Windows-host verification. No service was started or stopped by this review.

`mysqlsh.exe` is installed at `C:\Program Files\MySQL\MySQL Shell 8.0\bin\mysqlsh.exe` (8.0.46), but it cannot connect while no listener exists. `Backend\HRMS.API\appsettings.Development.json` selects MySQL but has blank `ConnectionStrings:Catalog` and blank `Sharding:MySqlConnectionStringTemplate`. The user environment contains a credential-bearing `ConnectionStrings__MySql` value for the catalog database, but no `ConnectionStrings__MySqlCatalog`, `ConnectionStrings__Catalog`, `Sharding__MySqlConnectionStringTemplate`, or `Database__Provider` user setting. Credentials were not printed or changed.

The repository also contains historical WEB1 evidence unrelated to the supplied operation: host `web1.localhost`, an older tenant ID, and recovery operation `b89d04aa-1419-4c85-a7e3-48ab1d92d111`. Those historical values must not be substituted for the supplied live operation. The prior `Unknown column 'e.ImportMode'` error is resolved in the review SQL by checking `information_schema.COLUMNS` and branching before selecting optional columns.

Therefore the following required values are intentionally **not asserted**:

| Required value | Verified result |
|---|---|
| Live MySQL database | Supplied live result: `hrms_web1` |
| Tenant ID / tenant code | Tenant ID supplied: `16313e68-2e72-4a6a-b689-79b271cec295`; tenant code still needs the catalog row output |
| Import operation ID | Supplied live result: `4872bc21-fdb4-483a-9db0-9f08151453da` |
| Uploaded row counts | 10,000 total; 10,000 succeeded; 0 failed; 0 skipped |
| Created employee count and IDs | Not proven; 10,000 distinct matching IDs is only an upper bound |
| Updated-existing employee count | Not supplied; requires ImportMode and PreparedTargetEmployeeId evidence |
| Dependency counts | 152 FK column metadata entries supplied; actual dependent row counts not supplied |

The existing precheck has been updated with the supplied database, tenant, and operation values. It remains read-only. The supplied message contains no live employee-ID/code list, no ImportMode result, no PreparedTargetEmployeeId result, and no actual dependent-row counts. The value 152 is treated as FK-column metadata, not as a count of child records.

## Connectivity continuation result

The requested read-only authentication attempt was made using the existing `ConnectionStrings__MySql` setting without printing its secret. The MySQL connector returned `Connect Timeout expired`. A fresh port check again returned `TcpTestSucceeded=False`; no MySQL/MariaDB process or listener was observed. Therefore authentication, catalog access, WEB1 routing, `hrms_web1`, and the import precheck remain unverified in the current environment.

Per the safety requirement, the deletion script is not execution-ready and must remain blocked until a live read-only precheck produces the exact operation and employee set. The generated scripts default to NULL identifiers and a zero approval gate.

## Repository findings

The durable import tables are `EmployeeImportOperations`, `EmployeeImportRows`, `ImportBatches`, and `EmployeeImportRecoveryAudits`. The legacy physical WEB1 schema verified by API SQL logs contains operation identity, batch, state, totals, and timestamps, but does not contain `ImportMode` or `PreparedTargetEmployeeId`. Those columns exist in the current EF model/migrations but cannot be assumed applied to WEB1. `EmployeeImportRow` legacy columns include row number, status, employee ID/code, and errors.

Row status values are `Pending=0`, `Processing=1`, `Succeeded=2`, `Failed=3`, and `Skipped=4`. Import modes are `CreateOnly=0`, `UpdateOnly=1`, and `Upsert=2`.

For a post-migration Upsert schema, `PreparedTargetEmployeeId IS NOT NULL` identifies an existing employee selected during preparation and must be protected. A successful Upsert row with `PreparedTargetEmployeeId IS NULL` is the repository’s durable create marker. For a legacy schema without that column, the operation is deletable only if live migration history and operation provenance prove it was CreateOnly; matching employee IDs alone are insufficient. Numeric employee-code ranges are not used.

The implementation confirms that `CreateOnly` writes new employees, while `Upsert` routes rows with prepared targets through update logic and only creates rows with no prepared target. The application status endpoint also classifies Upsert rows from `PreparedTargetEmployeeId` and import audit rows. Therefore the exact deletion count cannot be inferred from the supplied 10,000/10,000 aggregate.

The worker writes the employee and successful row in the same transaction. A processing row with no employee ID is not evidence of a committed employee. Create and child persistence cover personal details, contact, addresses, family, bank details, previous employment, supervisors, education, employment, employment history, and additional info. Update/Upsert also writes import audit records for mutations.

## Employee-related tables found in the EF model snapshot

The current model snapshot identifies these direct or indirect employee-reference tables. The live precheck must confirm the physical schema before any statement is approved.

`AccountEmployeeCurrentLinks`, `AccountEmployeeLinkEvents`, `AttendanceAdjustments`, `AttendanceAdminCorrections`, `AttendanceDeviceAuditEvents`, `AttendanceDeviceEmployeeMappings`, `AttendanceDeviceIngestionEvents`, `AttendanceExceptionResolutions`, `AttendanceOnDutyRequests`, `AttendancePunches`, `AttendanceRegularizationRequests`, `BankAdvicePayments`, `CompOffEarnings`, `CompOffLedgerEntries`, `ConfirmationDecisions`, `ConfirmationProbationCycles`, `ConfirmationProbationExtensions`, `ConfirmationReminderDeliveries`, `ConfirmationReviewCases`, `ConfirmationReviewerReviews`, `EmployeeAdditionalInfo`, `EmployeeAddresses`, `EmployeeAttendanceDays`, `EmployeeAttendanceMonthlySummaries`, `EmployeeAuditLogs`, `EmployeeBankDetails`, `EmployeeContacts`, `EmployeeDocuments`, `EmployeeEducationRecords`, `EmployeeEmployments`, `EmployeeEmploymentHistory`, `EmployeeFamilyMembers`, `EmployeeImportRows`, `EmployeeLeaveBalances`, `EmployeeLoans`, `EmployeeMonthlyOvertimes`, `EmployeePreviousEmployments`, `EmployeeRosterChangeHistories`, `EmployeeRosterDays`, `EmployeeSalaryAssignments`, `EmployeeSalaryAssignmentHistories`, `EmployeeStatutoryProfiles`, `EmployeeStatutoryProfileHistories`, `EmployeeSupervisors`, `EmployeeTaxDeclarations`, `FinalSettlementCases`, `GratuityCalculations`, `LeaveAccrualOccurrences`, `LeaveBalanceImportRows`, `LeaveBalanceTransactions`, `LeaveEncashmentCalculations`, `LeaveEntitlementGrants`, `LeavePeriodCloseOccurrences`, `LeaveReminderDeliveries`, `LeaveRequests`, `LeaveRequestEvents`, `NoticeSettlementCalculations`, `OvertimeRequests`, `PayrollAdjustments`, `PayrollAnomalyFlags`, `PayrollAttendanceSnapshots`, `PayrollCalculationErrors`, `PayrollCalculationHistories`, `PayrollInputLines`, `PayrollJournalLines`, `PayrollOvertimeSnapshots`, `PayrollReconciliationFindings`, `PayrollRetroCases`, `PayrollRetroResults`, `PayrollResults`, `PayrollRunEmployees`, `PayrollStatutoryResults`, `PayrollStatutoryReturnEmployees`, `PayrollStatutoryReturnSources`, `Payslips`, `ReimbursementClaims`, `ReimbursementSettlements`, `EmployeeSeparations`, `SeparationAssetReturns`, `SeparationClearances`, `SeparationExitExecutions`, `SeparationExitInterviews`, `SeparationGeneratedDocuments`, `SeparationSettlementOrchestrations`, `SeparationBenefitHistories`, `ShiftApplicabilityRules`, `StatutoryFilingRunItems`, `VariablePayAwards`, `VariablePaySettlements`, `WelcomeInvitationAttempts`, `YearEndTaxAdjustments`, `YearEndTaxEmployees`, `YearEndTaxPreviousEmployerInputs`, `YearEndTaxStatements`.

Several relationships are not safe to classify as ordinary child cleanup: actor, reviewer, recipient, supervisor, referred-by, payroll snapshot, and other employee-to-employee references. The precheck lists every installed FK referencing `Employees` and identifies these protected relationships. They require manual review and can block deletion.

## Required verification and execution order

1. Verify an encrypted backup of the exact tenant shard and perform a tested restore into an isolated MySQL 8 environment. Record backup and restore hashes, timestamps, and `CHECK TABLE`/integrity results.
2. Without changing service state, use an elevated read-only PowerShell shell to confirm the MySQL Windows service and listener. If it is stopped or the endpoint is remote, obtain DBA approval to provide/start the correct endpoint; do not start it from this review.
3. Run the updated `scripts/employee-import-delete-precheck.sql` against `hrms_web1` read-only.
4. Confirm database, tenant, operation, mode, totals, terminal row statuses, and exact candidate employee IDs/codes.
5. Confirm all `PreparedTargetEmployeeId` rows survive as protected existing employees. Resolve all protected references before considering deletion.
6. Generate/approve direct-child statements from the live FK inventory. Do not rely on the model snapshot alone.
7. Run the approved deletion inside a transaction, capture counts, and use `ROLLBACK` if any count or FK check differs. Commit only after explicit approval.
8. Run `scripts/employee-import-delete-postcheck.sql` and retain its output with the backup evidence.
9. Treat import operation/row/recovery history as a separate optional retention cleanup. It is not included in employee deletion.

## Rollback and recovery limitations

Transaction rollback is available only before commit and only for changes made in that transaction. After commit, recovery requires restoring the encrypted backup into an isolated database and using an approved point-in-time/data-reconciliation procedure; do not restore over the live tenant without a separate change approval. Audit records are historical evidence and should not be removed merely to make counts look clean.

## Deliverables

- [employee-import-delete-precheck.sql](../scripts/employee-import-delete-precheck.sql) — read-only evidence queries.
- [employee-import-delete.sql](../scripts/employee-import-delete.sql) — fail-closed deletion template; it currently stops before employee deletion because live FK/data verification is unavailable.
- [employee-import-delete-postcheck.sql](../scripts/employee-import-delete-postcheck.sql) — read-only post-deletion validation.

No employee IDs, mode, provenance, dependent-row counts, or exact eligible count should be filled in from this review. The supplied operation/database aggregates are recorded above, but the task remains stopped pending unique employee-creation evidence.

## Current eligibility report

| Measure | Verified result | Deletion interpretation |
|---|---:|---|
| Database | `hrms_web1` | Supplied live result |
| Tenant ID | `16313e68-2e72-4a6a-b689-79b271cec295` | Supplied live result |
| Operation ID | `4872bc21-fdb4-483a-9db0-9f08151453da` | Supplied live result |
| Total rows | 10,000 | Verified aggregate |
| Succeeded | 10,000 | Verified aggregate |
| Failed / skipped | 0 / 0 | Verified aggregate |
| Distinct matching employee IDs | 10,000 | Candidate matches only; not proof of creation |
| FK column metadata entries | 152 | Not dependent-row count |
| Employees eligible for deletion | **Not yet determinable** | Requires mode/provenance, exact IDs/codes, and dependency evidence |

The current safe deletion count is therefore **unresolved**, with 10,000 only an upper bound. Existing employees updated by Upsert remain protected until `ImportMode` and `PreparedTargetEmployeeId` evidence are reviewed.

Before any approval, the operator must provide the output of the updated precheck’s physical-column gate, operation mode, exact target employee list, generated dependency-count SQL, and protected cross-employee reference counts. The 152 FK metadata entries must be expanded into actual row counts, including composite keys, self-references, multiple employee-role FKs, and each `ON DELETE` action.

If deletion is later approved, the transaction plan is: capture a verified target manifest; begin an explicit InnoDB transaction; reselect and lock only the same tenant/operation-derived targets; recheck protected references and counts; delete child rows in live FK dependency order; delete only the proven-created employee rows; validate zero remaining references; then commit only after count reconciliation. Any mismatch requires `ROLLBACK`. After commit, recovery requires restoring the encrypted backup into an isolated database; transaction rollback cannot undo a committed deletion.

## Exact blocker and operator commands

Run these commands from an elevated PowerShell session, without printing connection-string values:

```powershell
Get-Service | Where-Object { $_.Name -match 'mysql|maria' -or $_.DisplayName -match 'mysql|maria' } |
  Select-Object Name,DisplayName,Status,StartType
Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in 3306,3307,33060,33061 }
Test-NetConnection 127.0.0.1 -Port 3306 -InformationLevel Detailed
Get-Command mysql,mysqlsh -ErrorAction SilentlyContinue
```

If the service is stopped, the port is forwarded elsewhere, or WEB1 is remote, the DBA/operator must provide the approved read-only endpoint and confirm whether the physical schema has the two additive columns. No password reset, credential change, service start/stop, migration, or write operation is authorized by this review.

## Codex network-namespace finding and host-side verification

The Codex shell reports Windows 10.0.26300 on computer `AMIT`, user `amit`, working directory `D:\HRMS`, and the normal Windows PowerShell process path. It does not report WSL or a Linux container. However, the process environment contains `CODEX_SANDBOX_NETWORK_DISABLED=1`. From the Codex sandbox, no MySQL/MariaDB listener was visible and `127.0.0.1:3306` was unreachable. This means Codex loopback is not an approved path to the host-side MySQL service, even though an Administrator PowerShell session on the Windows host can see MySQL80.

The available Windows Computer Use capability cannot be used to automate Windows PowerShell, Command Prompt, Windows Terminal, or the Run dialog. Therefore no approved host-side execution mode is available in this session for running the database precheck. Do not bypass the sandbox or alter firewall/network settings.

Run the following commands yourself in the verified Administrator PowerShell host session. They are read-only and do not expose the password if `mysqlsh` prompts interactively:

```powershell
Get-Service MySQL80 | Select-Object Name,Status,StartType
Get-NetTCPConnection -State Listen | Where-Object LocalPort -eq 3306 |
  Select-Object LocalAddress,LocalPort,OwningProcess
Test-NetConnection 127.0.0.1 -Port 3306 -InformationLevel Detailed
& 'C:\Program Files\MySQL\MySQL Shell 8.0\bin\mysqlsh.exe' --sql --host 127.0.0.1 --port 3306 --user root --password
```

At the `mysqlsh` SQL prompt, run only these read-only statements. Replace no credentials in the file; enter the approved password only at the prompt.

```sql
SELECT VERSION() AS mysql_version, CURRENT_USER() AS authenticated_user,
       @@hostname AS server_hostname, @@port AS server_port;
SHOW DATABASES;
SELECT Id, TenantCode, Host, ShardKey, DatabaseProvider, Status
FROM hrms_catalog.Tenants
WHERE UPPER(TenantCode) = 'WEB1' OR LOWER(Host) = 'web1.localhost';
```

After the catalog result verifies the WEB1 route and database, run the following against the returned shard database. These statements deliberately inspect physical columns before selecting optional fields and avoid the earlier `Unknown column 'e.ImportMode'` failure.

```sql
USE hrms_web1;

SELECT TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION, IS_NULLABLE, DATA_TYPE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('EmployeeImportOperations','EmployeeImportRows')
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SELECT Id, TenantId, ImportBatchId, State, TotalRows, SucceededRows,
       FailedRows, SkippedRows, PreparedAtUtc, StartedAtUtc, CompletedAtUtc
FROM EmployeeImportOperations
WHERE TenantId = '<VERIFIED_WEB1_TENANT_ID>'
  AND TotalRows = 10000
ORDER BY PreparedAtUtc, Id;

SELECT MigrationId
FROM __EFMigrationsHistory
WHERE MigrationId IN (
  '20261118120000_AddEmployeeImportMode',
  '20261119120000_AddEmployeeImportPreparedTarget');
```

For each returned candidate operation, substitute its verified ID in the following read-only checks:

```sql
SELECT Status, COUNT(*) AS row_count
FROM EmployeeImportRows
WHERE TenantId = '<VERIFIED_WEB1_TENANT_ID>'
  AND OperationId = '<VERIFIED_OPERATION_ID>'
GROUP BY Status ORDER BY Status;

SELECT ExcelRowNumber, Status, EmployeeId, EmployeeCode, ErrorCode,
       SanitizedErrorMessage
FROM EmployeeImportRows
WHERE TenantId = '<VERIFIED_WEB1_TENANT_ID>'
  AND OperationId = '<VERIFIED_OPERATION_ID>'
ORDER BY ExcelRowNumber;

SELECT e.Id AS employee_id, e.EmployeeCode, e.TenantId,
       r.ExcelRowNumber, r.Status, e.CreatedDate, e.ModifiedDate
FROM EmployeeImportRows r
JOIN Employees e ON e.TenantId=r.TenantId AND e.Id=r.EmployeeId
WHERE r.TenantId = '<VERIFIED_WEB1_TENANT_ID>'
  AND r.OperationId = '<VERIFIED_OPERATION_ID>'
  AND r.Status = 2 AND r.EmployeeId IS NOT NULL
ORDER BY r.ExcelRowNumber;

SELECT kcu.CONSTRAINT_NAME, kcu.TABLE_NAME AS child_table,
       GROUP_CONCAT(kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS child_columns,
       GROUP_CONCAT(kcu.REFERENCED_COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS parent_columns,
       rc.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME=kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA=DATABASE()
  AND kcu.REFERENCED_TABLE_NAME='Employees'
GROUP BY kcu.CONSTRAINT_NAME,kcu.TABLE_NAME,rc.DELETE_RULE
ORDER BY kcu.TABLE_NAME,kcu.CONSTRAINT_NAME;
```

If `PreparedTargetEmployeeId` exists, run the existing precheck file after replacing only its NULL tenant/operation variables with the verified values. If it does not exist, treat the operation as legacy/CreateOnly only after the migration history and application provenance prove that fact; otherwise stop. Do not run the deletion file. Return the read-only output to Codex for reconciliation and final script review.

## Host-side read-only verification script

Repository inspection confirms the implementation default is `CreateOnly`. The `ImportMode` migration adds a non-null integer column with default `0`; the enum maps `CreateOnly=0`, `UpdateOnly=1`, and `Upsert=2`. The later migration adds nullable `PreparedTargetEmployeeId` to `EmployeeImportRows`. During Upsert preparation/execution, a non-null prepared target identifies an existing employee update; an Upsert row with a null prepared target follows the create path. A database predating either migration does not store that evidence: the mode must not be guessed from employee codes or row counts. The legacy application contract can support a CreateOnly inference only when migration history and deployment provenance prove the operation predates mode support.

Run the new verifier from the Windows host PowerShell session, not from Codex:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File D:\HRMS\scripts\Invoke-EmployeeDeletionReadOnlyPrecheck.ps1
```

Before running it, set the already-approved catalog MySQL connection string in the existing host environment variable without placing it in a command line or file. The default variable name is `ConnectionStrings__MySql`; use `-ConnectionStringEnvironmentVariable` only if the approved deployment uses a different existing variable. The script prompts once for the password, passes it only to `mysqlsh`, and never writes the connection string or password to output.

The script first verifies the server and WEB1 catalog route, then inspects the live columns and migration history before selecting optional fields. It exports a timestamped result directory below `D:\HRMS\artifacts\employee-deletion-precheck`, including the exact candidate employee IDs/codes, provenance classifications, import status rows, CreatedDate window evidence, the live composite foreign-key inventory, per-constraint dependent-row counts, and cross-employee protected-reference results. Its read-only guard rejects write/destructive SQL before invoking `mysqlsh`; it does not read or execute the deletion scripts, run migrations, disable foreign keys, or change service/configuration state. `@approved` remains `0` and deletion remains disabled.

The verifier uses the installed MySQL Server `mysql.exe` client in batch SQL mode instead of MySQL Shell JSON mode. MySQL Shell was authenticating successfully but wrote its password prompt to stdout before the JSON payload, making stdout unsuitable as a machine-readable stream. `mysql.exe` receives the approved password only through the child-process `MYSQL_PWD` environment variable, never as an argument or exported result, while stderr is captured separately. The verifier intentionally produces zero deletion candidates when `ImportMode` or `PreparedTargetEmployeeId` is absent. That is a fail-closed result, not proof that the import created no employees. The final deletion count remains unresolved until the host output shows an operation mode and provenance-safe candidate set, and all protected/dependent counts are reviewed.

## Latest host artifact reconciliation

Reviewed the timestamped directories under `D:\HRMS\artifacts\employee-deletion-precheck` on the repository host. The newest available directory is `20261121-172603`, and it contains only `01-server`, `02-web1-tenant`, and `03-schema-columns` result files plus the migration-history stderr file. It does not contain the expected `mysql.exe` batch outputs (`*.tsv`), operation report, row-status report, provenance report, candidate report, FK inventory, dependency counts, protected-reference report, manifest, or README.

The available evidence verifies MySQL `8.0.46`, authenticated user `root@localhost`, server `Amit`, port `3306`, database `hrms_web1`, and the WEB1 catalog route: tenant `16313e68-2e72-4a6a-b689-79b271cec295`, code `WEB1`, host `web1.localhost`, shard key `web1`, provider `MySql`, status `1`. The schema report contains `EmployeeImportOperations`, `EmployeeImportRows`, and `Employees`, but does not contain `ImportMode` or `PreparedTargetEmployeeId`. The migration-history result is absent, so the applied migration state is not verified by the available artifact set.

The previously supplied live aggregates remain recorded: operation `4872bc21-fdb4-483a-9db0-9f08151453da`, 10,000 total rows, 10,000 succeeded rows, 0 failed, 0 skipped, and 10,000 distinct matching employee IDs. Those aggregates do not establish CreateOnly versus Upsert, newly created versus pre-existing employees, or actual dependent-row counts.

Current verified eligibility is therefore:

- Newly created employees: unresolved.
- Existing employees updated through Upsert: unresolved.
- Employees eligible for deletion: unresolved; no safe deletion set is established.
- Employees requiring protection: unresolved from the missing FK/dependency reports.
- Actual dependent records by table: unavailable.
- Outstanding blocker: rerun the updated `mysql.exe` verifier and provide the new timestamped directory containing the `.tsv` reports and manifest. Do not activate the deletion script.

The verifier now emits timestamped progress messages for every query, writes `manifest.json` in a `finally` block, records every required stage and query status, and exits with code `1` when a required stage or non-optional query fails. A run with missing `ImportMode` or `PreparedTargetEmployeeId` may complete as `COMPLETED_UNRESOLVED_PROVENANCE`, but its manifest marks deletion eligibility `UNVERIFIED` and contains no deletion candidate set. A partial run cannot be reported as successful.

Required completion artifacts are `02-web1-tenant.tsv`, `05-operation.tsv`, `06-row-status-counts.tsv`, `08-import-mode.tsv`, `09-employee-provenance.tsv`, `11-eligible-candidates.tsv`, `11-employee-fk-inventory.tsv`, `dependency-counts.csv`, `cross-employee-protected-references.csv`, and `manifest.json`. `README.txt` identifies the result directory and final status. The script remains read-only, does not execute any deletion SQL, and keeps `approved=0`.
