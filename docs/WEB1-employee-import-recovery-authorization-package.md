<!-- LOCAL-WEB1-OWNER-START -->

## Local WEB1 Environment Ownership and Read-Only Authorization

| Field | Value |
|---|---|
| Environment | Local Development |
| Application | Anevra HRMS |
| Organization | Anevra Technology |
| Document preparation date | 2026-11-12 (preparation date only; not an approval or signature timestamp) |
| Environment owner | Amit Agarwal — identity confirmed by owner; attestation remains unsigned |
| Operator | Amit Agarwal — identity confirmed by owner; attestation remains unsigned |
| Approver | Amit Agarwal |
| Approver role | Local Development Environment Owner / Administrator |
| Tenant | WEB1 |
| Database provider | MySQL |
| Catalog database | hrms_catalog |
| Tenant database | hrms_web1 |
| Import operation ID | b89d04aa-1419-4c85-a7e3-48ab1d92d111 |
| Purpose | Read-only validation for existing employee bulk-import recovery readiness |
| Confirmed ownership and scope | WEB1 is local development; `hrms_catalog` and `hrms_web1` are on the owner's local development machine; owner administers the environment |
| Approval reference | `WEB1-RO-20261112-AA01` |
| Approval issue date | 2026-11-12 |
| Approval expiry date | 2026-11-19 |
| Operator electronic attestation | Recorded chat-based owner authorization; no cryptographic or handwritten signature claimed |
| Approver electronic attestation | Recorded chat-based owner authorization; source is the owner's statement in this conversation |
| Database account identifier | Catalog and tenant logins verified as `hrms_web1_ro@127.0.0.1` |
| MySQL endpoint/server identity | Configured endpoint `127.0.0.1:3306`; observed local server metadata recorded below; certificate/hostname validation remains PENDING |
| Read-only privilege verification | Catalog and tenant authentication verified; effective grants remain read-only |
| DBA privilege evidence | Catalog and tenant login evidence verified; no write/admin grants shown |
| TLS configuration and server identity verification | TLS REQUIRED login reported; certificate/hostname validation remains PENDING |
| Authorization status | OWNER READ-ONLY AUTHORIZATION: GRANTED — SUBJECT TO TECHNICAL PREREQUISITES |

### Permitted Scope (Owner-Authorized Read-Only)

- Verify database and server identity.
- Validate tenant routing.
- Inspect tables, foreign keys, indexes and composite keys.
- Inspect migration history and pending migrations.
- Verify recovery-audit table status.
- Run read-only metadata and validation queries.

### Prohibited Operations

- INSERT, UPDATE, DELETE, DDL or database migrations.
- Employee import recovery execution.
- Enabling or starting the import worker.
- Production deployment or employee data modification.
- Credential or database privilege changes.

### Owner Attestation — Chat-Based Electronic Authorization

Source: owner's statement in this conversation. No cryptographic signature, handwritten signature, independently verified identity, or timestamp beyond the documented approval date is claimed.

> "I approve the WEB1 read-only validation authorization with expiry 19 November 2026."

Owner: Amit Agarwal
Authority: Local Development Environment Owner / Administrator
Organization: Anevra Technology
Environment: Local Development
Approval reference: `WEB1-RO-20261112-AA01`
Approval issue date: 2026-11-12
Approval expiry date: 2026-11-19

This authorization covers read-only validation for existing employee bulk-import recovery readiness for WEB1, including `hrms_catalog` and `hrms_web1`, with operation ID `b89d04aa-1419-4c85-a7e3-48ab1d92d111`.

It does not authorize INSERT, UPDATE, DELETE, schema modifications, database migrations, employee import recovery, import worker startup, deployment or credential changes.

**Owner/Approver:** Amit Agarwal — chat-based authorization recorded; no independent identity verification claimed

**Electronic approval:** GRANTED — chat-based owner statement recorded; subject to technical prerequisites

**Approval date:** 2026-11-12

**Approval reference:** `WEB1-RO-20261112-AA01`

### Separate Operational Approvals

Backup, isolated restore, migration, import recovery, deployment
and worker startup each remain separately gated and PENDING.

<!-- LOCAL-WEB1-OWNER-END -->

# WEB1 Employee Bulk Import Recovery Authorization Package

Status: `OWNER READ-ONLY AUTHORIZATION GRANTED â€” TENANT LOGIN AND OPERATIONAL APPROVALS PENDING`

This package is an operator/DBA worksheet only. It contains no credentials, tokens, encryption keys, or cryptographic signatures. It records sanitized, owner-provided local MySQL server identity and catalog/tenant read-only authentication evidence; certificate validation, MigrationHost validation, and separate operational approvals remain `PENDING`.

## 0. TLS and MigrationHost readiness update — 2026-11-13

Status: `BLOCKED — live MySQL certificate does not satisfy VerifyFull`

The local MySQL server was inspected read-only with MySQL Shell, OpenSSL, and Windows `certutil`. No private-key file was opened. The previously observed server identity and TLS cipher remain consistent: MySQL `8.0.46`, server UUID `427ae1f9-8277-11f1-8100-e0d55d3beb5a`, endpoint `127.0.0.1:3306`, and cipher `TLS_AES_256_GCM_SHA384`.

| Check | Sanitized result | Status |
| --- | --- | --- |
| MySQL TLS variables | `have_ssl=YES`; `tls_version=TLSv1.2,TLSv1.3`; `ssl_ca=ca.pem`; `ssl_cert=server-cert.pem`; `require_secure_transport=OFF` | `VERIFIED — encryption available` |
| Live peer certificate subject | `CN=MySQL_Server_8.0.46_Auto_Generated_Server_Certificate` | `OBSERVED` |
| Live peer certificate issuer | `CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate` | `OBSERVED` |
| Live peer certificate validity | `2026-07-18 07:06:56Z` through `2036-07-15 07:06:56Z` | `CURRENT` |
| Live peer certificate SAN | No SAN extension reported by OpenSSL; Windows `certutil` also reported no DNS/IP SAN | `FAIL — neither 127.0.0.1 nor localhost is authorized for VerifyFull` |
| Approved CA path | `%LOCALAPPDATA%\Anevra\HRMS\WEB1Backup\Config\local-dev-ca.pem` exists; SHA-256 `7C5304AB8E99EB9254C6FE98F82473B379701BECBFEF17F86440649116A59645`; protected ACL; matches the staged public CA file | `PATH READY` |
| Approved CA against staged public certificate | OpenSSL `verify`: `OK`; staged certificate SANs were `IP Address:127.0.0.1`, `DNS:localhost` | `VERIFIED FOR STAGED MATERIAL ONLY` |
| Approved CA against live server | MySQL Shell `VERIFY_IDENTITY` failed with certificate verification failure; Oracle connector test failed with CA mismatch | `FAIL — live server uses a different CA/certificate` |
| Private-key handling | No private-key contents read or exposed | `VERIFIED` |
| Installed connector | `MySql.Data 26.7.0`, target `net10.0`; `MySqlSslMode.VerifyFull` and `SslCa` are accepted by the builder; `SslCa` maps to the connector certificate-file option | `CAPABILITY VERIFIED` |
| `hrms_web1_ro` process secret | Not present in the current process environment; existing User Secrets were not modified | `INJECTION REQUIRED AT RUN TIME` |
| MigrationHost `validate` | Not executed because the live certificate/CA/hostname prerequisites failed | `BLOCKED` |

The active peer certificate was obtained through OpenSSL MySQL STARTTLS inspection as public certificate material only. The staged `HRMS-LocalTLS-20261105-225218` certificate and CA were not treated as live server evidence. No certificate was generated, replaced, installed, or trusted by this task.

### Conditional read-only MigrationHost command

The following is the exact command to use only after the live MySQL certificate is replaced or otherwise approved with a SAN for the selected host, the live CA is copied to the approved path, and the `hrms_web1_ro` secret is injected through a protected process-scoped mechanism. It has not been executed in this turn:

```powershell
$oldAsp = $env:ASPNETCORE_ENVIRONMENT
$oldDot = $env:DOTNET_ENVIRONMENT
$oldCatalog = $env:ConnectionStrings__Catalog
$oldShard = $env:Sharding__MySqlConnectionStringTemplate
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:DOTNET_ENVIRONMENT = 'Development'

    # Populate these two variables from the approved secret source only.
    # Host must be the certificate SAN; use 127.0.0.1 only if it is present as an IP SAN.
    # Do not echo, log, persist, or place the password on the command line.
    $env:ConnectionStrings__Catalog = 'Server=<approved-san-host>;Port=3306;Database=hrms_catalog;User ID=hrms_web1_ro;Password=<injected-secret>;SslMode=VerifyFull;SslCa=<approved-ca-path>'
    $env:Sharding__MySqlConnectionStringTemplate = 'Server=<approved-san-host>;Port=3306;Database=hrms_{shardKey};User ID=hrms_web1_ro;Password=<injected-secret>;SslMode=VerifyFull;SslCa=<approved-ca-path>'

    dotnet run --no-build --project Backend/HRMS.MigrationHost -- validate `
      --catalog hrms_catalog `
      --tenant-id 16313e68-2e72-4a6a-b689-79b271cec295 `
      --tenant-code WEB1 `
      --shard web1 `
      --provider MySql
}
finally {
    if ($null -eq $oldAsp) { Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_ENVIRONMENT = $oldAsp }
    if ($null -eq $oldDot) { Remove-Item Env:DOTNET_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:DOTNET_ENVIRONMENT = $oldDot }
    if ($null -eq $oldCatalog) { Remove-Item Env:ConnectionStrings__Catalog -ErrorAction SilentlyContinue } else { $env:ConnectionStrings__Catalog = $oldCatalog }
    if ($null -eq $oldShard) { Remove-Item Env:Sharding__MySqlConnectionStringTemplate -ErrorAction SilentlyContinue } else { $env:Sharding__MySqlConnectionStringTemplate = $oldShard }
}
```

Do not run this command with the current live certificate, with `SslMode=Required`, with `TrustServerCertificate`, or with the existing root/test connection. The remaining technical blockers are: (1) the live certificate has no approved DNS/IP SAN, (2) the live server CA does not match the approved CA file, and (3) the restricted-account secret must be injected into the validation process without changing User Secrets.

## 0A. Local MySQL TLS certificate remediation plan — proposed, not approved

Status: `PLAN ONLY — NO CERTIFICATE, CONFIGURATION, ACCOUNT, OR SERVICE CHANGE PERFORMED`

This plan is limited to the local development MySQL80 service. It does not authorize production certificate work, account/grant changes, migrations, recovery, deployment, worker startup, or HRMS data changes. The plan requires a separate maintenance-window approval and an explicit owner/administrator approval before any operational command below is run.

### Existing service and TLS configuration

| Item | Observed value | Evidence / impact |
| --- | --- | --- |
| Windows service | `MySQL80`, running, automatic start | `sc.exe qc MySQL80` |
| Server executable | `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqld.exe` | Service configuration |
| Defaults file | `C:\ProgramData\MySQL\MySQL Server 8.0\my.ini` | Service `--defaults-file` reference |
| Service identity | `NT AUTHORITY\NetworkService` | Private key must be readable by this identity; do not grant broad access |
| Data directory | `C:\ProgramData\MySQL\MySQL Server 8.0\Data` | `my.ini` |
| Current explicit TLS directives | None found for `ssl_ca`, `ssl_cert`, or `ssl_key` | Live server is using the MySQL auto-generated certificate fallback |
| Current server TLS metadata | `have_ssl=YES`; `TLSv1.2,TLSv1.3`; `ssl_ca=ca.pem`; `ssl_cert=server-cert.pem`; `ssl_key=server-key.pem` | Read-only MySQL Shell query |
| Current secure-transport setting | `require_secure_transport=OFF` | Do not change as part of this certificate-only plan; account-level TLS requirements remain separately governed |

The exact proposed `my.ini` change is to add these three directives under the existing `[mysqld]` section, using the final approved absolute paths. Do not add or change `require_secure_transport` in this change:

```ini
ssl_ca=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/ca.pem
ssl_cert=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/server-cert.pem
ssl_key=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/server-key.pem
```

### Local applications and consumers affected

The certificate change affects every client that opens a TLS connection to `127.0.0.1:3306` or `localhost:3306`, even though it does not change database data or accounts. The known local consumers are:

- `HRMS.MigrationHost` (`Backend/HRMS.MigrationHost`) and the read-only validation scripts that use `ConnectionStrings__Catalog` and `Sharding__MySqlConnectionStringTemplate`.
- `HRMS.API` and the normal local backend configuration, including catalog and tenant shard connection strings.
- `HRMS.EmployeeImportPreflight`, `HRMS.EmployeeImportRecovery`, `HRMS.WelcomeInvitationOperator`, and other backend/test processes when configured with MySQL connection strings.
- Backend integration and provider-acceptance tests using `HRMS_MYSQL_TEST_CONNECTION` or `HRMS_MYSQL_CATALOG_TEST_CONNECTION`.
- MySQL Shell / MySQL CLI, database administration tools, and any local scripts using `mysqlsh`, `mysql.exe`, or an option file.
- Any local IDE, test runner, or background `dotnet` process holding a MySQL connection; current process inventory showed MySQL server processes and Node processes, but no separate HRMS service was identified.

Before approval, the operator must search active local process command lines and local configuration sources for additional MySQL clients. Command-line output must be reviewed for secrets and must never be recorded in this package. Stop all HRMS/API/worker/test processes that could use the server during the maintenance window, and restart them only after the client validation below passes.

### Proposed certificate chain and profile

Generate a new dedicated local-development CA and a separate MySQL server certificate. Do not reuse the live auto-generated CA, the stale staged CA, or any production CA. The final certificate must have:

- Subject identifying the local MySQL server, for example `CN=HRMS Local MySQL Server`.
- `subjectAltName` containing exactly the approved local identities: `IP:127.0.0.1` and `DNS:localhost`.
- `extendedKeyUsage=serverAuth` and `keyUsage=digitalSignature,keyEncipherment`.
- A validity period approved for local development, recommended 825 days or less for the server certificate and 5 years or less for the local CA; record UTC `notBefore`/`notAfter` values before installation.
- A CA signature verifiable with the dedicated CA public certificate.
- No private-key material copied into this repository, authorization package, logs, or chat.

The following commands are exact proposals only. They must not be run until the additional approval below is granted. Replace `<change-id>` with the approved maintenance identifier; do not use a production directory.

```powershell
$ErrorActionPreference = 'Stop'
$openssl = 'C:\Program Files\Git\mingw64\bin\openssl.exe'
$tlsRoot = 'C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-<change-id>'
$configPath = Join-Path $tlsRoot 'server-ext.cnf'
New-Item -ItemType Directory -Path $tlsRoot -Force | Out-Null
@'
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=critical,serverAuth
subjectAltName=critical,IP:127.0.0.1,DNS:localhost
'@ | Set-Content -LiteralPath $configPath -Encoding ascii -NoNewline

& $openssl genrsa -out (Join-Path $tlsRoot 'ca-key.pem') 4096
& $openssl req -x509 -new -nodes -key (Join-Path $tlsRoot 'ca-key.pem') `
  -sha256 -days 1825 -out (Join-Path $tlsRoot 'ca.pem') `
  -subj '/C=IN/O=Anevra Technology/OU=Local Development/CN=HRMS Local Development Root CA'
& $openssl genrsa -out (Join-Path $tlsRoot 'server-key.pem') 2048
& $openssl req -new -key (Join-Path $tlsRoot 'server-key.pem') `
  -out (Join-Path $tlsRoot 'server.csr') `
  -subj '/C=IN/O=Anevra Technology/OU=Local Development/CN=HRMS Local MySQL Server'
& $openssl x509 -req -in (Join-Path $tlsRoot 'server.csr') `
  -CA (Join-Path $tlsRoot 'ca.pem') -CAkey (Join-Path $tlsRoot 'ca-key.pem') `
  -CAcreateserial -out (Join-Path $tlsRoot 'server-cert.pem') `
  -days 825 -sha256 -extfile $configPath
Remove-Item -LiteralPath (Join-Path $tlsRoot 'server.csr'),(Join-Path $tlsRoot 'ca.pem.srl'),$configPath -Force
```

The key-generation command must run in a protected administrative session. The CA private key is a signing key and must not be placed in the MySQL data directory or readable by `NetworkService`. After issuance, protect the server key and public files with supported Windows ACLs. The following is the proposed ACL shape; verify the resulting owner and rules before installation:

```powershell
$tlsRoot = 'C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-<change-id>'
icacls $tlsRoot /inheritance:r
icacls $tlsRoot /grant:r 'SYSTEM:(OI)(CI)(F)' 'BUILTIN\Administrators:(OI)(CI)(F)' 'NT AUTHORITY\NetworkService:(OI)(CI)(RX)'
icacls (Join-Path $tlsRoot 'ca-key.pem') /inheritance:r /grant:r 'SYSTEM:(F)' 'BUILTIN\Administrators:(F)'
icacls (Join-Path $tlsRoot 'server-key.pem') /inheritance:r /grant:r 'SYSTEM:(F)' 'BUILTIN\Administrators:(F)' 'NT AUTHORITY\NetworkService:(R)'
icacls (Join-Path $tlsRoot 'ca.pem') /inheritance:r /grant:r 'SYSTEM:(R)' 'BUILTIN\Administrators:(R)' 'NT AUTHORITY\NetworkService:(R)'
icacls (Join-Path $tlsRoot 'server-cert.pem') /inheritance:r /grant:r 'SYSTEM:(R)' 'BUILTIN\Administrators:(R)' 'NT AUTHORITY\NetworkService:(R)'
```

The operator must verify that `NetworkService` can read only the server key and public certificate files, while the CA private key remains unavailable to it. If local policy requires a different supported ACL, stop and obtain security approval; never bypass ACLs.

### Backup and rollback procedure

Before changing `my.ini` or the active certificate references, obtain the approved maintenance-window authorization and capture a protected, timestamped backup outside the live TLS directory:

```powershell
$changeId = '<change-id>'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$ini = 'C:\ProgramData\MySQL\MySQL Server 8.0\my.ini'
$data = 'C:\ProgramData\MySQL\MySQL Server 8.0\Data'
New-Item -ItemType Directory -Path $backup -Force | Out-Null
sc.exe qc MySQL80 | Out-File (Join-Path $backup 'MySQL80-service.txt') -Encoding utf8
Copy-Item -LiteralPath $ini -Destination (Join-Path $backup 'my.ini.before')
Get-FileHash -LiteralPath $ini -Algorithm SHA256 | ConvertTo-Json | Set-Content (Join-Path $backup 'my.ini.before.sha256')
Copy-Item -LiteralPath (Join-Path $data 'ca.pem'),(Join-Path $data 'server-cert.pem'),(Join-Path $data 'server-key.pem') -Destination $backup
Get-ChildItem $backup -File | Get-FileHash -Algorithm SHA256 | Export-Csv (Join-Path $backup 'files.sha256.csv') -NoTypeInformation
```

If validation fails after the change, stop HRMS clients, restore the previous `my.ini` and the previous certificate references/files from the protected backup, verify hashes and ACLs, restart `MySQL80`, and rerun only the read-only TLS identity checks. Do not delete the failed change directory until the owner/security reviewer confirms retention. If the service cannot start, do not repeatedly restart it; capture the sanitized Windows/MySQL service error and use the approved rollback owner.

### Post-change validation sequence

Run these only after the maintenance-window approval, installation, and restart. All output must be sanitized before recording.

```powershell
$openssl = 'C:\Program Files\Git\mingw64\bin\openssl.exe'
$tlsRoot = 'C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-<change-id>'
& $openssl x509 -in (Join-Path $tlsRoot 'server-cert.pem') -noout -subject -issuer -dates -ext subjectAltName -ext extendedKeyUsage
& $openssl verify -purpose sslserver -CAfile (Join-Path $tlsRoot 'ca.pem') (Join-Path $tlsRoot 'server-cert.pem')
$null | & $openssl s_client -connect 127.0.0.1:3306 -starttls mysql -CAfile (Join-Path $tlsRoot 'ca.pem') -verify_ip 127.0.0.1 -verify_return_error
$null | & $openssl s_client -connect 127.0.0.1:3306 -starttls mysql -CAfile (Join-Path $tlsRoot 'ca.pem') -verify_hostname localhost -verify_return_error
```

Using MySQL Shell, the exact read-only CLI check is:

```powershell
mysqlsh --sql --host=127.0.0.1 --port=3306 --user=hrms_web1_ro --passwords-from-stdin `
  --ssl-ca="C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-<change-id>\ca.pem" `
  --ssl-mode=VERIFY_IDENTITY --database=hrms_catalog `
  -e "SELECT DATABASE(),@@version,@@server_uuid,@@hostname,@@port; SHOW SESSION STATUS LIKE 'Ssl_cipher';"
