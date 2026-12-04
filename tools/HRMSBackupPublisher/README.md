# HRMS Backup Publisher (.NET 8 candidate)

This is a separate synthetic-data-only implementation candidate for the WEB1 recovery gate. It is **not production-approved** and has not connected to MySQL, read credentials, processed HRMS data, or been deployed.

The independent-review package is maintained at `docs/hrms-backup-publisher-independent-review-package.md`. It contains the threat model, residual risks, reviewer checklist, dry-run command, proposed execution gate, acceptance criteria, and stop/cleanup responsibilities. It is not an approval record.

For a solo-developer environment, the package also defines a development-only owner authorization policy. Owner authorization is limited to one synthetic disposable MySQL run and is never independent security approval or production authorization.

## Format and controls

- AES-256-GCM is applied per ordered stream chunk.
- A fresh 256-bit data key is generated per artifact. The key is wrapped with an RSA certificate using RSA-OAEP-SHA256; production custody must be an approved KMS/HSM or separately governed certificate private key.
- The header, backup scope, key reference, chunk sequence, chunk length, ciphertext, nonce derivation, and authenticated terminal count/length record are covered by AEAD authentication.
- A random four-byte package nonce prefix plus a monotonically increasing eight-byte record sequence creates the 96-bit GCM nonce. Sequence reuse or reordering fails verification.
- Restore performs a complete authentication pass before a second decryption pass emits plaintext. Both passes use the same read-only file handle, closing the path-replacement/TOCTOU window between authentication and restore.
- Publication writes to a unique staging directory, refuses overwrite, uses Windows ACL enforcement by default, atomically moves the artifact, and reports cleanup failure.
- `PublishProcessAsync` captures the producer exit code separately from publisher success. A nonzero producer exit raises `ProducerProcessException` with both exit codes, and no artifact is published. Producer stderr is consumed but never emitted by the library.
- `IsolatedMySqlRestoreAdapter` requires an explicit allowlisted target identity, loopback host, non-live port, disposable flag, disabled scheduler/workers, distinct server UUID, distinct datadir, expected database, and owner ID. It authenticates the complete artifact before starting the target import process, then re-verifies during the streaming pass and aborts/cleans up on failure.
- `MySqlSourceInvocation` and `MySqlSourceDumpAdapter` form an explicit source boundary. The adapter uses non-shell `ArgumentList` process launching, clears MySQL credential/endpoint environment overrides, requires an independently verified read-only/TLS identity, streams stdout directly into encryption, and rejects password arguments, broad database selection, and file-output options.
- The source adapter also requires `--skip-comments` and `--skip-triggers`, keeping executable/versioned comments, delimiter changes, and programmable trigger SQL outside the accepted dump shape.
- `MySqlSourceIdentityProbe` performs a bounded, fail-closed `mysql.exe` probe through the same protected login path, endpoint, and `VERIFY_IDENTITY` TLS mode. It verifies `DATABASE()`, `@@hostname`, `@@port`, `@@server_uuid`, `CURRENT_USER()`, and `@@read_only` state, then validates explicit database-scoped read-only grants. `@@read_only` is recorded but is not treated as proof of account least privilege.
- The source probe rejects active roles, role grants, grant-option authority, global/dynamic privileges, and any privilege outside the explicit read-only allowlist. Non-`USAGE` grants must target exactly the approved database. Role/default-role evidence is fail-closed rather than implicitly trusted.

## Synthetic validation

