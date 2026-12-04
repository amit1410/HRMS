[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9-]{12,41}$')]
    [string] $RunId,
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $ServerIdentity,
    [string] $MySqlLoginPath = 'hrms_f1_admin',
    [string] $MySqlConfigEditor = 'mysql_config_editor.exe',
    [ValidatePattern('^8\.0\.46')]
    [string] $ExpectedVersionPrefix = '8.0.46'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$testsProject = Join-Path $repoRoot 'Backend\HRMS.Tests\HRMS.Tests.csproj'
$provisioningScript = Join-Path $PSScriptRoot 'Prepare-EmployeeImportF1Provisioning.ps1'
$composeFile = Join-Path $repoRoot 'deploy\employee-import\f1\docker-compose.f1.yml'
$approvedAdministratorUser = 'f1_admin'

if (-not $RunId) {
    $RunId = 'local-' + (Get-Date -Format 'yyyyMMddHHmmss') + '-' + (Get-Random -Minimum 1000 -Maximum 9999)
}
if ($RunId.Length -gt 41) { throw 'Generated run ID is unexpectedly too long.' }

foreach ($path in @($testsProject, $provisioningScript, $composeFile)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required repository artifact is missing: $path" }
}

# Keep all generated artifacts outside the repository and protected HRMS/MySQL paths.
# The filesystem gate requires a path segment named exactly for this run.
$runDirectory = Join-Path ([IO.Path]::GetTempPath()) "employee-import-f1-$RunId"
$storageRunDirectory = Join-Path $runDirectory $RunId
$storageRoot = Join-Path $storageRunDirectory 'workbooks'
$resultPath = Join-Path $runDirectory 'result.json'
$manifestPath = Join-Path $runDirectory 'ownership-manifest.json'
$storageConfigurationPath = Join-Path $runDirectory 'storage.json'
$reviewDirectory = Join-Path $runDirectory 'provisioning-review'
$acceptanceTestName = 'HRMS.Tests.EmployeeImportMySqlProviderAcceptanceEntryPoint.MySql_schema_and_minio_provider_acceptance'
$acceptanceFilter = "FullyQualifiedName~$acceptanceTestName"
$trxPath = Join-Path $runDirectory 'acceptance.trx'

if (Test-Path -LiteralPath $runDirectory) {
    throw "Refusing to reuse an existing run directory: $runDirectory"
}
New-Item -ItemType Directory -Path $storageRoot, $reviewDirectory -Force | Out-Null

$databasePrefix = 'hrms_ei1_' + $RunId.Replace('-', '_').ToLowerInvariant() + '_'
$catalogDatabase = $databasePrefix + 'catalog'
$tenantDatabase = $databasePrefix + 'tenant'
$migrationDownDatabase = $databasePrefix + 'migrationdown'
$databaseAllowlist = "$catalogDatabase,$tenantDatabase,$migrationDownDatabase"

if (($catalogDatabase.Length -gt 64) -or ($tenantDatabase.Length -gt 64) -or ($migrationDownDatabase.Length -gt 64)) {
    throw 'Generated disposable database name exceeds MySQL identifier length.'
}
if ($databaseAllowlist -match '(?i)(hrms_web1|hrms_catalog|web1)') {
    throw 'Generated database allowlist contains a protected or ambiguous name.'
}

function Request-Approval([string] $Operation) {
    $answer = Read-Host "Type APPROVE to authorize $Operation"
    if ($answer -cne 'APPROVE') { throw "Explicit approval was not provided for: $Operation" }
    return $true
}

