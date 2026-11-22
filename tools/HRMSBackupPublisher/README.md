# HRMS Backup Publisher (.NET 8 candidate)

This is a separate synthetic-data-only implementation candidate for the WEB1 recovery gate. It is **not production-approved** and has not connected to MySQL, read credentials, processed HRMS data, or been deployed.

## Format and controls

- AES-256-GCM is applied per ordered stream chunk.
- A fresh 256-bit data key is generated per artifact. The key is wrapped with an RSA certificate using RSA-OAEP-SHA256; production custody must be an approved KMS/HSM or separately governed certificate private key.
- The header, backup scope, key reference, chunk sequence, chunk length, ciphertext, nonce derivation, and authenticated terminal count/length record are covered by AEAD authentication.
- A random four-byte package nonce prefix plus a monotonically increasing eight-byte record sequence creates the 96-bit GCM nonce. Sequence reuse or reordering fails verification.
- Restore performs a complete authentication pass before a second decryption pass emits plaintext.
- Publication writes to a unique staging directory, refuses overwrite, uses Windows ACL enforcement by default, atomically moves the artifact, and reports cleanup failure.
- `PublishProcessAsync` captures the producer exit code separately from publisher success. Producer stderr is consumed but never emitted by the library.
- `IsolatedMySqlRestoreAdapter` requires an explicit allowlisted target identity, loopback host, non-live port, disposable flag, disabled scheduler/workers, distinct server UUID, distinct datadir, expected database, and owner ID. It authenticates the complete artifact before starting the target import process, then re-verifies during the streaming pass and aborts/cleans up on failure.

## Synthetic validation

The executable self-test covers round-trip recovery, wrong certificate key, modified ciphertext, truncation, reordered chunks/nonces, cancellation, producer failure, synthetic I/O failure, and cleanup. Run only with synthetic data:

```powershell
dotnet run --project tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj -- --self-test
```

The test harness disables filesystem ACL enforcement only for its disposable synthetic directory. Production publication defaults to strict Windows ACL enforcement and must use a pre-created, fixed local backup root owned by the operator, SYSTEM, and local Administrators.

## Production prerequisites

Before any deployment or WEB1 use, an independent security review must approve the format, code, certificate/KMS key custody, certificate trust/rotation, private-key recovery, one-key-per-artifact audit, backup-root ACL, source identity binding, producer launcher, isolated MySQL restore adapter, signed evidence, retention, and destruction procedures. The publisher must be built from a reviewed commit, code-signed, hash-pinned, and installed at the separately documented path only after approval.

No command in this project runs `mysqldump` or connects to a database. A reviewed production adapter must provide the verified MySQL source and invoke `PublishProcessAsync` with no password or secret in arguments.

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

The current workspace has only the .NET 10 SDK and could not complete this native .NET 8 gate offline. A .NET 10 source build and synthetic self-test are informative only.

## Isolated restore procedure

The production adapter must provision the disposable MySQL instance before calling `RestoreAsync`; provisioning itself must be separately reviewed. The target identity probe must return the exact configured instance ID, loopback host, non-live port, disposable database name, distinct server UUID, datadir, owner ID, disabled event scheduler, and disabled application workers. Any missing, ambiguous, production-like, or mismatched field is rejected. The adapter performs a complete authentication pass before `StartImportAsync`, then streams the second verified pass to the target's stdin and requires a successful import exit code. It calls `AbortAndCleanupAsync` on any post-start failure.

The current source includes only a synthetic target implementation in the self-test. A real MySQL process launcher, target provisioning, TLS/login-path setup, schema/table verification, and disposable cleanup adapter are still required and must not be pointed at WEB1.

## Windows disposable-instance procedure

`WindowsMySqlIsolatedInstanceProvisioner` is the reviewed lifecycle boundary for a future operator adapter. It accepts an explicit `WindowsMySqlProvisioningOptions` record and rejects non-loopback hosts, ports outside `34060..34999`, production-like names/paths, existing datadirs, missing MySQL executables, and ambiguous ownership. It creates a new marker-owned datadir, applies exact Windows ACLs, runs `mysqld.exe --initialize-insecure` only against that new directory, starts a direct child `mysqld.exe` with `event-scheduler=OFF`, creates a dedicated local credential through isolated stdin, and records no credential in arguments or diagnostics. Cleanup requires the matching ownership marker and only terminates the owned child process before deleting the disposable datadir. It never controls the `MySQL80` service.

The future operator flow is:

1. Obtain written approval for the exact instance ID, loopback host, disposable port, database name, datadir, owner ID, MySQL executable hashes, and live server UUID/data directory.
2. Construct options using a new empty path such as `hrms_restore_<change-id>`; do not use `hrms_web1`, `hrms_catalog`, the live datadir, port `3306`, or the MySQL80 service.
3. Provision the target and verify the returned server UUID, event scheduler state, datadir, owner marker, process identity, and port.
4. Run `IsolatedMySqlRestoreAdapter.RestoreAsync`. It authenticates the complete artifact before calling `StartImportAsync`; the second pass streams directly into `mysql.exe` through the protected credential file.
5. Verify schema/table inventory, migration history, operation counters, exact target IDs, and import exit code. On any failure call `AbortAndCleanupAsync`; retain evidence if cleanup fails and escalate.

The backup stream used for this restore must be schema-only for the disposable database: `mysqldump` must not include `--databases hrms_web1`, because that emits a `CREATE DATABASE hrms_web1` statement and conflicts with the production-name rejection. The source adapter must use the reviewed schema-only dump shape and record that fact in evidence; no SQL rewrite is permitted without separate review.

No real disposable MySQL instance was started in this workspace. The tests use synthetic bytes and fake targets/process boundaries only.

## Security-review checklist

- [ ] Independent cryptography review confirms AES-GCM record/AAD format, nonce construction, bounds, and key wrapping.
- [ ] Independent key-custody owner approves KMS/HSM or certificate private-key storage, recovery, rotation, revocation, and destruction.
- [ ] Certificate has approved EKU/policy, RSA strength, validity, thumbprint pinning, and private-key ACL/HSM enforcement.
- [ ] MySQL source adapter proves TLS identity, read-only privilege, exact database/tenant route, DDL-free snapshot window, and producer exit status.
- [ ] No password, raw key, credential, plaintext dump, or producer stderr can enter arguments, logs, evidence, crash dumps, or telemetry.
- [ ] Protected root and staged/final artifact ACLs are exact and non-inherited; overwrite and reparse-point tests pass.
- [ ] Tamper, truncation, reordering, duplicate-sequence/nonce, oversized-length, empty-stream, partial-read/write, cancellation, disk-full, producer failure, and cleanup-failure tests pass.
- [ ] Restore authenticates the full artifact before output, uses a distinct disposable target, and has tested cleanup on every failure.
- [ ] Code is reviewed, signed, hash-pinned, deployed from a reproducible build, and accompanied by signed evidence and retention approval.

Passing the self-test does not satisfy these gates and does not authorize WEB1 use.
