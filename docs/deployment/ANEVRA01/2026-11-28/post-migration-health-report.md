# ANEVRA01 post-migration health

**PASS** at 2026-11-28T16:17:50.720374+00:00 UTC.

The probe used TLS VerifyCA and a MySQL read-only transaction. It did not run migrations or change data, schema, accounts or permissions.

| Verification | Status | Evidence |
|---|---|---|
| MySQL endpoint, UUID and TLS | PASS | Fixed loopback target, expected UUID, pinned CA, and nonempty session TLS cipher verified. |
| 92 migration records and final ID | PASS | Observed 92 records. The last ID is recorded in migration-history.json. |
| Exact applied history | PASS | Ordered comparison against the 22 backed-up baseline IDs, 68 rehearsed prerequisites and two approved migrations. |
| Both Welcome Invitation migrations | PASS | Checked both exact MySQL migration IDs. |
| Six later migrations unapplied | PASS | Compared every later ID in the current MySQL migration assembly with the applied history. |
| Five distinct ANEVRA01 employee IDs | PASS | Observed 5 employee rows. |
| Original employee IDs unchanged | PASS | Compared the actual IDs against the verified encrypted backup's isolated restoration. |
| Tenant identity and MySQL routing | PASS | Catalog route, active MySql provider, shard template hrms_{shardKey}, and connected tenant schema checked. |
| Root connection quota restored | PASS | Queried MAX_USER_CONNECTIONS for root@localhost. |
| Migration lock released | PASS | IS_USED_LOCK returned NULL when the lock was free. |
| Welcome Invitation tables | PASS | Both required tables must exist with the InnoDB engine. |
| Column types, nullability and defaults | PASS | Compared all declared columns against both MySQL migrations. |
| Outbox processing fields | PASS | Checked retry count, maximum attempts, due time, lease, processing and completion fields. |
| Indexes and uniqueness | PASS | Compared both primary keys, ordered idempotency keys, relationship and worker queue indexes. |
| Foreign keys and delete rules | PASS | Compared FK target schemas, columns and CASCADE, SET NULL or RESTRICT rules. |
| Invitation relationship integrity | PASS | Invalid batch relationships: 0. Invalid or cross-tenant attempt relationships: 0. |
| EF entity mapping compatibility | PASS | Compared migrated metadata to the reviewed entity properties and relationship/index configurations. |

[Sanitized query evidence](live-health-evidence.json) Â· [Applied migration history](migration-history.json) Â· [Excluded migration IDs](excluded-migrations.json)
