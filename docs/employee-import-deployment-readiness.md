# Employee bulk import deployment checklist

Record the release revision, tenant and shard list, provider versions, backup and restore evidence, test run links, owners, and approval in the release record. Complete this checklist separately for each deployment cohort.

## Release gate

- [ ] Review the regression and provider runtime evidence in the [gap analysis](employee-master-data-import-gap-analysis.md). Resolve genuine regressions and obtain a documented decision for unrelated provider gates that did not run.
- [ ] Review Create Only, Update Only, and Upsert results for all providers in the cohort. Require runtime workbook acceptance and checks of committed records, audit history, interruption, restart, and replay. Repeat the release smoke test with the cohort's provider and application timeout settings.
- [ ] List existing queued, claimed, and processing import operations and their workbook versions. Confirm who will resolve abandoned leases and draft the cutover and rollback timing.
- [ ] Record the application, worker, template, and frontend versions as one release. Record the tenant migration history and any known provider schema differences.

## Backup and migration

- [ ] Take verified backups of the catalog and affected shards using approved procedures. Record timestamps, retention, and recovery point objectives. Preserve encrypted workbook objects, key identifiers, and the authorized key recovery procedure.
- [ ] Restore representative backups to disposable databases. Verify schema history, tenant routing, employee counts, and that a retained synthetic workbook can be read using the intended key. Record recovery duration and evidence.
- [ ] Compare tenant history against the checked-in migrations. Verify the five import migrations below in order on each applicable shard.
- [ ] Review generated SQL for the applicable provider and rehearse it against a restored older tenant. Existing operations should read as Create Only after the mode migration and existing row targets should remain null. Verify lease and row indexes, tenant-qualified operation references, and worksheet uniqueness after migration.
- [ ] Run approved migrations on the selected shards during the change window. Record applied versions and health checks. Phase 7 uses the existing schema. The import migration sequence targets tenant shards.

| Order | MySQL migration | SQL Server migration |
|---|---|---|
| 1 | `20261028043743_AddEmployeeImportPersistence` | `20261028043714_AddEmployeeImportPersistence` |
| 2 | `20261028052420_AddEmployeeImportClaimLease` | `20261028052350_AddEmployeeImportClaimLease` |
| 3 | `20261104173339_AddEmployeeImportRecoveryAudit` | `20261104173442_AddEmployeeImportRecoveryAudit` |
| 4 | `20261118120000_AddEmployeeImportMode` | `20261118120000_AddEmployeeImportMode` |
| 5 | `20261119120000_AddEmployeeImportPreparedTarget` | `20261119120000_AddEmployeeImportPreparedTarget` |

## Cutover and smoke tests

- [ ] Pause new import submissions and drain old work before replacing the API and worker. Finish or explicitly resolve work that requires the old workbook contract. Keep its encrypted artifact and lease history available until resolution.
- [ ] Deploy the API, worker, and web bundle as a coordinated release. Keep worker targeting and storage settings scoped to the approved tenant and operation. Confirm catalog/shard resolution and new migration visibility from the release candidate.
- [ ] Confirm permissions for each mode. Employment detail changes, job status changes for existing employees, and dated position changes require Employment History Change. Check that a lower-privilege account receives the appropriate denial.
- [ ] In an approved test tenant, download the template and verify master lists, text identifiers, date columns, validation coordinates, preview counts, and the three routes. Include an unchanged row, a nullable clear, a child record, and an intentional runtime row failure to verify failed-row CSV export.
- [ ] Confirm row progress, terminal totals, audit attribution, tenant isolation, and stale row handling. Exercise recovery or replay in an isolated tenant using the original workbook.
- [ ] Enable **Create or Update** for the approved cohort after the gate and smoke tests pass. The web build uses `VITE_ENABLE_EMPLOYEE_IMPORT_UPSERT`. Keep API access controls aligned with the rollout decision.

## Monitoring and rollback

