# ANEVRA01 Welcome Invitation Migration Readiness

Date: 2026-11-23

Target database: `hrms_anevra01`  
Plan: `welcome-invitation-anevra01`

## Current result

Latest engineering update: expanded hashed metadata and bounded snapshot data fingerprint acquisition plus an executable disposable transport harness are implemented. Harness scenarios are compiled but unexecuted; programmable-object fencing, complete metadata validation/fixtures, TLS-negative/interruption/timeout integration cases, full export/restore and independent approval remain PENDING. No production readiness or real transport integration PASS is claimed.

Connector progress: disposable-only MySql.Data transport implements verified TLS configuration, source identity/grant checks and a single-connection read-only snapshot with backup-lock acquisition and cleanup. Partial settings/table acquisition intentionally rejects completion. Full inventory, tenant/authorization validation integration, executable disposable transport tests and real TLS/DDL/consistency verification remain pending. Production remains BLOCKED and backup-anevra01 remains disabled.

Snapshot coordinator orchestration and synthetic lifecycle failure fixtures are implemented. Concrete TLS MySQL transport, trusted definitions/settings acquisition, server-enforced DDL fence, and same-transaction data export remain missing. Production remains BLOCKED; no real snapshot consistency guarantee is asserted.

Inventory progress: typed inventory and exact comparison checks are implemented for all requested object categories, table data fingerprints and database settings. Trusted inventory acquisition, consistent snapshot coordination, full exporter and programmable-object restore remain unimplemented. Production backup remains BLOCKED; inventory comparison tests do not establish complete export coverage.

Hardening update: dedicated `backup-anevra01` command fails closed pending trusted runtime evidence, production authorization and complete object export/restore implementation. `AnevraBackupBoundary.cs` checks identity/TLS/authorization/grants and all required object coverage categories; regression fixtures cover missing evidence and omitted objects. Certificate-store custody is proposed; independent review remains PENDING. Production backup stays BLOCKED.

Production reviewer handoff: `docs/hrms-backup-publisher-production-handoff.md`. Independent assessment of every production control remains PENDING. Source review confirms the current archive scope excludes ANEVRA01 and generic encryption dispatch does not enforce the source identity adapter; a reviewed production command boundary and complete backup object policy are required before execution.

**BLOCKED.** No migration or database write was executed.

## Synthetic disposable integration status

**COMPLETE — 2026-11-24.** The real synthetic disposable MySQL backup/restore integration passed and was not repeated. Retained sanitized audit evidence records authorization `143b99ab-b4f2-414d-8d77-d7a1546fcd9e`, instance `hrms-synthetic-20261124130000`, database `hrms_restore_synthetic_20261124130000`, executable SHA-256 evidence, synthetic artifact SHA-256 evidence, and marker-verified cleanup `PASS`.

This closes the synthetic integration-testing requirement only. It is not evidence for ANEVRA01 access, production backup, production restore, migration authorization, retention approval, or key custody.

## Verified repository evidence

- MigrationHost builds successfully.
- ANEVRA01 migration-plan tests pass: 14/14 after the selective-execution hardening.
- `git diff --check` passes.
- The plan permits exactly these migrations, in order:
  - `20261013132338_AddWelcomeInvitationCenter`
  - `20261013133934_AddWelcomeInvitationOutboxProcessing`
- Later Employee Import migrations may remain pending and are excluded from the execution target.
- The guard requires the approved baseline migration to be the final applied migration, validates the complete known applied prefix, and requires the two Welcome Invitation IDs to be the next pending pair.
- The ANEVRA01 executor calls EF Core `IMigrator.MigrateAsync` with only `20261013133934_AddWelcomeInvitationOutboxProcessing`; it does not call unrestricted `Database.MigrateAsync` for this plan.
- Prerequisite `Tenants`, `Employees`, and `Users` tables are checked before execution; both Welcome Invitation tables must be absent.
- MySQL table metadata is matched case-insensitively and the query uses `LOWER(TABLE_NAME)`, which is compatible with Windows `lower_case_table_names` behavior while still accepting only the exact canonical table names.
- Endpoint host/port/server UUID and post-lock identity revalidation are required.
- Catalog route uniqueness, active status, provider, tenant identity, and target-table absence are required.

