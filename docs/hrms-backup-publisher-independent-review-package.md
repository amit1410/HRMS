# HRMS Backup Publisher — Independent Review Package

Status: **ENGINEERING REVIEW PACKAGE — NOT PRODUCTION APPROVED**
Repository: `D:\HRMS`
Component: `tools/HRMSBackupPublisher`
Target framework: `net8.0`

## Scope and evidence boundary

This package covers the disposable MySQL integration harness, encrypted publisher, source identity probe, isolated restore adapter, TLS material generation, protected login-path handling, and cleanup controls.

No live ANEVRA01 or `hrms_catalog` connection, production backup, migration, or disposable MySQL startup was performed. The package is a review aid, not independent approval.

Verified engineering evidence:

- Native .NET 8 Release build: PASS.
- Synthetic publisher/restore tests: PASS.
- Synthetic SQL-fixture validation and deterministic checksum tests: PASS.
- Disposable CLI dry-run: PASS.
- `git diff --check`: PASS.
- MySQL 8 executables present.
- Existing `MySQL80` service was not started, stopped, modified, or reconfigured.

Current implementation note: `ValidateExecutionGate` requires `--dry-run false`, `--synthetic-only true`, the explicit `--start-disposable true` switch, and the literal development-only marker `SYNTHETIC-DISPOSABLE-MYSQL-TEST`. Under the approved Development-only Synthetic Authorization Amendment, the sole owner may authorize one narrowly scoped local synthetic run without independent signoff. Actual execution remains blocked pending a fresh protected owner authorization and all final preflight checks. The literal marker is not an approval record and must not be treated as independent security approval.

## Solo-developer development authorization policy

Because Anevra Technology has one founder who controls the development environment, the environment owner may authorize one narrowly scoped synthetic test under the approved Development-only Synthetic Authorization Amendment. This is owner authorization only; it is not independent security approval and must never be represented as such.

### Authority the environment owner may exercise

- Authorize one disposable MySQL test on the named development machine.
- Approve the synthetic test root, datadir, loopback port, instance ID, synthetic database, execution window, and cleanup owner.
- Confirm that no employee/customer data, ANEVRA01, `hrms_catalog`, production credentials, production keys, or HRMS migration command is in scope.
- Review sanitized test evidence and confirm cleanup completion.

### Authority explicitly excluded

Owner authorization cannot approve or enable:

- Production or staging backups, restores, migrations, or database grants.
- ANEVRA01 or `hrms_catalog` access.
- Production encryption keys, KMS/HSM custody, certificate trust, or key rotation.
- Code-signing or production deployment.
- The production `MigrationHost` allowlist or approval configuration.
- Any use of real employee or customer data.

### Proposed auditable owner gate

The current development-only execution build requires an owner authorization record supplied from a protected local file outside source control. The record contains only non-secret scope data: owner Windows SID, machine identifier, purpose `synthetic-disposable-mysql-test`, instance ID, datadir, port, database, live UUID/datadir reference, start/expiry window, cleanup owner, and an owner decision. The harness verifies the file ACL, exact scope match, expiry, synthetic database naming, loopback endpoint, and one-time execution identifier immediately before startup. It rejects production names, paths, UUIDs, endpoints, and any scope mismatch. The literal CLI marker remains only a local gate; it is not sufficient evidence of independent approval by itself.

The owner record should be retained with sanitized evidence, then invalidated or moved to a restricted audit location after the run. It must contain no password, private key, login-path content, ciphertext key, or employee data. This gate must remain separate from all production approval configuration.

### Residual risk of founder-authorized testing

There is no separation of duties: the same person can author code, approve the local test, and inspect results. This leaves residual risks of confirmation bias, accidental scope expansion, compromised local credentials, inadequate review of cryptographic/parser behavior, and incomplete recovery evidence. Synthetic-only isolation, loopback binding, explicit disposable ownership, no production paths, and independent production review reduce but do not eliminate those risks.