function Invoke-MySqlIdentityProbe {
    $editor = Get-Command $MySqlConfigEditor -ErrorAction SilentlyContinue
    if (-not $editor) { throw "mysql_config_editor was not found: $MySqlConfigEditor" }
    $mysql = Get-Command mysql.exe -ErrorAction SilentlyContinue
    if (-not $mysql) { throw 'mysql.exe was not found on PATH.' }

    $query = 'SELECT @@hostname, @@port, VERSION(), CURRENT_USER();'
    $lines = @(& $mysql.Source "--login-path=$MySqlLoginPath" '--host=127.0.0.1' '--port=3306' '--database=mysql' '--batch' '--skip-column-names' '--execute' $query 2>$null)
    if ($LASTEXITCODE -ne 0 -or $lines.Count -ne 1) {
        throw 'Read-only MySQL identity probe failed or returned an unexpected result shape.'
    }
    $parts = $lines[0] -split "`t"
    if ($parts.Count -ne 4) { throw 'Read-only MySQL identity probe returned an unexpected column count.' }
    $observedPort = 0
    if (-not [int]::TryParse($parts[1], [ref] $observedPort)) { throw 'MySQL identity probe returned an invalid server port.' }
    if ($parts[0] -cne $ServerIdentity) { throw 'MySQL server hostname identity did not match the explicitly approved identity.' }
    if ($observedPort -ne 3306) { throw 'MySQL server port identity did not match the approved endpoint port 3306.' }
    if (-not $parts[2].StartsWith($ExpectedVersionPrefix, [StringComparison]::Ordinal)) { throw 'MySQL server version did not match the approved version prefix.' }
    if ([string]::IsNullOrWhiteSpace($parts[3])) { throw 'MySQL identity probe returned an empty CURRENT_USER value.' }
    $observedUser = ($parts[3] -split '@', 2)[0].Trim('`', '"')
    if ($observedUser -cne $approvedAdministratorUser) {
        throw "MySQL login path authenticated as an unapproved administrator account; expected $approvedAdministratorUser."
    }

    [pscustomobject]@{
        Hostname = $parts[0]
        Port = $observedPort
        Version = $parts[2]
        CurrentUser = $parts[3]
    }
}

function Assert-AcceptanceTestExists {
    $listOutput = @(& dotnet test $testsProject --no-restore --list-tests --filter $acceptanceFilter 2>&1)
    $listExitCode = $LASTEXITCODE
    if ($listExitCode -ne 0) { throw 'The acceptance test discovery command failed.' }
    $listedTests = @($listOutput | ForEach-Object { $_.ToString().Trim() })
    if ($listedTests -notcontains $acceptanceTestName) {
        throw "The selected TenRows acceptance test was not found: $acceptanceTestName"
    }
    Write-Host "Verified acceptance test exists: $acceptanceTestName"
}

function Assert-TenRowsResult {
    if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
        throw 'Sanitized result.json was not produced.'
    }
    try {
        $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
    }
    catch {
        throw 'Sanitized result.json is not valid JSON.'
    }
    if ($result.RunId -cne $RunId -or $result.Status -cne 'SCHEMA_PROVIDER_CHECKS_PASSED') {
        throw 'Sanitized result.json does not report the approved run as passed.'
    }
    if ($null -ne $result.Failure -or $null -ne $result.FailingCheckpoint) {
        throw 'Sanitized result.json contains a failure diagnostic for the acceptance run.'
    }
    if ($result.ProcessedRows -ne 10 -or $result.SuccessfulRows -ne 10) {
        throw 'Sanitized result.json does not confirm exactly ten processed and successful rows.'
    }
    if ($result.LastCompletedCheckpoint -cne 'ten_row_repeated_upload') {
        throw 'Sanitized result.json does not confirm the repeated-upload TenRows assertion.'
    }
    $requiredChecks = @(
        'Employee import operation/row tables and tenant keys verified on MySQL',
        'Durable prepare, confirm/queue, worker execution, generated code, audit association, and committed row outcomes',
        'Migration-down database rolled back in isolation'
    )
    foreach ($check in $requiredChecks) {
        if (@($result.CompletedChecks) -notcontains $check) {
            throw "Sanitized result.json is missing required acceptance assertion: $check"
        }
    }
}

Assert-AcceptanceTestExists
$approveConnection = Request-Approval 'the loopback MySQL identity/version read probe and connection approval'
$approveExistingLoopback = Request-Approval 'use of the explicitly approved ExistingLoopback MySQL mode'
$approveAdoption = Request-Approval 'use of the explicitly approved pre-provisioned run-scoped databases'
$identity = Invoke-MySqlIdentityProbe
Write-Host ("Verified MySQL endpoint: {0}:3306; version {1}; current user {2}" -f $identity.Hostname, $identity.Version, $identity.CurrentUser)

