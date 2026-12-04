[CmdletBinding()]
param(
    [switch]$Apply,
    [string]$ApprovalFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $Apply -or -not $ApprovalFile) {
    throw 'The exact owner approval record and explicit Apply switch are required.'
}
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run from the normal amitk Windows account.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$recovery = Join-Path $repo '.anevra01-september-recovery'
$plan = Join-Path $PSScriptRoot 'AnevraHrAdminPermissionPlan.json'
$transaction = Join-Path $PSScriptRoot 'AnevraHrAdminPermissionTransaction.py'
$approval = Get-Content -LiteralPath $ApprovalFile -Raw | ConvertFrom-Json
if ($approval.status -cne 'APPROVED' -or $approval.action -cne 'ANEVRA01-HRADMIN-WELCOME-INVITATION-PERMISSIONS' -or
    $approval.tenantId -cne 'f92b6b9a-512a-42b2-b653-907cc2c1f70e' -or
    $approval.serverUuid -cne 'b67ecfdc-ea69-11f1-883e-a82bdd4e8222' -or
    (Get-FileHash -LiteralPath $plan).Hash -ine $approval.planSha256 -or
    (Get-FileHash -LiteralPath $transaction).Hash -ine $approval.transactionSha256) {
    throw 'Owner approval is absent or does not bind this transaction and plan.'
}
if ($approval.actorReviewReference -cnotmatch '^[a-f0-9]{12}$') { throw 'The approved audit actor reference is invalid.' }
$confirmedActor = Read-Host "If you are the approved ANEVRA01 TenantAdmin audit actor, enter reference $($approval.actorReviewReference)"
if ($confirmedActor -cne $approval.actorReviewReference) { throw 'Audit attribution was not confirmed.' }

$ca = Join-Path $recovery 'recovery-mysql-ca.pem'
if ((Get-FileHash -LiteralPath $ca).Hash -cne '03FD52CC05464078B7BBB61A07347C350DCCB1B7B13936A98B8D7BFFD3343833') {
    throw 'Recovery TLS CA mismatch.'
}
$shell = Join-Path $recovery 'mysql-shell-8.0.46-windows-x86-64bit\bin\mysqlsh.exe'
$credential = Import-Clixml -LiteralPath 'C:\Users\amitk\AppData\Local\Temp\anevra01-recovery-credential.xml'
if ($credential -is [PSCredential] -and $credential.UserName -ceq 'root') { $credential = $credential.Password }
if ($credential -isnot [Security.SecureString] -or $credential.Length -eq 0) {
    throw 'The existing protected root credential is unavailable.'
}
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\')
$work = Join-Path $temp ('anevra-permissions-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($work)
$priorHome = $env:MYSQLSH_USER_CONFIG_HOME
$priorLogin = $env:MYSQL_TEST_LOGIN_FILE
$priorPassword = $env:MYSQL_PWD
$payload = @{
    approval = $approval; planPath = [string]$plan; ca = [string]$ca
    password = [Net.NetworkCredential]::new('', $credential).Password
}
try {
    $env:MYSQLSH_USER_CONFIG_HOME = $work
    $env:MYSQL_TEST_LOGIN_FILE = Join-Path $work 'unused.cnf'
    $env:MYSQL_PWD = $null
    $output = @(ConvertTo-Json -InputObject $payload -Depth 5 -Compress |
        & $shell --no-defaults --py --no-wizard --quiet-start=2 --log-level=1 --log-sql=off "--file=$transaction")
    if ($LASTEXITCODE -ne 0) {
        $safeMessages = @($output | Where-Object { $_ -cmatch '^ACTIVATION_STOPPED [A-Za-z0-9_]+( MYSQL_CODE=[0-9-]+)?$' })
        throw ('Permission activation stopped. ' + ($safeMessages -join ' '))
    }
    if ($output -cnotcontains 'COMMITTED_5_DEFINITIONS_5_HRADMIN_GRANTS_5_AUDIT_EVENTS' -or
        $output -cnotcontains 'VERIFIED_HRADMIN_43_MANAGER_6_EMPLOYEE_8_AUDIT_5') {
        throw 'Commit status is unavailable. Verify the live state before any retry.'
    }
    $output | Where-Object { $_ -cin 'COMMITTED_5_DEFINITIONS_5_HRADMIN_GRANTS_5_AUDIT_EVENTS','VERIFIED_HRADMIN_43_MANAGER_6_EMPLOYEE_8_AUDIT_5' }
}
finally {
    $payload.Clear()
    $credential.Dispose()
    $env:MYSQLSH_USER_CONFIG_HOME = $priorHome
    $env:MYSQL_TEST_LOGIN_FILE = $priorLogin
    $env:MYSQL_PWD = $priorPassword
    $item = Get-Item -LiteralPath $work -Force
    if ($item.FullName -ceq $work -and $item.Parent.FullName -ceq $temp -and
        $item.Name -cmatch '^anevra-permissions-[a-f0-9]{32}$' -and
        -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