### Approved Development-only Synthetic Authorization Amendment

The sole developer and owner may authorize one synthetic-only disposable MySQL test on the named local development machine without independent signoff. This exception does not waive any runtime control: protected owner authorization outside the repository, current SID and machine binding, exact scope, maximum 15-minute expiry, restricted non-inherited ACLs, fresh Release and MySQL executable hashes, loopback-only endpoint, TLS `VERIFY_IDENTITY`, synthetic fixture only, database-scoped grants, final pre-start revalidation, one-time authorization consumption, and marker- and executable-identity-verified cleanup remain mandatory.

This amendment applies only to the one local synthetic test scope. It does not authorize production or staging backup/restore, migrations, ANEVRA01, `hrms_catalog`, `hrms_web1`, `MySQL80` service changes, production credentials or keys, employee/customer data, code signing, deployment, or any production approval activity. Independent security review remains mandatory for production, staging, broader scope, deployment, key custody, and operational use. This amendment was approved by the sole owner in the controlling task request; no independent security review is claimed.

## Threat model

| Threat | Existing mitigation | Residual risk / reviewer focus |
|---|---|---|
| Accidental ANEVRA01 or catalog access | Synthetic-only gate, production database-name rejection, explicit database/host/UUID policy, loopback target requirements | The execution gate must be independently approved and must revalidate identity immediately before startup and restore. |
| Wrong MySQL process termination | Owned child-process lifecycle, executable-path validation, marker validation before cleanup, process identity checks | PID reuse and privileged inspection failures require fail-closed behavior and retained evidence. |
| Datadir deletion or corruption | New datadir requirement, owner marker, test-root containment, reparse checks, cleanup ownership checks | Reviewer must test junctions, interrupted startup, and cleanup failure without touching live paths. |
| Path traversal or junction/reparse redirection | Full-path canonicalization, root containment, live-datadir separation, reparse rejection | Windows ACL and all existing ancestor paths require independent verification. |
| Credential/private-key exposure | No command-line passwords, protected login paths, environment cleanup, restricted PEM/login-file ACLs, stderr suppression | `mysql_config_editor` behavior and ACLs must be verified on the target Windows host. |
| Port ownership changes | Reserved loopback range and bind/release preflight | Port availability is race-prone; execution must bind/revalidate immediately before launch and fail closed on any collision. |
| SQL outside target database | Full artifact authentication before import, non-persisting SQL safety pass, target database validation, conservative rejection of administrative SQL | The SQL filter is not a complete MySQL parser. Versioned comments, delimiter tricks, unusual comment splitting, and future syntax require parser review or continued rejection. |
| Partial restore | Two-pass authentication, direct streaming, import exit-code validation, target cleanup on failure | Real MySQL interruption and recovery evidence remains outstanding. |
| Cleanup failure | Ownership marker and process executable checks; cleanup refuses ambiguous ownership | Cleanup failures must preserve sanitized evidence and trigger operator escalation; never retry against ambiguous paths. |

## Component review checklist

Independent reviewer must inspect and record commit/file hashes for:

- [ ] `Program.cs` command dispatch and argument parsing.
- [ ] `DisposableIntegrationHarness.cs` dry-run and execution-gate validation.
- [ ] `WindowsMySqlIsolatedInstance.cs` provisioning, TLS files, login paths, grants, process lifecycle, and cleanup.
- [ ] `MySqlSourceInvocation.cs` source identity probe, grant policy, and producer launch.
- [ ] `IsolatedMySqlRestoreAdapter.cs` authentication-before-import ordering and cleanup.
- [ ] `MySqlRestoreSafetyValidatorStream.cs` accepted dump shape and parser limitations.
- [ ] `Program.cs` synthetic fixtures and negative tests.
- [ ] README and readiness-document evidence statements.

## Independent reviewer handoff checklist

This checklist is an evidence request, not an approval. Empty reviewer fields must remain empty until the reviewer independently verifies the item. No reviewer identity, signature, approval, or execution authorization is asserted by this package.