$approveMigration = Request-Approval 'run-scoped schema migrations'
$approveWorker = Request-Approval 'TenRows worker and HTTP acceptance processing'
$approveFileSystemStorage = Request-Approval 'run-scoped filesystem workbook storage'

# This existing script creates only review artifacts; it does not connect to MySQL or execute SQL.
$provisioningArguments = @{
    RunId = $RunId
    CatalogDatabase = $catalogDatabase
    TenantDatabase = $tenantDatabase
    MigrationDownDatabase = $migrationDownDatabase
    ApplicationUser = 'hrms_f1_app'
    StorageRoot = $storageRoot
    OutputDirectory = $reviewDirectory
}
try {
    & $provisioningScript @provisioningArguments
}
catch {
    throw "The existing F1 provisioning review script failed: $($_.Exception.Message)"
}

# Generate test-only encryption keys locally; no passwords or database credentials are stored here.
$keyBytesV1 = New-Object byte[] 32
$keyBytesV2 = New-Object byte[] 32
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($keyBytesV1)
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($keyBytesV2)
$keyV1 = [Convert]::ToBase64String($keyBytesV1)
$keyV2 = [Convert]::ToBase64String($keyBytesV2)
$storageJson = [ordered]@{
    EmployeeImportStorage = [ordered]@{
        Provider = 'FileSystem'
        RetentionDays = 7
        RootPath = $storageRoot
        Encryption = [ordered]@{
            ActiveKeyId = "f1-$RunId-v1"
            Keys = [ordered]@{
                "f1-$RunId-v1" = $keyV1
                "f1-$RunId-v2" = $keyV2
            }
        }
    }
}
$storageJson | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $storageConfigurationPath -Encoding UTF8

$env:HRMS_EMPLOYEE_IMPORT_F1_EXECUTE = 'true'
$env:HRMS_EMPLOYEE_IMPORT_F1_CI_REQUIRED = 'true'
$env:HRMS_EMPLOYEE_IMPORT_F1_ENVIRONMENT = 'isolated-employee-import-f1'
$env:HRMS_EMPLOYEE_IMPORT_F1_DATABASE_MODE = 'AdoptExistingEmpty'
$env:HRMS_EMPLOYEE_IMPORT_F1_MYSQL_MODE = 'ExistingLoopback'
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_EXISTING_LOOPBACK = if ($approveExistingLoopback) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_RUN_ID = $RunId
$env:HRMS_EMPLOYEE_IMPORT_F1_SERVER_IDENTITY = $ServerIdentity
$env:HRMS_EMPLOYEE_IMPORT_F1_HOST_PORT = '3306'
$env:HRMS_EMPLOYEE_IMPORT_F1_SERVER_PORT = '3306'
$env:HRMS_EMPLOYEE_IMPORT_F1_MYSQL_LOGIN_PATH = $MySqlLoginPath
$env:HRMS_EMPLOYEE_IMPORT_F1_MYSQL_CONFIG_EDITOR = $MySqlConfigEditor
$env:HRMS_EMPLOYEE_IMPORT_F1_MYSQL_CONNECTION = 'Server=127.0.0.1;Port=3306;Database=mysql;User ID=f1_admin;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true'
$env:HRMS_EMPLOYEE_IMPORT_F1_APPLICATION_MYSQL_CONNECTION = 'Server=127.0.0.1;Port=3306;Database=mysql;User ID=hrms_f1_app;Pooling=false;SslMode=Disabled;AllowPublicKeyRetrieval=true'
$env:HRMS_EMPLOYEE_IMPORT_F1_CATALOG_DATABASE = $catalogDatabase
$env:HRMS_EMPLOYEE_IMPORT_F1_TENANT_DATABASE = $tenantDatabase
$env:HRMS_EMPLOYEE_IMPORT_F1_MIGRATION_DOWN_DATABASE = $migrationDownDatabase
$env:HRMS_EMPLOYEE_IMPORT_F1_DATABASE_ALLOWLIST = $databaseAllowlist
$env:HRMS_EMPLOYEE_IMPORT_F1_MANIFEST_PATH = $manifestPath
$env:HRMS_EMPLOYEE_IMPORT_F1_RESULT_PATH = $resultPath
$env:HRMS_EMPLOYEE_IMPORT_F1_STORAGE_CONFIGURATION = $storageConfigurationPath
$env:HRMS_EMPLOYEE_IMPORT_F1_STORAGE_MODE = 'FileSystem'
$env:HRMS_EMPLOYEE_IMPORT_F1_FILESYSTEM_ROOT = $storageRoot
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_FILESYSTEM_STORAGE = if ($approveFileSystemStorage) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_CONNECTION = if ($approveConnection) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_ADOPTION = if ($approveAdoption) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_CREATE = 'false'
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_MIGRATION = if ($approveMigration) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_WORKER = if ($approveWorker) { 'true' } else { 'false' }
$env:HRMS_EMPLOYEE_IMPORT_F1_APPROVE_DELETE = 'false'
$env:HRMS_EMPLOYEE_IMPORT_F1_COMPOSE_PROJECT = "hrms-f1-$($RunId.ToLowerInvariant())"
$env:HRMS_EMPLOYEE_IMPORT_F1_COMPOSE_FILE = $composeFile
$env:HRMS_EMPLOYEE_IMPORT_F1_SCENARIO = 'TenRows'