## Runtime verification

Status: **PASS — read-only evidence recorded**.

- The owner/operator verified the `MySQL80` service and TCP endpoint `127.0.0.1:3306`.
- ANEVRA01 tenant identity and MySQL route passed: tenant ID `f92b6b9a-512a-42b2-b653-907cc2c1f70e`, code `ANEVRA01`, host `anevra01.localhost`, shard `anevra01`, provider `MySql`, and physical database `hrms_anevra01`.
- The verified MySQL server UUID is `427ae1f9-8277-11f1-8100-e0d55d3beb5a`.
- The verified migration history contains 89 applied EF migrations. The two Welcome Invitation migrations are not applied.
- Root metadata verification confirmed `WelcomeInvitationBatches` and `WelcomeInvitationAttempts` are absent. No write, migration, worker start, or employee-data query was performed for this readiness update.
- The previously recorded catalog uniqueness evidence remains `TotalMatches=1`, `IdMatches=1`, `CodeMatches=1`, and `HostMatches=1`.
- The existing history artifact remains a known prefix: `KNOWN_PREFIX=True`, `APPLIED_COUNT=89`, `ASSEMBLY_COUNT=97`.

### Plan-level safety finding - resolved in source

The previous issue was that the guard compared the entire pending list with only the two Welcome Invitation IDs and the executor used unrestricted `Database.MigrateAsync`. This is corrected in `Backend/HRMS.MigrationHost/EmployeeImportMigrationSafety.cs` and `Backend/HRMS.MigrationHost/Program.cs`; the focused regression suite now passes 14/14. Later Employee Import migrations remain pending in the synthetic test and are not passed to the executor. The lowercase metadata behavior is covered by the ANEVRA01 schema-table regression test.

### Endpoint and effective configuration

- The operator-supplied UUID is not hardcoded in the ANEVRA01 plan. The host requires `--expected-server-uuid` and compares both catalog and tenant runtime UUIDs to that value before and after the migration lock.
- The checked `appsettings.json` contains no ANEVRA01 `AllowedTenants` entry and no ANEVRA01 plan-specific approval entry. It contains only WEB1 allowlist entries. Protected User Secrets provide the catalog and shard connection templates, resolving to `127.0.0.1:3306`, `hrms_catalog`, and `hrms_{shardKey}`; secret values were not printed. No effective ANEVRA01 allowlist or approval was found in the checked User Secrets key names.
- Therefore the supplied UUID matches the host's runtime comparison format, but the endpoint identity is not yet an approved configured target. The ANEVRA01 plan will fail closed until an authorized configuration change registers the exact tenant and plan-specific approval.
- The ANEVRA01 runtime route query selects by tenant ID, tenant code, or host and rejects a second matching row. The operator-supplied counts prove unique routing by total match, tenant ID, tenant code, and host; route uniqueness is **PASS**.

## Backup and restore

Status: **BLOCKED — production evidence outstanding**.

- The required approved publisher `C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe` is absent.
- `tools/BackupEncryptionPrototype` is not production-approved.
- The existing legacy backup script is not an approved encrypted-backup replacement.
- The only ANEVRA01 backup found is `.db-backups/hrms_anevra01-20260916`; it predates this migration review and is not evidence of a fresh approved encrypted backup or isolated restore.

The completed synthetic disposable integration does not change these production findings. No ANEVRA01 backup or restore operation was executed, and no production encryption, retention, or isolated-restore evidence was claimed.

## Required read-only verification

After an authorized operator makes the approved MySQL endpoint available, run the catalog and tenant identity queries using protected login paths, without printing credentials:

```powershell
$mysql = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
& $mysql --no-defaults --login-path=anevra_catalog_readonly --host=127.0.0.1 --port=3306 --protocol=TCP --database=hrms_catalog --batch --raw --skip-column-names --execute="SELECT DATABASE(), @@hostname, @@port, @@server_uuid, VERSION(); SELECT Id,TenantCode,Host,ShardKey,Status,DatabaseProvider FROM Tenants WHERE Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e' OR TenantCode='ANEVRA01' OR Host='anevra01.localhost';"
& $mysql --no-defaults --login-path=anevra_tenant_readonly --host=127.0.0.1 --port=3306 --protocol=TCP --database=hrms_anevra01 --batch --raw --skip-column-names --execute="SELECT DATABASE(), @@hostname, @@port, @@server_uuid, VERSION(); SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME IN ('Tenants','Employees','Users','WelcomeInvitationBatches','WelcomeInvitationAttempts'); SELECT MigrationId,ProductVersion FROM __EFMigrationsHistory ORDER BY MigrationId;"
```

The operator must confirm that the pending set is exactly the two approved migrations and that both Welcome Invitation tables are absent.

The read-only commands above are **not reported as passed** until they return results from the intended local MySQL instance. The protected connection configuration must be used without printing its values.

## Approval gates

Before any migration command is considered, provide:

1. Verified catalog and tenant runtime identity, including matching approved server UUID.
2. Exact active ANEVRA01 catalog route and physical database identity.
3. Fresh encrypted backup created by an approved publisher.
4. Successful isolated restore and schema/history verification.
5. Retention and recovery approval.
6. Controlled `MigrationHost:AllowedTenants` registration and plan-specific approval reference.
7. Approved maintenance window and operator/rollback owner.

## Deployment-readiness procedure

### Required ANEVRA01 configuration

After separate authorization, configure the effective MigrationHost settings without committing secrets:

```text
MigrationHost:AllowedTenants =
  ANEVRA01:f92b6b9a-512a-42b2-b653-907cc2c1f70e:anevra01:hrms_anevra01
MigrationHost:AllowedApprovals:AnevraWelcomeInvitation =
  <approved-plan-specific-approval-id>
```

The guarded invocation must also supply the operator-verified runtime values through protected operator parameters:

```text
--expected-endpoint-host Amit
--expected-endpoint-port 3306
--expected-server-uuid 427ae1f9-8277-11f1-8100-e0d55d3beb5a
```

No allowlist or approval was registered by this review.

After all evidence and approvals exist, the operator command shape is below. It is **NOT APPROVED** and must not be executed from this review:

```powershell
dotnet run --project Backend/HRMS.MigrationHost -- migrate --tenant-only --tenant-plan welcome-invitation-anevra01 --catalog hrms_catalog --tenant-id f92b6b9a-512a-42b2-b653-907cc2c1f70e --tenant-code ANEVRA01 --shard anevra01 --provider MySql --database hrms_anevra01 --approved-migrations 20261013132338_AddWelcomeInvitationCenter,20261013133934_AddWelcomeInvitationOutboxProcessing --expected-endpoint-host Amit --expected-endpoint-port 3306 --expected-server-uuid 427ae1f9-8277-11f1-8100-e0d55d3beb5a --approval <approved-plan-specific-approval-id> --backup-reference <verified-encrypted-backup-reference> --restore-test-reference <verified-isolated-restore-reference> --confirm --backup-verified --backup-encrypted --retention-approved --restore-ready --isolated-restore-tested --maintenance-window
```

### Backup and isolated restore procedure

Status: **BLOCKED — operator preparation only**.