### Implementation and test evidence

| Review area | Current code reference | Evidence status / reviewer action |
|---|---|---|
| Execution dispatch and fail-closed switches | `tools/HRMSBackupPublisher/Program.cs:27-30,53-70,74-103` | Execution branch is implemented but unexecuted. Confirm `--dry-run false`, `--synthetic-only true`, `--start-disposable true`, `--synthetic-fixture true`, protected owner authorization, final revalidation, and cleanup/audit behavior. |
| Scope, path, port, and datadir isolation | `DisposableIntegrationHarness.cs:16-45`; `WindowsMySqlIsolatedInstance.cs:33-48` | Dry-run and negative authorization/path/port tests are reported PASS. Confirm loopback-only addressing, reserved disposable port range, new datadir, live-datadir separation, reparse rejection, and production-name rejection. |
| Windows process and filesystem isolation | `WindowsMySqlIsolatedInstance.cs:52-76,106-137`; `OwnerAuthorization.cs:29-50` | Confirm direct-child process ownership, bounded utility execution, ACL validation, SID/machine binding, one-time consumption, and fail-closed behavior on ambiguous ownership. |
| MySQL executable integrity | `Program.cs:114-126`; `WindowsMySqlIsolatedInstance.cs:44-46` | Last reported snapshot is recorded below; fresh pre-execution hashes are still required. Confirm fixed paths, non-reparse files, release-binary hash, and operational control for hash-to-launch replacement risk. |
| TLS `VERIFY_IDENTITY` | `WindowsMySqlIsolatedInstance.cs:98-103,147-150`; `Program.cs:99-100` | Synthetic TLS material is generated in the disposable datadir and client probes request `VERIFY_IDENTITY`. No live startup evidence exists. Reviewer must verify SAN/CA/hostname behavior on the target Windows host. |
| Protected login paths | `WindowsMySqlIsolatedInstance.cs:153-158` | Confirm new `MYSQL_TEST_LOGIN_FILE` storage under the disposable datadir, protected ACLs, no password in arguments/diagnostics, separate source and restore paths, and no overwrite of an existing file. |
| Database-scoped grants | `WindowsMySqlIsolatedInstance.cs:153-158`; `MySqlSourceInvocation.cs` | Code requests separate source and restore accounts with database-scoped privileges. Reviewer must verify no roles, dynamic/global privileges, or `GRANT OPTION`, and confirm least privilege against actual MySQL output during the approved run. |
| Encryption and authenticated restore | `Program.cs:82-90`; `IsolatedMySqlRestoreAdapter.cs:36-57`; `MySqlRestoreSafetyValidatorStream.cs:7-10,42-56` | Synthetic authenticated artifact and deterministic SQL fixture tests are reported PASS. Confirm complete authentication before import, two-pass verification, key-wrapping review, truncation/tamper rejection, and no plaintext staging. |
| SQL restore validation | `IsolatedMySqlRestoreAdapter.cs:40-57`; `MySqlRestoreSafetyValidatorStream.cs:7-10,51-56` | Conservative validator and unsafe-SQL negative tests are reported PASS. Confirm parser limitations are acceptable or require a reviewed dump/parser restriction. |
| Shutdown and marker-verified cleanup | `WindowsMySqlIsolatedInstance.cs:79-92`; `Program.cs:95-109` | Confirm executable identity before termination, matching ownership marker before deletion, cleanup on success/failure, preserved sanitized diagnostics, and no retry against an ambiguous target. |

### Executable hash evidence

The following values are the last reported snapshot from the owner-risk-acceptance record, not fresh approval evidence. Fresh hashes must be captured and reviewed immediately before any authorized execution; no hash is to be treated as current solely because it appears here.