if ($env:HRMS_EMPLOYEE_IMPORT_F1_SCENARIO -cne 'TenRows') { throw 'TenRows scenario was not fixed.' }
Write-Host "Starting exactly one TenRows acceptance run: $RunId"
Write-Host "Sanitized result: $resultPath"
Write-Host "Ownership manifest: $manifestPath"

try {
    # PowerShell is the interactive boundary. SecureString is used for entry; only the
    # child test process receives short-lived plaintext environment handoff values. They
    # are never placed in arguments, files, TRX, manifests, or result.json.
    function ConvertTo-PlainSecret([Security.SecureString] $Secret) {
        $pointer = [IntPtr]::Zero
        try {
            $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secret)
            return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
        }
        finally {
            if ($pointer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
        }
    }

    $adminPassword = Read-Host 'F1 administrator password' -AsSecureString
    $applicationPassword = Read-Host 'F1 restricted application password' -AsSecureString
    $env:HRMS_EMPLOYEE_IMPORT_F1_ADMIN_PASSWORD_HANDOFF = ConvertTo-PlainSecret $adminPassword
    $env:HRMS_EMPLOYEE_IMPORT_F1_APPLICATION_PASSWORD_HANDOFF = ConvertTo-PlainSecret $applicationPassword

    Push-Location $repoRoot
    try {
        & dotnet test $testsProject --no-restore --filter $acceptanceFilter --logger 'console;verbosity=minimal' --logger "trx;LogFileName=$trxPath"
        $testExitCode = $LASTEXITCODE
        if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
            throw 'The acceptance test did not produce a TRX result file.'
        }
        try { [xml]$trx = Get-Content -LiteralPath $trxPath -Raw }
        catch { throw 'The acceptance TRX result is not valid XML.' }
        $testResults = @($trx.TestRun.Results.UnitTestResult)
        if ($testResults.Count -eq 0) { throw 'The acceptance test executed zero tests.' }
        if (@($testResults | Where-Object { $_.outcome -ieq 'Skipped' }).Count -ne 0) {
            throw 'The acceptance test run contained a skipped test.'
        }
        if (@($testResults | Where-Object { $_.outcome -ine 'Passed' }).Count -ne 0) {
            throw 'The acceptance test run contained a failed or non-passed test.'
        }
        if ($testResults.Count -ne 1 -or $testExitCode -ne 0) {
            throw 'The selected acceptance test did not complete as exactly one passing test.'
        }
        Assert-TenRowsResult
    }
    finally {
        Pop-Location
    }

    Write-Host 'TenRows acceptance completed. Inspect the preserved sanitized result.json and ownership-manifest.json.'
}
finally {
    Remove-Item Env:HRMS_EMPLOYEE_IMPORT_F1_ADMIN_PASSWORD_HANDOFF -ErrorAction SilentlyContinue
    Remove-Item Env:HRMS_EMPLOYEE_IMPORT_F1_APPLICATION_PASSWORD_HANDOFF -ErrorAction SilentlyContinue
    Remove-Variable adminPassword, applicationPassword -ErrorAction SilentlyContinue
}
