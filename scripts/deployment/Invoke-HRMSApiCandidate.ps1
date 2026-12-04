[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Normal', 'Import')]
    [string]$Mode,

    [Parameter(Mandatory = $true)]
    [ValidateSet('B', 'C')]
    [string]$Approval,

    [int]$Port,

    [string]$ApiDllPath,

    [string]$ExpectedPackageManifestSHA256,

    [string]$DiagnosticDllPath,

    [string]$ExpectedDiagnosticDllSHA256
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'readiness.administrator_required: Run readiness and candidate startup from an elevated Windows PowerShell session.'
}
if (($Mode -eq 'Normal' -and $Approval -ne 'B') -or ($Mode -eq 'Import' -and $Approval -ne 'C')) {
    throw 'Normal API handover requires Approval B; import worker startup requires Approval C.'
}
if ($Port -eq 0) { $Port = if ($Mode -eq 'Normal') { 5080 } else { 5090 } }
if (($Mode -eq 'Normal' -and $Port -ne 5080) -or ($Mode -eq 'Import' -and $Port -ne 5090)) {
    throw 'The selected mode is restricted to its reviewed loopback port.'
}

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$apiDll = if ([string]::IsNullOrWhiteSpace($ApiDllPath)) {
    Join-Path $repositoryRoot 'Backend\HRMS.API\bin\Debug\net10.0\HRMS.API.dll'
} else {
    (Resolve-Path -LiteralPath $ApiDllPath -ErrorAction Stop).Path
}
$defaultDiagnosticDll = Join-Path $repositoryRoot 'Backend\HRMS.EmployeeImportPreflight\bin\Debug\net10.0\HRMS.EmployeeImportPreflight.dll'
$diagnosticDll = if ([string]::IsNullOrWhiteSpace($DiagnosticDllPath)) {
    if (-not [string]::IsNullOrWhiteSpace($ExpectedDiagnosticDllSHA256)) {
        throw 'ExpectedDiagnosticDllSHA256 requires an explicit DiagnosticDllPath.'
    }
    $defaultDiagnosticDll
} else {
    if ([string]::IsNullOrWhiteSpace($ExpectedDiagnosticDllSHA256)) {
        throw 'A reviewed SHA-256 is required with DiagnosticDllPath.'
    }
    (Resolve-Path -LiteralPath $DiagnosticDllPath -ErrorAction Stop).Path
}
if (-not (Test-Path -LiteralPath $apiDll -PathType Leaf) -or -not (Test-Path -LiteralPath $diagnosticDll -PathType Leaf)) {
    throw 'Build the API and preflight projects before the approved handover window.'
}
$freshnessCheck = Join-Path $PSScriptRoot 'Test-HRMSReadinessBinaryFreshness.ps1'
if (-not (Test-Path -LiteralPath $freshnessCheck -PathType Leaf)) {
    throw 'The read-only readiness binary freshness check is missing.'
}
. $freshnessCheck
$freshness = Test-HRMSReadinessBinaryFreshness -BinaryPath $diagnosticDll `
    -SourceRoot (Join-Path $repositoryRoot 'Backend\HRMS.EmployeeImportPreflight') `
    -ExpectedSHA256 $ExpectedDiagnosticDllSHA256
if (-not $freshness.IsFresh) {
    throw "The readiness diagnostic binary is unavailable or stale ($($freshness.Category)); rebuild before the approved handover window."
}
if ([IO.Path]::GetFileName($apiDll) -ne 'HRMS.API.dll') {
    throw 'ApiDllPath must identify the reviewed HRMS.API.dll package entry.'
}
if (-not [string]::IsNullOrWhiteSpace($ApiDllPath)) {
    if ([string]::IsNullOrWhiteSpace($ExpectedPackageManifestSHA256)) {
        throw 'A reviewed expected package manifest SHA-256 is required with ApiDllPath.'
    }
    $packageVerifier = Join-Path $PSScriptRoot 'Test-HRMSDeploymentPackage.ps1'
    & $packageVerifier -PackagePath (Split-Path -Parent $apiDll) -ExpectedManifestSHA256 $ExpectedPackageManifestSHA256
}

$keys = @(
    'DOTNET_ENVIRONMENT', 'ASPNETCORE_ENVIRONMENT',
    'EmployeeBulkImportWorker__Enabled', 'EmployeeBulkImportWorker__TargetTenantCode',
    'EmployeeBulkImportWorker__TargetOperationId', 'WelcomeInvitations__Enabled',
    'LeaveReminders__Enabled', 'ConfirmationReminders__Enabled', 'LeaveAccrual__Enabled',
    'AttendanceDeviceWorker__Enabled'
)
$oldValues = @{}
foreach ($key in $keys) { $oldValues[$key] = [Environment]::GetEnvironmentVariable($key, 'Process') }

try {
    $env:DOTNET_ENVIRONMENT = 'Development'
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    if ($Mode -eq 'Normal') {
        $env:EmployeeBulkImportWorker__Enabled = 'false'
        $readinessArgument = '--deployment-readiness-normal'
    }
    else {
        $env:EmployeeBulkImportWorker__Enabled = 'true'
        $env:EmployeeBulkImportWorker__TargetTenantCode = 'WEB1'
        $env:EmployeeBulkImportWorker__TargetOperationId = 'b89d04aa-1419-4c85-a7e3-48ab1d92d111'
        $env:WelcomeInvitations__Enabled = 'false'
        $env:LeaveReminders__Enabled = 'false'
        $env:ConfirmationReminders__Enabled = 'false'
        $env:LeaveAccrual__Enabled = 'false'
        $env:AttendanceDeviceWorker__Enabled = 'false'
        $readinessArgument = '--deployment-readiness'
    }

    if ($Mode -eq 'Normal') {
        $configurationAudit = Join-Path $PSScriptRoot 'Test-HRMSApiCandidateConfiguration.ps1'
        if (-not (Test-Path -LiteralPath $configurationAudit -PathType Leaf)) {
            throw 'The read-only normal-candidate configuration audit is missing.'
        }
        & $configurationAudit -ContentRoot (Join-Path $repositoryRoot 'Backend\HRMS.API')
        if ($LASTEXITCODE -ne 0) { throw 'Normal-candidate effective configuration audit failed.' }
    }

    Push-Location $repositoryRoot
    try { & dotnet $diagnosticDll $readinessArgument; $readinessExitCode = $LASTEXITCODE }
    finally { Pop-Location }
    if ($readinessExitCode -ne 0) {
        throw 'Readiness did not PASS; candidate startup was refused.'
    }

    Write-Host "Readiness PASS. Starting the reviewed $Mode API in the foreground on loopback port $Port."
    Write-Host 'Use Ctrl+C in this console for graceful host cancellation.'
    Push-Location (Join-Path $repositoryRoot 'Backend\HRMS.API')
    try { & dotnet $apiDll --urls "http://127.0.0.1:$Port"; exit $LASTEXITCODE }
    finally { Pop-Location }
}
finally {
    foreach ($key in $keys) {
        $value = $oldValues[$key]
        if ($null -eq $value) { Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($key, $value, 'Process') }
    }
}
