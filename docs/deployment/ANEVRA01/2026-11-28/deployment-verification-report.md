# ANEVRA01 deployment verification

## A. Migration verification

<!-- live-verification:start -->

Independent query time 2026-11-28T16:17:50.720374+00:00 UTC.

- Migration count 92. Final ID $(@{checkedAtUtc=2026-11-28T16:17:50.720374+00:00; readOnlyTransaction=True; connection=; tenantRoute=System.Object[]; rootQuota=0; migrationLockFree=True; migrationCount=92; finalMigration=20261013133934_AddWelcomeInvitationOutboxProcessing; employeeCount=5; checks=; migrationHistory=System.Object[]; excludedMigrations=System.Object[]; tables=System.Object[]; columns=System.Object[]; indexes=System.Object[]; foreignKeys=System.Object[]}.finalMigration).
- Employee rows 5. Original ID comparison PASS.
- Tenant route PASS. Root maximum connections 0.
- Migration lock free True. Excluded migration comparison PASS.

[Applied migration history](migration-history.json) Â· [Excluded migrations](excluded-migrations.json)

<!-- live-verification:end -->

## B. Database health

<!-- health-verification:start -->

**PASS**. The checks include live table names, column types and defaults, outbox columns, indexes, foreign keys, and relationship integrity.

[Per-check database health report](post-migration-health-report.md)

<!-- health-verification:end -->

## C. Welcome Invitation QA

| Suite | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Backend xUnit | 67 | 0 | 0 |
| Frontend Vitest | 12 | 0 | 0 |
| Total | 79 | 0 | 0 |

The backend run selected the Welcome Invitation suites and the employee portal account service suite. The frontend run selected Welcome Invitations and Page Access Management. Node 26’s experimental web storage interfered with jsdom in setup and teardown on the earlier attempts. The verified run disabled that Node feature and used jsdom storage.

The executed tests transmitted **zero external emails or SMS messages**. They used SQLite fixtures, in-process recording delivery doubles, stubbed HTTP responses, and provider-free preview startup. The expected mocked 503 exercised UI error handling. No live invitation worker was started or test record inserted. The backup-derived MySQL application scenarios remain **BLOCKED** pending the protected clone and isolated app run.

| # | Scenario | Observed coverage |
|---:|---|---|
| 1 | HR Admin creates a batch | Passed in policy and service fixtures with an explicit Send grant. The full HTTP-to-MySQL path remains pending. |
| 2 | Authorized users select eligible employees | Passed in frontend selection and backend preview/send tests. The service queued two eligible employees and excluded an employee without an address and one in another tenant. |
| 3 | Unauthorized users cannot create invites | Passed in the Send policy fixture. A view-only HR Admin and a sender resolving to the wrong tenant were denied. |
| 4 | Cross-tenant access denied | Passed in scoped policy, list/history and worker fixtures. |
| 5 | Invitation payloads | Passed with captured fake email, expected invite URL, and invalid-address rejection. |
| 6 | Secure tokens | Passed for stored token hash, activation and single-use enforcement. Source uses 32 cryptographically random bytes. |
| 7 | Duplicate invitations | Passed for same-key submission replay, race-safe claiming and restart suppression. Duplicate submissions using different keys still need an explicit MySQL test. |
| 8 | Multiple employees | Passed for mixed-results batch processing and UI partial acceptance with synthetic fixtures. |
| 9 | Outbox rows | Passed in SQLite service and processor fixtures. The Send test checked the batch, tenant, correlation ID, recipient snapshot, queue status and due time. MySQL persistence remains pending. |
| 10 | Retries and leases | Passed for bounded backoff, expired-lease recovery, stale-lease handling and competing claimants. |
| 11 | Simulated success | Passed with recording delivery doubles. |
| 12 | Simulated failures | Passed for transient retry, mixed outcomes and mocked email failure rollback. |
| 13 | Maximum retries | Passed. The processor stopped reclaiming an attempt at the maximum. |
| 14 | Reprocessing | Passed for a persisted successful delivery. A process crash between provider acceptance and committed local state remains untested. |
| 15 | Audit records | Passed for request metadata, processor status and history in SQLite. Request-to-audit persistence under MySQL remains pending. |
| 16 | Employee records unchanged | The synthetic before/after check passed. Production received no QA writes. The live-to-backup ID comparison and cloned app before/after check remain pending. |
| 17 | Tenant isolation | Passed in tenant-filtered query translation, history, preview and attempt processing fixtures. |
| 18 | No external delivery | Passed for the executed QA. Welcome Invitation delivery is email-based. The tests did not exercise SMS as an invitation feature. |

[Test counts and delivery isolation](welcome-invitation-qa.json)

## D. Remaining risks

- Run the protected collector to independently confirm the live history, original IDs, routing, root quota, lock and schema. Attach a sanitized original transcript if one exists.
- Run the direct API and UI Send workflow on an access-restricted copy of the already migrated backup-derived MySQL rehearsal clone with synthetic users and recipients. Keep API database startup and the invitation worker disabled and use a recording sender. Verify submission replay, outbox creation and auditing through the MySQL provider. The repository’s general provider acceptance runner invokes migrations and was excluded.
- Verify the intended HR Admin grants. The default seed for `HRAdmin` omits the Welcome Invitation permissions. The policy test accepted an explicit Send grant.
- Before starting a live invitation worker, validate its TLS delivery configuration and test the acceptance-to-commit crash window. The current tests cover restart after the local success state is persisted. The base API configuration enables the invitation worker, so the isolated API run needs `WelcomeInvitations__Enabled=false` and `Database__StartupMode=Disabled`.

## E. Final readiness

<!-- readiness:start -->

| Area | Status |
|---|---|
| Database migration | PASS |
| Database health | PASS |
| Welcome Invitation QA | BLOCKED |
| Application deployment readiness | NOT READY |

<!-- readiness:end -->
