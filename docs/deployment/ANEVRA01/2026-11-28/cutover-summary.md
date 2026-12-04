# ANEVRA01 cutover evidence · November 28, 2026

Approval `ANEVRA01-SEPTEMBER-CUTOVER-20261128-04-EAE943` authorized the single-session MySQL cutover from 21:05 to 22:05 IST. The approved source is `127.0.0.1:54198` with server UUID `b67ecfdc-ea69-11f1-883e-a82bdd4e8222`. ANEVRA01 routes from `hrms_catalog_anevra01_recovery` to `hrms_anevra01`. [Copied approval](cutover-approval.json)

The owner reported that the live launcher completed with 92 migrations, all five original employees, six later migrations excluded and root quota restored to zero. Correlated Windows events place the launcher engine start at 21:14:50 IST and stop at 21:15:46 IST. The original transcript and exact SQL commit timestamps were unavailable. [Operator-reported output](operator-reported-cutover.txt) · [Correlated engine events](launcher-engine-events.json)

The approved final migration is `20261013133934_AddWelcomeInvitationOutboxProcessing`. The approval binds encrypted backup `ANEVRA01-20261128T042203Z-769df522c3584b55ac4c6397f6e2ea9c`, SHA-256 `08BDC1F66008EDDF33FFAE44807A1FE011750710D4A775AF5C9EE9481FC0D191`, its isolated restore evidence, and the 30-day retention record.

The evidence manifest records which artifacts are present. The operator collector checks the pinned sources before copying them and verifies the live state in a MySQL read-only transaction over CA-verified TLS. It compares the live employee IDs with a separate restoration of the verified encrypted backup. The encrypted ID record is restricted to the Windows custodian and SYSTEM at the filesystem layer, bound to the custodian’s DPAPI account, and excluded from Git. [Evidence manifest](evidence-manifest.json) · [Package checksums](SHA256SUMS.txt)

The focused application tests used synthetic fixtures and isolated providers. Application readiness is tracked separately. [Database health](post-migration-health-report.md) · [Deployment verification](deployment-verification-report.md)

Run the evidence collector from the normal Windows session for `amitk`. It copies protected evidence, restores the encrypted baseline into a separate disposable instance for the ID comparison, and opens the live recovery instance only for read-only queries.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "D:\HRMS\tools\AnevraCutoverRehearsal\Collect-AnevraPostMigrationEvidence.ps1"
```