1. Obtain an approved production publisher at `C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe`, with independent security and key-custody approval. The path is currently absent.
2. Use the installed MySQL 8 client as the consistent dump producer for `hrms_anevra01`, authenticating through the approved protected login mechanism. Never put credentials in arguments, files, logs, or evidence.
3. Stream the producer output directly into the approved authenticated-encryption publisher. Do not retain a plaintext dump. Record the immutable backup ID, source database, source UUID, UTC timestamps, ciphertext SHA-256, encryption/key-wrapping method, and retention reference.
4. Authenticate and integrity-check the complete encrypted artifact before restore. Restore only into a separately provisioned disposable MySQL 8 instance with a new datadir, non-production port, distinct server UUID, restricted owner, and no relationship to `MySQL80` or `hrms_anevra01`.
5. Verify the isolated restore's database identity, schema, migration history, ANEVRA01 tenant row, target-table absence, and exact backup hash. Record restore start/end, instance identity, operator, cleanup result, and recovery reference.
6. Retain the encrypted artifact and evidence under the approved restricted root until the approved retention expiry. A successful decryption or restore assertion without independently generated evidence is not sufficient.

`tools/BackupEncryptionPrototype` and `tools/HRMSBackupPublisher` are repository candidates only; neither is the installed approved production publisher. No backup or restore was executed.

### Exact owner-controlled production procedure

This procedure is prepared but **not authorized or executable** until the approved publisher path, CLI contract, release hash, key reference, and approvals below exist.

1. Confirm a fresh written production-backup authorization naming `hrms_anevra01`, endpoint `127.0.0.1:3306`, the verified server UUID, the approved read-only account, the backup root, retention expiry, key reference, operator, and rollback/recovery owner.
2. Verify the approved `mysqldump.exe` hash and use the protected read-only login path with `--ssl-mode=VERIFY_IDENTITY`; use a consistent InnoDB snapshot and the approved routines/triggers/events policy. Do not place a password in arguments, environment variables, plaintext files, logs, or the artifact.
3. Stream `mysqldump` stdout directly into the approved encrypted publisher. Never create a plaintext dump. The publisher must use a unique per-artifact data key, approved KMS/HSM or governed certificate wrapping, authenticated scope/sequence/end records, atomic restricted output, and an auditable ciphertext SHA-256.
4. Record only non-secret evidence: immutable backup ID, source database, server UUID, tool/release hashes, key reference, ciphertext hash, UTC timestamps, retention reference, operator, and approval IDs.
5. Authenticate the complete encrypted artifact before restore. Provision a separate disposable MySQL instance with a new datadir, non-production port, distinct server UUID, restricted ACL owner, disabled workers/scheduler, and no `MySQL80` service control.
6. Restore only after authentication. Verify isolated database identity, UUID, schema/table metadata, 89-migration history and pending sequence, ANEVRA01 tenant identity, absence of the two Welcome Invitation tables before migration, artifact hash, and no writes outside the disposable target.
7. Stop the disposable process through the owned shutdown path, wait for exit, verify the port is free, and remove only the marker-owned datadir. Retain protected audit and recovery evidence through the approved retention period.

The exact executable command cannot be issued yet because `C:\Program Files\Anevra\BackupTools\hrms-backup-encrypt.exe` and its approved invocation contract are not present. Do not substitute `tools/BackupEncryptionPrototype`, the candidate publisher, or the legacy backup script.

### Backup architecture recommendation

### Publisher engineering evidence (2026-11-24)

The candidate publisher now has native .NET 8 evidence: SDK `8.0.428`, reference pack `8.0.34`, restore PASS, Release build PASS with zero warnings/errors, and synthetic self-test PASS. The implementation uses a single read-only artifact handle for authentication and decryption, reports producer and publisher exit codes independently, and asserts failed-publication cleanup. `MySqlSourceDumpAdapter` validates an independently supplied read-only/TLS source identity, launches only the exact approved `mysqldump.exe` path without shell execution, clears MySQL credential/endpoint environment overrides, and streams producer stdout directly into authenticated encryption. `MySqlSourceIdentityProbe` adds bounded fail-closed verification of database, server hostname, port, UUID, current account, `@@read_only` state, explicit database-scoped grants, active roles, grant-option authority, and dynamic/global privilege rejection; server `@@read_only` is not treated as an account-privilege substitute. The isolated restore adapter authenticates the complete artifact and performs a non-persisting SQL safety pass before starting `mysql.exe`, rejecting cross-schema or administrative SQL, executable comments, delimiter changes, and programmable SQL. The disposable provisioner uses synthetic-only ephemeral CA/server certificate generation, secure transport, ACL-protected temporary MySQL option files, and separate database-scoped source/restore grants without `ALL PRIVILEGES` or `GRANT OPTION`. The owner-authorized real synthetic integration completed PASS with marker-verified cleanup PASS; its retained audit records executable and artifact hashes. The existing `MySQL80` service was not started, stopped, or reconfigured. Production source identity, approved TLS trust, key custody, encrypted-backup acceptance, and ANEVRA01 isolated-restore evidence remain required.

