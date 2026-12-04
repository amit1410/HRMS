[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$wrapper = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'Run-LocalTenRowsAcceptance.ps1')).Path
$provisioning = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'Prepare-EmployeeImportF1Provisioning.ps1')).Path

$tokens = $null
$errors = $null
[System.Management.Automation.Language.Parser]::ParseFile($wrapper, [ref]$tokens, [ref]$errors) | Out-Null
if ($errors.Count -ne 0) { throw 'Wrapper PowerShell syntax parse failed.' }
[System.Management.Automation.Language.Parser]::ParseFile($provisioning, [ref]$tokens, [ref]$errors) | Out-Null
if ($errors.Count -ne 0) { throw 'Provisioning PowerShell syntax parse failed.' }

$command = Get-Command -Name $provisioning -CommandType ExternalScript
$requiredParameters = @(
    'RunId', 'CatalogDatabase', 'TenantDatabase', 'MigrationDownDatabase',
    'ApplicationUser', 'StorageRoot', 'OutputDirectory'
)
foreach ($parameter in $requiredParameters) {
    if (-not $command.Parameters.ContainsKey($parameter)) {
        throw "Provisioning parameter metadata is missing: $parameter"
    }
}

$wrapperText = Get-Content -LiteralPath $wrapper -Raw
if ($wrapperText -notmatch '(?m)\& \$provisioningScript \@provisioningArguments\s*\r?\n') {
    throw 'Wrapper does not use the splatted provisioning argument boundary.'
}
if ($wrapperText -match '(?m)\& \$provisioningScript `') {
    throw 'Wrapper still uses the fragile backtick argument continuation.'
}
if ($wrapperText -match "The existing F1 provisioning review script failed.*LASTEXITCODE") {
    throw 'Wrapper still relies on LASTEXITCODE for provisioning script error handling.'
}
if ($wrapperText -notmatch [regex]::Escape('HRMS.Tests.EmployeeImportMySqlProviderAcceptanceEntryPoint.MySql_schema_and_minio_provider_acceptance')) {
    throw 'Wrapper does not select the existing provider acceptance entry point.'
}
if ($wrapperText -notmatch [regex]::Escape("HRMS_EMPLOYEE_IMPORT_F1_DATABASE_MODE = 'AdoptExistingEmpty'")) {
    throw 'Wrapper does not force AdoptExistingEmpty.'
}
if ($wrapperText -match '(?i)DATABASE_MODE\s*=\s*''CreateNew''') {
    throw 'Wrapper contains an unsafe CreateNew database mode.'
}
if ($wrapperText -match [regex]::Escape('EmployeeImportMySqlAcceptanceGateTests.MySql_schema_and_minio_provider_acceptance')) {
    throw 'Wrapper still contains the obsolete acceptance test filter.'
}
foreach ($requiredText in @(
        '--list-tests',
        'The selected TenRows acceptance test was not found',
        'HRMS_EMPLOYEE_IMPORT_F1_CI_REQUIRED',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_EXISTING_LOOPBACK = if',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_FILESYSTEM_STORAGE = if',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_CONNECTION = if',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_ADOPTION = if',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_MIGRATION = if',
        'HRMS_EMPLOYEE_IMPORT_F1_APPROVE_WORKER = if',
        "`$approvedAdministratorUser = 'f1_admin'",
        'MySQL login path authenticated as an unapproved administrator account',
        'HRMS_EMPLOYEE_IMPORT_F1_ADMIN_PASSWORD_HANDOFF',
        'HRMS_EMPLOYEE_IMPORT_F1_APPLICATION_PASSWORD_HANDOFF',
        'ConvertTo-PlainSecret',
        'Read-Host ''F1 administrator password'' -AsSecureString',
        'Read-Host ''F1 restricted application password'' -AsSecureString',
        'Remove-Item Env:HRMS_EMPLOYEE_IMPORT_F1_ADMIN_PASSWORD_HANDOFF',
        'Remove-Item Env:HRMS_EMPLOYEE_IMPORT_F1_APPLICATION_PASSWORD_HANDOFF',
        'Explicit approval was not provided for',
        'The acceptance test executed zero tests',
        'contained a skipped test',
        'contained a failed or non-passed test',
        'Assert-TenRowsResult')) {
    if ($wrapperText -notmatch [regex]::Escape($requiredText)) {
        throw "Wrapper preflight/result guard is missing: $requiredText"
    }
}
if ($wrapperText -match '(?i)Password\s*=.*\$env:HRMS_EMPLOYEE_IMPORT_F1_.*HANDOFF') {
    throw 'Wrapper must not write credential handoff values to a connection-string setting.'
}
foreach ($requiredText in @(
        '[IO.Path]::GetTempPath()',
        '$storageRunDirectory = Join-Path $runDirectory $RunId',
        '$storageRoot = Join-Path $storageRunDirectory ''workbooks''')) {
    if ($wrapperText -notmatch [regex]::Escape($requiredText)) {
        throw "Wrapper filesystem path construction is missing: $requiredText"
    }
}
foreach ($key in $requiredParameters) {
    if ($wrapperText -notmatch "(?m)^\s+$key\s*=\s*") {
        throw "Wrapper provisioning argument is missing: $key"
    }
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('hrms-f1-provisioning-regression-' + [Guid]::NewGuid().ToString('N'))
$tempStorage = Join-Path $tempRoot 'storage'
$tempOutput = Join-Path $tempRoot 'output'
New-Item -ItemType Directory -Path $tempStorage, $tempOutput -Force | Out-Null
try {
    $run = 'regression-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $prefix = 'hrms_ei1_' + $run.Replace('-', '_') + '_'
    $unique = @{
        RunId = $run
        CatalogDatabase = $prefix + 'catalog'
        TenantDatabase = $prefix + 'tenant'
        MigrationDownDatabase = $prefix + 'migrationdown'
        ApplicationUser = 'hrms_f1_app'
        StorageRoot = $tempStorage
        OutputDirectory = $tempOutput
    }
    try {
        & $provisioning @unique | Out-Null
    }
    catch {
        throw "Three unique disposable database names were rejected: $($_.Exception.Message)"
    }
    $plan = Get-Content -LiteralPath (Join-Path $tempOutput "employee-import-f1-$run-provisioning-review.txt") -Raw
    if ($plan -match '\$CatalogDatabase|\$TenantDatabase|\$MigrationDownDatabase|\$ApplicationUser') {
        throw 'Generated provisioning SQL contains unresolved PowerShell placeholders.'
    }
    if ($plan -match '(?im)^\s*CREATE\s+DATABASE\b|ALL\s+PRIVILEGES|''hrms_f1_app''@''%''|ON\s+\*\.\*') {
        throw 'Generated provisioning SQL contains unsafe database creation, broad host, or excessive privilege text.'
    }
    foreach ($requiredSqlText in @(
        "CREATE USER 'f1_admin'@'127.0.0.1'",
        "CREATE USER 'hrms_f1_app'@'127.0.0.1'",
        'CREATE ROUTINE', 'ALTER ROUTINE', 'EXECUTE', 'TRIGGER',
        "ON ``$($unique.CatalogDatabase)``.*",
        "ON ``$($unique.TenantDatabase)``.*",
        "ON ``$($unique.MigrationDownDatabase)``.*")) {
        if ($plan -notmatch [regex]::Escape($requiredSqlText)) { throw "Generated provisioning SQL is missing: $requiredSqlText" }
    }

    $duplicate = $unique.Clone()
    $duplicate.TenantDatabase = $duplicate.CatalogDatabase
    try {
        & $provisioning @duplicate | Out-Null
        throw 'Duplicate disposable database names were accepted.'
    }
    catch {
        if ($_.Exception.Message -like 'Duplicate disposable database names were accepted.*') { throw }
    }

    $protected = $unique.Clone()
    $protected.CatalogDatabase = 'hrms_catalog'
    try {
        & $provisioning @protected | Out-Null
        throw 'Protected database name was accepted.'
    }
    catch {
        if ($_.Exception.Message -like 'Protected database name was accepted.*') { throw }
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) { Remove-Item -LiteralPath $tempRoot -Recurse -Force }
}

Write-Output 'Run-LocalTenRowsAcceptance syntax/parameter-binding/validation regression: PASS'
