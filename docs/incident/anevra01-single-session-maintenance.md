# ANEVRA01 single-session maintenance

The owner-approved window is 28 November 2026 from 21:05 inclusive to 22:05 exclusive IST. The plan targets MySQL `127.0.0.1:54198`, server UUID `b67ecfdc-ea69-11f1-883e-a82bdd4e8222`, and tenant `ANEVRA01` with ID `f92b6b9a-512a-42b2-b653-907cc2c1f70e`.

## Protection and evidence

Use MySQL's per-account `MAX_USER_CONNECTIONS 1` for the existing `root@localhost` login. On this instance root is the only login with write privileges. The other unlocked account, `anevra_recovery_readonly@127.0.0.1`, has SELECT on `hrms_anevra01` and `hrms_catalog_anevra01_recovery`. The current root limit and global `max_user_connections` are both zero. The event scheduler is off, there are no replication appliers, and the instance is loopback-only with no separate admin, named-pipe or shared-memory interface.

A focused MySQL 8.0.46 fixture passed all 18 checks. A fresh root session enrolled under the limit could read another schema and perform DDL and DML while holding the named lock. A second connection using the same root credentials was rejected with error 1226, including after a commit. A session authenticated before activation could still write, which makes draining pre-existing writers mandatory. The separate emergency login restored the limit with the sole root slot occupied by another session. Its direct writes were rejected and its rollback procedure refused to reopen root admission while the migration lock was held. The fixture contained synthetic tables.

The full rehearsal reused the verified encrypted backup's retained disposable restore at `127.0.0.1:53774`, UUID `5380cc87-eb11-11f1-8519-a82bdd4e8222`. With the root account limit set to one, the run deliberately raised MySQL error 1644 in the first migration and independently restored the quota while another root session occupied the slot. The original 22 IDs and five employee IDs passed verification after that failure. The successful run then executed all 70 migrations, verified 92 history records ending at the approved target, found the same five employee IDs, and confirmed that all six later migrations were still pending. Independent verification confirmed the root limit returned to zero and the clone stopped cleanly. The final build repeated the entire test after reseeding only the disposable schemas from the hash-verified snapshot. All 35 focused regressions passed in Release.

## Approval and guarded launch

Approval `ANEVRA01-SEPTEMBER-CUTOVER-20261128-04-EAE943` is recorded in the new addendum. The launcher pins the approval, Release build, encrypted archive, original rehearsal, restore and retention records. MigrationHost checks the same approval and time window in single-session mode. [New approval](anevra01-cutover-approval-20261128-04-EAE943.json) · [Previous approval](anevra01-cutover-approval-20261128-03-C8427B.json)

Run from the normal `DESKTOP-CO7URUL\amitk` PowerShell session. The launcher checks the live source, the restored root quota of zero, and the existing emergency account, procedure and DPAPI credential. It verifies the emergency login and exercises the procedure's probe mode before applying the root connection limit.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "D:\HRMS\tools\AnevraCutoverRehearsal\Invoke-AnevraSingleSessionCutover-20261128-04-EAE943.ps1"
```

Add `-PreflightOnly` to run the read-only guards. After a failed or partial cutover, review migration and schema state before using the same launcher with `-RecoverQuota` to reopen root access through the independent emergency login.

## Prepare the emergency path

The 21:05 cutover uses the already installed emergency path. Use the SQL below when provisioning an emergency path for the first time. Revalidate the endpoint, accounts, grants, database identity, encrypted backup, isolated restore, retention and migration rehearsal. Verify that resource limits use MySQL's default matched-account grouping and that no independent writer or internal write mechanism has appeared. Confirm `anevra_cutover_control` and the emergency account are absent before creating them.

Generate a separate emergency password under independent custody and bind it through the protected, audited administrator connection. The angle-bracket value below is a secret binding. Do not pass a password as a command argument.

```sql
CREATE DATABASE anevra_cutover_control;
CREATE USER 'anevra_maintenance_recovery'@'127.0.0.1'
  IDENTIFIED WITH caching_sha2_password BY <protected-emergency-secret>
  REQUIRE SSL;

