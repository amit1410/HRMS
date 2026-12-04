[CmdletBinding()]
param([switch]$PreflightOnly, [switch]$RecoverQuota)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = 'D:\HRMS'
$root = Join-Path $repo '.anevra01-september-recovery'
$approval = 'ANEVRA01-SEPTEMBER-CUTOVER-20261128-03-C8427B'
$start = [DateTimeOffset]::Parse('2026-11-28T18:45:00+05:30')
$end = [DateTimeOffset]::Parse('2026-11-28T19:45:00+05:30')
$uuid = 'b67ecfdc-ea69-11f1-883e-a82bdd4e8222'
$tenantId = 'f92b6b9a-512a-42b2-b653-907cc2c1f70e'
$catalog = 'hrms_catalog_anevra01_recovery'
$database = 'hrms_anevra01'
$rootCredential = 'C:\Users\amitk\AppData\Local\Temp\anevra01-recovery-credential.xml'
$emergencyCredential = Join-Path $root 'cutover-emergency-03-C8427B.credential.xml'
$control = Join-Path $PSScriptRoot 'SingleSessionCutoverControl.py'
$shell = Join-Path $root 'mysql-shell-8.0.46-windows-x86-64bit\bin\mysqlsh.exe'
$dotnet = Join-Path $root 'dotnet\dotnet.exe'
$hostDll = Join-Path $repo 'Backend\HRMS.MigrationHost\bin\Release\net10.0\HRMS.MigrationHost.dll'

function Assert-Window {
    $now = [DateTimeOffset]::UtcNow
    if ($now -lt $start -or $now -ge $end) { throw 'Outside the approved November 28 18:45–19:45 IST window.' }
}

function Require-Hash([string]$Path, [string]$Sha256) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $Sha256) {
        throw ('Evidence hash mismatch for ' + (Split-Path $Path -Leaf))
    }
}

function Read-SecureCredential([string]$Path, [string]$User) {
    $credential = Import-Clixml -LiteralPath $Path
    if ($credential -is [PSCredential] -and $credential.UserName -ceq $User) { $credential = $credential.Password }
    if ($credential -isnot [Security.SecureString] -or $credential.Length -eq 0) {
        throw 'The DPAPI credential is invalid for this user.'
    }
    $credential
}

function Assert-KnownWritersPaused {
    $worker = Join-Path $root 'Get-AnevraCutoverWorkerState.ps1'
    Require-Hash $worker '63C3384DC6968C6F3AB9A87972BC598A1CF3C4676622F642B3B112E9807DB2E8'
    $source = Get-Content -LiteralPath $worker -Raw
    $boundary = $source.IndexOf('function Get-ActionProperty')
    if ($boundary -lt 0 -or $source.Substring(0,$boundary).Contains('Get-ScheduledTask')) {
        throw 'The verified worker filter is unavailable.'
    }
    $check = @'
if ($processes.Count -or @($services | Where-Object { $_.State -ne 'Stopped' -or $_.StartMode -ne 'Disabled' }).Count) {
    throw 'Known HRMS writers or their services are active.'
}
foreach ($task in Get-ScheduledTask) {
    if ($task.State -eq 'Disabled') { continue }
    if (($task.TaskPath + $task.TaskName) -match $scope) { throw 'An enabled HRMS scheduled task must be paused.' }
    foreach ($action in $task.Actions) {
        foreach ($property in 'Execute','Arguments') {
            $value = $action.PSObject.Properties[$property]
            if ($value -and $value.Value -match $scope) { throw 'An enabled HRMS scheduled action must be paused.' }
        }
    }
}
'@
    & ([ScriptBlock]::Create($source.Substring(0,$boundary) + [Environment]::NewLine + $check))
    $listener = @(Get-NetTCPConnection -State Listen -LocalPort 54198)
    if ($listener.Count -ne 1 -or $listener[0].LocalAddress -ne '127.0.0.1' -or
        (Get-Process -Id $listener[0].OwningProcess).ProcessName -ne 'mysqld' -or
        @(Get-NetTCPConnection -State Established -LocalPort 54198 -ErrorAction SilentlyContinue).Count) {
        throw 'The recovery listener or client state failed verification.'
    }
}