- [ ] Watch queue age, claim failures and expired leases, row throughput, failed and skipped rows, permission failures, artifact reads, and database retry warnings. Use operation and tenant identifiers for correlation and keep workbook content out of operational logs.
- [ ] After a provider interruption, reconcile durable row checkpoints and the lease before any re-upload. Resume with the stored workbook and the compatible worker. Verify committed rows and their audit entries before reprocessing pending rows.
- [ ] If acceptance fails, pause new submissions at the API and remove access in the web bundle. Keep the current worker available for compatible in-flight operations or resolve them explicitly before worker rollback.
- [ ] Roll the API, worker, and frontend back to compatible versions together. Retain the additive import columns and original encrypted artifacts while recovery depends on them. Use a backup restore only through the approved recovery process after accounting for post-backup writes.
- [ ] Recheck routing, permissions, queue state, workbook access, and duplicate prevention before reopening imports. Record the rollback outcome and residual operations.

## Phase 8 isolated staging rehearsal

**Status: incomplete. Production NO-GO.** The SQL Server migration gate failed. Completed checks in this section apply to disposable staging resources. The production checklist above remains open.

### Isolation and artifact preflight

- The self-contained Linux API and the Upsert-enabled web bundle built under `artifacts/employee-import-phase8`. The web bundle targets the synthetic staging API on port 18082.
- The API ran in a WSL network namespace with loopback as its only interface and no IPv4 or IPv6 routes out. The launcher used an empty temporary content root and an allowlisted environment with generated signing and encryption keys. The catalog, per-tenant SQLite files, and encrypted workbook storage resolved beneath the same fresh temporary directory. Email and SMS used fake providers.
- Preflight checked the private API listener with database startup and the import worker disabled. It verified that no database files existed before enabling disposable initialization. The run used the synthetic DEMO01 and DEMO02 tenants. Windows blocked reading the existing candidate deployment scripts with error 225. The rehearsal used the published API directly inside its private namespace.
- The running API, WEB1, live database configuration, and production storage were outside the rehearsal.

### SQLite backup and restore

The rehearsal backed up the synthetic catalog and both tenant shards with SQLite's backup API and restored them to separate staging files. Each restore matched the source schema and every table's row count. SQLite integrity and foreign-key checks passed, and the restarted API returned healthy using the restored configuration. Temporary database and backup files are disposable. Counts and sizes are retained in the evidence report.

| Database | Backup bytes | Tables | Total rows |
|---|---:|---:|---:|
| Catalog | 126,976 | 9 | 4 |
| DEMO01 tenant | 6,963,200 | 298 | 1,363 |
| DEMO02 tenant | 6,963,200 | 298 | 1,348 |

Evidence is under `artifacts/employee-import-phase8` in `sqlite-preflight.log`, `sqlite-initialize.log`, `sqlite-restored-api.log`, and `sqlite-rehearsal.json`.

### Native migration rehearsal

| Provider | Result |
|---|---|
| MySQL 8.0.46 | A fresh private data directory and named pipe passed preflight with TCP disabled. EF applied the predecessor chain through `20261104173339_AddEmployeeImportRecoveryAudit`, leaving only ImportMode and PreparedTarget pending. A 639,447-byte logical backup took 1.64 seconds. Two restores took 7.65 and 7.73 seconds and matched DDL and row counts across 301 tables, including foreign keys and indexes in the restored DDL. |
| SQL Server 2025 LocalDB | A newly created local instance passed its preflight. The unchanged chain stopped at the welcome-invitation foreign key with SQL Server error 1785 after 117 migrations had applied. A separate rehearsal backed up the synthetic pre-blocker shard to a 16,375,808-byte backup, verified its checksum, and restored it to a new database. The restored employee count, tenant row, migration history, and `DBCC CHECKDB` passed. Running the failing migration against that restore preserved its history and `CHECKDB` still passed. The import migration pair and a restored tenant already beyond the blocker remain unverified. The scratch databases and instance were removed. |

The MySQL recovery exercise deliberately added the second release column to one restore before running the migration sequence. The second migration failed with error 1060, and the history retained only the first release migration. A fresh restore applied both migrations. EF read the seeded legacy operation as Create Only, the prepared employee target remained null, and the tenant-qualified operation and row still matched. No pending migrations remained. See `migration-mysql-restore.log`, `migration-sqlserver.log`, and `migration-sqlserver-restore.log`.

### SQLite API and worker smoke

