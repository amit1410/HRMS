# Backup Publisher production reviewer handoff

Status: PENDING independent review and production authorization. Prepared 2026-11-24.

## ANEVRA01 boundary hardening

Latest inventory/harness update: ConnectorSnapshotSession now reads SHOW CREATE definitions for tables, views, triggers, routines and events; schema charset/collation; column/index/constraint/key metadata; and bounded typed row fingerprints on the snapshot connection. Programmable objects/views are explicitly rejected after acquisition because a complete DDL fence has not been demonstrated. SHOW_ROUTINE and scoped SELECT/SHOW VIEW/TRIGGER/EVENT visibility evidence are required. Metadata is hashed without emitting definitions/data. Metadata canonicalization, dependency manifests, non-table object consistency and complete export remain incomplete; inventory must not be labeled complete production coverage.

SnapshotTransportHarness now has an executable fresh-owner-authorized path which provisions only a new isolated target through the existing provisioner. It creates synthetic data and a dedicated TLS account with disposable BACKUP_ADMIN/SHOW_ROUTINE, compares snapshots across a concurrent update, requires MySQL error 1205 for a blocked ALTER, rejects UUID mismatch and bad authentication, and invokes owned cleanup. This path has been compiled but NOT executed. TLS-negative, interruption and timeout integration scenarios remain missing, as do full metadata fixtures. No real MySQL integration PASS is asserted.

Command preparation: use `dotnet exec tools/HRMSBackupPublisher/bin/Release/net8.0/HRMSBackupPublisher.dll --disposable-snapshot-transport-test` with the exact new owner-authorized scope arguments used by the existing preparation procedure; dry-run true validates without consumption, false additionally requires start-disposable true, synthetic-fixture true and the existing exact synthetic execution token. A no-placeholder execution command requires a fresh verified authorization; do not reuse historical authorizations. This is a new transport test, not the completed backup/restore test.

Concrete transport update: `ConnectorSnapshotSession.cs` uses `MySql.Data` 26.7.0 (the repository provider family), CA-validated `VerifyFull`, pooling disabled, bounded connection/commands, disposable loopback ports/databases only, UUID/database/connection ID checks, cipher checks and an explicit grant allowlist. One connection executes `LOCK INSTANCE FOR BACKUP`, REPEATABLE READ and `START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY`; rollback/unlock and disposal own cleanup. The fixture account needs explicit BACKUP_ADMIN, which is not granted by existing source provisioning. This is an exceptional disposable fence privilege, not a production read-only policy approval. Backup locks do not establish complete programmable-object/settings consistency.

Only schema charset/collation and InnoDB SHOW CREATE TABLE acquisition is currently implemented. Full visibility proof, all object metadata/data fingerprints and export remain blocked; ReadInventoryAsync intentionally throws rather than return partial evidence. Authorization ID is bound but OpenAsync alone does not validate or consume a protected owner record. Tenant binding and independent TLS validation integration evidence remain pending. Cancellation is fail-closed but connector failures are deliberately sanitized to generic errors. No real transport integration success is claimed.

`--disposable-snapshot-transport-test --dry-run true ... --owner-authorization-file PATH` accepts the existing explicit disposable-plan arguments, validates a fresh protected authorization without consumption and checks absent datadir/free port. It is preparation-only; it cannot launch MySQL. The executable harness and success/concurrent-DDL/interruption/TLS tests are still incomplete. Do not substitute the old completed backup/restore integration. Once implemented, use the existing owner preparation script for a new authorization and generate a command from its exact scope; no runnable fixture command is approved by this handoff.

Snapshot update: `MySqlSnapshotCoordinator.cs` owns one disposable session, validates identity/authorization/TLS/grant evidence, requires a fenced snapshot, binds inventory/export to one snapshot identifier, compares inventories, checks connection identity/fence again, and bounds rollback before disposal. Synthetic session fixtures exercise identity change, fence loss, unsupported-engine rejection, interruption and expiry. This is an orchestration contract only: there is no concrete trusted MySQL transport or server fence implementation. Booleans/session callbacks are not independent database evidence. No MySQL consistency guarantee or trusted acquisition completion is claimed. A separate mysqldump process cannot share the connection transaction. Snapshot transport must prove metadata visibility, storage-engine policy and DDL exclusion before being enabled.