```

Supply the password only through the interactive protected stdin mechanism; do not put it in the command line, an option file committed to the repository, or logs. Repeat the same read-only check for `hrms_web1`. The `MySql.Data`/MigrationHost check is the conditional process-scoped `validate` command in section 0; both connection strings must use the approved SAN host, `SslMode=VerifyFull`, and the new CA path. It must report `VALIDATE OK` before any separate migration or recovery approval is considered.

### Maintenance-window and restart checklist

- [ ] Separate owner approval identifies this local-only TLS change, change ID, operator, date/time window, and rollback owner.
- [ ] Security approval confirms the CA profile, SANs, server-auth EKU, validity, key sizes, and ACLs.
- [ ] Application inventory is complete; HRMS API, MigrationHost, workers, test runners, and other MySQL clients are stopped or confirmed disconnected.
- [ ] Protected backup contains `my.ini`, current certificate files, service configuration output, ACL evidence, and SHA-256 hashes.
- [ ] New certificate chain and live peer certificate pass OpenSSL SAN, EKU, validity, and chain checks.
- [ ] Only the three explicit TLS directives are added to `[mysqld]`; no account, grant, database, or `require_secure_transport` change is made.
- [ ] `MySQL80` is restarted once within the window; service status, listener ownership, and configured defaults-file identity are verified.
- [ ] MySQL CLI read-only checks pass for both databases using `hrms_web1_ro` and VERIFY_IDENTITY.
- [ ] MySql.Data VerifyFull compatibility and process-scoped MigrationHost `validate` pass; no migration/worker command is run.
- [ ] HRMS clients are restarted one at a time and their sanitized TLS connection health is checked.
- [ ] Rollback remains available until the owner closes the window.

### Additional approval required

The existing `WEB1-RO-20261112-AA01` authorization does not approve certificate generation, installation, `my.ini` modification, ACL changes, service restart, or application restart. Obtain a new explicit local-development TLS maintenance approval that names the change ID, paths, certificate profile, affected consumers, maintenance window, backup location, rollback owner, and post-change validation commands. Keep the current status `PENDING`; do not infer approval from the read-only database authorization.

## 0B. TLS maintenance approval worksheet — separate approval required

Status: `OWNER CONDITIONAL TLS AUTHORIZATION GRANTED — EXECUTION READINESS PENDING PREREQUISITE VERIFICATION`

This section is a review worksheet, not an approval or signature. Values marked `APPROVED` are limited to already established scope facts. Values marked `PROPOSED` are planning values only. Values marked `PENDING` require an explicit owner/security/operations decision and must not be treated as authorization.

### Approval record

| Field | Status | Value / decision required |
| --- | --- | --- |
| Existing read-only authorization | `APPROVED` for its stated scope only | `WEB1-RO-20261112-AA01`; expires 2026-11-19; does not authorize TLS maintenance |
| Environment | `APPROVED` | Local Development only |
| MySQL service | `APPROVED` | `MySQL80` |
| Endpoint | `APPROVED` | `127.0.0.1:3306` |
| Databases in surrounding recovery scope | `APPROVED` | `hrms_catalog`, `hrms_web1`; no database change is in this TLS scope |
| Proposed change reference | `APPROVED` | `WEB1-TLS-20261113-01` |
| Approval date | `APPROVED` | 2026-11-13 |
| Approval type | `APPROVED` | Conditional owner authorization |
| Approval scope | `APPROVED` | Development-only MySQL TLS certificate/CA installation, documented `my.ini` updates, and controlled MySQL80 restart |
| Maintenance window | `PENDING` | Owner must specify start/end date, time, and timezone |
| Operator | `PENDING` | Amit Agarwal is the owner/administrator; execution operator confirmation remains required |
| Approver | `GRANTED` | Amit Agarwal |
| Approver authority | `GRANTED` | Local Development Environment Owner / Administrator |
| Organization | `APPROVED` | Anevra Technology |
| Environment | `APPROVED` | Local Development |
| Backup owner | `GRANTED — directory-only` | `AMIT\amit` is authorized to create/protect the new directory; broader file/database backup ownership remains `PENDING` |
| Rollback owner | `PENDING` | Named person authorized to restore files and restart MySQL80 if validation fails |
| Security/ACL reviewer | `PENDING` | Named reviewer for CA/key ACLs and `NetworkService` read access |
| Owner conditional TLS authorization | `GRANTED` | Conditional on verified backups, rollback readiness, certificate security, and controlled restart |
| Maintenance execution readiness | `PENDING` | Prerequisite verification and maintenance-window details remain outstanding |
| Approval evidence | `GRANTED` | Owner’s chat statement recorded below; no handwritten or cryptographic signature claimed |

### Owner conditional authorization statement

> I have reviewed the TLS maintenance worksheet and personally approve change WEB1-TLS-20261113-01 for my local MySQL80 development environment, conditional on verified backups, rollback readiness, certificate security and a controlled restart. This does not authorize migrations, employee-import recovery, deployment or worker startup.

| Approval detail | Recorded value |
| --- | --- |
| Source | Owner’s statement in this conversation |
| Approver | Amit Agarwal |
| Authority | Local Development Environment Owner / Administrator |
| Organization | Anevra Technology |
| Environment | Local Development |
| Change reference | `WEB1-TLS-20261113-01` |
| Approval date | 2026-11-13 |
| Approval type | Conditional owner authorization |
| Scope | Development-only MySQL TLS certificate/CA installation, documented `my.ini` updates, and controlled MySQL80 restart |
| Signature claim | None; no handwritten or cryptographic signature, independent identity verification, or additional approval evidence is claimed |

### Exact maintenance scope for review

If approved, the scope is exactly:

1. Generate a dedicated local-development CA and MySQL server certificate under the proposed path `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-<change-id>\` with `IP:127.0.0.1`, `DNS:localhost`, and `serverAuth` EKU.
2. Protect the CA private key and server private key with the proposed Windows ACLs; permit `NT AUTHORITY\NetworkService` to read only the server key and public files required by MySQL80.
3. Capture the current configuration and certificate backup under the proposed path `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-<change-id>\`.
4. Add only these three `[mysqld]` directives to `C:\ProgramData\MySQL\MySQL Server 8.0\my.ini`:

   ```ini
   ssl_ca=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/ca.pem
   ssl_cert=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/server-cert.pem
   ssl_key=C:/ProgramData/MySQL/MySQL Server 8.0/HRMS-LocalTLS-<change-id>/server-key.pem
   ```

5. Restart `MySQL80` once within the approved window after all clients that may connect to MySQL have been stopped or confirmed disconnected.
6. Copy the approved public CA to the process validation path `C:\Users\amit\AppData\Local\Anevra\HRMS\WEB1Backup\Config\local-dev-ca.pem` only after its hash and chain have been reviewed; do not overwrite that file without recording the new approved hash.
7. Run only the read-only OpenSSL, MySQL Shell, and MySql.Data VerifyFull checks in section 0A, followed by the process-scoped MigrationHost `validate` command if and only if every prerequisite passes.
8. Restart affected HRMS clients one at a time and record sanitized connection-health results.

### Explicitly out of scope

The approval must exclude certificate work outside Local Development, production certificates, MySQL account/password/grant changes, `require_secure_transport` changes, schema or data changes, migrations, employee-import recovery, deployment, worker/API startup for recovery, and any use of `TrustServerCertificate` or non-verifying TLS modes.

### Validation acceptance criteria

All criteria must be `PASS` before the maintenance is considered successful:

| Criterion | Required result | Status |
| --- | --- | --- |
| Certificate profile | SAN includes `IP:127.0.0.1` and `DNS:localhost`; EKU includes `serverAuth`; validity is current | `PENDING` |
| Chain | OpenSSL `verify -purpose sslserver` succeeds against the new CA | `PENDING` |
| Live peer identity | OpenSSL STARTTLS checks succeed for both loopback IP and `localhost` hostname | `PENDING` |
| Windows ACLs | CA key is not readable by `NetworkService`; MySQL server key/public files are readable only by approved identities | `PENDING` |
| Service | MySQL80 is running from the approved executable and defaults file; listener is `127.0.0.1:3306` | `PENDING` |
| CLI | `hrms_web1_ro` connects to both databases with VERIFY_IDENTITY and returns the expected server UUID/cipher | `PENDING` |
| Connector | MySql.Data 26.7.0 opens both connections with `SslMode=VerifyFull` and the approved CA path | `PENDING` |
| Application | Affected HRMS clients reconnect successfully; no secret or employee data is recorded | `PENDING` |
| MigrationHost | Read-only `validate` returns `VALIDATE OK`; no migration/recovery/worker command is run | `PENDING` |

### Proposed rollback commands — not approved for execution

Use only if the rollback owner declares validation failure during the approved window. These commands restore the pre-change files captured in the protected backup; they do not alter databases or accounts.

```powershell
$ErrorActionPreference = 'Stop'
$changeId = '<change-id>'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$ini = 'C:\ProgramData\MySQL\MySQL Server 8.0\my.ini'
$data = 'C:\ProgramData\MySQL\MySQL Server 8.0\Data'
Stop-Service -Name MySQL80 -ErrorAction Stop
Copy-Item -LiteralPath (Join-Path $backup 'my.ini.before') -Destination $ini -Force
Copy-Item -LiteralPath (Join-Path $backup 'ca.pem'),(Join-Path $backup 'server-cert.pem'),(Join-Path $backup 'server-key.pem') -Destination $data -Force
Start-Service -Name MySQL80 -ErrorAction Stop
Get-Service -Name MySQL80 | Select-Object Name,Status
```

After rollback, rerun only the sanitized service identity, certificate, and read-only TLS checks. If MySQL80 does not start, stop further retries, preserve the backup and service logs, and escalate to the named rollback owner. The rollback command is `PENDING` until the owner explicitly approves the maintenance window and rollback authority.

### Approval completion block

```text
Proposed change reference: WEB1-TLS-20261113-01
Approved change reference: WEB1-TLS-20261113-01
Maintenance window: PENDING
Operator: PENDING — Amit Agarwal / execution confirmation required
Approver: Amit Agarwal — GRANTED
Approver authority: Local Development Environment Owner / Administrator
Approval date: 2026-11-13
Approval type: Conditional owner authorization
Backup owner: GRANTED — directory-only to AMIT\amit; broader backup ownership PENDING
Rollback owner: PENDING
Security/ACL reviewer: PENDING
Validation evidence reference: PENDING
Owner conditional TLS authorization: GRANTED
Maintenance execution readiness: PENDING PREREQUISITE VERIFICATION
Owner approval statement/signature: Statement recorded in chat; no signature claimed
```

## 0C. TLS pre-execution verification report — 2026-11-13

Status: `PRE-EXECUTION VERIFICATION COMPLETE — MAINTENANCE EXECUTION NOT READY`

This report records read-only checks only. No backup was created, no file was written, no certificate was generated or installed, `my.ini` was not modified, and `MySQL80` was not stopped or restarted.

### Verified environment evidence

| Check | Observed evidence | Result |
| --- | --- | --- |
| MySQL80 service identity | Service `MySQL80`; executable `C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqld.exe`; startup argument references `--defaults-file=C:\ProgramData\MySQL\MySQL Server 8.0\my.ini`; start account `NT AUTHORITY\NetworkService`; service running | `PASS` |
| Actual `my.ini` path | `C:\ProgramData\MySQL\MySQL Server 8.0\my.ini` exists; size observed 15,553 bytes | `PASS` |
| Current TLS references | MySQL reports relative names `ca.pem`, `server-cert.pem`, and `server-key.pem`; no explicit `ssl_ca`, `ssl_cert`, or `ssl_key` directives are present in `my.ini` | `PASS — current fallback documented` |
| Proposed certificate paths | `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-LocalTLS-WEB1-TLS-20261113-01\` does not yet exist | `PENDING — creation is an execution action` |
| Endpoint | `127.0.0.1:3306` | `PASS` |
| MySQL identity | Version `8.0.46`; server UUID `427ae1f9-8277-11f1-8100-e0d55d3beb5a`; hostname `Amit`; TLS cipher previously observed `TLS_AES_256_GCM_SHA384` | `PASS — existing sanitized evidence` |
| Current listener impact | Read-only TCP inventory found a MySQL listener/process (`mysqld`); no separate HRMS Windows service was identified | `PASS — restart impact remains for all client processes` |
| Potential applications | HRMS API, MigrationHost, preflight/recovery/operator tools, integration tests, MySQL Shell/CLI, IDE/test runners, and any local process using the endpoint are documented in section 0A | `PASS — inventory documented; clients must be rechecked during execution` |

### Backup and rollback readiness evidence

| Check | Observed evidence | Result |
| --- | --- | --- |
| Documented configuration backup destination | Proposed path `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01\` does not exist | `FAIL — no backup exists` |
| Backup destination parent | Parent `C:\ProgramData\MySQL\MySQL Server 8.0\` exists, but its ACL includes inherited `BUILTIN\Users` write access and `NetworkService` full control; this is not sufficient protection for the backup destination | `FAIL — protected destination must be created and ACL-reviewed during execution` |
| Current `my.ini` preservation | File exists and is readable for hash/backup preparation; no backup copy was made | `PENDING — separately authorized backup action` |
| Current TLS file preservation | MySQL names the current files relative to the data directory, but `Data\ca.pem`, `Data\server-cert.pem`, and `Data\server-key.pem` were not operator-readable during this check; no private-key content was read | `FAIL/PENDING — backup owner with approved access required` |
| Database backup prerequisite | Backup and isolated-restore requirements remain separately documented in sections 5A and the backup/restore runbooks; no database backup artifact was inspected or claimed here | `PENDING — separate evidence required` |
| Rollback commands | Commands are documented in section 0B and restore `my.ini` plus the pre-change TLS files, then restart MySQL80 and re-run read-only checks | `PASS — documentation only; not executed` |
| Rollback backup availability | Required backup directory/files do not yet exist; rollback owner is not named | `FAIL/PENDING` |

### Certificate and security readiness evidence

| Requirement | Documented requirement / observed evidence | Result |
| --- | --- | --- |
| Dedicated development CA | Section 0A specifies a dedicated local CA; current approved CA path contains the previously staged but live-mismatched CA | `PENDING — replacement requires execution approval` |
| Server certificate SANs | Required `IP:127.0.0.1` and `DNS:localhost`; current live auto-generated certificate has no SAN | `FAIL — current certificate` |
| Server authentication EKU | Required `serverAuth`; future certificate command and acceptance criteria specify it | `PASS — plan requirement; certificate not generated` |
| Validity and chain | Future certificate validity and OpenSSL chain checks are documented; no new certificate exists to verify | `PENDING` |
| Private-key ACLs | Proposed ACLs grant `NetworkService` read access to the server key only and exclude it from the CA key; no new key exists and current data-directory ACL could not be fully inspected by the operator | `PENDING/FAIL — security review and protected installation required` |
| Approved CA distribution path | `C:\Users\amit\AppData\Local\Anevra\HRMS\WEB1Backup\Config\local-dev-ca.pem` exists with protected ACL; its current contents are not the live server CA | `FAIL for current live server; replacement pending` |

### PASS / FAIL / PENDING readiness matrix

| # | Readiness item | Result | Evidence / next action |
| ---: | --- | --- | --- |
| 1 | Owner conditional authorization | `PASS` | Exact owner chat statement recorded in section 0B; scope excludes migrations, recovery, deployment, and worker startup |
| 2 | Exact change scope | `PASS` | Certificate/CA, three `my.ini` directives, protected ACLs, controlled restart, and read-only validation only |
| 3 | Maintenance window | `PENDING` | Owner must provide start/end time and timezone |
| 4 | MySQL service identity | `PASS` | MySQL80 executable, defaults file, service account, and running state verified |
| 5 | Configuration paths | `PASS/PENDING` | Existing paths verified; proposed TLS directory and explicit directives do not yet exist |
| 6 | Affected applications | `PASS/PENDING` | Consumers documented; all clients must be stopped/rechecked during the approved window |
| 7 | Configuration backup readiness | `FAIL` | Destination absent; parent ACL is not an approved protected backup ACL; current TLS files are not operator-readable |
| 8 | Database backup evidence | `PENDING` | No database backup artifact was inspected or claimed; separate backup/restore approval remains required |
| 9 | Certificate and CA requirements | `FAIL/PENDING` | Current live certificate has no SAN and current CA mismatches; future profile is documented but not executed |
| 10 | Private-key ACL readiness | `PENDING/FAIL` | Proposed ACL shape exists; new key and security review are absent; current data ACL inspection was unauthorized |
| 11 | Rollback readiness | `PENDING/FAIL` | Rollback commands are documented, but backup files and named rollback owner are absent |
| 12 | TLS validation commands | `PASS/PENDING` | OpenSSL, MySQL Shell, and MySql.Data VerifyFull commands are documented; none were run against a new certificate |
| 13 | Service restart authorization/prerequisites | `PENDING` | Conditional owner authorization exists; maintenance window, backup, ACL/security review, and rollback owner remain pending |
| 14 | Outstanding blockers | `FAIL/PENDING` | Backup protection, database backup evidence, certificate/CA installation, private-key ACL review, maintenance window, and named owners remain outstanding |

### Exact actions requiring separate execution authorization

The following actions remain outside this documentation-only turn and require execution authorization within the approved maintenance window:

1. Create the protected backup directory, capture `my.ini` and current TLS files, record hashes/ACLs, and obtain backup-owner confirmation.
2. Generate the dedicated CA and server certificate, validate SAN/EKU/validity/chain, and protect private keys with the approved ACLs.
3. Copy the approved CA to the protected process-validation path after recording its new hash; do not use the current mismatched CA.
4. Add the three approved TLS directives to `my.ini` and preserve a before/after diff for review.
5. Stop affected client applications, restart `MySQL80` once, and verify service identity/listener ownership.
6. Run OpenSSL and MySQL Shell VERIFY_IDENTITY checks for both databases, then the process-scoped MySql.Data/MigrationHost read-only validation if all checks pass.
7. Restart clients one at a time and record sanitized health evidence. Do not run migrations, recovery, deployment, or worker startup.

The owner’s conditional authorization does not by itself complete these prerequisites. Maintenance execution readiness remains `PENDING`.

## 0D. Backup and rollback preparation — proposed commands only

Status: `PENDING — no backup directory, ACL, certificate copy, database artifact, or rollback action was created`

This section prepares commands for a later, separately authorized maintenance execution. It does not grant permission to run them. The existing read-only WEB1 account must not be used as an assumed full-backup account, and no credential value is recorded here.

### Missing backup directory and required ACL

The documented TLS configuration backup destination is:

```text
C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01\
```

It does not currently exist. Its parent directory exists but has inherited broad permissions, including `BUILTIN\Users` write access and `NT AUTHORITY\NetworkService` full control. The backup directory must therefore be created with inheritance disabled and only the approved backup operator, `SYSTEM`, and local `BUILTIN\Administrators` granted access. `NetworkService` must not be granted access to the backup directory merely because it runs MySQL80.

Proposed creation and verification commands; do not execute until the backup owner, security/ACL reviewer, and maintenance window are recorded as `GRANTED`:

```powershell
$ErrorActionPreference = 'Stop'
$changeId = 'WEB1-TLS-20261113-01'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$operator = [Security.Principal.WindowsIdentity]::GetCurrent().Name
New-Item -ItemType Directory -Path $backup -Force | Out-Null
icacls $backup /inheritance:r
icacls $backup /grant:r "${operator}:(OI)(CI)(F)" 'NT AUTHORITY\SYSTEM:(OI)(CI)(F)' 'BUILTIN\Administrators:(OI)(CI)(F)'
icacls $backup /verify
Get-Acl -LiteralPath $backup | Select-Object Owner,AreAccessRulesProtected,AccessToString
```

The execution operator must confirm that the resulting ACL contains no inherited `BUILTIN\Users`, `Everyone`, `Authenticated Users`, or `NetworkService` grant. If the command would require bypassing Defender, taking ownership, or overriding an ACL denial, stop and obtain Windows security-owner direction; do not bypass the control.

The separate database backup root described by the existing runbook is proposed as:

```text
C:\Users\amit\AppData\Local\Anevra\HRMS\Backups\WEB1\
```

That directory has not been verified or created in this turn. It requires the runbook’s protected ACL of only the current operator, `SYSTEM`, and local Administrators, with a named retention/key custodian. Do not assume it exists because the path appears in documentation.

### MySQL80 identity and certificate-file access

Verified service identity:

```text
Service: MySQL80
Executable: C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqld.exe
Defaults file: C:\ProgramData\MySQL\MySQL Server 8.0\my.ini
Service account: NT AUTHORITY\NetworkService
Endpoint: 127.0.0.1:3306
```

MySQL reports the current certificate references as relative names `ca.pem`, `server-cert.pem`, and `server-key.pem`; with the configured data directory, the expected source paths are:

```text
C:\ProgramData\MySQL\MySQL Server 8.0\Data\ca.pem
C:\ProgramData\MySQL\MySQL Server 8.0\Data\server-cert.pem
C:\ProgramData\MySQL\MySQL Server 8.0\Data\server-key.pem
```

The current operator could not enumerate/read the data-directory ACL or these files; a read-only ACL query returned `UnauthorizedAccessException`, and no private-key content was opened. This is an access-control boundary, not evidence that the files are absent. The supported access method is a Windows administrator or explicitly authorized backup operator using an approved administrative session that already has read access. It must preserve the source ACLs and must not grant broad read access, copy key contents to the repository, or log file contents.

If a temporary read grant is considered necessary, it requires a separate Windows security-owner approval naming the identity, exact source paths, start/end time, read-only scope, removal step, and post-removal ACL evidence. No temporary grant is authorized by this document.

### Proposed configuration/TLS backup commands

Run only after the protected destination exists and the approved backup operator has access. These commands copy files; they are intentionally not executed here. The source permissions are not changed by the copy commands.

```powershell
$ErrorActionPreference = 'Stop'
$changeId = 'WEB1-TLS-20261113-01'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$ini = 'C:\ProgramData\MySQL\MySQL Server 8.0\my.ini'
$data = 'C:\ProgramData\MySQL\MySQL Server 8.0\Data'
$sourceFiles = @(
    $ini,
    (Join-Path $data 'ca.pem'),
    (Join-Path $data 'server-cert.pem'),
    (Join-Path $data 'server-key.pem')
)
foreach ($source in $sourceFiles) {
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Required source file is unavailable: $source" }
    Copy-Item -LiteralPath $source -Destination $backup -Force:$false
}
Get-FileHash -LiteralPath $sourceFiles -Algorithm SHA256 |
    Export-Csv -LiteralPath (Join-Path $backup 'source-files.sha256.csv') -NoTypeInformation