The hosted API authenticated synthetic staging accounts, downloaded the tenant template, and rejected ordinary import access with HTTP 403. A DEMO01 token presented to DEMO02 received HTTP 401. The three validated operations remained queued with the worker disabled, then committed after a restart with the worker targeting the exact tenant and operation. Create Only committed one employee, Update Only committed one sparse update with a clear, and Upsert committed one create and one update. The restored database contained two imported education records and seven import audit entries. The API returned operation history and the failed-row CSV endpoint. See `sqlite-api-worker-passed.json` and the mode-specific API and worker logs.

The extended smoke hosted the built frontend on private loopback port 18083 and verified its staging API target. A deliberately stale Update Only row failed. The browser-downloaded CSV reported the employee change after preparation and omitted the submitted phone value. Five duplicate workbook preparations returned HTTP 409. See `phase8-browser-failed-rows.csv`.

The first worker was paused after one of 20 rows committed. A second API and worker on private loopback port 18085 targeted the same operation and reported that it could not acquire the live lease. The harness terminated the paused staging worker, expired the durable lease in the disposable database, and started a fresh worker. All 20 rows finished without failed or duplicate employees. Staging retained two imported education records and 27 import audit entries. The API/worker processes serving the final browser run had peak resident memory of 388,752 to 432,260 KiB. This exercised contention for a single operation. Multi-operation capacity and production alert thresholds remain unverified. See `sqlite-competing-worker.log` and `sqlite-rehearsal.json`.

The initial web build blocked the separate API origin under its Content Security Policy. The deployed rehearsal bundle used `VITE_API_CSP_CONNECT_SRC=http://demo01.localhost:18082` and an exact staging CORS origin. The real browser then downloaded the staging template, chose the workbook and mode, validated the expected row count, prepared and confirmed each of the three import modes, and displayed terminal results and history. Screenshots are retained as `browser-CreateOnly.png`, `browser-UpdateOnly.png`, `browser-Upsert.png`, `browser-UpdateOnly-stale.png`, and `browser-CreateOnly-interrupted.png`. The release artifact and database backup hashes are in `artifact-sha256.json`. Dashboard requests canceled by navigation appeared as HTTP 500 in the staging server logs. Monitoring should distinguish those cancellations from import processing errors.

The SQLite data and configuration rollback started the API against the pre-import backups with the worker disabled. It returned healthy and the rolled-back tenant had zero import operations. A coordinated rollback to a previous binary remains unverified. See `sqlite-rehearsal.json` and `sqlite-rollback.log`. The reusable isolated API and browser runner is `scripts/employee-import/rehearse_isolated_sqlite.py`.

### Desktop Excel

Desktop workbook interaction remains unverified. The automation preflight found Excel workbooks already open, and the desktop control session ended before it could open the synthetic workbook. The generated package inspection found 29 validation rules on Employees and dependent validation rules on the address sheet. The package contained no worksheet protection. These are file-level checks. The native dropdown behavior, displayed date format, and workbook open without repair still need verification in Excel. See `template-package-inspection.json`.

### Release decision

**Production NO-GO.** The SQL Server migration blocker is reproducible on a fresh staging chain and its restored pre-blocker backup. Approval requires a reviewed database migration or an approved representative predecessor that already contains the welcome-invitation migration, followed by a successful import migration and runtime rehearsal. A previous-binary rollback and rehearsal against a representative production provider, storage, and proxy configuration remain open. No production deployment was attempted.

## Phase 8B SQL Server cascade path and staging

### Cause and compatibility

`20261013132325_AddWelcomeInvitationCenter` defined two cascading delete paths from `Tenants` to `WelcomeInvitationAttempts`. The direct tenant-to-attempt path used CASCADE. The indirect path used CASCADE from tenant to `WelcomeInvitationBatches`, then SET NULL through `FK_WelcomeInvitationAttempts_WelcomeInvitationBatches_BatchId`. SQL Server counts SET NULL as a cascading action and rejected the second path with error 1785. The attempt-to-employee link is non-cascading. The optional attempt-to-user link uses SET NULL, but tenant-to-user deletion is restricted, so that route adds no tenant cascade. The batch-to-attempt SET NULL was explicitly configured in EF. MySQL accepted the same relationship graph.

The SQL Server tenant model now uses `ClientSetNull` for the nullable BatchId, with a matching SQL Server snapshot. The database enforces that foreign key with NO ACTION. Deleting a batch through EF with its attempts loaded detaches and retains the attempts. A raw batch delete with references is blocked. The other relationships and MySQL mapping retain their original delete actions.

