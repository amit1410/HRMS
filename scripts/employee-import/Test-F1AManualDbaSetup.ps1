[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$reviewRoot = Join-Path (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..\employee-import-f1-adopt-20261115-f1a\provisioning-review')).Path ''
$databaseSql = Get-Content -LiteralPath (Join-Path $reviewRoot 'employee-import-f1-adopt-20261115-f1a-manual-dba-setup.sql') -Raw
$accountSql = Get-Content -LiteralPath (Join-Path $reviewRoot 'employee-import-f1-adopt-20261115-f1a-manual-dba-account-setup.sql') -Raw
$grantsSql = Get-Content -LiteralPath (Join-Path $reviewRoot 'employee-import-f1-adopt-20261115-f1a-manual-dba-grants.sql') -Raw
$instructions = Get-Content -LiteralPath (Join-Path $reviewRoot 'employee-import-f1-adopt-20261115-f1a-manual-dba-instructions.txt') -Raw

foreach ($name in @('hrms_ei1_adopt_20261115_f1a_catalog', 'hrms_ei1_adopt_20261115_f1a_tenant', 'hrms_ei1_adopt_20261115_f1a_migrationdown')) {
    foreach ($content in @($databaseSql, $grantsSql)) {
        if ($content -notmatch [regex]::Escape($name)) { throw "Exact database name is missing: $name" }
    }
}
if ($databaseSql -match '(?im)^\s*(CREATE\s+USER|GRANT\b|FLUSH\s+PRIVILEGES)') { throw 'Database stage contains account or grant operations.' }
if ($accountSql -match '(?im)^\s*(CREATE\s+DATABASE|GRANT\b|FLUSH\s+PRIVILEGES)') { throw 'Account stage contains database or grant operations.' }
if ($grantsSql -match '(?im)^\s*(CREATE\s+DATABASE|CREATE\s+USER)') { throw 'Grant stage contains database or account creation.' }
if ($accountSql -notmatch "CREATE USER 'f1_admin'@'127\.0\.0\.1' IDENTIFIED BY RANDOM PASSWORD") { throw 'f1_admin is not server-generated.' }
if ($accountSql -notmatch "CREATE USER 'hrms_f1_app'@'127\.0\.0\.1' IDENTIFIED BY RANDOM PASSWORD") { throw 'hrms_f1_app is not server-generated.' }
foreach ($content in @($databaseSql, $accountSql, $grantsSql)) {
    if ($content -match '(?i)<SUPPLY-|<PASSWORD|--password\s*=|Password\s*=|IDENTIFIED\s+BY\s+') {
        if ($content -notmatch 'IDENTIFIED\s+BY\s+RANDOM\s+PASSWORD') { throw 'A SQL artifact contains a password placeholder or literal.' }
    }
}
if ($databaseSql.IndexOf('CREATE DATABASE `', [StringComparison]::OrdinalIgnoreCase) -lt $databaseSql.IndexOf('_f1a_database_absence_guard', [StringComparison]::OrdinalIgnoreCase)) { throw 'Database guard is not before creation.' }
if ($accountSql.IndexOf("CREATE USER 'f1_admin'", [StringComparison]::OrdinalIgnoreCase) -lt $accountSql.IndexOf('_f1a_account_absence_guard', [StringComparison]::OrdinalIgnoreCase)) { throw 'Account guard is not before creation.' }
if ($grantsSql -notmatch "ON ``hrms_ei1_adopt_20261115_f1a_catalog``\.\* TO 'hrms_f1_app'@'127\.0\.0\.1'") { throw 'Catalog grant is missing or broadened.' }
if ($grantsSql -notmatch "ON ``hrms_ei1_adopt_20261115_f1a_tenant``\.\* TO 'hrms_f1_app'@'127\.0\.0\.1'") { throw 'Tenant grant is missing or broadened.' }
if ($grantsSql -notmatch "ON ``hrms_ei1_adopt_20261115_f1a_migrationdown``\.\* TO 'hrms_f1_app'@'127\.0\.0\.1'") { throw 'Migration-down grant is missing or broadened.' }
if ($grantsSql -match "(?i)ALL\s+PRIVILEGES|ON\s+\*\.\*|'hrms_f1_app'@'%'|GRANT\s+OPTION") { throw 'Grant stage contains a broad privilege or host.' }
foreach ($required in @('manual-dba-setup.sql', 'manual-dba-account-setup.sql', 'manual-dba-grants.sql', 'manual-verification.sql', 'Do not run acceptance', 'Do not use --force', 'mysql_config_editor.exe set', '$LASTEXITCODE')) {
    if ($instructions -notmatch [regex]::Escape($required)) { throw "Manual sequence is missing: $required" }
}
if ($instructions -match '(?i)CREATE USER.*<') { throw 'Instructions contain a CREATE USER placeholder.' }
if ($instructions -match '(?i)--verbose|--log-error|Start-Transcript|Out-File|Tee-Object|Set-Clipboard|login-path=hrms_f1_app') { throw 'Instructions expose or persist the application password unsafely.' }
foreach ($command in @($instructions -split "`r?`n" | Where-Object { $_ -match '^& mysql\.exe|^& mysql_config_editor\.exe|^  The \.NET connectivity' })) {
    if ($command -match '(?i)--password\s*=|Password\s*=') { throw "A manual command contains a password argument: $command" }
}

Write-Output 'F1A manual DBA setup regression: PASS'