function Invoke-Control([string]$Mode, [hashtable]$Payload) {
    $temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\')
    $work = Join-Path $temp ('anevra-control-03-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($work)
    $process = $null
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $shell
    $startInfo.Arguments = '--no-defaults --py --no-wizard --quiet-start=2 --log-level=1 --log-sql=off --file="' + $control + '" ' + $Mode
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.EnvironmentVariables['MYSQLSH_USER_CONFIG_HOME'] = $work
    $startInfo.EnvironmentVariables['MYSQL_TEST_LOGIN_FILE'] = Join-Path $work 'unused.cnf'
    try {
        $process = [Diagnostics.Process]::Start($startInfo)
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine(($Payload | ConvertTo-Json -Depth 8 -Compress))
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(45000)) {
            $process.Kill()
            $process.WaitForExit()
            throw 'MySQL control check timed out. Verify the quota before retrying.'
        }
        $null = $errors.Result
        $lines = @($output.Result -split '\r?\n' | Where-Object { $_ })
        if ($process.ExitCode) {
            $safe = @($lines | Where-Object { $_ -match '^(EMERGENCY_OK|QUOTA_APPLIED|CONTROL_FAILURE:[a-z ]+:\w+:\d+)$' })
            throw ('MySQL control stopped. ' + ($safe -join ' '))
        }
        $lines
    } finally {
        if ($process) { $process.Dispose() }
        $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
        $item = Get-Item -LiteralPath $resolved -Force
        if ($resolved -cne $work -or $item.Parent.FullName -ine $temp -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected temporary MySQL Shell configuration directory.'
        }
        Remove-Item -LiteralPath $resolved -Force -Recurse
    }
}