Get-ChildItem -LiteralPath $backup -File |
    Get-FileHash -Algorithm SHA256 |
    Export-Csv -LiteralPath (Join-Path $backup 'backup-files.sha256.csv') -NoTypeInformation
Get-Acl -LiteralPath $backup | Select-Object Owner,AreAccessRulesProtected,AccessToString |
    Out-File -LiteralPath (Join-Path $backup 'backup-directory-acl.txt') -Encoding utf8
```

The commands must fail closed if any source file is unavailable. They must not substitute the stale CA at the approved process path, and they must not use `TrustServerCertificate` or a non-verifying connection to make a backup appear successful. A backup evidence record may contain paths, timestamps, sizes, hashes, ACL summaries, operator, and approval references, but never private-key contents or credentials.

### Database backup and isolated-restore plan

The database backup is a separate prerequisite from the TLS file backup. No database backup exists by virtue of this document. The existing `docs/web1-employee-import-backup-setup.md` records that the operational streaming/encryption/restore adapters, key custody, and signed evidence producer are not yet ready for WEB1 use.

The approved future database plan is:

1. Obtain a separate backup-owner/security approval for an encrypted artifact covering both `hrms_catalog` and `hrms_web1`, or two individually evidenced artifacts. The `hrms_web1_ro` account is not assumed to have sufficient privileges for routines, events, triggers, metadata, or backup tooling; do not change its grants. Use a separately approved backup credential or a reviewed privilege evidence package.
2. Confirm the repaired certificate/CA passes VerifyFull/VERIFY_IDENTITY first, then verify catalog route, tenant identity, server UUID, endpoint, and that all base tables are InnoDB. Establish a DDL-free window; `--single-transaction` does not protect against concurrent DDL.
3. Use the reviewed MySQL 8.0.46 `mysqldump` streaming adapter with `--single-transaction`, `--routines`, `--events`, `--triggers`, `--hex-blob`, and `--set-gtid-purged=OFF`, writing stdout directly into the separately approved authenticated-encryption writer. Do not create a plaintext dump on disk.
4. Publish only an encrypted artifact and protected key metadata under the protected database backup root. Record source identity, UTC time, schema scope, artifact hash, encryption/key-custody reference, retention expiry, and approval references. Do not manually assert success flags.
5. Restore only into a newly created isolated MySQL instance/datadir on a distinct loopback port such as `34060`, with a distinct server UUID, no HRMS application or worker attached, and no existing `hrms_catalog` or `hrms_web1` target. Verify authenticated artifact integrity before restore.
6. Compare schema/table inventory, migration history, sanitized aggregate evidence, and expected database identity. Capture signed evidence only through the reviewed verifier. Keep the isolated instance available until evidence is reviewed, then clean it up through a separately approved cleanup step.

The existing script command shapes are planning references only and remain blocked by the runbook’s implementation/key-custody gate:

```powershell
# Candidate shape only; do not run until the backup/encryption/security gates pass.
.\scripts\Invoke-HRMSWeb1BackupRestoreVerification.ps1 `
  -BackupOnly `
  -EvidenceRoot 'C:\Users\amit\AppData\Local\Anevra\HRMS\Backups\WEB1' `
  -TlsCaPath 'C:\Users\amit\AppData\Local\Anevra\HRMS\WEB1Backup\Config\local-dev-ca.pem'

# Candidate isolated-restore preflight/restore shapes only; exact artifact hash,
# isolated datadir, server identity, and approved evidence paths are required.
.\scripts\Invoke-HRMSWeb1BackupRestoreVerification.ps1 -RestoreOnlyPreflight `
  -EncryptedBackupPath '<approved-encrypted-artifact>' `
  -EvidenceRoot '<approved-evidence-root>'
.\scripts\Invoke-HRMSWeb1BackupRestoreVerification.ps1 -RestoreOnly `
  -EncryptedBackupPath '<approved-encrypted-artifact>' `
  -EvidenceRoot '<approved-evidence-root>'
```

