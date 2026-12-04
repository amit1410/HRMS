# ANEVRA01 cutover write isolation

Pending live owner approval and full rehearsal. This proposal targets only MySQL `127.0.0.1:54198`, server UUID `b67ecfdc-ea69-11f1-883e-a82bdd4e8222`. The inventory found `root@localhost` as the sole unlocked privileged login. The scoped backup login is `anevra_recovery_readonly@127.0.0.1`. The privilege-bearing MySQL internal accounts are locked. The starting history has 22 applied IDs and five employees.

Native MySQL authentication, isolation and emergency rollback passed on a disposable fixture. Connector/NET rejected the migration credential with MySQL error 1045 before the lock step. The full encrypted-backup rehearsal is pending. The clone wrapper requires an elevated `amitk` shell to verify current BitLocker protection, then stops before any account locks if managed authentication fails.

## Credential custody

Ask the existing MySQL CA custodian to issue two short-lived TLS client certificates with the subjects below. Keep the migration key with a dedicated interactive Windows identity or an operator-controlled hardware key. Keep the emergency key and password with a separately authenticated emergency custodian and recovery profile. The CA signing key needs separate, restricted custody as well.

The normal `amitk` account passed a DPAPI `CurrentUser` roundtrip for a disposable private key in a directory restricted to `amitk` and `SYSTEM`. Any process that can run as `amitk` can potentially exercise those same permissions. DPAPI and the tested ACL protect stored files from other standard users. Migration and emergency availability require separate custody, instrumented client authentication, and a tested recovery copy for the emergency credential.

## Proposed live SQL

Perform a new read-only identity, privilege, role, session and TLS check before provisioning. Confirm `partial_revokes=OFF` before using the escaped schema grants. Bind two independently generated passwords through a protected, audited administrative connection. Angle-bracket values represent secret bindings.

```sql
CREATE USER 'anevra_cutover_migrator'@'127.0.0.1'
  IDENTIFIED WITH caching_sha2_password BY <migration-secret>
  REQUIRE ISSUER '/CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate'
  AND SUBJECT '/CN=ANEVRA01 Cutover Migration';

CREATE USER 'anevra_cutover_emergency'@'127.0.0.1'
  IDENTIFIED WITH caching_sha2_password BY <emergency-secret>
  REQUIRE ISSUER '/CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate'
  AND SUBJECT '/CN=ANEVRA01 Emergency Rollback';

CREATE DATABASE anevra_cutover_control;
```

Create the exact `restore_access` procedure from the [rehearsal runner](../../tools/AnevraCutoverRehearsal/Program.cs) with locked-capable `root@localhost` as its definer. The procedure acquires the existing migration lock without waiting, rejects a call from the lock holder, and has a probe mode. Its only account changes are to unlock the two original logins. Create the [emergency isolation view](../../tools/AnevraCutoverRehearsal/emergency-policy.sql) under the same definer. Before locking either account, compare the server's procedure and view definitions with the reviewed SQL and independently authenticate both new logins and CA-verified client configurations. Require the emergency probe to return `PROBE_OK`, and verify original root and backup connectivity at this checkpoint.

```sql
GRANT SELECT, INSERT, UPDATE, CREATE, ALTER, INDEX, REFERENCES,
  CREATE ROUTINE, ALTER ROUTINE, EXECUTE
  ON `hrms\_anevra01`.* TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.*
  TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT PROCESS ON *.* TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT (User, Host, account_locked, ssl_type, x509_issuer, x509_subject)
  ON mysql.user TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT ON performance_schema.threads
  TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT ON performance_schema.replication_connection_status
  TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT ON performance_schema.replication_applier_status
  TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT SELECT ON anevra_cutover_control.emergency_isolation
  TO 'anevra_cutover_migrator'@'127.0.0.1';
GRANT EXECUTE ON PROCEDURE anevra_cutover_control.restore_access
  TO 'anevra_cutover_emergency'@'127.0.0.1';
```

The migration credential has no role or account-management authority. The candidate SQL completed a disposable create, call and drop of a tenant routine without `SYSTEM_USER`. The emergency credential has no direct tenant or catalog access and no global privileges. The isolation view checks its exact TLS subject and grant. `PROCESS` is the only proposed global privilege for the migration identity and supports the cross-session InnoDB write check. Review the complete 70-migration rehearsal output before treating the scoped tenant grants as sufficient.

## Activate and verify

Proceed only after full clone rehearsal, independently tested live emergency access, a new approved window, and the original backup, restore, retention, tenant and target checks. Keep the known process, service, task and client checks. Do not use a paused-worker attestation as proof that existing MySQL sessions have closed.

```sql
ALTER USER 'root'@'localhost', 'anevra_recovery_readonly'@'127.0.0.1' ACCOUNT LOCK;
```

Close the administrator session. Wait for any authenticated writers to finish or roll back and disconnect voluntarily. Stop the cutover if anything remains. Account locking prevents fresh authentication and does not end an existing session. Run the CA-verified `MigrationHost validate --verify-anevra-write-isolation` with the pinned rehearsal before launching, then recheck live isolation on the same session under the migration lock. The workload stops at `20261013133934_AddWelcomeInvitationOutboxProcessing` after 68 prerequisites and two Welcome Invitation migrations. Six later migrations remain unapplied.

## Recover access

Stop the cutover and check the application and migration history before reopening access. If DDL committed before a failure, leave the accounts locked until the owner has selected a repair or recovery plan. The emergency procedure restores authentication and does not undo DDL. Connect using the independent emergency profile and use the probe before requesting the unlock.

```sql
CALL anevra_cutover_control.restore_access(TRUE);
CALL anevra_cutover_control.restore_access(FALSE);
```

Confirm that both original credentials reconnect and that the backup credential retains SELECT-only access. Verify no stored object is defined by a temporary identity, including any partial `__hrms_apply_review_round` procedure, before retiring temporary credentials and the dedicated control schema. Resume workers only after the accepted history and schema verification.