| Executable | Fixed path | Last reported SHA-256 | Fresh status |
|---|---|---|---|
| `mysqld.exe` | `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqld.exe` | `1C40B282F3DEFE814926ABB3256790E936B82B62107B1B601EB5B20A5364C366` | PENDING |
| `mysql.exe` | `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe` | `DB5440EA2E7F27A1F5DE1C1DA04AD5480DAD4832804E884F75BC2957F4D8E814` | PENDING |
| `mysqladmin.exe` | `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqladmin.exe` | `DE9C808079466C19906BC7F834130D432495ED489509DABEBECB03CFB749A61C` | PENDING |
| `mysql_config_editor.exe` | `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql_config_editor.exe` | `739B2C9A9F1DC029E0F75B1EE5C09FD305ABB105EB77422251CA6BF46D56735C` | PENDING |

### Residual risks requiring explicit disposition

- Executable replacement between hashing and process creation remains a Windows filesystem TOCTOU risk; hashes are evidence, not immutable process pinning.
- Port availability can change after the preflight probe; the provisioner rechecks immediately before initialization and launch, but the reviewer must assess the remaining race.
- The SQL validator is intentionally conservative and is not a complete MySQL parser; unusual comments, future syntax, delimiters, and parser gaps require continued rejection or separate parser review.
- Founder-controlled owner authorization has no separation of duties and does not substitute for independent security review.
- Real server-side TLS, grant, UUID, schema, constraint, row-count, and cleanup evidence is outstanding because the execution branch has not been invoked.

### Approval boundary

Approval of one narrowly scoped synthetic local test, if granted, is limited to the named machine, owner, test root, datadir, loopback port, instance ID, synthetic database, execution window, and cleanup owner. It does not authorize production or staging backup/restore, migrations, ANEVRA01, `hrms_catalog`, `MySQL80` service changes, production credentials or keys, code signing, deployment, or any use of employee/customer data. Production deployment requires a separate production security, key-custody, release, and operational approval process.

### Reviewer decision

Reviewer identity: ______________________________________________
Reviewer role / authority: ______________________________________
Review date (UTC): ______________________________________________

Decision — select one:

- [ ] **APPROVE** one synthetic local execution window, subject to the listed scope and conditions.
- [ ] **REJECT** synthetic execution.
- [ ] **REQUEST CHANGES** before any execution decision.

Conditions / required changes: __________________________________
External authorization reference: _______________________________
Reviewer signature / system record: ______________________________

## Independent security signoff requirements for production or broader use

The following must be approved independently; self-review and passing tests do not satisfy them:

- [ ] Windows process and filesystem security review.
- [ ] MySQL 8 TLS certificate, SAN, CA trust, and `VERIFY_IDENTITY` review.
- [ ] `mysql_config_editor` protected login-path behavior and ACL review.
- [ ] Source-account grant policy review, including roles, dynamic privileges, and grant options.
- [ ] Restore-account grant policy review.
- [ ] Cryptographic format and key-custody review.
- [ ] SQL safety-validator/parser review.
- [ ] Code signing, reproducible build, release hash, and deployment-path review.
- [ ] Retention, recovery, and destruction approval.
- [ ] Explicit authorization for production, staging, or any broader-than-owner-only synthetic scope.

## Proposed synthetic integration authorization procedure

Do not invent or register an approval token in source control. The reviewer/owner must provide a separately recorded authorization reference outside this repository, then supply the exact approved value to the operator through the controlled change process.

Before any execution:

1. Capture the current `MySQL80` service state, process identity, port, server UUID, and datadir without changing it.
2. Confirm the proposed test root is restricted to the operator and is not a reparse point.
3. Confirm the proposed datadir does not exist and is contained under the test root.
4. Confirm the proposed port is free immediately before startup.
5. Confirm the live server UUID/datadir values are independently recorded.
6. Run the dry-run command and archive its sanitized output.
7. For the approved owner-only synthetic exception, record the owner decision and create the fresh protected owner authorization. Independent reviewer signoff remains required for production, staging, deployment, key custody, or broader scope.
8. Re-run all preflight checks immediately before provisioning.