The independent-review package is at `docs/hrms-backup-publisher-independent-review-package.md`. It records the threat model, mitigations, residual risks, reviewer signoff checklist, exact dry-run and proposed execution command shapes, acceptance criteria, and stop/cleanup responsibilities. It is not an approval record and does not authorize disposable startup.

### Solo-developer development authorization

The environment owner may, after completing a protected local authorization record, authorize only one synthetic disposable MySQL test on the development machine. That owner authorization is not independent security approval and cannot authorize ANEVRA01, `hrms_catalog`, production/staging backups or restores, migrations, grants, production keys, or real employee/customer data. The record identifies the owner SID, machine, exact test root/datadir/port/instance/database, expiry, cleanup owner, and synthetic-only purpose, with no secrets. The implemented execution branch verifies the record's ACL, exact scope, expiry, SID/machine/cleanup-owner binding, and one-time identifier immediately before startup; it additionally requires explicit `--start-disposable true` and `--synthetic-fixture true`.

These are engineering results only. No ANEVRA01 backup or restore was executed. Independent cryptographic review, KMS/HSM or governed certificate key-custody approval, code signing/hash pinning, production source-adapter review, disposable MySQL restore acceptance, retention approval, and operational authorization remain outstanding.

No established approved encrypted-backup solution is currently available on this machine. The recommended production design is:

1. Use a reviewed MySQL 8.0 source adapter to invoke `mysqldump` with a consistent InnoDB snapshot, bounded streaming, required routines/triggers/events policy, exact source identity binding, and a protected login path. The dump must stream directly to the publisher and must never be written as plaintext.
2. Use the reviewed `HRMSBackupPublisher` format only after native .NET 8 build/test, independent cryptography review, code signing, and deployment approval. Use AES-256-GCM per ordered chunk, authenticated scope/metadata/sequence/length/end records, and a unique data key per artifact.
3. Wrap the data key with an approved KMS/HSM or governed certificate private key. Key generation, access, rotation, recovery, destruction, and one-key-per-artifact audit belong to the key custodian, not the operator or source repository.
4. Publish atomically into a restricted local backup root. Record artifact ID, source UUID/database, ciphertext SHA-256, tool/release hashes, UTC timestamps, key reference, retention expiry, operator, and approval references without recording secrets.
5. Authenticate the complete artifact before restore. Restore only into a newly provisioned disposable MySQL 8 instance with a separate datadir and port, distinct server UUID, disabled scheduler/workers, restricted owner, and no `MySQL80` service control. Verify schema, migration history, tenant identity, table inventory, and integrity before cleanup.

Reusable but non-approving components are `tools/HRMSBackupPublisher` (candidate streaming publisher/restore boundary), `tools/BackupEncryptionPrototype` (synthetic-only prototype), `Backend/HRMS.MigrationHost/LocalDevelopmentRecoveryPolicy.cs` (evidence validation contract), and the installed MySQL 8 client tools. The prototype, old `.db-backups` material, and MySQL client alone do not satisfy production encryption or key-custody requirements.

### Minimum implementation and approval work

