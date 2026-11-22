# Employee Bulk Import production release approval

**Decision pending. Production NO-GO.** This package covers Create Only, Update Only and Upsert. It authorizes no deployment, migration, production database access, smoke operation or worker start. Complete the gates below in the approved change record before starting any production step.

## Release baseline and evidence

| Record | Value |
|---|---|
| Exact local candidate | `2d63f5a5c0cbeaa63027d2a0109d8e67bd495cb6` |
| Base | `e570294fac53076df742feb45d6c997e63580c66` on `fix/employee-import-f1-run7-checkpoints` |
| Mainline comparison | Local `origin/master` reference `e6402ca8fa69abbd57784e625a86ffb7c835169b`, 18 commits on its side and one on the base's side. This comparison used existing local refs. Three changed F1 test/diagnostics files overlap. |
| Approved release commit and branch | Pending mainline integration review, final candidate verification and approval. Record the resulting exact commit. |
| Source inventory and build | [Candidate paths](../artifacts/employee-import-phase10/candidate-paths.tsv), [build recipe](../artifacts/employee-import-phase10/Build-Candidate.ps1), [package recipe](../artifacts/employee-import-phase10/Pack-Candidate.ps1), [release manifest](../artifacts/employee-import-phase10/release-manifest.json) |
| Package integrity | [SHA-256 digests](../artifacts/employee-import-phase10/packages/SHA256SUMS.txt). Record the final release and rollback manifests, trusted digest or signature reference, and verifier in the change record. |

The candidate is in a separate repository under the Phase 10 artifact directory. Its incremental Git bundle requires the base commit above. In an isolated local repository containing that base, use `git bundle verify <bundle>` and `git fetch <bundle> refs/heads/employee-import-phase10-candidate:refs/heads/employee-import-phase10-candidate`, then check out the resulting SHA. The active repository index and branch were left in place. The 98 candidate changes cover import API, domain and application logic, tenant-aware authorization, audit and database retries, mode and prepared-target migrations, SQL Server invitation outbox compatibility, the Excel fix, frontend route and permissions, and verification fixtures. The package retains the patched PKCS pin and the provider classifier changes used by import recovery. The separate F1 CI workflow changes, operational scripts, WEB1-specific paperwork and scratch runs stay in the original workspace. Existing base contents remain part of source history. Regenerate the candidate and artifacts after any integration change.

The backend and MigrationHost packages are framework-dependent .NET 10. The worker runs inside the API host. Its ZIP contains the same runtime bytes and must use distinct configuration, a distinct process, and a non-public listener. Runtime archives omit application settings and web host configuration. Supply reviewed configuration and secret references at execution. Frontend origin, workspace template and CSP are compile-time inputs. The packaged candidate uses reserved `release.invalid` origins and enables all three mode controls for local verification. Rebuild it from the approved release commit with the approved public values and record the new package hash before release. No credentials belong in a `VITE_` value.

To reproduce these bytes, use .NET SDK `10.0.401`, Node `24.19.0`, npm `11.17.0` and a canonical Git checkout with `core.autocrlf=false`. Extract `dependency-locks.zip` into the isolated candidate checkout, preserve the frontend lockfile, and run the published build and packaging scripts from the package workspace. The recipe runs locked NuGet restore, `dotnet publish -c Release --no-restore --self-contained false`, `npm ci`, `npm run build` and the offline MigrationHost release check. It generates sorted ZIPs with fixed timestamps. The frontend build includes TypeScript verification. A clean rebuild and a canonical checkout reproduced all six SHA-256 hashes. Build-time advisory audits were disabled during local artifact construction. Apply the organization's dependency review to the approved final revision.

Phase 10 focused checks passed 57 backend tests and 47 frontend tests. The initial VSTest launch timed out connecting to its host. The in-process xUnit run completed with zero errors, failures or skips. The ZIP checks verified package sizes and hashes, entry readability, required files, candidate frontend CSP and omission of runtime settings. The API and worker archive hashes match. The offline MigrationHost check verified API metadata and the required existing migration inventory. It made no database connection.