These are not claims that backup or restore is implemented, successful, or approved. The current plan remains `PENDING` until the reviewed backup adapter, encryption/key custody, isolated restore, and evidence-signing prerequisites are separately approved.

### Rollback verification preparation

Rollback must be verified from the protected pre-change evidence, not from memory. The rollback owner must:

1. Confirm the backup directory ACL and hashes before using it; reject missing, changed, or unreviewed files.
2. Compare the saved `my.ini` hash and saved source-file hashes with the pre-change manifest.
3. Restore only the original `my.ini`, `ca.pem`, `server-cert.pem`, and `server-key.pem` to their original locations using an approved administrative session; do not alter their source ACLs except as explicitly approved.
4. Confirm `sc.exe qc MySQL80` still references the approved executable and defaults file, then start MySQL80 only under the approved rollback decision.
5. Verify service status, process identity, listener ownership, MySQL version, server UUID, and sanitized TLS status. Do not claim VerifyFull success against the old certificate because the documented old certificate lacks SAN and the old CA mismatches the current approved CA.
6. Keep HRMS clients stopped until the restored TLS state has a separately approved validation outcome. If the old TLS state cannot satisfy the required verification policy, keep execution blocked and escalate rather than weakening TLS.

Proposed rollback command remains the command in section 0B. Its execution requires the named rollback owner, a maintenance window, verified backup hashes, and explicit rollback authorization. No rollback was performed here.

### Outstanding maintenance roles, window, and evidence

| Requirement | Status |
| --- | --- |
| Owner conditional TLS authorization | `GRANTED` — chat statement recorded in section 0B |
| Maintenance window with timezone | `PENDING` |
| Execution operator confirmation | `PENDING` |
| Backup owner | `GRANTED — directory-only to AMIT\amit; broader backup ownership PENDING` |
| Rollback owner | `PENDING` |
| Security/ACL reviewer | `PENDING` |
| Database backup/key custodian | `PENDING` |
| Isolated restore operator/reviewer | `PENDING` |
| Protected TLS backup directory and ACL evidence | `PENDING — not created` |
| Pre-change `my.ini`/TLS file hashes | `PENDING — not captured` |
| Encrypted database artifact and hash | `PENDING — none verified` |
| Isolated restore evidence/signature | `PENDING — none verified` |
| Rollback evidence | `PENDING — not executed` |

### Ordered execution checklist with approval checkpoints

1. **Checkpoint A — role/window approval:** record maintenance start/end time, timezone, execution operator, backup owner, rollback owner, security/ACL reviewer, database backup owner, and isolated-restore reviewer. Stop if any is missing.
2. **Checkpoint B — protected TLS backup approval:** create and ACL-protect the TLS backup directory; obtain ACL evidence; capture `my.ini` and current TLS files with hashes using approved privileged access; stop on any access denial or hash mismatch.
3. **Checkpoint C — database backup approval:** confirm separate database-backup and key-custody approval, protected root, approved credential, DDL-free window, and reviewed encrypted streaming adapter. Do not use `hrms_web1_ro` as an assumed backup credential.
4. **Checkpoint D — certificate security approval:** generate the dedicated CA/server certificate only after approval; validate SAN, EKU, validity, chain, private-key ACLs, and the approved CA distribution hash.
5. **Checkpoint E — configuration approval:** review the before/after `my.ini` diff; confirm only the three TLS directives change; preserve the original file and hashes.
6. **Checkpoint F — controlled restart approval:** stop affected client applications, restart MySQL80 once, verify service/process/listener identity, and stop on any unexpected service or endpoint change.
7. **Checkpoint G — read-only validation:** run OpenSSL, MySQL Shell VERIFY_IDENTITY for both databases, and MySql.Data VerifyFull/MigrationHost `validate`; do not run migration, recovery, deployment, or worker commands.
8. **Checkpoint H — client recovery and closeout:** restart clients one at a time, capture sanitized health evidence, retain rollback artifacts, and close the change only after the rollback owner and security reviewer sign off.

No checkpoint is completed by this documentation update. Operational execution remains blocked and separately authorized.

## 0E. Backup-preparation verification — 2026-11-13

Status: `BLOCKED — current operator lacks Windows administrator/elevated access and separate backup-owner/directory-creation authorization`

This verification was read-only. The dedicated backup directory was not created, no ACL was changed, no current TLS file was opened or copied, and no private key was accessed.

| Check | Actual result | Status |
| --- | --- | --- |
| Exact documented destination | `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01` | `VERIFIED` |
| Destination existence | Directory absent | `FAIL — no backup directory exists` |
| Parent existence | `C:\ProgramData\MySQL\MySQL Server 8.0` exists | `PASS` |
| Current operator | `AMIT\amit` | `VERIFIED` |
| Windows administrator role | Current operator is not in the Windows Administrators role | `FAIL` |
| Elevated access | Current process is not elevated | `FAIL` |
| Backup-owner role | No separate backup-owner assignment is recorded | `PENDING` |
| Directory-creation authorization | Exact owner authorization recorded in section 0G; limited to the new directory and its ACL | `GRANTED — limited scope` |
| Parent ACL | Owner `BUILTIN\Administrators`; inheritance enabled; `BUILTIN\Users` has inherited write; `NT AUTHORITY\NetworkService` has full control | `FAIL — does not meet protected-backup ACL requirement` |
| Proposed backup ACL | Documented target is operator + `SYSTEM` + local Administrators only, inheritance disabled, no `NetworkService`/Users access | `PENDING — cannot apply without authorized administrator` |
| `my.ini` source access | `C:\ProgramData\MySQL\MySQL Server 8.0\my.ini` exists and was readable for metadata; no backup copy was made | `PASS/PENDING` |
| Current TLS source access | Expected `Data\ca.pem`, `Data\server-cert.pem`, and `Data\server-key.pem` paths returned `UnauthorizedAccessException` for ACL access; no file contents were opened | `FAIL/PENDING — approved privileged backup operator required` |
| Certificate/key custody | No TLS private key was opened, copied, exported, or logged | `PASS` |
| Database backup | No database backup or restore artifact was inspected or created | `PENDING` |
| Rollback evidence | Rollback commands remain documented, but no pre-change backup or hashes exist | `PENDING/FAIL` |

### Precise blocker and required authorization

Directory creation and TLS-file backup must wait for all of the following:

1. A named backup owner and execution operator with Windows administrator/elevated access, or an explicitly authorized backup service identity that already has supported read access to the MySQL data directory.
2. Separate owner/security approval to create `HRMS-TLS-Backup-WEB1-TLS-20261113-01`, disable ACL inheritance on that directory, and apply the documented restricted ACL.
3. Explicit authorization for the backup operator to read the current TLS files, including `server-key.pem`, without changing the source ACL or copying key contents into logs/repository. If a temporary read grant is required, it must name the identity, exact paths, time bounds, removal step, and post-removal ACL evidence.
4. A separate database-backup/key-custody approval and a reviewed operational backup/isolated-restore adapter. The existing `hrms_web1_ro` authorization is not sufficient evidence for full logical backup privileges.
5. A scheduled maintenance window and named rollback owner before any file copy, certificate installation, `my.ini` edit, or service restart.

No command in sections 0D or 0B is authorized for execution by this verification. The next guarded action, after these approvals, is to run only the protected-directory creation commands, verify the ACL, then capture `my.ini` and TLS-file hashes through the approved privileged backup session. Database backup and isolated restore remain separate checkpoints.

## 0F. Administrator-readiness verification — 2026-11-13

Status: `CURRENT CODEX PROCESS BLOCKED — SEPARATE ELEVATED POWERSHELL EVIDENCE REPORTED, EXECUTION PREREQUISITES STILL PENDING`

