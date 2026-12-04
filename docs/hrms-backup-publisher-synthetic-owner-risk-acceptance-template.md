# Anevra HRMS Backup Publisher — Synthetic Owner Risk Acceptance

**Status: OWNER ACCEPTANCE TEXT ENTERED — AUTHORIZATION DETAILS AND FRESH EXECUTION CHECKS PENDING**

**Purpose:** One local, synthetic-only disposable MySQL integration test.

This document authorizes no production activity and does not constitute independent security approval.

The approved Development-only Synthetic Authorization Amendment permits this sole-owner record to authorize one narrowly scoped synthetic-only local test without independent signoff. All SID, ACL, expiry, executable-hash, TLS, scope, authorization, and cleanup controls remain mandatory. Independent security review remains mandatory for production, staging, deployment, key custody, or broader use.

## 1. Owner confirmation

**Owner name:** Amit Agarwal

**Organization:** Anevra Technology

**Windows user:** `AMIT\amit`

**Machine name:** `AMIT`

**Owner SID:** `S-1-5-21-1367038160-1308595365-2070466458-1001`

**Owner role:** Sole Owner and Developer

**Required confirmation phrase:** `I ACCEPT ONE SYNTHETIC DISPOSABLE TEST`

**Owner confirmation:** `I ACCEPT ONE SYNTHETIC DISPOSABLE TEST`

**Risk-acceptance decision:** `ACCEPTED — ONE LOCAL SYNTHETIC TEST`

**Confirmation UTC:** **[OWNER MUST RECORD ACTUAL UTC DATE/TIME OF CONFIRMATION]**

*The acceptance wording above was populated at the owner's request in chat. The owner must verify this completed record, its scope and risks, and record the actual confirmation UTC before using it as execution authorization.*

## 2. Synthetic test scope

**Scope source:** Successful PowerShell authorization and dry-run output dated November 24, 2026. The values below describe that run, not necessarily a currently valid authorization.

**Authorization file:**
`D:\HRMS-Synthetic-Test\owner-run-20261124062206-f3f43b65\owner-authorization.json`

**Authorization ID:** **[COPY EXACT AUTHORIZATION ID FROM THE JSON FILE — NOT THE FOLDER NAME]**

**Purpose:** `synthetic-disposable-mysql-test`

**Scope:** `synthetic-only`

**Test root:**
`D:\HRMS-Synthetic-Test\owner-run-20261124062206-f3f43b65`

**Datadir (must be absent before startup):**
`D:\HRMS-Synthetic-Test\owner-run-20261124062206-f3f43b65\mysql-data`

**Live-datadir sentinel:**
`D:\HRMS-Synthetic-Test\owner-run-20261124062206-f3f43b65\live-datadir-sentinel`

**Host:** `127.0.0.1`

**Port:** `34060`

**Instance ID:** `hrms-synthetic-20261124062206`

**Synthetic database:** `hrms_restore_synthetic_20261124062206`

**Cleanup owner:** `AMIT\amit`

**Authorization expiry UTC:** **[READ EXACT EXPIRY VALUE FROM AUTHORIZATION JSON]** — created with a maximum 15-minute validity period

**Authorization status:** **RECHECK REQUIRED; do not treat an old authorization as valid.**

**Execution requirement:** Obtain a new authorization when the existing one has expired; update every scope field above to exactly match it and verify its unconsumed state before any execution.

## 3. Executable evidence

**Executable directory:**
`C:\Program Files\MySQL\MySQL Server 8.0\bin`

| Executable | Last reported SHA-256 snapshot |
|---|---|
| `mysqld.exe` | `1C40B282F3DEFE814926ABB3256790E936B82B62107B1B601EB5B20A5364C366` |
| `mysql.exe` | `DB5440EA2E7F27A1F5DE1C1DA04AD5480DAD4832804E884F75BC2957F4D8E814` |
| `mysqladmin.exe` | `DE9C808079466C19906BC7F834130D432495ED489509DABEBECB03CFB749A61C` |
| `mysql_config_editor.exe` | `739B2C9A9F1DC029E0F75B1EE5C09FD305ABB105EB77422251CA6BF46D56735C` |

**Last reported hash verification:** PASS (at prior Codex check)

**Fresh pre-execution hash verification:** PENDING

**.NET 8 Release build:** PASS — 0 warnings/errors (at prior Codex check)

## 4. Residual risks accepted for this local synthetic test

- A temporary child `mysqld.exe` process will start and could require manual cleanup.
- Executable replacement between SHA-256 verification and process startup remains a residual risk.
- Port availability may change after validation.
- Ephemeral TLS certificates, protected login-path files, and their permissions require secure cleanup.
- Synthetic restore privileges include database-scoped DDL needed for the test.
- Cleanup failure requires an immediate stop; the same authorization must not be reused.

**Owner risk decision:** `ACCEPTED — ONE LOCAL SYNTHETIC TEST` (owner must verify acceptance of the risks listed above)

## 5. Strict test boundaries

No access or changes are permitted to:

- `hrms_anevra01`
- `hrms_catalog`
- `hrms_web1`
- Actual employee or customer records
- Production encryption keys or certificates
- `MySQL80` service and port `3306`
- Live datadirs
- HRMS migrations

Stop immediately on any unexpected authorization, ACL, identity, path, port, TLS, database, server UUID, process ownership, executable hash, grant, or cleanup mismatch.

## 6. Verification evidence

| Check | Status |
|---|---|
| .NET 8 Release build | PASS at last review |
| Synthetic self-tests | PASS |
| Windows ACL validation | PASS |
| Owner authorization preparation | PASS |
| Disposable MySQL dry-run | PASS |
| Executable hashes at last review | PASS |
| Owner acceptance wording | ENTERED AT OWNER REQUEST — UTC/ID STILL REQUIRED |
| Fresh execution authorization | RECHECK / RENEW IF EXPIRED |
| Actual disposable MySQL startup | NOT EXECUTED |
| Live TLS and grant validation | NOT VERIFIED |
| Actual synthetic restore | NOT VERIFIED |
| Marker-verified cleanup | NOT VERIFIED |
| Independent production security review | NOT GRANTED |

## 7. Cleanup confirmation

**Cleanup owner:** `AMIT\amit`

**Disposable process stopped:** [Pending execution]

**Owned datadir removed after marker verification:** [Pending execution]

**Port released:** [Pending execution]

**Cleanup UTC:** [Pending execution]

**Final cleanup result:** NOT VERIFIED

## 8. Final owner decision

**Owner:** Amit Agarwal

**Organization:** Anevra Technology

**Owner acceptance:** `I ACCEPT ONE SYNTHETIC DISPOSABLE TEST`

**Decision:** `ACCEPTED — ONE LOCAL SYNTHETIC TEST`

**Decision UTC:** **[OWNER MUST RECORD ACTUAL UTC DATE/TIME]**

**Authorization status:** MUST VERIFY FRESH MATCHING AUTHORIZATION

**Synthetic integration execution status:** NOT YET VERIFIED READY FOR EXECUTION

**Production security status:** NOT APPROVED

**ANEVRA01 migration status:** BLOCKED

*Keep a personally confirmed copy outside Git source control. Do not treat this prefilled draft as evidence of an actual signature or as permission for production operations.*