### Blank authorization record — for independent reviewer completion

This template intentionally contains no signature, token, approval ID, or decision.

```text
Reviewer identity: ______________________________________________
Reviewer role / authority: ______________________________________
Review date (UTC): ______________________________________________
Decision: [ ] APPROVE SYNTHETIC WINDOW   [ ] REJECT   [ ] CONDITIONAL
Scope: _________________________________________________________
Test root: _____________________________________________________
Datadir: _______________________________________________________
Port: __________________________________________________________
Synthetic database: ____________________________________________
Instance ID: ___________________________________________________
Expiration / execution window: _________________________________
Conditions: ____________________________________________________
External authorization reference: ______________________________
Reviewer signature / system record: ____________________________
```

## Exact dry-run command

Replace angle-bracket placeholders only through the controlled operator procedure. This command must not start MySQL:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-build -- `
  --disposable-mysql-integration-test `
  --dry-run true `
  --synthetic-only true `
  --test-root <restricted-temp-root> `
  --datadir <new-child-datadir> `
  --live-datadir <verified-live-datadir> `
  --port 34060 `
  --instance-id <synthetic-instance-id> `
  --database <hrms_restore_name> `
  --owner-id <operator-owner-id> `
  --base-dir "C:\Program Files\MySQL\MySQL Server 8.0" `
  --mysql-bin "C:\Program Files\MySQL\MySQL Server 8.0\bin" `
  --live-server-uuid <verified-live-server-uuid>
```

## Proposed execution command shape — NOT APPROVED

The current build contains the real execution branch, but this command is not approved for use until the owner-only amendment has been applied to the exact local scope and all final checks pass. The operator command must retain all dry-run identity/path values and use the fresh protected owner authorization:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -c Release --no-build -- `
  --disposable-mysql-integration-test `
  --dry-run false `
  --synthetic-only true `
  --start-disposable true `
  --synthetic-fixture true `
  --execution-authorization SYNTHETIC-DISPOSABLE-MYSQL-TEST `
  --owner-authorization-file <protected-owner-authorization-file> `
  ...the same explicit identity, path, port, and ownership arguments...