| Check | Actual result | Status |
| --- | --- | --- |
| Windows operator identity | `AMIT\amit`; SID recorded in the local check only and not repeated as approval evidence | `PASS` |
| Administrator-group membership | Current Codex token is not in the Windows Administrators role; visible relevant groups were `BUILTIN\Users` and `NT AUTHORITY\Authenticated Users` | `FAIL — current Codex process` |
| PowerShell elevation | `WindowsPrincipal.IsInRole(Administrator)` returned `False` in the current Codex-hosted PowerShell process | `FAIL — current Codex process` |
| Separate elevated PowerShell evidence | Operator reports a separate Administrator PowerShell session returned `BUILTIN\Administrators — Enabled by default, Enabled group, Group owner` | `PASS — user-reported evidence; not independently verified by this process` |
| Documented backup destination | `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01` | `PASS — exact path confirmed` |
| Destination existence | Absent | `PASS for non-overwrite safety; creation remains pending` |
| MySQL data separation | Backup path is not equal to, inside, or containing `C:\ProgramData\MySQL\MySQL Server 8.0\Data` | `PASS — planned path does not target live data` |
| Parent ACL suitability | Inheritance enabled; inherited `BUILTIN\Users` write and `NetworkService` full control observed | `FAIL` |
| Documented directory ACL method | Disable inheritance, grant only approved operator/`SYSTEM`/local Administrators, verify ACL, and exclude Users/Everyone/Authenticated Users/NetworkService | `PASS — plan reviewed; not executed` |
| Existing source-permission rule | Planned file-copy commands state source permissions remain unchanged; no copy was attempted | `PASS — plan reviewed` |
| TLS-file access mechanism | Current Codex process cannot access the data-directory ACL/files; separate elevated-session evidence does not itself authorize key access or prove source-file readability | `FAIL/PENDING` |
| Directory-creation authorization | Exact limited owner authorization recorded in section 0G; execution remains confined to the separate elevated session | `GRANTED — limited scope` |
| Security/ACL approval | Named security/ACL reviewer remains `PENDING` | `PENDING` |

### Safe next operator action

Do not run the commands from the current Codex session. The separate elevated-session evidence distinguishes administrator readiness from this process, but does not complete directory-creation, backup-owner, security, key-custody, or maintenance-window approval. After those approvals are `GRANTED`, the elevated operator must run this verification and guarded directory-creation sequence in that separate session:

```powershell
$ErrorActionPreference = 'Stop'
$changeId = 'WEB1-TLS-20261113-01'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$data = 'C:\ProgramData\MySQL\MySQL Server 8.0\Data'
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($id)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Elevated Administrator PowerShell is required.' }
if (Test-Path -LiteralPath $backup) { throw 'Refusing to overwrite an existing backup directory.' }
if ([IO.Path]::GetFullPath($backup).TrimEnd('\').Equals([IO.Path]::GetFullPath($data).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) { throw 'Backup path must not equal the live data directory.' }
if ([IO.Path]::GetFullPath($backup).StartsWith([IO.Path]::GetFullPath($data).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Backup path must not be inside the live data directory.' }
$operator = [Security.Principal.WindowsIdentity]::GetCurrent().Name
New-Item -ItemType Directory -Path $backup -Force | Out-Null
icacls $backup /inheritance:r
icacls $backup /grant:r "${operator}:(OI)(CI)(F)" 'NT AUTHORITY\SYSTEM:(OI)(CI)(F)' 'BUILTIN\Administrators:(OI)(CI)(F)'
icacls $backup /verify
Get-Acl -LiteralPath $backup | Select-Object Owner,AreAccessRulesProtected,AccessToString
```

The operator must stop if the target already exists, if the ACL retains inherited/broad access, or if the command requests Defender/ACL bypass. After ACL evidence is reviewed, the same approved administrator/backup operator may evaluate source-file access. The current TLS files must not be opened or copied until key-custody approval is recorded. The approved method is read-only access through an existing privileged Windows identity; changing the live data-directory ACL is not part of this approval.

The planned backup path is confirmed separate from the live data directory: it is not equal to, inside, or a parent of `C:\ProgramData\MySQL\MySQL Server 8.0\Data`, and it is currently absent. The commands use `-Force:$false`/existence guards and do not overwrite existing files or directories.

Separate authorization remains required for the configuration/TLS file backup, encrypted database backup, isolated restore, certificate generation/installation, `my.ini` changes, service restart, and any client restart. No authorization is inferred from the owner’s conditional TLS approval alone.

## 0G. Approved backup-directory preparation authorization — 2026-11-13

Status: `DIRECTORY-CREATION AUTHORIZATION GRANTED — DIRECTORY NOT YET CREATED; BACKUP READINESS REMAINS PENDING`

### Exact owner authorization

> I authorize AMIT\amit, acting as the local development environment administrator and backup owner, to create the dedicated backup directory for change WEB1-TLS-20261113-01 and apply the reviewed protective ACL configuration.
>
> This authorization is limited to the new backup directory. It does not authorize changing source-directory permissions, accessing private keys, backing up databases, modifying my.ini, restarting MySQL, or executing import recovery.

| Approval detail | Recorded value |
| --- | --- |
| Source | Owner’s statement in this conversation |
| Change reference | `WEB1-TLS-20261113-01` |
| Authorized identity | `AMIT\amit` |
| Role | Local development environment administrator and backup owner |
| Authorized action | Create only `C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01` and apply the reviewed protective ACL |
| Directory-creation authorization | `GRANTED — limited to the new directory and its ACL` |
| Source-directory ACL changes | `NOT AUTHORIZED` |
| TLS/private-key access | `NOT AUTHORIZED` |
| Database backup/restore | `NOT AUTHORIZED` |
| `my.ini` or certificate changes | `NOT AUTHORIZED` |
| MySQL restart | `NOT AUTHORIZED` |
| Migration/recovery/deployment/worker startup | `NOT AUTHORIZED` |
| Signature/evidence claim | No handwritten or cryptographic signature claimed; no independent identity verification fabricated |

### Pre-execution path and security review

The current read-only check confirms the authorized target is absent, the live `Data` directory exists, and the target is not equal to, inside, or a parent of the live data directory. The reviewed ACL is inheritance-protected and grants only the current authorized operator, `NT AUTHORITY\SYSTEM`, and `BUILTIN\Administrators` full control. It grants no access to `NetworkService`, `BUILTIN\Users`, `Everyone`, or `Authenticated Users`.

The exact script prepared for the separate elevated Administrator session is:

```text
scripts/Prepare-Web1TlsBackupDirectory.ps1
```

The script is fail-closed: it verifies elevation with `WindowsPrincipal.IsInRole(Administrator)`, requires identity `AMIT\amit`, validates the exact path and live-data separation, refuses an existing target, creates only the target directory, applies the reviewed ACL, and verifies protected inheritance and exact principals. It does not read source TLS files, copy files, access private keys, touch `my.ini`, or contact MySQL.

### Exact next commands for the authorized elevated operator

Review the script and execute it only in a separately opened elevated Administrator PowerShell session. Do not run it from the current Codex process:

```powershell
Get-Content -LiteralPath 'D:\HRMS\scripts\Prepare-Web1TlsBackupDirectory.ps1'
& 'D:\HRMS\scripts\Prepare-Web1TlsBackupDirectory.ps1'
```

Expected output, if the separate authorized session succeeds, is limited to a directory/ACL result such as `DIRECTORY_CREATED_AND_ACL_VERIFIED`. That result would not mean TLS files, database backups, certificates, `my.ini`, or MySQL readiness are complete. If the script fails, preserve the error category and do not retry with bypasses or broader permissions.

### Remaining approval checkpoints

| Checkpoint | Status |
| --- | --- |
| Limited directory-creation authorization | `GRANTED` |
| Authorized operator/backup owner identity | `GRANTED — AMIT\amit, subject to separate elevated session verification` |
| Security/ACL reviewer | `PENDING` |
| Maintenance window | `PENDING` |
| Configuration/TLS file backup authorization | `PENDING` |
| TLS private-key/key-custody authorization | `PENDING` |
| Database backup/key-custody authorization | `PENDING` |
| Isolated restore authorization | `PENDING` |
| Certificate generation/installation authorization | `PENDING` |
| `my.ini` update/restart authorization | `PENDING` |
| Backup completion/readiness | `PENDING — directory not created and no files backed up` |

## 0H. RAV Endpoint Protection security review — 2026-11-13

Status: `BLOCKED — SECURITY REVIEW REQUIRED; FLAGGED SCRIPT NOT APPROVED OR EXECUTED`

### Detection evidence

| Field | Recorded value | Status |
| --- | --- | --- |
| Endpoint product | RAV Endpoint Protection / Reason Cybersecurity | `OBSERVED` from Windows Security Center provider metadata |
| Detection name | `Suspicious.File.ES` | `OWNER/OPERATOR-REPORTED DETECTION` |
| Flagged path | `D:\HRMS\scripts\Prepare-Web1TlsBackupDirectory.ps1` | `EXACT PATH CONFIRMED` |
| Git state | Untracked (`??`); not committed | `VERIFIED` |
| Execution state | Script has not been executed | `RECORDED — no execution authorized` |
| File state | File remains present, but reads fail with `System.IO.IOException`, HRESULT `0x800700E1`, stating the file contains a virus or potentially unwanted software | `BLOCKED` |
| Quarantine/deletion | No evidence of deletion or quarantine was established; file metadata remains visible | `UNCONFIRMED — do not infer remediation state from presence alone` |
| Windows Defender metadata | No corresponding Defender threat record was returned by the read-only query | `OBSERVED — RAV remains the relevant detector` |
| Source inspection | Not performed because endpoint protection blocks file access | `PENDING SECURITY REVIEW` |

The blocked file must not be opened through alternate readers, copied, renamed, restored, hashed, executed, or recreated to evade the detection. No endpoint exclusion or protection change is authorized.

### RAV-supported review path