if (($PreflightOnly -and $RecoverQuota) -or
    [Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Use the normal Windows account amitk and select at most one mode.'
}
if ($env:MYSQL_PWD -or $env:MYSQL_TEST_LOGIN_FILE -or $env:EmployeeImportStorage__ConfigurationFile) {
    throw 'Clear MySQL credential overrides and the external configuration overlay.'
}
if (-not $RecoverQuota) { Assert-Window }
Require-Hash $control 'D8614B5C0A72D65BF7AB7DEB6A4CF8E4EBAA31CEEFAD7DAFD16C3814975831B9'
$ca = Join-Path $root 'recovery-mysql-ca.pem'
Require-Hash $ca '03FD52CC05464078B7BBB61A07347C350DCCB1B7B13936A98B8D7BFFD3343833'
$approvalFile = Join-Path $repo 'docs\incident\anevra01-cutover-approval-20261128-03-C8427B.json'
Require-Hash $approvalFile '49DCAE0A04A73410B6A7DDF3F71832266CD490D6413F0FC19EB63AB735333B78'
$record = Get-Content -LiteralPath $approvalFile -Raw | ConvertFrom-Json
$payload = @{approval=$approval; ca=$ca}
$emergencySecret = $null
$rootSecret = $null
$priorEnv = @{}
$builder = [Data.Common.DbConnectionStringBuilder]::new()
try {
    if ($RecoverQuota) {
        $emergencySecret = Read-SecureCredential $emergencyCredential 'anevra_maintenance_recovery'
        $payload.emergency = [Net.NetworkCredential]::new('', $emergencySecret).Password
        $rollback = @(Invoke-Control 'recover' $payload)
        if ($rollback -cnotcontains 'QUOTA_RESTORED') { throw 'Emergency procedure did not verify quota restoration.' }
        Write-Output 'QUOTA_RESTORED 0'
        return
    }

    $backupFolder = Join-Path $root 'encrypted-backups'
    $backupId = $record.evidence.backupId
    $backup = Join-Path $backupFolder "$backupId.backup-evidence.json"
    $restore = Join-Path $backupFolder "$backupId.restore-evidence.json"
    Require-Hash (Join-Path $backupFolder "$backupId.aesgcm") $record.evidence.archiveSha256
    Require-Hash $backup $record.evidence.backupEvidenceSha256
    Require-Hash $restore $record.evidence.restoreEvidenceSha256
    Require-Hash (Join-Path $root $record.evidence.retentionEvidenceFile) $record.evidence.retentionEvidenceSha256
    $rehearsal = Join-Path $root 'september-migration-rehearsal.json'
    Require-Hash $rehearsal $record.migrationPlan.rehearsalSha256
    Require-Hash $hostDll 'D6DDF72D57A86B7572C3918B1F68367E9C6DF2E197E0C1C86248440A30D8D8D2'
    $plan = Get-Content -LiteralPath $rehearsal -Raw | ConvertFrom-Json
    $payload.startingHistory = @($plan.appliedMigrations)
    $payload.finalHistory = @($plan.appliedMigrations + $plan.missingPrerequisiteMigrations + $record.migrationPlan.welcomeInvitation | Sort-Object)
    if ($payload.startingHistory.Count -ne 22 -or $plan.missingPrerequisiteMigrations.Count -ne 68 -or $payload.finalHistory.Count -ne 92) {
        throw 'Unexpected migration scope in the pinned evidence.'
    }
    $rootSecret = Read-SecureCredential $rootCredential 'root'
    $payload.root = [Net.NetworkCredential]::new('', $rootSecret).Password
    Assert-KnownWritersPaused
    if (@(Invoke-Control 'preflight' $payload) -cnotcontains 'PREFLIGHT_OK 22 5 0') { throw 'Live baseline did not verify.' }
    Write-Output 'PREFLIGHT_OK 22 5 0'
    if ($PreflightOnly) { return }

    if (Test-Path -LiteralPath $emergencyCredential) { throw 'The emergency credential already exists. Inspect the prior attempt before retrying.' }
    $procedureSource = Join-Path $repo 'Backend\HRMS.MigrationHost\AnevraSingleSessionMaintenance.cs'
    Require-Hash $procedureSource 'F93A947A656397740EBA5A6C70EB3023C35B57A91871E31FDF577A27E89704F9'
    $source = Get-Content -LiteralPath $procedureSource -Raw
    $body = [regex]::Match($source, '(?ms)^    internal const string RollbackBody = """\r?\n(?<body>.*?)^        """;')
    if (-not $body.Success) { throw 'The rehearsed emergency procedure is missing.' }
    $canonical = [regex]::Replace($body.Groups['body'].Value,'(?m)^ {8}','').Trim()
    $payload.rollbackProcedure = 'CREATE DEFINER=''root''@''localhost'' PROCEDURE anevra_cutover_control.restore_root_quota(IN probe_only BOOLEAN) SQL SECURITY DEFINER' + [Environment]::NewLine + $canonical
    $emergencySecret = Read-Host 'Enter a new emergency MySQL password (at least 24 printable ASCII characters). Keep it in separate custody' -AsSecureString
    $payload.emergency = [Net.NetworkCredential]::new('', $emergencySecret).Password
    if ($payload.emergency -cnotmatch '^[!-~]{24,128}$' -or $payload.emergency -ceq $payload.root) {
        throw 'Use a distinct emergency password of 24 to 128 printable ASCII characters.'
    }
    [PSCredential]::new('anevra_maintenance_recovery',$emergencySecret) | Export-Clixml -LiteralPath $emergencyCredential -NoClobber
    $roundTrip = Read-SecureCredential $emergencyCredential 'anevra_maintenance_recovery'
    try {
        if ([Net.NetworkCredential]::new('',$roundTrip).Password -cne $payload.emergency) { throw 'Emergency DPAPI custody check failed.' }
    } finally { $roundTrip.Dispose() }

    Assert-Window
    Assert-KnownWritersPaused
    $activation = @(Invoke-Control 'activate' $payload)
    if ($activation -cnotcontains 'EMERGENCY_OK' -or $activation -cnotcontains 'QUOTA_APPLIED' -or
        $activation -cnotcontains 'EXCLUSIVE_ROOT_OK') { throw 'Emergency access or the root connection quota failed verification.' }
    Write-Output 'Emergency login verified and single-root-session enforcement proved.'

    $builder['Server'] = '127.0.0.1'
    $builder['Port'] = 54198
    $builder['User ID'] = 'root'
    $builder['Password'] = $payload.root
    $builder['SslMode'] = 'VerifyCA'
    $builder['SslCa'] = [string]$ca
    $builder['Pooling'] = $false
    $builder['Database'] = $catalog
    $settings = @{
        ConnectionStrings__Catalog = $builder.ConnectionString
        MigrationHost__AllowedCatalogs__0 = $catalog
        MigrationHost__AllowedApprovals__AnevraWelcomeInvitation__0 = $approval
        MigrationHost__AllowedTenants__0 = "ANEVRA01:${tenantId}:anevra01"
        MigrationHost__AllowedTenants__1 = "ANEVRA01:${tenantId}:anevra01:$database"
        MigrationHost__AnevraSeptemberRecovery__ServerUuid = $uuid
    }
    $builder['Database'] = 'hrms_{shardKey}'
    $settings.Sharding__MySqlConnectionStringTemplate = $builder.ConnectionString
    foreach ($key in $settings.Keys) {
        $priorEnv[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process')
    }
    $settings.Clear()
    $builder.Clear()

    $arguments = @($hostDll, 'migrate', '--tenant-only', '--tenant-plan', 'welcome-invitation-anevra01',
        '--anevra-single-session-maintenance', '--catalog', $catalog, '--tenant-id', $tenantId, '--tenant-code', 'ANEVRA01',
        '--shard', 'anevra01', '--database', $database, '--provider', 'MySql',
        '--approved-migrations', ($record.migrationPlan.welcomeInvitation -join ','),
        '--expected-endpoint-host', '127.0.0.1', '--expected-endpoint-port', '54198',
        '--expected-server-hostname', 'DESKTOP-CO7URUL', '--expected-server-uuid', $uuid,
        '--approval', $approval, '--backup-reference', $backup, '--restore-test-reference', $restore,
        '--anevra-recovery-rehearsal', $rehearsal, '--confirm', '--backup-verified', '--backup-encrypted',
        '--retention-approved', '--restore-ready', '--isolated-restore-tested', '--maintenance-window', '--workers-paused')
    Assert-KnownWritersPaused
    Assert-Window
    & $dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw 'MigrationHost stopped. The quota remains in place. Inspect history and schema before using the independent recovery mode.'
    }

    $rollback = @(Invoke-Control 'recover' $payload)
    if ($rollback -cnotcontains 'QUOTA_RESTORED') { throw 'Cutover finished, but emergency quota restoration did not verify.' }
    if (@(Invoke-Control 'verify-complete' $payload) -cnotcontains 'LIVE_VERIFIED 92 5 0') {
        throw 'Post-cutover verification did not match the approved result.'
    }
    Write-Output 'SUCCESS: 92 migrations, 5 original employees, root quota 0.'
} finally {
    foreach ($key in $priorEnv.Keys) {
        [Environment]::SetEnvironmentVariable($key, $priorEnv[$key], 'Process')
    }
    $builder.Clear()
    $payload.Clear()
    if ($emergencySecret) { $emergencySecret.Dispose() }
    if ($rootSecret) { $rootSecret.Dispose() }
}