```

The protected owner record remains outside source control. The fixed CLI marker is not an independent approval reference. No production approval ID, credential, key, or employee data belongs in this command or repository.

## Decisions required before enabling disposable execution

## Implemented owner authorization validation

The current implementation includes a protected owner authorization record outside source control. Validation binds the record to the current Windows SID and machine, exact synthetic scope, database, test root, datadir, port, instance ID, expiry, and cleanup owner. It rejects replayed or malformed records, modified records, unsafe paths, reparse-linked files, and ACLs that are not restricted to the operator, SYSTEM, and Administrators. Consumption is atomic and produces sanitized audit evidence only. The synthetic execution branch is implemented but unexecuted. Under the approved owner-only amendment, actual execution remains blocked pending fresh owner authorization and final preflight checks; independent review remains required for production or broader use.

The self-test suite covers missing, expired, wrong-SID, wrong-machine, wrong-database, wrong-port, replayed, malformed-ACL, and cleanup-marker mismatch cases. The verified Windows operator run passed the ACL-positive fixture using the protected `D:\HRMS-Synthetic-Test` root. The fixture fails closed if that root is unavailable or unwritable and never substitutes an inherited or unrestricted temporary directory.

The fixture now provisions only newly created test resources with `icacls.exe /inheritance:r` and explicit grants for the current SID, `SYSTEM`, and `Administrators`, followed by the production validator. It does not alter existing directories or MySQL resources. The self-test requires the verified `D:\HRMS-Synthetic-Test` root and fails closed if that root is missing or not writable; it never falls back to an inherited or unrestricted temporary ACL.

The ACL subprocess path now drains both redirected streams concurrently, applies a bounded timeout, bounds post-kill stream cleanup, and kills only the owned subprocess tree on timeout. Inheritance removal and grant application are separately labeled. The timeout regression passes; the current fallback fixture reaches grant completion and then fails closed on its inherited ACLs.

The file-specific grant operation was removed from the process boundary. The fixture verifies the authorization file is closed, applies the restricted ACL through native .NET `FileSecurity`, and re-runs strict validation. Only directory ACL provisioning uses the bounded `icacls.exe` helper.

Operator evidence identifies `D:\HRMS-Synthetic-Test` as a protected, non-reparse directory owned by `BUILTIN\Administrators`, with exactly `AMIT\amit`, `SYSTEM`, and `Administrators` having Full Control and no inherited entries. The self-test now creates a unique child only under this verified root and fails closed if the operator context cannot write it.

The independent reviewer must make and record explicit decisions on:

- Whether the process/datadir/port ownership model is sufficient against PID reuse, junctions, ACL drift, and startup races.
- Whether generated certificates and `VERIFY_IDENTITY` provide adequate hostname and trust guarantees for the test host.
- Whether the protected login-path storage and cleanup are acceptable on the target Windows profile.
- Whether source and restore grants are minimally sufficient and free of role, dynamic, global, and grant-option authority.
- Whether the encrypted artifact format, key wrapping, and evidence handling are acceptable for synthetic testing.
- Whether the conservative SQL validator is acceptable, or whether a reviewed parser/dump restriction is required.
- Whether the proposed synthetic scope, owner, window, and cleanup owner are approved.
- Whether the future execution build must use an external authorization reference instead of the current literal development marker.

## Acceptance criteria for the controlled synthetic run

- [ ] Provisioner starts only a direct child `mysqld.exe` in the approved new datadir.
- [ ] Port is loopback-only and in the approved `34060–34063` range.
- [ ] Server UUID differs from the recorded `MySQL80` UUID.
- [ ] TLS `VERIFY_IDENTITY` succeeds for `localhost` and `127.0.0.1` using the ephemeral CA.
- [ ] Source and restore login paths authenticate through the owned login file.
- [ ] Source grants pass the strict read-only policy with no roles, dynamic/global privileges, or grant option.
- [ ] Restore grants are database-scoped and contain no global privileges or grant option.
- [ ] Event scheduler is OFF and no HRMS worker connects to the instance.
- [ ] Synthetic tables, rows, primary keys, unique constraints, indexes, and FKs match the fixture.
- [ ] Foreign-key enforcement is demonstrated with a positive and negative synthetic check.
- [ ] `CHECK TABLE` succeeds for every fixture table.
- [ ] Source and restored row counts and deterministic checksums match.
- [ ] Artifact authentication, SQL validation, and restore exit status all pass.
- [ ] Wrong UUID, wrong database, wrong CA, hostname mismatch, invalid login path, excessive grants, tampering, truncation, unsafe SQL, and interrupted restore are rejected before unsafe execution.
- [ ] No writes occur outside the disposable database.
- [ ] Cleanup removes only the owned process, datadir, certificates, login file, and synthetic artifacts.
- [ ] Cleanup failure leaves sanitized evidence and stops further automation.
- [ ] `MySQL80` service/process/datadir/UUID remain unchanged.

## Stop conditions and rollback responsibility

Stop immediately if any identity, port, datadir, certificate, login-path, grant, ownership marker, process path, or worker/scheduler check is ambiguous or differs from the approved plan. Do not retry against a different target.

The designated rollback owner is responsible for stopping only the owned disposable child process after revalidating its executable identity, invoking marker-verified cleanup, preserving sanitized diagnostics, and escalating any cleanup failure. No rollback action may touch `MySQL80`, `hrms_anevra01`, `hrms_catalog`, or any production path.

## Current readiness decision

**BLOCKED — OWNER-ONLY SYNTHETIC EXECUTION REQUIRES FRESH AUTHORIZATION AND FINAL PREFLIGHT; PRODUCTION REMAINS NOT APPROVED.**