### Verification carried forward from staging

| Phase | Evidence and scope |
|---|---|
| 7 | Historical full regression passed 2,613 backend tests with 282 opt-in skips and 832 frontend tests. Disposable SQLite, MySQL and SQL Server 10,000-row acceptance passed. See [gap analysis](employee-master-data-import-gap-analysis.md#phase-7-final-regression-and-readiness) and [Phase 7 results](../artifacts/employee-import-phase7/results). |
| 8 | Synthetic SQLite backups and restores, browser/API/worker import, negative authorization, failed-row CSV and restart recovery passed. MySQL scratch restore and import migrations passed. The original SQL Server chain stopped on error 1785. See [Phase 8 evidence](../artifacts/employee-import-phase8). |
| 8B | The restored SQL Server chain, trusted foreign keys, `CHECKDB`, HTTP/worker imports and invitation lifecycle passed. The native MySQL migration recovery drill passed. See [SQL Server rehearsal](../artifacts/employee-import-phase8b/restored-sqlserver-verified.log) and [MySQL rehearsal](../artifacts/employee-import-phase8b/mysql-provider-rehearsal.log). |
| 9 | Synthetic SQL Server schema audit, worker-off previous-binary rollback, recovery, isolated TLS proxy and encrypted S3, and desktop Excel round trip passed. The final staged code passed 42 focused backend and 47 focused frontend tests. See [Phase 9 report](employee-import-deployment-readiness.md#phase-9-production-readiness-and-rollback). |

The historical workbook acceptance covers supported employee fields and sections. Specialized employee workflows and separate privileged or document workflows retain the boundaries in the [field coverage matrix](employee-master-data-import-gap-analysis.md#phase-6-coverage). Broad worker scheduling and multi-operation production capacity remain unverified. The packaged worker requires one exact tenant and operation. An operator-controlled, limited-scope release fits that contract. Broad enablement requires a separately reviewed dispatch and capacity plan.

## Intended cohort and migration approval

Production cohort is unassigned. Repository paperwork for WEB1 concerns local development recovery, read-only verification or narrow prerequisite actions. Those approvals do not cover this release. The synthetic DEMO tenants and disposable restores establish staging evidence. The deployment approver must name each tenant and real target in a restricted change record before a live check.

Windows blocked access to the untracked candidate/readiness wrappers and their invocation test with error 225. They remain excluded from this package. Use the approved service manager and the runbook below, or obtain a security disposition and separately validate the wrappers before including them in a production procedure.

| Required cohort record | Evidence to attach | Status |
|---|---|---|
| Tenant scope and owner | Tenant code and GUID, approved canonical host, enabled modes, smoke tenant and synthetic-operation scope | Pending |
| Physical routing | Catalog identity/provider, tenant shard key, expected physical shard and provider, server/environment identity, and all co-tenants affected by schema changes | Pending |
| Restore evidence | Approved encrypted catalog/shard and object backup IDs and digests, key versions and custody, application consistency point, retention, measured isolated restore duration, RPO/RTO, integrity/relationship checks, queue reconciliation, and DBA sign-off | Pending |
| Provider compatibility | Read-only MigrationHost output, exact ordered pending histories, reviewed SQL and risk/lock window, legacy mode and prepared-target checks, approved representative restore rehearsal and recovery evidence | Pending |
| Deployed and previous versions | Current deployment identity, verified previous hashes, proof of supported read routes on the migrated schema, and worker/version inventory | Pending |

At minimum, review the existing import persistence, lease and recovery-audit prerequisites. The candidate provider migration inventory contains the following tenant migrations. Derive the actual pending set from the approved target. Leave catalog changes out unless separately required and approved.

| Order | ID | Scope and preflight |
|---|---|---|
| 1 | `20261118120000_AddEmployeeImportMode` | SQL Server and MySQL. Verify old operations remain `CreateOnly` through the default. |
| 2 | `20261119120000_AddEmployeeImportPreparedTarget` | SQL Server and MySQL. Verify nullable `EmployeeImportRows.PreparedTargetEmployeeId` and legacy rows retaining null. |
| 3 | `20261120190000_ReconcileWelcomeInvitationOutboxSql` | SQL Server. Verify prerequisite invitation history, five trusted/enabled FKs, attempt-to-batch `NO ACTION`, outbox columns, indexes, uniqueness and retained defaults, plus `DBCC CHECKDB`. |

On MySQL verify physical foreign keys and indexes, table definitions and history in the approved representative restore. The specialized WEB1 tenant-only guard accepts specifically defined legacy plans. For this release use the general MigrationHost plan only when its complete catalog-and-shard pending set is authorized. Escalate an unexpected catalog migration rather than expanding scope during execution.

## Read-only production configuration review

Only authorized operators should collect the following evidence. Capture approved references, redacted values and pass/fail results in the change record. Keep connection strings, JWTs, signing material, workbook contents, credentials and employee data out of it.

| Area | Verify and record | Owner role |
|---|---|---|
| Host routing | Check ingress allowlist and tenant host-to-catalog mapping. Confirm proxy replaces untrusted forwarded headers, backend trusts approved proxies only, and authenticated cross-tenant access is denied. Verify frontend API origin, workspace template, exact CORS/CSP and certificate names. | Platform / security |
| SQL Server / MySQL routing | Compare approved catalog and shard identities with restricted read-only preflight output. Verify provider-specific routing template, server certificate identity, TLS verification and separate runtime versus migration privileges. | DBA |
| Reverse proxy and HTTPS | Check public and upstream TLS policy, redirect and health routes, certificate chain, proxy environment and protected upload temporary path. Inspect effective config through a redacting review. | Platform |
| Header and body sizes | Phase 9 used `large_client_header_buffers 4 32k` for an 11,965-byte synthetic administrator token. Validate measured representative headers upstream and downstream. Align API's 10 MiB multipart request/form cap with ingress and test near-cap and rejected uploads. Check 10,000-row setting matches UI and backend. | Platform / app |
| Request and database timeouts | Verify client, proxy, Kestrel and provider settings for validation/preparation, and use durable asynchronous processing after confirmation. The shared Axios timeout is 30 seconds. Set an explicit test-backed budget and check gateway/DB timeout evidence. | Platform / DBA / app |
| Object storage | Confirm private TLS bucket or approved equivalent, correct prefix and versioning, write/read for the worker, denied anonymous access, least-privilege administrative actions and upload/download compatibility. | Storage / security |
| Encryption and retention | Verify application key-ring active and previous versions, restore/key recovery, approved server-side encryption policy, retention and lifecycle consistency with queued/recoverable work and backup rules. | Security / backup owner |
| Secrets | Verify provider identity and secret references, access restrictions, rotation and redaction. Prefer the reviewed identity chain when supported. Record resource references only. | Security |
| Worker and feature state | Confirm API startup mode is `Validate` or approved `Disabled`, and all ordinary API instances have `EmployeeBulkImportWorker__Enabled=false`. Compare deployed versions and target for any dedicated worker. Verify `Employee.Import`, `EmployeeSensitive.Edit` and mode-specific create/edit grants. Verify the frontend build flag and actual admission restriction. | Release operator / app |
| Leases and retries | Verify the operation-specific worker configuration, 10-second default poll interval, 10-minute claim/preparation lease and three transient row database retries in this candidate. Confirm graceful stop, time synchronization, and operator response after expiry. | App / DBA |
| Observability and sanitization | Check `/health` and `/ready`, alert delivery, correlation, retention and restricted trace access. Audit representative logs for absence of authorization headers, tokens, SQL secrets, object URLs, raw rows and validation payloads. | SRE / security |

## Proposed launch monitoring and alerting

These are proposed thresholds, pending cohort baselines, alert wiring and owner acceptance. Filter by approved cohort, release, import mode and time window. Use durable operation state and counters as the source of truth. Use access-controlled operation IDs to correlate and never put employee data or operation IDs in public metric labels. Verify the queries and trigger/delivery paths in isolated staging or an authorized smoke environment before enablement.

| Signal | Detection | Proposed condition and severity | Responsible role and action |
|---|---|---|---|
| Import failure | Terminal operation status, failed row count and sanitized reason mix | Any infrastructure-induced terminal failure is high. More than 5% failed rows with at least 20 processed rows for two operations in 15 minutes is warning. | App on-call separates row validation from infrastructure error, checks durable outcome, and pauses submissions on systemic failures. |
| Unclaimed or stuck operation | Approved read-only ledger and configured worker target | Targeted `Queued` for more than 2 minutes with worker up is warning. No claim or progress for more than 5 minutes is high. Off-window work follows its agreed backlog SLA. | Release operator checks target, worker state, rollout and route. SRE pages app on-call if still stalled. |
| Worker retry exhaustion | Correlate row retry warnings, poll failure and durable outcome with the same operation and row in restricted logs | Any exhaustion of the three allowed transient database retries, or at least three poll failures in 5 minutes, is high. | App on-call pauses target processing and coordinates DBA triage. Resume with original artifact and compatible worker after reconciliation. |
| Lease expiry | Durable claim deadline/state and worker liveness | Any past-due unfinished claim is warning. More than 2 minutes past expiry, repeated expiry, or competing claims is high. | SRE confirms previous worker exit, inspects state, and hands compatible recovery to the release operator. |
| Database timeouts | Provider timeout/error classifications, database metrics and import retry logs | At least 3 timeouts in 5 minutes is warning. Persistent timeouts across two windows or a terminal failure is high. | DBA checks lock waits, pool/capacity and query duration. Release operator pauses admissions if sustained. |
| Upload or storage error | HTTP 413/5xx, S3 failures and storage verification logs | Any 403 for an expected app read/write or failed artifact verification is high. At least 3 unexpected upload/storage failures in 5 minutes is warning. | Platform and storage owners verify proxy limits, temp space, IAM and key versions. Retain uploaded artifacts for recovery. |
| API availability or error rate | Ingress 5xx and `/ready` checks | More than 2% import-route 5xx with at least 20 requests in 5 minutes, or two successive readiness failures, is high. | SRE checks upstreams and deploy revision. Release operator halts rollout when attributable to the release. |
| Excess processing time | Compare elapsed time and rows per minute by mode, provider and size band | Warn if forecast exceeds twice the measured representative staging baseline or 30 minutes at 10,000 rows before a cohort baseline is signed. Raise high if throughput is flat for more than 5 minutes while a claim is live. | App on-call checks resource pressure and query latency. Hold additional admissions while capacity is unknown. |
| Duplicate, inconsistent or cross-tenant records | Reconcile persisted terminal counts, unique employee codes, expected child keys, audit attribution, tenant ownership and workbook replay | Any unexpected duplicate, state/counter inconsistency, audit gap or isolation failure is critical. | Incident commander blocks admissions and worker claims, preserves evidence, and coordinates DBA and security investigation before retry or rollback. |

## Authorized deployment runbook

The following is for the approved release window. Every gate needs recorded evidence. A mismatch blocks further execution. Record UTC timestamps and sanitized evidence at every checkpoint.

1. **Authorize the change.** Confirm operator, approver, change reference, cohort, co-tenant impact, maintenance window, exact release commit, rollback version, smoke scope and incident contacts. Document how admission will be paused. The feature switch in the frontend is a build-time UI control. Use a verified server-side routing or access restriction during cutover, including all public `prepare` and `confirm` routes and the API path independently of the UI.
2. **Verify artifacts.** Obtain the approved manifest through the trusted change channel. Verify the SHA-256 of each package after transfer, verify signatures if required, stage into a fresh path, and run `verify-release` offline. Verify migration inventories for both provider assemblies and confirm backend, worker, frontend, and template revision match. Preserve and hash the actual previous bundle and configuration revision. Store private configuration separately.
3. **Verify backup and restore.** Match the encrypted backup and tested restore IDs to this cohort, its consistency point, queue, object versions and key references. Verify the backup is within the agreed recovery point and the restore met RTO. Confirm availability of both responsible operators. Secure a final consistent backup after admissions and old-worker writes have quiesced if the verified recovery point would otherwise omit in-window writes.
4. **Pause admissions and drain workers.** Block new confirmations and preparations. Inventory every API/worker process and version. Let compatible in-flight jobs reach a durable terminal state or stop them gracefully and preserve their lease/queue state. Disable all previous worker instances, including API-embedded ones. Confirm the effective startup settings and scheduled or orchestrated restarts cannot start an older worker.
5. **Reconcile pending operations.** Record counts and restricted IDs by tenant, mode, state and artifact version. Keep UpdateOnly and Upsert jobs available to the matching release. An older worker must remain disabled while those modes are queued. Retain claimed/processing jobs and artifacts intact. Use the controlled recovery rules below for expired or interrupted jobs.
6. **Apply approved migrations.** Run read-only validation for each named cohort target with restricted credentials, verify target and ordered catalog/shard pending lists against the change record and compare with the representative restore. The general MigrationHost applies pending catalog migrations before tenant migrations and rechecks after acquiring locks. Only proceed if all reported pending IDs and databases are authorized. Run with temporary approved migration identity, record before/after, then revalidate using read-only credentials. Keep API startup migrations disabled. If the migration fails or history differs, keep workers and admissions off and invoke rollback triage.
7. **Deploy matching API and frontend.** Deploy the approved API and frontend by immutable release identity. Keep every worker disabled. Use the known previously approved listener, proxy and runtime settings. Use dedicated worker settings only on its dedicated host. Confirm runtime reports or inventory match the manifest and the compiled frontend contains the approved origin/CSP/Upsert setting.
8. **Run pre-worker smoke.** Check `/health`, `/ready`, tenant routing, TLS/CSP, sign-in, permission denials and read-only operation history. Download, open and validate a synthetic workbook without preparing or confirming it. Compare preview counts and verify storage readiness through an approved path. Check no unexpected leases or changes have appeared. Keep general admissions closed.
9. **Start the compatible worker for an exact target.** The operator admits only the smoke principal, prepares and confirms one authorized synthetic workbook, records its operation GUID and verifies `Queued`. Use the compatible dedicated host with `EmployeeBulkImportWorker__Enabled=true`, `EmployeeBulkImportWorker__TargetTenantCode=<approved code>` and `EmployeeBulkImportWorker__TargetOperationId=<queued GUID>`. Keep other hosts disabled. Verify the target, worker settings, one durable claim and progress. Disable or stop the worker after completion when changing target.
10. **Run limited-scope smoke.** Repeat per authorized mode and operation under the same control. Use only approved synthetic employee records. Check one Create Only, one sparse Update Only, Upsert with one create and one update, failed-row CSV for a controlled failure, history, audit attribution and expected employee/child counts. Check workbook replay handling. Avoid forced interruption or duplicate writes against the deployment cohort unless specifically authorized in a separately reviewed drill.
11. **Validate monitoring and reopen only the approved scope.** Check queue age and lease state, terminal totals, duplicates, application and proxy errors, and alert delivery. Match ledger and audit counts for the smoke window. Admit only the approved modes, tenants, users and volumes with a named operator handling the exact-operation worker. Maintain the server-side admission restriction for other scopes.
12. **Record acceptance.** Attach release and rollback hashes, migration history, backup/restore evidence, sanitized smoke and dashboard results, remaining exceptions and go/no-go decision. Operator and approver sign and record the post-release monitoring owner and handover. Leave an unapproved scope closed.

### Command forms and recovery actions

The following command forms contain only placeholders. Supply target identity and secret references through the approved environment or managed configuration and verify their effective scope locally before connecting. The generic `migrate` command may reach both the catalog and shard.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath <approved-package>
dotnet <approved-MigrationHost.dll> verify-release --publish-dir <verified-api-directory>
dotnet <approved-MigrationHost.dll> validate --catalog <catalog> --tenant-id <guid> --tenant-code <code> --shard <key> --provider <SqlServer-or-MySql>
dotnet <approved-MigrationHost.dll> migrate --catalog <catalog> --tenant-id <guid> --tenant-code <code> --shard <key> --provider <SqlServer-or-MySql> --approved-migrations <exact-comma-separated-list> --confirm --backup-verified --restore-ready
```

**Stop immediately** for a target/history/hash mismatch, unapproved migration, cross-tenant access, unauthorized writes, duplicate or partial durable data, missing or unreadable protected artifact, or the wrong worker claiming work. **Pause and start rollback triage** on two consecutive failed readiness probes, any infrastructure-caused terminal smoke failure, retries exhausted, a stuck smoke operation beyond the alert limit, or sustained storage, database or API errors. The incident commander and operator classify whether fix-forward or application rollback is appropriate. Keep admissions paused until an approver accepts the recovered state.

1. Block imports at ingress and stop the compatible worker gracefully. Record versions, queue/lease status, commit counters, artifacts and key versions. Preserve logs and the failed state under incident access controls.
2. For application rollback, deploy the verified previous API/frontend and settings with all workers disabled. Leave the additive migration schema in place. Verify supported read paths and authentication. Preserve queued and recoverable operations unchanged. Older workers must remain disabled while UpdateOnly or Upsert operations are queued, or compatibility is unknown.
3. For worker recovery, fix the failure and deploy the compatible build with worker disabled. Verify routing, ready state, protected original workbook and durable row counts. Confirm the former worker has exited and the lease expires naturally. Start only the approved exact-operation worker. Compare counts, audit and expected unique employees/children before admitting more work. Use the same durable operation and original artifact. Avoid resubmission or manual lease/history edits.
4. For schema or data recovery, get a separate incident and restore authorization. Assess writes since the verified recovery point, coordinate catalog, tenant shard, object versions and key ring, prove the chosen restore in isolation, and run the cohort's approved DBA restore procedure and integrity checks. Reconcile tenant routing and the operation ledger before reopening. The exact provider restore command, backup locator and previous production service revision are pending cohort approval. Use the tested procedure tied to that approved record. The SQL Server outbox correction explicitly keeps its schema during application rollback.

## Sign-off record

| Field | Record before approval |
|---|---|
| Release commit, artifacts and trusted digest reference | Pending |
| Approved tenant/provider/catalog/shard scope and co-tenants | Pending |
| Migration list, reviewed DDL, and restored-cohort rehearsal | Pending |
| Backup, restore, key custody, RPO/RTO and DBA evidence | Pending |
| Previous production bundle and rollback evidence | Pending |
| Configuration and alert evidence with role assignments | Pending |
| Operator identity and electronic sign-off | Pending |
| Approver identity and electronic sign-off | Pending |
| Backup/restore and incident owners | Pending |
| Change and approval references | Pending |
| Maintenance window with time zone | Pending |
| Authorized smoke scope and results | Pending |
| Final deployment acceptance and UTC timestamp | Pending |

**Production NO-GO.** Close all pending approval and operational gates before requesting separate deployment authorization.
