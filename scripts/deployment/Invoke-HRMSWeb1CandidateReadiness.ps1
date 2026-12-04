[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Normal', 'Import')]
    [string]$Mode,

    [Parameter()]
    [string]$DiagnosticDllPath
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'readiness.administrator_required: Run readiness from an elevated Windows PowerShell session.'
}
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$diagnosticDll = if ([string]::IsNullOrWhiteSpace($DiagnosticDllPath)) {
    Join-Path $repositoryRoot 'Backend\HRMS.EmployeeImportPreflight\bin\Debug\net10.0\HRMS.EmployeeImportPreflight.dll'
}
else {
    [System.IO.Path]::GetFullPath($DiagnosticDllPath)
}
if (-not (Test-Path -LiteralPath $diagnosticDll -PathType Leaf)) {
    throw 'readiness.binary_not_found: Build HRMS.EmployeeImportPreflight or provide a valid DiagnosticDllPath.'
}
Write-Verbose ("Invoking readiness binary: {0}" -f $diagnosticDll)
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
        $argument = '--deployment-readiness-normal'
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
        $argument = '--deployment-readiness'
    }

    Push-Location $repositoryRoot
    try { & dotnet $diagnosticDll $argument; $diagnosticExitCode = $LASTEXITCODE }
    finally { Pop-Location }
    exit $diagnosticExitCode
}
finally {
    foreach ($key in $keys) {
        $value = $oldValues[$key]
        if ($null -eq $value) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') }
        else { [Environment]::SetEnvironmentVariable($key, $value, 'Process') }
    }
}