The executable self-test covers round-trip recovery, wrong certificate key, modified ciphertext, truncation, reordered chunks/nonces, cancellation, producer failure, synthetic I/O failure, and cleanup. Run only with synthetic data:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -- --self-test
```

The test harness disables filesystem ACL enforcement only for its disposable synthetic directory. Production publication defaults to strict Windows ACL enforcement and must use a pre-created, fixed local backup root owned by the operator, SYSTEM, and local Administrators.

### Simplified owner-authorization preparation

Run this one command from Windows PowerShell. It checks the operator SID and machine, verifies the protected `D:\HRMS-Synthetic-Test` root and MySQL executable paths, creates a fresh restricted parent scope and free reserved port, leaves the proposed `mysql-data` datadir absent, displays the exact scope, and pauses for the literal confirmation `APPROVE SYNTHETIC SCOPE`. Only after that confirmation does it write the protected 15-minute authorization record. With `-RunDryRun`, it immediately runs the matching disposable CLI dry-run and prints `PASS` or `FAIL`; it never starts MySQL. The future provisioner creates and protects the datadir after the dry-run gate accepts it.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File D:\HRMS\scripts\Prepare-HRMSBackupPublisherOwnerAuthorization.ps1 -RunDryRun
```

Declining the prompt creates no authorization record. The helper uses a unique run directory, so an authorization ID cannot be reused through this procedure; the publisher separately rejects a consumed authorization marker. It never accesses `hrms_anevra01` or `hrms_catalog`, controls `MySQL80`, performs backup/restore, or executes migrations. Under the approved owner-only amendment, this procedure may authorize one local synthetic run after all runtime gates pass; it does not authorize production activity.

For the focused ACL regression only, use `-AclRegressionOnly`; it creates and removes a marker-owned fixture without prompting or creating an authorization record.

## Production prerequisites

Before any deployment or WEB1 use, an independent security review must approve the format, code, certificate/KMS key custody, certificate trust/rotation, private-key recovery, one-key-per-artifact audit, backup-root ACL, source identity binding, producer launcher, isolated MySQL restore adapter, signed evidence, retention, and destruction procedures. The publisher must be built from a reviewed commit, code-signed, hash-pinned, and installed at the separately documented path only after approval.

The source adapter can launch an explicitly allowlisted `mysqldump.exe`, but it does not establish or verify a database session itself. The caller must provide an independently verified read-only identity and protected login-path configuration. No production source path, credentials, or database connection has been used in this repository validation.

## Candidate CLI shape

The CLI uses a certificate thumbprint from the current user's Windows certificate store; it never accepts a private key, password, or raw AES key on the command line. These commands are examples for synthetic/review environments only and must not be used with WEB1 until the gates above pass:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -- encrypt `
  --output <new-artifact-path> --backup-id <unique-id> --source-server-uuid <verified-uuid> `
  --tenant WEB1 --database hrms_web1 --host 127.0.0.1 --port 3306 `
  --certificate-thumbprint <approved-public-certificate-thumbprint> `
  --producer <reviewed-producer> --producer-arg <argument>

dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -- restore `
  --input <artifact-path> --backup-id <expected-id> `
  --certificate-thumbprint <approved-private-certificate-thumbprint> | <isolated-mysql-client>
```

The restore command authenticates the complete artifact before emitting plaintext to stdout. It must be piped only to an already verified disposable target; never redirect it to a plaintext file or the live database.

## Native .NET 8 build gate

The release build must run on a machine with the .NET 8 SDK and targeting pack installed, with package restore from the approved internal source. Do not use a target-framework override as release evidence:

```powershell
dotnet --info
dotnet restore tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj --locked-mode
dotnet build tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-restore
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-build -- --self-test
```

The native .NET 8 gate now passes on this workspace with SDK 8.0.428 and reference pack 8.0.34. Restore, Release build, and synthetic self-test were run against the declared `net8.0` target. This does not constitute production approval.

## Engineering review status

The candidate implementation has been hardened locally to keep the authenticated and decrypting restore passes on one read-only file handle, report producer and publisher exit codes independently, clear credential environment overrides, and stream a validated producer directly into encryption without plaintext staging. Synthetic coverage includes authenticated round-trip and empty streams, partial reads, malformed headers, oversized lengths, ciphertext tampering, truncation, wrong wrapping keys, reordered and duplicate-sequence records, cancellation, failed producer publication, source-policy rejection before launch, wrong UUID/database/user, TLS/process failure, excessive grants, probe timeout, read-write identity rejection, synthetic producer failure, synthetic I/O failure, restore-target rejection, restore completion failure, and cleanup assertions.