DELIMITER $$
CREATE DEFINER='root'@'localhost' PROCEDURE anevra_cutover_control.restore_root_quota(IN probe_only BOOLEAN)
SQL SECURITY DEFINER
BEGIN
  DECLARE acquired BOOLEAN DEFAULT FALSE;
  DECLARE EXIT HANDLER FOR SQLEXCEPTION
  BEGIN
    IF acquired THEN DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e'); END IF;
    RESIGNAL;
  END;
  IF probe_only IS NULL OR IS_USED_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e') = CONNECTION_ID() THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Use a separate emergency session';
  END IF;
  IF NOT (GET_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e', 0) <=> 1) THEN
    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Migration lock is held';
  END IF;
  SET acquired = TRUE;
  IF NOT probe_only THEN
    ALTER USER 'root'@'localhost' WITH MAX_USER_CONNECTIONS 0;
  END IF;
  DO RELEASE_LOCK('hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e');
  SET acquired = FALSE;
  SELECT IF(probe_only, 'PROBE_OK', 'QUOTA_RESTORED');
END$$
DELIMITER ;

GRANT EXECUTE ON PROCEDURE anevra_cutover_control.restore_root_quota
  TO 'anevra_maintenance_recovery'@'127.0.0.1';
```

Compare the installed routine and grants with the reviewed SQL. Authenticate from a separate CA-verified session, run `CALL anevra_cutover_control.restore_root_quota(TRUE)` and require `PROBE_OK` before applying the account limit. Close the probe session. This login has only the procedure's EXECUTE grant and needs no schema write or account-management privilege.

## Activate

Before applying the quota, confirm the approved Release build includes the single-session recovery mode. It uses one physical connection for the fully qualified catalog queries, tenant validation, named lock, provider database-existence probes, migration commands and final verification. Pooling is disabled. EF connection lifecycle interceptors reject any attempt to open or close a physical connection during the run. Loss or replacement of that session aborts the run.

Pause the known HRMS workloads and let any active writers finish or roll back. Within the newly approved window, apply the proposed account limit using the existing protected administrator connection.

```sql
ALTER USER 'root'@'localhost' WITH MAX_USER_CONNECTIONS 1;
```

Disconnect the administrator session used for activation. Open a fresh CA-verified root session and verify the live UUID, port, intended tenant database and fully qualified catalog route. Verify `CURRENT_USER() = 'root@localhost'`, `@@SESSION.max_user_connections = 1`, and `mysql.user.max_user_connections = 1` for that account. Require zero other authenticated writer sessions, no outstanding writes, empty `XA RECOVER`, the approved login and grant inventory, disabled event scheduling, and no replication appliers. Require a second attempt with the same administrator credential to receive error 1226 while the first session remains connected. If any old session survives or a different client wins the slot, stop before writing.

Acquire the existing migration lock on the same physical session, then independently recheck its owner, the quota, writer state and active maintenance window before each write phase. Retain the connection through execution and post-verification. Run 68 rehearsed prerequisites and the two approved Welcome Invitation migrations. Stop at `20261013133934_AddWelcomeInvitationOutboxProcessing` and exclude all six later migrations. Verify the exact 92 history IDs, five employees and unchanged catalog routing before releasing the migration connection.

## Roll back maintenance

If a run fails, review the recorded migration and schema state before reopening admission. The emergency routine restores the original account limit, and any committed DDL requires its own recovery decision. Stop the migration workflow and use the separately held emergency credential.

```sql
CALL anevra_cutover_control.restore_root_quota(FALSE);
```

Require `QUOTA_RESTORED`. Confirm an ordinary root connection works and the original limit is zero. Verify that the backup login still has only its original SELECT grants. After owner acceptance, use the restored administrator connection to retire the temporary account and its dedicated control schema after confirming the schema contains only the reviewed maintenance routine.

```sql
DROP USER 'anevra_maintenance_recovery'@'127.0.0.1';
DROP PROCEDURE anevra_cutover_control.restore_root_quota;
DROP DATABASE anevra_cutover_control;
```

Retain the encrypted backup, original approval records and restore evidence for recovery independent of the live service.
