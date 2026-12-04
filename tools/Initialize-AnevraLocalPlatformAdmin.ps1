[CmdletBinding()]
param([switch]$VerifyOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk' -or
    ([Console]::IsInputRedirected -and -not $VerifyOnly)) {
    throw 'Run from an interactive PowerShell console under the normal amitk Windows account.'
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$bootstrap = Join-Path $PSScriptRoot 'PlatformAdminBootstrap\bin\Release\net10.0\PlatformAdminBootstrap.dll'
$ca = [string](Join-Path $repo '.anevra01-september-recovery\recovery-mysql-ca.pem')
if (-not (Test-Path -LiteralPath $bootstrap -PathType Leaf)) {
    throw 'The PlatformAdminBootstrap Release build is missing.'
}

$profile = Join-Path $env:LOCALAPPDATA 'Temp\anevra01-recovery-credential.xml'
$administrator = $null
if (Test-Path -LiteralPath $profile -PathType Leaf) {
    $administrator = Import-Clixml -LiteralPath $profile
    if ($administrator -is [PSCredential] -and $administrator.UserName -ceq 'root') {
        $administrator = $administrator.Password
    }
}
if ($administrator -isnot [Security.SecureString] -or $administrator.Length -eq 0) {
    if ([Console]::IsInputRedirected) { throw 'The protected administrator credential is unavailable.' }
    $administrator = Read-Host 'Enter the local recovery MySQL administrator password for port 54198' -AsSecureString
}

$connection = [Data.Common.DbConnectionStringBuilder]::new()
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = 'C:\Program Files\dotnet\dotnet.exe'
$start.Arguments = '"' + $bootstrap + '" --confirm-platform-bootstrap --anevra01-recovery'
if ($VerifyOnly) { $start.Arguments += ' --verify-only' }
$start.WorkingDirectory = $repo
$start.UseShellExecute = $false
$process = $null
try {
    $connection['Server'] = '127.0.0.1'
    $connection['Port'] = 54198
    $connection['Database'] = 'hrms_catalog_anevra01_recovery'
    $connection['User ID'] = 'root'
    $connection['Password'] = [Net.NetworkCredential]::new('', $administrator).Password
    $connection['SslMode'] = 'VerifyCA'
    $connection['SslCa'] = $ca
    $start.EnvironmentVariables['DOTNET_ENVIRONMENT'] = 'Development'
    $start.EnvironmentVariables['Database__CatalogProvider'] = 'MySql'
    $start.EnvironmentVariables['ConnectionStrings__Catalog'] = $connection.ConnectionString
    $process = [Diagnostics.Process]::Start($start)
    $start.EnvironmentVariables.Remove('ConnectionStrings__Catalog')
    $connection.Clear()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) {
        throw 'Platform admin bootstrap stopped. Review the guarded bootstrap result before retrying.'
    }
} finally {
    $start.EnvironmentVariables.Remove('ConnectionStrings__Catalog')
    $connection.Clear()
    $administrator.Dispose()
    if ($process) { $process.Dispose() }
}