This remains **ENGINEERING INCOMPLETE** until the native .NET 8 restore/build/test gate, production MySQL source adapter, independent cryptographic review, approved KMS/HSM or certificate key custody, code signing/hash pinning, and a real disposable-instance restore acceptance are complete. **SECURITY APPROVAL PENDING.** No WEB1 or ANEVRA01 backup/restore was executed.

## Isolated restore procedure

Before starting `mysql.exe`, the isolated restore adapter performs a complete artifact authentication pass and a second authenticated pass through a non-persisting SQL safety validator. The validator rejects database creation/drop/alteration, `USE`, account/grant changes, global/persistent settings, plugin installation, external file loading, `SOURCE`, stored-procedure calls, and qualified identifiers outside the approved target database. Only after this pass succeeds is the target import process started. SQL rewriting is never attempted.

The validator is intentionally conservative and is not a general MySQL parser. The approved dump shape excludes comments, triggers, routines, events, and delimiter-based programmable SQL. Versioned/executable comments and delimiter changes are rejected. Constructs split by unusual comments or encoded through future MySQL syntax require independent parser review; until then, restore remains fail-closed.

## MySQL source adapter procedure

`MySqlSourceDumpAdapter` is the source-process boundary. Before calling it, an independently verified read-only session must establish the exact host, port, database, server UUID, login identity, read-only privilege, and TLS certificate identity. The supplied `MySqlSourceAdapterPolicy` must pin those values and the exact approved `mysqldump.exe` path.

The adapter validates `--single-transaction`, `--quick`, `--skip-comments`, `--skip-triggers`, exact `--host`, `--port`, `--login-path`, `--ssl-mode=VERIFY_IDENTITY`, and one final exact database argument. It rejects passwords, `--databases`, `--all-databases`, result-file options, and mismatched identity. It starts the producer with `UseShellExecute=false` and `ArgumentList`, removes MySQL credential/endpoint environment overrides, drains stderr without retaining or emitting it, and streams stdout directly into the authenticated publisher. Cancellation, nonzero producer exit, partial output, and process failure leave no committed artifact.

The probe is an execution boundary, not an authorization record. Production deployment must independently approve the query set, grant-policy allowlist, TLS trust configuration, protected login path, server-UUID evidence, and retention of non-secret evidence. The current probe and fake-process tests are synthetic only.

The production adapter must provision the disposable MySQL instance before calling `RestoreAsync`; provisioning itself must be separately reviewed. The target identity probe must return the exact configured instance ID, loopback host, non-live port, disposable database name, distinct server UUID, datadir, owner ID, disabled event scheduler, and disabled application workers. Any missing, ambiguous, production-like, or mismatched field is rejected. The adapter performs a complete authentication pass before `StartImportAsync`, then streams the second verified pass to the target's stdin and requires a successful import exit code. It calls `AbortAndCleanupAsync` on any post-start failure.

The current source includes a real process-launch boundary and synthetic producer implementation in the self-test. Production still requires independent review of the MySQL identity probe, TLS/login-path setup, schema/table verification, dump option set, and disposable cleanup adapter; none may be pointed at WEB1 without approval.

The synthetic self-test publishes an authenticated SQL fixture containing tables, primary/unique/index definitions, a foreign key, and deterministic rows; validates it before fake isolated import; and compares SHA-256 payloads. It also rejects unsafe cross-schema SQL and executable comments before any target import starts. MySQL 8 executables are installed locally, but no disposable MySQL instance was started, so server-side row counts, `CHECK TABLE`, constraint enforcement, and no-write-outside-target evidence remain unverified.

Real disposable-instance acceptance remains blocked. The local MySQL executables are present, but no approved disposable listener was detected on the reserved ports and no instance identity was established. The existing `MySQL80` service was not started, stopped, or reconfigured.