The SQL Server tenant migration generator emits NO ACTION for the specific historical FK when EF generates or runs its DDL. Historical migration files and migration IDs are preserved. A database that already records the old migration does not replay it. Inspect the physical FK on such databases before rollout since their manually reconciled history may differ. Generate deployment SQL using the Phase 8B assembly.

The first restored rehearsal then reached the invitation lifecycle test and exposed missing SQL Server outbox columns. The old `AddWelcomeInvitationOutboxProcessingSql` source has no EF discovery metadata. The new SQL Server-only `20261120190000_ReconcileWelcomeInvitationOutboxSql` adds missing columns and indexes. When it adds the outbox batch key column, it assigns existing batches stable ID-based keys before creating the unique index. Existing keys in an already provisioned column are preserved. Keep additive outbox schema during application rollback.

### Restored SQL Server migration and lifecycle

- Restored the checksum-verified Phase 8 backup to a fresh dedicated SQL Server 2025 LocalDB instance. Its history matched all 117 migrations through the predecessor of `AddWelcomeInvitationCenter`. The fixed welcome migration ran in order, then the import mode and prepared-target migrations and the outbox correction. The result had 125 applied migrations and zero pending.
- The legacy import operation retained Create Only, its original tenant and checkpoint, and a null prepared employee target. The outbox correction retained two pre-existing invitation batches and assigned separate stable keys. `DBCC CHECKDB` passed before and after the application smoke.
- Catalog inspection showed five enabled, trusted invitation foreign keys. Batch-to-tenant and attempt-to-tenant remained CASCADE, attempt-to-employee remained NO ACTION, attempt-to-user remained SET NULL, and attempt-to-batch became NO ACTION. A raw batch delete with a reference returned error 547. EF detached the loaded attempt before deleting the batch, and the attempt retained its tenant, employee, and portal-user links.

### SQL Server staging HTTP and worker

The application ran on ephemeral Kestrel loopback ports with staging-only configuration, a disposable catalog and two distinct tenant shards, generated credentials and keys, and private encrypted file storage. The worker stayed off through preflight and submission. Each confirmed operation remained queued until a fresh host started the worker with the exact staging tenant and operation target.

| Scenario | Committed | Failed | Evidence |
|---|---:|---:|---|
| Create Only | 1 | 0 | Template, preview, confirmation, persisted employee and education |
| Update Only | 1 | 0 | Sparse phone clear through the existing employee update contract |
| Upsert | 2 | 0 | One create and one update, including child persistence |
| Stale Update Only | 0 | 1 | Failed-row CSV reported the concurrency change and omitted the submitted phone |
| Restart | 20 | 0 | One committed row survived host shutdown. A fresh worker finished after the harness expired the disposable lease. |

Results were visible in import history. Identical re-submissions returned HTTP 409. A restricted account received HTTP 403 and a DEMO01 token used at the DEMO02 host received HTTP 401. A DEMO02 account saw empty import history on its own shard. The final shard contained 22 unique imported employees, two imported education records, and audit entries attributed to the initiating account. The disposable LocalDB instance was stopped and removed. See `artifacts/employee-import-phase8b/restored-sqlserver-verified.log`.

### Regression and operational status

- Focused backend verification passed 172 tests with zero failures and seven opt-in skips. It includes SQL Server and MySQL FK model, snapshot and generated SQL checks, migration discovery, invitation lifecycle, and employee import. The separate final FK and tracked-delete suite passed three tests with zero skips. See `phase8b-focused-final.trx` and `phase8b-fk-lifecycle.trx` in `artifacts/employee-import-phase8b/results`. The initial broad run predated the outbox correction and was canceled after the replacement suite passed.
- The MySQL rehearsal repeated with the Phase 8B binaries on a new named-pipe-only instance. It verified both import migrations, the original provider history, restore parity across 301 tables, and recovery from a deliberately failed migration. The legacy Create Only operation and null prepared target were preserved. The SQL Server outbox migration was absent from the MySQL chain. See `artifacts/employee-import-phase8b/mysql-provider-rehearsal.log`.
- The focused frontend run passed all 47 employee bulk-upload and navigation tests. Phase 8 used the real browser on the SQLite staging stack. Phase 8B used real loopback HTTP for the SQL Server path.
- The dedicated SQL Server restore and worker sequencing passed. Before a production change, verify physical FK and outbox shape on an approved representative restore, regenerate migration SQL with the candidate assembly, and approve the new SQL-only migration ID. A history entry for the historical welcome migration does not prove how its FK was provisioned.
- Desktop Excel interaction, rollback to a previous binary, and production-equivalent proxy and object storage remain unverified. Phase 8 verified data/configuration rollback on disposable SQLite. The additive SQL Server outbox correction stays in place during application rollback. Use an approved backup/restore plan if a schema rollback is required.