- [x] Synthetic disposable MySQL backup/restore integration completed with retained PASS audit and marker-verified cleanup.
- [ ] Security and cryptography review signs the publisher format, nonce/AAD/end-record validation, streaming limits, failure cleanup, and decryption-before-restore behavior.
- [ ] Key custodian approves KMS/HSM or certificate custody, thumbprint/key reference, recovery, rotation, revocation, destruction, and audit access.
- [ ] Native .NET 8 release build/test, reproducible package hash, code signing, and installation at the approved publisher path are complete.
- [ ] MySQL source adapter and disposable restore provisioner receive independent production-readiness and failure-recovery review using the completed synthetic evidence and approved isolated data.
- [ ] Fresh ANEVRA01 encrypted backup and isolated restore are executed by authorized operators and independently verified.
- [ ] Retention/recovery owner, migration approver, maintenance-window owner, rollback owner, and postcheck owner sign the evidence package.

### Pre-migration checklist

- [x] Operator evidence: catalog route uniqueness counts are `TotalMatches=1`, `IdMatches=1`, `CodeMatches=1`, `HostMatches=1`; row is active and MySQL.
- [x] Catalog and tenant runtime identity match `hrms_catalog`/`hrms_anevra01`, host `Amit`, port `3306`, and UUID `427ae1f9-8277-11f1-8100-e0d55d3beb5a`.
- [x] 89 applied migrations are an exact known prefix; both Welcome Invitation migrations remain unapplied.
- [ ] `Tenants`, `Employees`, and `Users` exist; both Welcome Invitation tables are absent.
- [ ] Fresh encrypted backup hash, key-custody record, retention reference, and successful isolated restore evidence are attached.
- [ ] ANEVRA01 allowlist, plan-specific approval, release hashes, maintenance window, rollback owner, and postcheck owner are recorded.
- [ ] Application workers and concurrent schema writers are paused or drained under the approved window.

### Post-migration checklist

- [ ] Both Welcome Invitation migration IDs appear in `__EFMigrationsHistory` in order.
- [ ] The six later Employee Import migrations remain pending.
- [ ] `WelcomeInvitationBatches` and `WelcomeInvitationAttempts` exist with expected columns, indexes, and foreign keys.
- [ ] Catalog schema/history is unchanged and the ANEVRA01 route remains unique and active.
- [ ] Read-only application smoke checks pass without sending invitation email.
- [ ] Backup, restore, migration output, hashes, and operator signoffs are archived under the approval reference.

## Current decision

**BLOCKED - not ready for approval.**

Remaining production requirements are:

1. Approved production publisher deployment, independent cryptography review, key-custody approval, code signing/hash pinning, and source-adapter approval.
2. Fresh production-backup authorization, approved read-only credential evidence, exact publisher CLI contract, key reference, and retention/recovery approval.
3. A fresh encrypted ANEVRA01 backup with immutable hash and protected audit evidence.
4. Successful isolated restore verification covering identity, schema, migration history, tenant row, target-table absence, artifact hash, and marker-verified cleanup.
5. Effective `AllowedTenants` and plan-specific approval configuration, plus maintenance-window, rollback, migration-approver, and postcheck-owner signoffs.

Migration history and catalog route uniqueness are no longer blockers: the supplied CSV is a complete known prefix with the exact approved next-two sequence and six later migrations still excluded from targeted execution, and operator evidence proves unique catalog routing.

No credentials, approval references, backup claims, or migration-history changes are included in this report.

## Synthetic owner authorization implementation status

The backup publisher now validates a protected, out-of-repository owner authorization record for a single synthetic disposable test. It binds the record to the current Windows SID and machine, exact test root/datadir/port/instance/database, synthetic-only scope, expiry, cleanup owner, and one-time authorization ID; it rejects replay, malformed scope, unsafe/reparse paths, and insufficient ACLs, and writes sanitized audit evidence. This does not authorize ANEVRA01 backup, restore, or migration activity.

Validation status is **COMPLETE**: the operator-verified full self-test passed from Windows PowerShell with exit code `0`, and the authorized synthetic disposable MySQL backup/restore integration passed with retained audit evidence and marker-verified cleanup. No ANEVRA01, catalog, employee data, production key, or migration was accessed. Independent security review, key custody, approved encrypted backup, isolated restore evidence, retention, and migration approvals remain required.