The supported disposable CLI is dry-run gated:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-build -- --disposable-mysql-integration-test `
  --dry-run true --synthetic-only true --test-root <existing-restricted-temp-root> `
  --datadir <new-child-datadir> --live-datadir <verified-live-datadir> `
  --port 34060 --instance-id <synthetic-instance-id> --database <hrms_restore_name> `
  --owner-id <operator-owner-id> --base-dir "C:\Program Files\MySQL\MySQL Server 8.0" `
  --mysql-bin "C:\Program Files\MySQL\MySQL Server 8.0\bin" `
  --live-server-uuid <verified-live-server-uuid>
```

The command validates the plan and never starts MySQL. The implemented execution branch is separately gated by `--start-disposable true`, the exact `SYNTHETIC-DISPOSABLE-MYSQL-TEST` token, `--synthetic-fixture true`, and a fresh protected owner authorization; no ad-hoc launcher or external artifact is accepted.

Execution boundary review found and corrected: cleanup validates the ownership marker and expected executable identity before terminating the owned server; protected option files must be new and inside the disposable datadir; datadir/live-datadir nesting, reparse ancestors, executable paths, and base-directory boundaries are rejected; and execution authorization is separate from `--synthetic-only`. The implemented branch additionally requires explicit startup and synthetic-fixture switches, a fresh owner record, final port/datadir revalidation, bounded utility processes, and audit hashes. These controls were exercised by the completed synthetic integration.

The provisioner now contains a disposable-only TLS/client-option-file path: it generates an ephemeral CA and localhost/127.0.0.1 server certificate, configures `require_secure_transport=ON` with the generated PEM files, writes separate ACL-protected temporary client option files under the owned datadir, and creates separate database-scoped source and restore accounts. Passwords are never passed through arguments, environment variables, logs, or unrestricted files; every client invocation explicitly enforces `VERIFY_IDENTITY`. Source grants are `SELECT, SHOW VIEW, TRIGGER`; restore grants are limited to the synthetic database DDL/DML/index/reference operations and do not include `GRANT OPTION` or global privileges. The implementation has not been executed against MySQL in this workspace; certificate, UUID, and grant evidence therefore remain unverified.

## Windows disposable-instance procedure

`WindowsMySqlIsolatedInstanceProvisioner` is the lifecycle boundary for the narrowly gated synthetic execution path. It accepts an explicit `WindowsMySqlProvisioningOptions` record and rejects non-loopback hosts, ports outside `34060..34999`, production-like names/paths, existing datadirs, missing MySQL executables, and ambiguous ownership. It creates a new marker-owned datadir, applies exact Windows ACLs, runs `mysqld.exe --initialize-insecure` only against that new directory, starts a direct child `mysqld.exe` with `event-scheduler=OFF`, creates dedicated local credentials in ACL-protected temporary option files, and records no credential in arguments, environment, or diagnostics. Cleanup requires the matching ownership marker and only terminates the owned child process before deleting the disposable datadir. It never controls the `MySQL80` service.

The future operator flow is:

1. Obtain written approval for the exact instance ID, loopback host, disposable port, database name, datadir, owner ID, MySQL executable hashes, and live server UUID/data directory.
2. Construct options using a new empty path such as `hrms_restore_<change-id>`; do not use `hrms_web1`, `hrms_catalog`, the live datadir, port `3306`, or the MySQL80 service.
3. Provision the target and verify the returned server UUID, event scheduler state, datadir, owner marker, process identity, and port.
4. Run `IsolatedMySqlRestoreAdapter.RestoreAsync`. It authenticates the complete artifact before calling `StartImportAsync`; the second pass streams directly into `mysql.exe` through the protected credential file.
5. Verify schema/table inventory, migration history, operation counters, exact target IDs, and import exit code. On any failure call `AbortAndCleanupAsync`; retain evidence if cleanup fails and escalate.

The backup stream used for this restore must be schema-only for the disposable database: `mysqldump` must not include `--databases hrms_web1`, because that emits a `CREATE DATABASE hrms_web1` statement and conflicts with the production-name rejection. The source adapter must use the reviewed schema-only dump shape and record that fact in evidence; no SQL rewrite is permitted without separate review.

The owner-authorized synthetic disposable integration was completed on 2026-11-24. It used authorization `143b99ab-b4f2-414d-8d77-d7a1546fcd9e`, instance `hrms-synthetic-20261124130000`, database `hrms_restore_synthetic_20261124130000`, and port `34060`; the real disposable MySQL backup/restore path completed with `PASS` and marker-verified cleanup `PASS`. The retained audit is `D:\HRMS-Synthetic-Test\owner-run-20261124130000-3c23f0e3\synthetic-integration-audit.jsonl`; it records SHA-256 evidence for `mysqld.exe`, `mysql.exe`, `mysqladmin.exe`, the synthetic artifact, and the cleaned owned target. This is synthetic engineering evidence only and is not production ANEVRA01 backup, restore, migration, or approval evidence.

## Security-review checklist

- [ ] Independent cryptography review confirms AES-GCM record/AAD format, nonce construction, bounds, and key wrapping.
- [ ] Independent key-custody owner approves KMS/HSM or certificate private-key storage, recovery, rotation, revocation, and destruction.
- [ ] Certificate has approved EKU/policy, RSA strength, validity, thumbprint pinning, and private-key ACL/HSM enforcement.
- [ ] MySQL source adapter proves TLS identity, read-only privilege, exact database/tenant route, DDL-free snapshot window, and producer exit status; the local adapter policy and synthetic launcher tests are not production evidence.
- [ ] No password, raw key, credential, plaintext dump, or producer stderr can enter arguments, logs, evidence, crash dumps, or telemetry.
- [ ] Protected root and staged/final artifact ACLs are exact and non-inherited; overwrite and reparse-point tests pass.
- [ ] Tamper, truncation, reordering, duplicate-sequence/nonce, oversized-length, empty-stream, partial-read/write, cancellation, disk-full, producer failure, and cleanup-failure tests pass.
- [ ] Restore authenticates the full artifact before output, uses a distinct disposable target, and has tested cleanup on every failure.
- [ ] Code is reviewed, signed, hash-pinned, deployed from a reproducible build, and accompanied by signed evidence and retention approval.

Passing the self-test does not satisfy these gates and does not authorize WEB1 use.

## Owner-controlled synthetic authorization

The disposable test gate accepts a protected JSON authorization record only outside the repository. The record is bound to the current Windows user SID and machine, exact synthetic database, test root, datadir, approved port, instance ID, cleanup owner, synthetic-only purpose/scope, and a short UTC expiry. A GUID authorization ID is consumed through an atomic marker and cannot be replayed. The validator rejects reparse-linked files, malformed or expired records, scope mismatches, ACLs containing inherited or unauthorized rules, and production-like paths or databases. Audit output contains only the authorization ID, scope, instance, outcome, and cleanup result.

The owner action for one approved local test is to create that record outside source control with restricted ACLs and then provide it with `--owner-authorization-file`; execution additionally requires explicit owner risk acceptance and the exact synthetic startup switches. Owner authorization is limited to one synthetic disposable run and is not independent security approval, production approval, key-custody approval, or permission to access ANEVRA01 or `hrms_catalog`. Independent security review remains mandatory for production or broader use.

The self-test fixture provisions its newly created directory and files with `icacls.exe /inheritance:r` and explicit grants for the current SID, `SYSTEM`, and `Administrators`, then runs the same strict validator. If inherited entries remain, the test fails closed. The fixture never changes an existing operator directory, MySQL80 path, or production resource.

### Operator-verified self-test (2026-11-24)

The full self-test was executed successfully from Windows PowerShell in the operator context. The native file ACL fixture passed, the owner-authorization ACL fixture completed, and the synthetic publisher tests passed. Exit code was `0`. This verifies the local synthetic and ACL fixtures only; it is not evidence of a MySQL connection, backup, restore, migration, or production authorization.

ACL subprocesses drain stdout and stderr concurrently, enforce a 15-second timeout, and terminate only the owned child process tree on timeout. After termination, stream draining is itself bounded to two seconds, preventing a second deadlock in timeout cleanup. Inheritance removal and grant application are separate, progress-labeled operations. The self-test includes a bounded hanging-process regression.

File ACL fixture provisioning no longer invokes `icacls.exe`. It first verifies the JSON file is closed, then uses native .NET `FileSecurity` to replace the test file ACL and runs the same strict validator. Directory provisioning retains the bounded `icacls.exe` path. This removes the file-specific grant hang without weakening production validation.

An operator-verified fixture parent may be supplied at `D:\HRMS-Synthetic-Test` when its ACL is protected, non-reparse, and contains exactly those three principals. `BUILTIN\Administrators` is an acceptable directory owner for this test because authorization is bound to the current owner SID and the ACL, not to the directory owner name. The fixture creates a unique child and removes only that child during cleanup.

### Supported owner-authorization creation procedure

Create the record only after choosing a new child directory and reserved port for this one run. Use the exact values that will be passed to the CLI; do not hand-edit a record after creation. The JSON schema is the `OwnerAuthorizationRecord` constructor order: `Approved`, `AuthorizationId`, `OwnerSid`, `MachineName`, `Purpose`, `Scope`, `TestRoot`, `DataDirectory`, `Port`, `InstanceId`, `Database`, `ExpiresUtc`, and `CleanupOwner`.

From Windows PowerShell, in the operator context, use a protected existing parent such as `D:\HRMS-Synthetic-Test`, create one unique child, and verify the parent and child are non-reparse and restricted before writing the record:

```powershell
$testRoot = 'D:\HRMS-Synthetic-Test\run-20261124-01'
$dataDir = Join-Path $testRoot 'mysql-data'
$authPath = Join-Path $testRoot 'owner-authorization.json'
$port = 34060
$instanceId = 'hrms-synthetic-20261124-01'
$database = 'hrms_restore_synthetic_20261124'
$ownerId = "$env:COMPUTERNAME\$env:USERNAME"
$ownerSid = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
icacls.exe $testRoot /inheritance:r /grant:r "$ownerSid`:(OI)(CI)F" 'SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' | Out-Host
if ((Get-Item $testRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Test root is reparse-linked.' }
New-Item -ItemType Directory -Path $dataDir | Out-Null
$record = [ordered]@{
  Approved = $true
  AuthorizationId = [guid]::NewGuid().ToString()
  OwnerSid = $ownerSid
  MachineName = $env:COMPUTERNAME
  Purpose = 'synthetic-disposable-mysql-test'
  Scope = 'synthetic-only'
  TestRoot = (Resolve-Path $testRoot).Path
  DataDirectory = (Resolve-Path $dataDir).Path
  Port = $port
  InstanceId = $instanceId
  Database = $database
  ExpiresUtc = [DateTimeOffset]::UtcNow.AddMinutes(15).ToString('O')
  CleanupOwner = $ownerId
}
$record | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $authPath -Encoding UTF8 -NoNewline
icacls.exe $authPath /inheritance:r /grant:r "$ownerSid`:F" 'SYSTEM:F' 'BUILTIN\Administrators:F' | Out-Host
icacls.exe $authPath
```

The operator must confirm the final ACL output has no inherited entries and only the current SID, `SYSTEM`, and local `Administrators` with full control. The authorization file must remain outside the repository, contain no secret, expire shortly (15 minutes is the proposed maximum), and be destroyed with the run directory after evidence retention is complete. The publisher performs the authoritative ACL, scope, expiry, machine/SID, reparse, and one-time-consumption checks; a record that fails any check must not be repaired in place.

### Proposed single-run scope and execution command

The proposed run is synthetic-only, loopback-only, one disposable database (`hrms_restore_synthetic_20261124`), one new datadir under the protected test root, one reserved port in `34060..34063`, a new instance ID, disabled scheduler/workers, ephemeral TLS material, and dedicated database-scoped accounts. The cleanup owner is the operator who created the record. The run must consume the authorization immediately before provisioning; the consumed marker and sanitized audit record are retained until the approved evidence-retention point.

After the execution gate is explicitly enabled in a reviewed change, the exact command shape for the above record is:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-build -- --disposable-mysql-integration-test `
  --dry-run false --synthetic-only true --start-disposable true --synthetic-fixture true `
  --test-root 'D:\HRMS-Synthetic-Test\run-20261124-01' `
  --datadir 'D:\HRMS-Synthetic-Test\run-20261124-01\mysql-data' `
  --live-datadir 'D:\HRMS-Synthetic-Test\run-20261124-01\live-datadir-sentinel' `
  --port 34060 --instance-id 'hrms-synthetic-20261124-01' --database 'hrms_restore_synthetic_20261124' `
  --owner-id "$env:COMPUTERNAME\$env:USERNAME" --base-dir 'C:\Program Files\MySQL\MySQL Server 8.0' `
  --mysql-bin 'C:\Program Files\MySQL\MySQL Server 8.0\bin' `
  --live-server-uuid 'synthetic-live-server-sentinel' `
  --execution-authorization 'SYNTHETIC-DISPOSABLE-MYSQL-TEST' `
  --owner-authorization-file 'D:\HRMS-Synthetic-Test\run-20261124-01\owner-authorization.json'
```

Before execution, verify the Release binary hash, MySQL executable hashes, test-root ACL, free reserved port, exact authorization values, and absence of any production path/database/UUID in the command. During execution, require evidence of the owned child `mysqld.exe`, loopback/TLS identity, generated marker, disabled scheduler/workers, separate grants, successful artifact authentication/import, and no writes outside the test root. On any failure, stop, call the owned-target cleanup path, preserve sanitized evidence, and do not retry with the same authorization. Afterward verify target schema/table counts and constraints, then confirm the owned process is gone, the port is free, the datadir is removed only by marker-verified cleanup, and the authorization/audit evidence is retained or destroyed according to the documented retention decision.

The owner-authorized execution branch is complete for synthetic integration. It consumed the one-time authorization immediately before `ProvisionAsync`, provisioned only the revalidated plan, generated an in-process synthetic artifact with an ephemeral certificate, ran the reviewed TLS/option-file restore flow, and completed marker- and executable-identity-verified cleanup. It did not accept external artifacts or production keys and did not access ANEVRA01, `hrms_catalog`, `MySQL80`, or migrations. Do not repeat this completed synthetic test.

### Owner-authorized synthetic execution path

The completed synthetic execution used `--dry-run false`, `--synthetic-only true`, `--start-disposable true`, `--synthetic-fixture true`, the exact execution token, and a fresh protected owner authorization. It used the existing direct-child `mysqld.exe` provisioner, ephemeral TLS, protected option files, database-scoped grants, authenticated two-pass restore, and marker-verified cleanup. Missing, expired, replayed, SID/machine/cleanup-owner mismatched, or scope-mismatched records fail before startup. Synthetic integration testing is COMPLETE.

The execution audit records SHA-256 hashes for `mysqld.exe`, `mysql.exe`, and `mysqladmin.exe`, plus the generated synthetic artifact hash. Paths are required to remain under the fixed MySQL installation and non-reparse. These hashes are evidence for operator review; a file replacement between hashing and process creation remains a residual Windows filesystem TOCTOU risk and requires independent operational control or stronger deployment pinning before approval.

### Owner-readable synthetic acceptance checklist

- [ ] Fresh owner record was created outside the repository and expires within 15 minutes.
- [ ] SID, machine, cleanup owner, test root, absent datadir, loopback port, instance ID, and synthetic database exactly match the command.
- [ ] Release binary and all three fixed-path MySQL executable hashes were recorded and reviewed.
- [ ] Execution output proves the direct child process, loopback TLS `VERIFY_IDENTITY`, disabled scheduler/workers, protected login file, database-scoped grants, and synthetic-only artifact.
- [ ] Restore checks prove authenticated two-pass verification, expected tables/rows/keys/foreign key, and no writes outside the disposable database.
- [ ] Success or failure audit is protected; cleanup proves the owned process is gone, the port is free, and only the marker-owned datadir was removed.
- [ ] `MySQL80`, ANEVRA01, `hrms_catalog`, employee data, production keys, backups, and migrations were not touched.