**Phase 8B isolated acceptance passed. Production NO-GO.** The restored SQL Server migration and staging import gates passed. Deployment approval remains open for the operational checks above and the production checklist. Live WEB1, its data and secrets, and the running API were outside the rehearsal.

## Phase 9 production readiness and rollback

### SQL Server physical schema

A fresh SQL Server 2025 LocalDB instance restored the checksum-verified synthetic Phase 8 backup and applied the release chain. All 125 migrations were applied with zero pending. `DBCC CHECKDB` passed. The system catalogs showed five enabled, trusted invitation foreign keys. The corrected attempt-to-batch link was NO ACTION, the two direct tenant links were CASCADE, the employee link was NO ACTION, and the user link was SET NULL.

The audit compared 157 physical definitions for `WelcomeInvitationBatches`, `WelcomeInvitationAttempts`, `EmployeeImportRows`, `EmployeeImportOperations` and `EmployeeImportRecoveryAudits`. It checked column shapes, defaults, named indexes and column order, FK actions and trust, and check constraints. EF reported zero snapshot-to-current-model operations. Comparison against a disposable schema built from that model identified two physical differences. The restored SQL Server schema has additional defaults of 0 for `WelcomeInvitationAttempts.RetryCount` and empty string for `WelcomeInvitationBatches.IdempotencyKey`. These come from the additive outbox correction. Column types, nullability, index and FK definitions in the audited scope matched. Retain these defaults and verify them on each approved representative restore. This audit covered the synthetic target, and no production database was inspected. See `artifacts/employee-import-phase9/sqlserver-physical-schema.json` and `sqlserver-schema.log`.

### Rollback sequence

1. Record the approved current and rollback API, worker, and web artifact hashes. Preserve the approved backup, encrypted objects, key versions, and the operation ledger.
2. Pause new submissions. Allow compatible active work to finish or resolve it with the current worker. Record pending, claimed and processing operations and their workbook versions. Keep queued operations and encrypted objects in place. Confirm that no old worker can claim them.
3. Disable the current worker and stop the current hosts after checking durable state. Restore the approved previous binaries and their compatible configuration with import submissions and the worker disabled. Retain the additive database schema. Check health, tenant routing, sign-in and supported read routes.
4. Leave pending new-mode operations and their artifacts queued for the release that created them. Do not enable the old worker on these operations. Use the current release for drainage and recovery. Avoid editing lease expiry in production and wait for the configured lease to expire after the previous worker has stopped.
5. Restore the current signed bundle with the worker disabled. Recheck the migration history, routing, payload storage and release configuration. Enable the staging or approved production worker for the exact tenant and operation only after those checks. Compare durable counts and audit records before reopening submissions.
6. Restore a database only after an approved recovery decision accounts for post-backup writes. Restore catalog, router state, shard, encrypted objects and approved key references consistently. The SQL Server outbox migration deliberately retains its schema during application rollback.

The Windows rehearsal verified both archived Phase 7 HRMS assembly hashes before loading them in a disposable loopback host. The current release completed Create Only, stopped, and queued an Upsert with its worker disabled. On the same migrated SQL Server schema, the older API passed readiness, sign-in, history and operation status. Its worker remained disabled. A physical queue check found zero committed rows and no claim lease. Returning to the current bundle committed both Upsert rows once. The final `DBCC CHECKDB` passed and the rehearsal needed no database restore between binaries. See `artifacts/employee-import-phase9/sqlserver-rollback-verified.log`.