Inventory implementation update: `MySqlObjectInventory.cs` models database settings, tables/data, indexes, primary/foreign keys, constraints, views, triggers, procedures, functions and events. It validates hashes, duplicate identities, settings coverage and per-table data fingerprints; comparison rejects missing/extra/altered objects and snapshot/source mismatches. These are comparison primitives, not trusted inventory acquisition. Synthetic fixtures cover incomplete exports, unknown types and identity/snapshot mismatch. A snapshot mismatch test does not prove interrupted-stream recovery.

Still unimplemented: validated read-only inventory transport, proof of metadata visibility, same-snapshot extraction/fingerprinting, concurrent DDL exclusion, object definition/dependency/charset/collation capture, complete encrypted export and programmable-object isolated restore. Existing restore SQL validation rejects programmable objects and must remain unchanged until a separately scoped implementation is reviewed. Production command remains blocked. No full-coverage export success is claimed.

`AnevraBackupBoundary.cs` defines required identity, pinned source UUID, verified route/grants/authorization, TLS VERIFY_IDENTITY and complete inventory/coverage evidence. Regression fixtures reject missing evidence and each omitted object class. `backup-anevra01` always fails before process creation: runtime evidence acquisition, production authorization and full exporter are still missing. Generic archive scope remains unchanged, preserving WEB1/synthetic behavior and preventing ANEVRA01 use through generic encryption.

Complete object policy: inventory and export all tables/data/schema, views, triggers, routines, events, constraints and indexes, including explicit zero-object evidence. Inventory visibility must be independently proven; compare export and restored inventories/definitions and detect concurrent DDL. Reject unsupported engines, object syntax, definers or omitted objects. Existing skip-triggers/SQL safety restrictions cannot satisfy this policy and must not be silently reused. Metadata-only source grants are insufficient for a full backup.

Proposed initial key backend: governed Windows certificate-store RSA wrapping with restricted private-key access, approved certificate policy and pinned key reference, controlled recovery escrow, rotation preserving old keys until retained backups expire, revocation and tested recovery procedures. Keep `IKeyWrapper` as the future KMS/HSM integration boundary. Certificate policy/custody implementation and independent assessment remain PENDING. No production authorization or cryptographic approval is asserted.

## Evidence and scope

Read alongside `tools/HRMSBackupPublisher/README.md`, `docs/hrms-backup-publisher-independent-review-package.md`, and `docs/anevra01-welcome-invitation-migration-readiness.md`. Historical unexecuted-synthetic statements in the older review package are superseded by the retained PASS audit for authorization `143b99ab-b4f2-414d-8d77-d7a1546fcd9e`. Synthetic integration and cleanup are complete; do not repeat them. ANEVRA01 identity/schema results are owner-supplied verified evidence, not independent review.

## Source and command contract

- `tools/HRMSBackupPublisher/Program.cs`: dispatch, certificate store, RSA wrapper, archive format, ACL helper, self-tests.
- `MySqlSourceInvocation.cs` in that directory: source identity, grants and dump invocation validation.
- `IsolatedMySqlRestoreAdapter.cs` and `MySqlRestoreSafetyValidatorStream.cs`: authenticated restore, target checks, SQL restrictions.
- `WindowsMySqlIsolatedInstance.cs`: TLS, protected option files, process identity and marker cleanup.
- `DisposableIntegrationHarness.cs` and `OwnerAuthorization.cs`: synthetic-only authorization and audit.

Implemented commands (contracts for review, not execution approval):

```text
--self-test
--disposable-mysql-integration-test --name value ...
encrypt --output PATH --certificate-thumbprint THUMBPRINT --backup-id ID --source-server-uuid UUID --tenant CODE --database DB --host HOST --port PORT [--producer EXE --producer-arg ARG ...]
restore --input PATH --certificate-thumbprint THUMBPRINT --backup-id ID
```