No local RAV command-line or event-log submission workflow was established by the read-only inspection. Use the RAV/Reason Endpoint Protection management interface’s built-in detection details/report/submit-for-analysis action if that action is available to the owner or administrator. If the local product does not expose that action, submit the review request through ReasonLabs support using the official [ReasonLabs contact page](https://reasonlabs.com/contact-us) or the published support address `support@reasonlabs.com`; the official ReasonLabs help center also lists `helpcenter@reasonlabs.com` ([ReasonLabs Help](https://reasonlabs.com/help)).

Do not restore the file merely to submit it. Do not upload the blocked file, a private key, credentials, or employee data unless the endpoint-security owner and ReasonLabs support explicitly require and authorize that transmission. Prefer supplying detection metadata and the review request first; the security administrator can use the product’s controlled evidence/export workflow if needed.

### Concise review request

```text
Subject: Security review request — Suspicious.File.ES on WEB1 TLS directory-only preparation script

Product: RAV Endpoint Protection / Reason Cybersecurity
Detection: Suspicious.File.ES
Path: D:\HRMS\scripts\Prepare-Web1TlsBackupDirectory.ps1
Change reference: WEB1-TLS-20261113-01
Environment: Local Development only
Owner: Amit Agarwal, Anevra Technology
Git state: Untracked; never executed
Observed block: Windows read attempt failed with HRESULT 0x800700E1

Intended scope: create exactly one new backup directory at
C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-WEB1-TLS-20261113-01,
disable inheritance on that new directory, grant only the authorized operator,
SYSTEM, and local Administrators, verify the ACL, and exit.

The intended procedure does not access existing TLS files or private keys, change
source-directory ACLs, download or execute external code, modify antivirus
settings, change MySQL configuration, restart MySQL80, access databases, or run
migrations/recovery/workers. The script has not been executed. Please review the
blocked artifact and advise whether it is malicious, should remain blocked, or
may be resubmitted through an approved controlled workflow.
```

### Replacement-procedure approval gate

No replacement script or manual administrative procedure may be used until all of the following are separately recorded:

- RAV/Reason security review disposition or explicit security-owner direction.
- Confirmation that the replacement source was independently inspected and approved.
- Owner approval naming the exact replacement path/commands and limiting scope to the new backup directory and ACL only.
- Elevated operator identity and backup-owner confirmation for `AMIT\amit`.
- Security/ACL reviewer approval of the exact principals, inheritance state, and rights.
- Confirmation that the target is absent and outside the live MySQL data directory.

Security clearance would only unblock the directory-only preparation step. It would not approve TLS-file access, private-key custody, database backup, isolated restore, certificate generation, `my.ini` changes, MySQL80 restart, client restart, migration, recovery, deployment, or worker startup.

### Post-clearance TLS maintenance checklist

1. Record RAV security disposition and replacement-procedure approval.
2. Open a separately elevated Administrator PowerShell session and verify `WindowsPrincipal.IsInRole(Administrator)` and identity `AMIT\amit`.
3. Run only the approved directory-only preparation procedure; verify protected ACL and record sanitized evidence.
4. Obtain separate key-custody approval and authorized privileged access before backing up current TLS files; preserve source ACLs and never expose key contents.
5. Obtain separate database-backup/key-custody and isolated-restore approvals; use the reviewed encrypted streaming adapter only.
6. Complete certificate/CA security review, then separately approve certificate installation and the three `my.ini` directives.
7. Schedule and approve the controlled MySQL80 restart; validate service identity, OpenSSL chain/SAN/EKU, MySQL Shell VERIFY_IDENTITY, and MySql.Data VerifyFull.
8. Restart affected clients one at a time only after TLS validation; keep migrations, recovery, deployment, and workers separately gated.

### Outstanding blockers

`Suspicious.File.ES` security disposition, source inspection, replacement-procedure approval, security/ACL review, TLS-file/key-custody approval, database backup/restore approval, maintenance window, certificate installation approval, `my.ini` approval, and MySQL80 restart approval remain `PENDING`. Backup completion and TLS maintenance readiness must not be marked `PASS` from the owner’s directory-only authorization.

## 1. Read-only database validation authorization

### Scope

| Field | Value / status |
| --- | --- |
| Authorization type | Read-only WEB1 validation |
| Organization | Anevra Technology |
| Document preparation date | 2026-11-12 (preparation date only; not an approval or signature timestamp) |
| Operator | Amit Agarwal — identity confirmed by owner; attestation remains unsigned |
| Environment | Local Development |
| Tenant | `WEB1` |
| Catalog database | `hrms_catalog` |
| Tenant database | `hrms_web1` |
| Provider | MySQL |
| Purpose | Read-only validation before recovering the existing 10,000-employee bulk import |
| Employee import operation | `b89d04aa-1419-4c85-a7e3-48ab1d92d111` |
| Permitted access | Read-only database identity, schema, migration-history, and tenant-routing checks |
| Prohibited actions | All database writes, schema changes, migrations, recovery, deployment, and worker startup |
| Proposed status | `OWNER READ-ONLY AUTHORIZATION: GRANTED — SUBJECT TO TECHNICAL PREREQUISITES` |

### Authorization record

| Field | Completion |
| --- | --- |
| Operator name and identity | `Amit Agarwal — identity confirmed; attestation remains unsigned` |
| Operator team / organization | `Anevra Technology` |
| Approver name and identity | `Amit Agarwal — identity confirmed; final approval pending` |
| Approver authority / role | `Local Development Environment Owner / Administrator` |
| Approval reference / ticket / change record | `WEB1-RO-20261112-AA01` |
| Approval issued UTC | `2026-11-12 (documented approval date; timezone not claimed)` |
| Approval expires UTC | `2026-11-19 (expiry date; timezone not claimed)` |
| Owner attestation | `GRANTED — chat-based statement recorded from owner; no cryptographic or handwritten signature claimed` |
| Approved database scopes explicitly list both databases (`hrms_catalog`, `hrms_web1`) | `hrms_catalog; hrms_web1` |
| Approved credential/account reference (identifier only; no secret) | `hrms_web1_ro@127.0.0.1` verified for `hrms_catalog` and `hrms_web1` |
| Credential is restricted to read-only access | Catalog and tenant authentication verified; `SELECT` and `SHOW VIEW` only |
| Endpoint/server identity approved | `PENDING — certificate/hostname validation not verified` |
| Operator signature / electronic approval | `PENDING — owner action required` |
| Approver signature / electronic approval | `PENDING — owner action required` |
| Granted status | `OWNER READ-ONLY AUTHORIZATION: GRANTED — SUBJECT TO TECHNICAL PREREQUISITES` |

The owner read-only authorization is granted for the stated scope and dates, subject to the technical prerequisites above. It does not grant any separate operational approval. Do not infer technical verification from appsettings, User Secrets, an environment variable, or a migration allowlist.

### Verified Read-only MySQL Authentication Evidence — Catalog Login

The following sanitized evidence was provided separately for the successful `hrms_catalog` login using the existing account. No password, authentication hash, connection string, or raw credential material is recorded.

| Evidence | Recorded value | Status / limitation |
| --- | --- | --- |
| Owner authorization reference | `WEB1-RO-20261112-AA01` | Scope reference for local WEB1 read-only validation |
| Authentication result | Successful | Catalog login only |
| Effective account | `hrms_web1_ro@127.0.0.1` | Dedicated read-only account |
| Database | `hrms_catalog` | Catalog login verified; tenant login remains `PENDING` |
| Server hostname | `Amit` | Observed MySQL server metadata |
| Server port | `3306` | Matches the configured loopback endpoint |
| Server UUID | `427ae1f9-8277-11f1-8100-e0d55d3beb5a` | Matches the recorded local server identity |
| Effective privileges | `SELECT`, `SHOW VIEW` on `hrms_catalog` and `hrms_web1` | No write or administrative grants shown |
| TLS cipher | `TLS_AES_256_GCM_SHA384` | Encryption confirmed |
| Server-certificate identity verification | `PENDING` | `ssl-mode=REQUIRED` confirms encryption but does not verify hostname or certificate trust |

### Verified Read-only MySQL Authentication Evidence — Tenant Login

The following sanitized evidence was provided separately for the successful `hrms_web1` login using the same account and local MySQL server. No password, authentication hash, connection string, or raw credential material is recorded.

| Evidence | Recorded value | Status / limitation |
| --- | --- | --- |
| Owner authorization reference | `WEB1-RO-20261112-AA01` | Scope reference for local WEB1 read-only validation |
| Authentication result | Successful | Tenant login verified |
| Effective account | `hrms_web1_ro@127.0.0.1` | Dedicated read-only account |
| Database | `hrms_web1` | Tenant database identity verified |
| Server hostname | `Amit` | Observed MySQL server metadata |
| Server port | `3306` | Matches the configured loopback endpoint |
| MySQL version | `8.0.46` | Matches the approved local baseline |
| Server UUID | `427ae1f9-8277-11f1-8100-e0d55d3beb5a` | Matches the catalog-login server identity |
| TLS cipher | `TLS_AES_256_GCM_SHA384` | Encryption confirmed |
| Server-certificate identity verification | `PENDING` | `ssl-mode=REQUIRED` confirms encryption but does not verify hostname or certificate trust |

### Verified Local MySQL Administrative Connection Evidence

The following sanitized identity evidence was provided by the environment owner after an interactive administrative login using TLS `REQUIRED`. It distinguishes the configured client endpoint from the observed MySQL server metadata. The `root@localhost` account has administrative privileges and must not be treated as the approved read-only account.

| Evidence | Recorded value | Status / limitation |
| --- | --- | --- |
| Configured client endpoint | `127.0.0.1:3306` | Configuration value; local loopback endpoint |
| Observed MySQL hostname | `Amit` | Owner-provided server metadata |
| Observed MySQL port | `3306` | Owner-provided server metadata |
| Observed MySQL version | `8.0.46` | Owner-provided server metadata |
| Observed MySQL server UUID | `427ae1f9-8277-11f1-8100-e0d55d3beb5a` | Owner-provided server metadata |
| Effective administrative account | `root@localhost` | Administrative account; not read-only |
| Administrative login transport | TLS `REQUIRED` | Login evidence only; certificate/hostname validation remains PENDING |
| `hrms_catalog` existence | Confirmed by owner | Database identity still requires read-only validation evidence |
| `hrms_web1` existence | Confirmed by owner | Database identity still requires read-only validation evidence |
| Dedicated `hrms_web1_ro` account and grants | Catalog and tenant logins verified | No changes authorized here |

## 2. DBA read-only privilege checklist

The DBA must perform these checks using the approved account or approved access path. Do not place a password, connection string, token, or key in this worksheet.

| Check | Result |
| --- | --- |
| Account identifier recorded without secret material | `VERIFIED — hrms_web1_ro@127.0.0.1 for catalog and tenant logins` |
| Server identity matches the approved authorization record | `PENDING` |
| `hrms_catalog` is explicitly in scope | `VERIFIED` |
| `hrms_web1` is explicitly in scope | `VERIFIED` |
| `SELECT` is granted for required metadata/data validation | `VERIFIED — catalog and tenant evidence` |
| `SHOW VIEW` is granted if required by the approved query set | `VERIFIED — catalog and tenant evidence` |
| No `INSERT`, `UPDATE`, `DELETE`, `CREATE`, `ALTER`, `DROP`, `TRUNCATE`, `INDEX`, `GRANT OPTION`, or administrative write privilege | `VERIFIED — no write/admin grants shown` |
| No stored procedure or trigger path can perform writes under this account | `PENDING` |
| Credential is time-bounded or revocable | `PENDING` |
| DBA evidence reference | `WEB1-RO-20261112-AA01 — catalog authentication evidence` |
| DBA approval | `PENDING` |

Sanitized DBA evidence should contain only the account/role identifier, server identity, database names, privilege categories, timestamp, and evidence reference. Redact passwords, connection strings, tokens, certificates, and key material.

Suggested DBA checks, run by the DBA and not by this preparation task:

```sql
SELECT CURRENT_USER(), DATABASE(), @@version, @@server_uuid;
SHOW GRANTS;

SELECT GRANTEE, TABLE_SCHEMA, PRIVILEGE_TYPE
FROM information_schema.SCHEMA_PRIVILEGES
WHERE TABLE_SCHEMA IN ('hrms_catalog', 'hrms_web1');
```

The DBA should repeat the effective privilege check for both databases and confirm the account cannot write. A successful `SHOW GRANTS` result alone is not sufficient unless the grants are reviewed against the prohibited privilege list.

## 3. Existing MigrationHost read-only validation command

The repositoryâ€™s existing command is the `validate` command described by `HRMS.MigrationHost` usage. It opens the catalog and tenant contexts, checks identity, reports metadata, and states that no schema, migration-history, or seed writes are attempted.

### Read-only compatibility review

Source inspection confirms that `validate` calls `OpenTargetAsync`, `CheckIdentityAsync`, `ReportAsync`, and the MySQL recovery-audit table existence check. These paths open connections and issue identity, catalog-route, migration-history, and metadata reads only. They do not call `SaveChanges`, `MigrateAsync`, migration executors, seeders, recovery services, or worker code. The restricted account's `SELECT` privilege covers the required catalog and tenant reads; `SHOW VIEW` is retained for the approved query set but is not itself a write privilege.

Do not run `validate` until certificate identity and the process-scoped restricted-account configuration below are satisfied. The previously observed pending migrations are expected to be reported by validation and must not be applied by this command.

### Local TLS certificate inspection status

Read-only server metadata reported:

| Setting | Observed value |
| --- | --- |
| `have_ssl` | `YES` |
| `tls_version` | `TLSv1.2,TLSv1.3` |
| `ssl_ca` | `ca.pem` |
| `ssl_cert` | `server-cert.pem` |
| `ssl_key` | `server-key.pem` — private key contents were not read |
| `require_secure_transport` | `OFF` — account-level `REQUIRE SSL` remains the relevant restriction |
| MySQL data directory | `C:\ProgramData\MySQL\MySQL Server 8.0\Data\` |

The local `my.ini` exposes the default data directory but no explicit certificate overrides. The operator context cannot read the public certificate or CA files because their ACL denies access; the private key was not opened. Therefore the certificate SAN, issuer, validity, and trust chain are not verified. It is not yet established whether the certificate supports `127.0.0.1` as an IP SAN or requires an approved DNS hostname.

An owner/DBA with approved certificate-file access must inspect public material only:

```powershell
openssl x509 -in 'C:\ProgramData\MySQL\MySQL Server 8.0\Data\server-cert.pem' -noout -subject -issuer -dates -ext subjectAltName
openssl verify -CAfile 'C:\ProgramData\MySQL\MySQL Server 8.0\Data\ca.pem' 'C:\ProgramData\MySQL\MySQL Server 8.0\Data\server-cert.pem'
```

Record only whether SAN contains `IP Address:127.0.0.1` or an approved DNS name, and whether verification succeeds. Never copy private-key contents or certificate-chain secrets into this worksheet.

### Process-scoped restricted-account configuration

Use a separately approved secret-manager entry or protected validation configuration containing the `hrms_web1_ro` credential. Do not overwrite `ConnectionStrings:Catalog`, `Sharding:MySqlConnectionStringTemplate`, or normal User Secrets. The two process-scoped values must resolve to:

```text
ConnectionStrings__Catalog = Server=<approved-host>;Port=3306;Database=hrms_catalog;User ID=hrms_web1_ro;Password=<injected-secret>;SslMode=VerifyFull;SslCa=<approved-ca-path>
Sharding__MySqlConnectionStringTemplate = Server=<approved-host>;Port=3306;Database=hrms_{shardKey};User ID=hrms_web1_ro;Password=<injected-secret>;SslMode=VerifyFull;SslCa=<approved-ca-path>
```

Populate these values only through the approved secret/configuration mechanism, in the current process, without echoing them. If the certificate has only a DNS SAN, use that approved DNS hostname in both connection strings; do not substitute `127.0.0.1` with an unapproved alias. Clear the process-scoped values in the `finally` block after validation.

Run from `D:\HRMS`, only after the authorization and DBA gates are `GRANTED`:

```powershell
$oldEnvironment = $env:ASPNETCORE_ENVIRONMENT
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'

    dotnet run --project Backend/HRMS.MigrationHost -- validate `
      --catalog hrms_catalog `
      --tenant-id 16313e68-2e72-4a6a-b689-79b271cec295 `
      --tenant-code WEB1 `
      --shard web1 `
      --provider MySql
}
finally {
    if ($null -eq $oldEnvironment) {
        Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue
    } else {
        $env:ASPNETCORE_ENVIRONMENT = $oldEnvironment
    }
}
```

### Command prerequisites

- Authorization record is `GRANTED` and unexpired.
- DBA evidence confirms read-only privileges on both databases.
- Approved endpoint identity matches the authorization record.
- Certificate public-key SAN includes the selected host, and the CA verifies the server certificate.
- `SslMode=VerifyFull` and the approved CA path are used for both connections.
- Process-scoped `ConnectionStrings__Catalog` resolves with `hrms_web1_ro`; normal User Secrets are not overwritten.
- Process-scoped `Sharding__MySqlConnectionStringTemplate` resolves with `hrms_web1_ro` and contains `{shardKey}`.
- The requested tenant identity is exactly WEB1, the specified tenant ID, shard `web1`, and provider `MySql`.
- Capture stdout/stderr in a protected location; sanitize before sharing.
- Stop on any identity, authorization, provider, route, or migration-history mismatch.

Do not add `migrate`, `catalog-migrate`, `--confirm`, backup flags, approval flags, or recovery arguments to this command.

The exact command is:

```powershell
$oldAsp = $env:ASPNETCORE_ENVIRONMENT
$oldDot = $env:DOTNET_ENVIRONMENT
$oldCatalog = $env:ConnectionStrings__Catalog
$oldShard = $env:Sharding__MySqlConnectionStringTemplate
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:DOTNET_ENVIRONMENT = 'Development'

    # Populate the two process-scoped variables from the approved secret source here.
    # Do not echo, log, persist, or place the password in this command line.

    dotnet run --no-build --project Backend/HRMS.MigrationHost -- validate `
      --catalog hrms_catalog `
      --tenant-id 16313e68-2e72-4a6a-b689-79b271cec295 `
      --tenant-code WEB1 `
      --shard web1 `
      --provider MySql
}
finally {
    if ($null -eq $oldAsp) { Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_ENVIRONMENT = $oldAsp }
    if ($null -eq $oldDot) { Remove-Item Env:DOTNET_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:DOTNET_ENVIRONMENT = $oldDot }
    if ($null -eq $oldCatalog) { Remove-Item Env:ConnectionStrings__Catalog -ErrorAction SilentlyContinue } else { $env:ConnectionStrings__Catalog = $oldCatalog }
    if ($null -eq $oldShard) { Remove-Item Env:Sharding__MySqlConnectionStringTemplate -ErrorAction SilentlyContinue } else { $env:Sharding__MySqlConnectionStringTemplate = $oldShard }
}
```

## 4. Sanitized validation results template

| Validation | Expected | Result | Evidence reference |
| --- | --- | --- | --- |
| Authorization record | Granted and unexpired | `PENDING` | `PENDING` |
| Credential restriction | Read-only on both databases | `VERIFIED — catalog and tenant` | `WEB1-RO-20261112-AA01` |
| Catalog identity | `hrms_catalog` | `VERIFIED` | `WEB1-RO-20261112-AA01` |
| Catalog provider | MySQL | `VERIFIED` | `WEB1-RO-20261112-AA01` |
| WEB1 route count | Exactly one active route | `PENDING` | `PENDING` |
| Tenant ID | `16313e68-2e72-4a6a-b689-79b271cec295` | `PENDING` | `PENDING` |
| Tenant code | `WEB1` | `PENDING` | `PENDING` |
| Tenant host | `web1.localhost` | `PENDING` | `PENDING` |
| Shard key | `web1` | `PENDING` | `PENDING` |
| Tenant provider | MySQL | `VERIFIED` | `WEB1-RO-20261112-AA01` |
| Tenant database identity | `hrms_web1` | `VERIFIED` | `WEB1-RO-20261112-AA01` |
| MySQL version | Approved version/baseline | `8.0.46 — catalog and tenant login evidence` | `WEB1-RO-20261112-AA01` |
| MySQL server UUID | Matches approved endpoint record | `427ae1f9-8277-11f1-8100-e0d55d3beb5a — catalog and tenant login evidence` | `WEB1-RO-20261112-AA01` |
| Required schema tables | Present and expected baseline | `PENDING` | `PENDING` |
| Composite keys/indexes | Present and expected baseline | `PENDING` | `PENDING` |
| Foreign keys | Present and expected baseline | `PENDING` | `PENDING` |
| Catalog migration history | Read successfully; no unexpected entries | `PENDING` | `PENDING` |
| Tenant migration history | Read successfully; known prefix/order | `PENDING` | `PENDING` |
| Exact pending migration set | Record migration IDs only | `PENDING` | `PENDING` |
| `EmployeeImportRecoveryAudits` | Present/absent as observed; no write | `PENDING` | `PENDING` |
| Overall validation | PASS only if all gates pass | `PENDING` | `PENDING` |

Do not record connection strings, usernames where they reveal sensitive identity, passwords, tokens, encryption keys, or raw exception text. Migration IDs and sanitized failure categories are acceptable.

## 5. Separate approval gates

### A. Backup and restore approval

| Requirement | Status |
| --- | --- |
| Backup scope explicitly covers `hrms_catalog` and `hrms_web1` | `PENDING` |
| Backup completed and integrity verified | `PENDING` |
| Encryption and retention controls verified | `PENDING` |
| Restore performed in an isolated, non-WEB1 environment | `PENDING` |
| Isolated restore validated against approved schema/baseline | `PENDING` |
| Restore evidence reference | `PENDING` |
| Restore owner approval | `PENDING` |
| Granted status | `PENDING` |

### B. Migration approval

| Requirement | Status |
| --- | --- |
| Exact pending migration set reviewed | `PENDING` |
| Recovery-audit migration explicitly identified | `PENDING` |
| Backup approval is `GRANTED` | `PENDING` |
| Isolated restore approval is `GRANTED` | `PENDING` |
| Maintenance window approved | `PENDING` |
| Migration plan and ordered IDs approved | `PENDING` |
| `MigrationHost:AllowedApprovals` contains the external approval reference | `PENDING` |
| Migration operator and rollback owner assigned | `PENDING` |
| Granted status | `PENDING` |

### C. Recovery approval

| Requirement | Status |
| --- | --- |
| Operation ID matches `b89d04aa-1419-4c85-a7e3-48ab1d92d111` | `PENDING` |
| Read-only preflight passed | `PENDING` |
| Recovery-audit migration status approved for the chosen path | `PENDING` |
| Workbook storage and historical encryption-key availability verified | `PENDING` |
| Recovery operator, reason, and owner approval recorded outside this file | `PENDING` |
| Recovery scope limited to WEB1 operation | `PENDING` |
| Granted status | `PENDING` |

### D. Deployment approval

| Requirement | Status |
| --- | --- |
| Approved source/build hash recorded | `PENDING` |
| Production configuration source verified | `PENDING` |
| Deployment target and rollback artifact identified | `PENDING` |
| Storage, database, and TLS controls verified | `PENDING` |
| Deployment window approved | `PENDING` |
| Granted status | `PENDING` |

### E. Worker-start approval

| Requirement | Status |
| --- | --- |
| Recovery validation and migration gates are `GRANTED` | `PENDING` |
| Exact tenant and operation target recorded | `PENDING` |
| Normal API worker remains disabled | `PENDING` |
| No competing worker/API process can process the operation | `PENDING` |
| Worker startup window approved | `PENDING` |
| Stop/rollback owner assigned | `PENDING` |
| Granted status | `PENDING` |

## 6. Operator sequence

1. Complete the authorization record and obtain the approverâ€™s external approval reference.
2. Have the DBA verify effective read-only privileges on both databases and attach sanitized evidence.
3. Set `ASPNETCORE_ENVIRONMENT=Development` only for the validation process.
4. Run the exact `MigrationHost validate` command above.
5. Stop immediately on any endpoint, tenant-route, provider, schema, or migration-history mismatch.
6. Complete backup and isolated-restore approval before discussing migration execution.
7. Obtain separate migration, recovery, deployment, and worker-start approvals. None is implied by read-only validation approval.

Remaining `PENDING` fields cover certificate/hostname trust verification, MigrationHost validation gates, route/schema/history results from the restricted-account run, backup, restore, migration, recovery, deployment, and worker-start approvals.