The Linux rehearsal used the preserved Phase 8 bundle and the current bundle over the same isolated SQLite catalog, shards and encrypted storage. The older API served readiness, template, history, and legacy validation while the newer Upsert stayed queued. The restored current worker recovered both rows, and identical resubmission returned HTTP 409. No schema downgrade, database restore, or worker enablement on the old release was exercised. This establishes worker-off rollback for the archived rehearsal bundles. It does not identify the binaries currently deployed to production or authorize running their worker against mixed-version work.

### Isolated proxy and storage

Nginx and the repository-pinned S3-compatible server ran inside a loopback-only WSL network namespace with a generated TLS certificate and nonproduction keys. HTTPS validation succeeded. The proxy rejected unknown tenant hosts, replaced caller-supplied forwarded host information, and produced a 504 in about one second for a deliberately delayed staging route. The application returned 403 for a restricted user and 401 for a token routed to the other synthetic tenant.

The staging proxy needed explicit header buffers for an administrator JWT of about 12 KB and a separate writable request-body buffer directory. The final configuration accepted workbook uploads. The application wrote ciphertext to the private bucket, and the restored current worker read and decrypted the preserved pending workbook. Anonymous object reads and deletion by the restricted application identity returned 403. The sampled logs did not contain the generated credentials and encryption key. Validate the actual production proxy limits, cloud identity, bucket or retention policy, certificate chain and secret injection in a separately approved environment. The rehearsal used generated credentials and a private S3-compatible server. See `artifacts/employee-import-phase9/rollback-and-infrastructure.json` and the associated proxy, prior-binary, and recovery logs.

### Desktop Excel and final regression

Excel 16.0 opened a control workbook and failed to open the original generated template. Removing validations made a diagnostic copy open. Open XML validation identified a single empty `sqref` on the Employees sheet. The Country Location dropdown was applied twice, leaving an obsolete validation with no target range. The generator now applies it once. The regression test checks nonempty validation ranges throughout the generated workbook.

The rebuilt API exported a workbook with zero Open XML validation errors. Excel opened it, evaluated the master and dependent geography dropdowns, displayed a date as `yyyy-mm-dd`, and saved and reopened edits to Employees and EmployeeEducation. The API rejected the separate Excel-saved invalid-date workbook. The worker imported the valid Excel-saved workbook through the final TLS proxy and private S3 setup, and the database contained the expected employee and education values. Date correctness is enforced by the API. See `desktop-excel.json`, `excel-upload-api.log`, `excel-upload-worker.log`, and `rollback-and-infrastructure.json`.

Final backend verification passed 42 tests with zero failures or skips. The 47 focused frontend tests also passed. The final Linux API publish succeeded. Candidate and previous application bundle hashes and the restored backup digest are recorded in `artifacts/employee-import-phase9/rehearsed-artifact-manifest.json`. The release commit and approval fields are intentionally pending.

### Production release checklist

Record the actual release commit, PR or change record, deployment cohort, window, operator, backup/restore owner, approver and approval timestamp before scheduling. Those identities and approvals remain pending.

- [ ] Match the approved source revision to signed or otherwise verified API, worker, web and MigrationHost artifact hashes. Preserve the previous bundle and verify its manifest. Candidate rehearsal hashes do not constitute release approval.
- [ ] Verify a backup and restore of the approved cohort’s catalog, shards, object artifacts, and key references. Record restore times, integrity checks, queue counts and the recovery point.
- [ ] Run MigrationHost validation against the approved target identity and record the exact pending list. Review generated SQL from the release assembly. Apply historical prerequisites first, then ImportMode and PreparedTargetEmployeeId. Include `20261120190000_ReconcileWelcomeInvitationOutboxSql` for SQL Server when pending. Review both physical FK actions and outbox shape on the representative restore.
- [ ] Pause imports, record the current queue, and drain or isolate older operations by compatible worker release. Apply only approved migrations. Deploy API and frontend with the worker off. Match worker, API, frontend, and template revisions before enabling the import feature.
- [ ] Check TLS and certificate trust, expected tenant hosts, sanitized forwarding headers, proxy upload limits and timeouts, representative administrator token size, tenant-specific authorization, and object read/write policy. Keep application keys out of deployment logs and command histories.
- [ ] On the approved smoke tenant, download and open the template, validate and submit a synthetic workbook, check progress, history, a failed-row CSV, durable records, and audit correlation. Confirm the intended upsert feature setting and grant checks.
- [ ] Watch readiness, authentication failures, proxy 4xx/5xx, upload latency, storage access denied, queue age, expired leases, failed rows and incomplete operations. Put thresholds, incident recipients, and a verification owner in the change record. Roll back for migration drift, authorization or tenant leakage, lost durable outcomes, repeated storage failures or stalled processing.
- [ ] Rehearse recovery with the previous bundle manifest, backup location and tested restore commands. Keep the old worker disabled for incompatible or unknown queue contents and reconcile durable outcomes before retrying.