Critical production gaps: archive scope currently accepts WEB1 or synthetic shapes, not ANEVRA01. Generic `encrypt --producer` calls `PublishProcessAsync`, bypassing the stricter source identity/grant adapter; stdin encryption also has no independent source proof. Generic `restore` emits plaintext to stdout rather than enforcing isolated-target policy. No supported approved ANEVRA01 end-to-end CLI exists. Do not simply broaden scope validation or use the synthetic authorization for real data.

## Implemented controls and limits

AES-256-GCM per ordered chunk, fresh per-artifact key, RSA-OAEP-SHA256 wrapping, authenticated header/end records, size limits, full authentication before plaintext emission, same authenticated read handle, restricted atomic publication and failure cleanup are implemented. Certificate-store RSA wrapping exists; a remote KMS/HSM adapter is not implemented. Certificate lookup alone does not establish certificate policy, validity or private-key custody.

Source adapter verifies endpoint/UUID/account and scoped privileges, rejects active roles and grant authority, and requires TLS identity checking. Metadata-only credentials for two tables cannot back up the complete ANEVRA01 database. Full backup privileges and object coverage need a separate approved policy. Current dump restrictions skip triggers and reject programmable SQL; complete production routines/triggers/events coverage remains unresolved.

Disposable TLS, credential ACLs, bounded utility processes, separate accounts and marker cleanup are implemented. Some import/identity/process-drain waits remain cancellation-dependent rather than uniformly bounded. Executable hashes provide evidence rather than immutable launch pinning. Synthetic in-process SQL fixture success does not establish a real mysqldump backup's completeness.

## Threat model and assumptions

Review wrong-source access, malicious SQL, artifact replacement/tampering, truncation, nonce misuse, private-key theft, credential/diagnostic leakage, reparse redirection, PID reuse, executable replacement, port races and cleanup failures. Assumptions include a trusted Windows operator/OS, protected installation and backup roots, reviewed client binaries, valid TLS trust, and separately governed keys. Local administrator compromise is outside the protection offered by file ACLs alone.

Engineering evidence: recorded Release build/self-tests PASS, username/TLS/credential/timeout/cleanup regressions, archive tamper tests, and real synthetic integration PASS. This handoff performs no database activity or repeated integration test. Reviewers must bind evidence to the exact source revision and final package hashes; no current signed release is asserted.

## Owner decisions and external assessment

Owner decisions PENDING: exact backup scope/object policy; backup account and grants; storage root and retention expiry; recovery time/data-loss objectives; operator, key custodian and recovery owner; isolated restore host/window; incident escalation and rollback decision authority. Owner may choose suppliers and authorize deployment/operations after requirements pass. Owner decisions are not independent technical review.

Independent assessment PENDING for every area: cryptographic construction/parser; source/restore completeness and privileges; TLS and credential handling; Windows process/ACL/path security; failure recovery; key management; signing/build/deployment integrity. Preserve reviewer identity, scope, findings, remediation, source/package hashes, date and decision. Self-review and automated tests do not satisfy independence.

Key management PENDING: choose governed Windows certificate/CNG custody or implement a KMS adapter; define key IDs/versions, access boundaries, non-exportability where applicable, rotation, revocation, disaster recovery and destruction after backup expiry. Demonstrate restore access across key rotation before real use; never use ephemeral synthetic certificates.

Release/deployment PENDING: finalize guarded ANEVRA01 CLI, pinned build inputs/dependencies, reproducible package manifest/SHA-256, Authenticode identity and signature verification policy, signing-key custody, protected installation, controlled upgrades/rollback and hash-to-launch race mitigation.

Integrity/operations PENDING: immutable backup ID, ciphertext hash, authenticated source binding, protected audit, retention enforcement and recoverable key lifetime. Separately authorize real backup and isolated restore; verify schema/history/constraints/object coverage, then owned shutdown, process exit, free port and marker cleanup. Keep original encrypted artifact if restore fails; never roll back live data automatically. Migration and worker authorization remain separate.

Next action: owner selects the key-custody model and backup object coverage, then commissions independent review of this exact source/package scope and the missing ANEVRA01 command boundary.