The synthetic fixture attempts to remove inheritance only on its newly created test root and authorization files using `icacls.exe`, then requires the same strict ACL validator. It does not touch existing operator directories, MySQL80 resources, or production paths. The current environment still leaves inherited entries, so owner authorization remains unvalidated here.

The ACL helper was hardened after the operator observed hung `icacls.exe` children: stdout and stderr are drained concurrently, a 15-second timeout is enforced, post-kill stream cleanup is bounded to two seconds, and timeout cleanup terminates only the owned child tree. Inheritance removal and grant application now report separate sanitized stages. The bounded timeout regression passed. The operator has now verified the complete ACL fixture in Windows PowerShell; the previous timeout blocker is resolved.

The file authorization fixture no longer calls `icacls.exe` for file grants. After confirming the file stream is closed, it uses native .NET `FileSecurity` and the unchanged strict validator. The current fallback root still fails closed on inherited ACLs, but the previous file-grant subprocess timeout is eliminated.

Operator ACL evidence for `D:\HRMS-Synthetic-Test` is PASS: protected ACL, non-reparse path, owner `BUILTIN\Administrators`, and exactly the current user, SYSTEM, and Administrators with Full Control. That owner is acceptable for this fixture. The owner-authorization ACL fixture completed successfully in the operator's Windows PowerShell context. This does not authorize production access.

### Completed owner-authorized synthetic integration

The completed run used one loopback disposable instance, one synthetic database, one reserved non-production port, a new datadir under the protected test root, ephemeral TLS/option-file material, and marker-owned cleanup. The authorization file stayed outside source control and was bound to the current SID and machine. Do not repeat this completed synthetic test.

The actual record schema is `OwnerAuthorizationRecord`: approved flag, GUID authorization ID, owner SID, machine name, purpose `synthetic-disposable-mysql-test`, scope `synthetic-only`, exact test root/datadir/port/instance/database, UTC expiry, and cleanup owner. It has no secret fields. The record is protected by strict ACLs and a one-time consumed marker.

The execution gate remains fail-closed for anything outside the narrow synthetic path: `ValidateExecutionGate` checks `--dry-run false`, `--synthetic-only true`, the exact execution token, the dry-run plan, and the protected owner record with `consume: false`; the execution branch then requires explicit startup and synthetic-fixture switches, revalidates the plan, consumes the record immediately before `ProvisionAsync`, and runs provision/restore/verification/cleanup under failure handling. It does not accept external artifacts or production keys and cannot enable production identifiers, source access, migrations, `MySQL80` service control, or live paths. This branch is complete for synthetic integration and must not be repeated.

Implementation status: the owner-authorized synthetic execution path is compiled and covered by synthetic validation, including expired/replayed/SID/machine/database/port/datadir/cleanup-owner mismatch rejection and marker-verified cleanup behavior. The one authorized synthetic MySQL process completed and was cleaned up; no ANEVRA01, catalog, employee data, production key, or migration was accessed.

Focused security review findings: authorization is checked without consumption during the gate, then revalidated and consumed atomically exactly once after synthetic artifact creation and immediately before provisioning. The path accepts no external artifact or production key; it creates an in-process synthetic artifact with an ephemeral certificate. Existing provisioner controls enforce fixed MySQL executable paths, loopback binding, new datadir, protected marker/login files, TLS `VERIFY_IDENTITY`, separate database-scoped grants, distinct server UUID, disabled scheduler/workers, process identity checks, and marker-verified cleanup. Execution audit now records executable and artifact SHA-256 evidence. Residual risk: executable hashes are evidence rather than immutable process pinning, so a file replacement race between hashing and process creation remains an operational approval blocker.

Synthetic owner acceptance is complete for the recorded run. Production approval remains pending; Codex review is not independent security signoff.

Exact next operator action: obtain the remaining production approvals and execute the authorized read-only ANEVRA01 identity/backup-preparation procedure; do not repeat synthetic integration and do not run migrations until the encrypted backup, isolated restore, retention, route/identity, and migration approvals are complete.