The approved operator can use these read-only preflight forms with the actual approved identifiers. The generic SQL Server command has no tenant-only plan option.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath <verified-artifact>
dotnet <verified-MigrationHost.dll> verify-release --publish-dir <verified-publish-dir>
dotnet <verified-MigrationHost.dll> validate --catalog <catalog> --tenant-id <guid> --tenant-code <code> --shard <shard-key> --provider SqlServer
```

Any approved migration run must use the exact preflight list with `migrate --approved-migrations <comma-separated-ids> --confirm --backup-verified --restore-ready` and the same target identity arguments. Never substitute a live connection while running a restore rehearsal. Recovery resumes under the compatible release with `EmployeeBulkImportWorker__Enabled=true`, `EmployeeBulkImportWorker__TargetTenantCode` and `EmployeeBulkImportWorker__TargetOperationId` set for the authorized scope. Use readiness and history with the worker disabled before assigning that scope.

### Phase 9 decision

**Phase 9 isolated verification is complete. Production NO-GO.** The rehearsal verified the restored SQL Server schema, worker-off previous-binary rollback on SQL Server and SQLite, scoped recovery, TLS proxy and S3-compatible storage, and desktop Excel round-trip import. The outstanding production gates are an approved release commit and signed artifact pair, the approved cohort’s representative backup and restore, the exact deployment proxy and storage or retention policy, production alert thresholds, and named operator and approver sign-off. All database mutations and worker starts in this phase targeted disposable staging resources.

## Phase 10 production release approval package

**Local preparation complete. Production NO-GO.** The [approval package](employee-import-production-release-approval.md) contains the cohort worksheet, provider migration plan, read-only configuration checklist, proposed alert matrix, worker-off rollback, deployment sequence and unfilled sign-off record.

- Exact isolated candidate `2d63f5a5c0cbeaa63027d2a0109d8e67bd495cb6` is based on `e570294fac53076df742feb45d6c997e63580c66`. The active branch and index were preserved. A local `origin/master` comparison found divergence. Review integration and approve the resulting commit before rebuilding release artifacts. See the [candidate path inventory](../artifacts/employee-import-phase10/candidate-paths.tsv).
- The [release manifest](../artifacts/employee-import-phase10/release-manifest.json) and [SHA-256 file](../artifacts/employee-import-phase10/packages/SHA256SUMS.txt) cover API, worker, MigrationHost, frontend, dependency locks and the incremental Git source bundle. All six hashes matched after a clean rebuild and a canonical Git checkout rebuild. The worker shares the API binaries and requires a dedicated process scoped to one tenant and operation. The built frontend uses reserved candidate-only origins. Production must use the approved frontend settings and verified hashes. No production settings are in the runtime ZIPs.
- The Phase 10 candidate passed 57 focused backend and 47 focused frontend tests. The first VSTest launch timed out before connecting to its test host. The xUnit in-process runner completed with zero errors, failures or skips. Production builds, package integrity checks and the offline MigrationHost binary check passed. Phase 7 full suites and 10,000-row workloads, Phase 8/8B migration and smoke tests, and Phase 9 rollback, TLS/S3 and Excel checks are historical isolated evidence. See the [candidate verification and evidence index](../artifacts/employee-import-phase10/release-manifest.json).
- No production cohort is approved. The WEB1 local recovery paperwork does not authorize this release. Production gates remain release commit and artifact approval, cohort routing and pending-migration verification, approved backup and tested restore, exact deployed proxy/storage/secret configuration, previous production binary rollback evidence, alert activation, and operator, approver and maintenance-window sign-off. General availability also requires an approved worker dispatch and capacity plan. Older workers must stay disabled while UpdateOnly or Upsert operations are queued.

No live database, deployment or worker action was taken. The release package is ready for review subject to the gates above.
