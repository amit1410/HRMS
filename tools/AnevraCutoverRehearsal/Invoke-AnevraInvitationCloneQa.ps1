[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run the protected backup-derived QA as the normal Windows user amitk.'
}
$sandbox = 'C:\AnevraSecureRestore'
$source = Join-Path $sandbox 'anevra-restore-e37aa71df2cb4f27b0dee2084ebead71'
$originalData = Join-Path $source 'data'
$package = Join-Path $repo 'docs\deployment\ANEVRA01\2026-11-28'
$recovery = Join-Path $repo '.anevra01-september-recovery'
$backupSha = '32613EE75C44757894EC12DE99EF646CB60C1274D45A6FDB54C1244C5FB59275'
$archiveSha = '08BDC1F66008EDDF33FFAE44807A1FE011750710D4A775AF5C9EE9481FC0D191'
$approvalId = 'ANEVRA01-SEPTEMBER-CUTOVER-20261128-04-EAE943'
$liveUuid = 'b67ecfdc-ea69-11f1-883e-a82bdd4e8222'
$retainedUuid = '5380cc87-eb11-11f1-8519-a82bdd4e8222'
$utf8 = [Text.UTF8Encoding]::new($false)

$drive = Get-BitLockerVolume -MountPoint 'C:'
if ($drive.ProtectionStatus -ne 'On' -or $drive.VolumeStatus -ne 'FullyEncrypted') {
    throw 'The disposable copy requires the encrypted C: scratch volume.'
}
$acl = Get-Acl -LiteralPath $sandbox
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
if (-not $acl.AreAccessRulesProtected -or
    @($rules | Where-Object { $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $sid,'S-1-5-18' }).Count) {
    throw 'The isolated scratch ACL permits a principal other than the custodian or SYSTEM.'
}
foreach ($directory in $sandbox,$source,$originalData) {
    if ((Get-Item -LiteralPath $directory).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected clone directory reparse point.' }
}
if (@(Get-ChildItem -LiteralPath $originalData -Force -Recurse | Where-Object {
                $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'The retained data contains a reparse point.' }
if (-not ((Get-Content -LiteralPath (Join-Path $originalData 'auto.cnf')) -ccontains "server-uuid=$retainedUuid") -or
    @(netstat -ano -p tcp | Select-String '127\.0\.0\.1:53774\s+\S+\s+LISTENING').Count) {
    throw 'The verified retained rehearsal must be stopped before copying.'
}

$backupFile = Join-Path $package 'encrypted-backup-manifest.json'
if ((Get-FileHash -LiteralPath $backupFile).Hash -cne $backupSha) { throw 'Backup manifest identity does not match cutover.' }
$backup = Get-Content -LiteralPath $backupFile -Raw | ConvertFrom-Json
$sql = Join-Path $source 'authenticated\backup.sql'
if ($backup.archiveSha256 -cne $archiveSha -or $backup.sourceUuid -cne $liveUuid -or
    (Get-FileHash -LiteralPath $sql).Hash -cne $backup.sqlSha256) {
    throw 'The retained rehearsal does not contain the approved authenticated backup payload.'
}
$health = Get-Content -LiteralPath (Join-Path $package 'live-health-evidence.json') -Raw | ConvertFrom-Json
if ($health.checks.'Exact applied history'.status -cne 'PASS' -or
    $health.checks.'Original employee IDs unchanged'.status -cne 'PASS' -or $health.connection.serverUuid -cne $liveUuid) {
    throw 'Successful post-cutover history and employee verification are required.'
}
$history = @($health.migrationHistory | ForEach-Object id)
$identifiedCipher = Join-Path $package 'restricted\original-employee-ids.dpapi'
Add-Type -AssemblyName System.Security
$plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($identifiedCipher), $utf8.GetBytes($approvalId), 'CurrentUser')
try { $identityEvidence = ConvertFrom-Json ($utf8.GetString($plain)) }
finally { [Array]::Clear($plain, 0, $plain.Length) }
if ($identityEvidence.approval -cne $approvalId -or $identityEvidence.archiveSha256 -cne $archiveSha -or
    $identityEvidence.serverUuid -cne $liveUuid -or $identityEvidence.ids.Count -ne 5) {
    throw 'The protected employee evidence does not match the approved backup.'
}

$dotnet = Join-Path $recovery 'dotnet\dotnet.exe'
$testDll = Join-Path $repo 'Backend\HRMS.Tests\bin\Release\net10.0\HRMS.Tests.dll'
if (-not (Test-Path -LiteralPath $testDll -PathType Leaf)) { throw 'Build HRMS.Tests in Release before running the disposable QA.' }
$base = Join-Path $recovery 'mysql-8.0.46-winx64'
$mysqld = Join-Path $base 'bin\mysqld.exe'
$mysql = Join-Path $base 'bin\mysql.exe'
$mysqlShell = Join-Path $recovery 'mysql-shell-8.0.46-windows-x86-64bit\bin\mysqlsh.exe'
$work = Join-Path $sandbox ('anevra-invitation-qa-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($work)
$data = Join-Path $work 'data'
$ini = Join-Path $work 'my.ini'
$init = Join-Path $work 'start.sql'
$clientProfile = Join-Path $work 'disposable-client.cnf'
$shutdownProbe = Join-Path $work 'shutdown.py'
$pidFile = Join-Path $work 'server.pid'
$process = $null
$confirmed = $false
$proof = $null
$password = 'CloneQa1!' + [Guid]::NewGuid().ToString('N')
$priorQa = $env:HRMS_ANEVRA_CLONE_QA
$priorLogins = $env:MYSQL_TEST_LOGIN_FILE
$priorPassword = $env:MYSQL_PWD
$priorShellHome = $env:MYSQLSH_USER_CONFIG_HOME
try {
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $socket.ExclusiveAddressUse = $true
    $socket.Start()
    $port = [int]$socket.LocalEndpoint.Port
    $socket.Stop()
    if ($port -lt 49152 -or $port -in 54198,53774,62530) { throw 'The disposable port overlaps a protected port.' }
    Copy-Item -LiteralPath $originalData -Destination $data -Recurse -Force
    [IO.File]::Delete((Join-Path $data 'auto.cnf'))
    $ca = Join-Path $data 'ca.pem'
    [IO.File]::WriteAllLines($ini, [string[]]@(
        '[mysqld]', ('basedir="' + $base.Replace('\','/') + '"'), ('datadir="' + $data.Replace('\','/') + '"'),
        ('log-error="' + (Join-Path $work 'mysql-error.log').Replace('\','/') + '"'),
        ('pid-file="' + $pidFile.Replace('\','/') + '"'), "port=$port", 'bind-address=127.0.0.1', 'mysqlx=OFF',
        'skip-log-bin', 'skip-replica-start', 'persisted-globals-load=OFF', 'event-scheduler=OFF',
        'require-secure-transport=ON', 'lower-case-table-names=1'
    ), $utf8)
    [IO.File]::WriteAllText($init, ("ALTER USER 'root'@'localhost' IDENTIFIED WITH caching_sha2_password BY '" + $password + "' WITH MAX_USER_CONNECTIONS 0;"), $utf8)
    [IO.File]::WriteAllLines($clientProfile, [string[]]@(
        '[client]', 'user=root', "password=$password", 'host=127.0.0.1', "port=$port", 'protocol=TCP',
        'ssl-mode=VERIFY_CA', ('ssl-ca="' + $ca.Replace('\','/') + '"')
    ), $utf8)
    $env:MYSQL_TEST_LOGIN_FILE = Join-Path $work 'unused-login'
    $env:MYSQL_PWD = $null
    $env:MYSQLSH_USER_CONFIG_HOME = $work
    $process = Start-Process -FilePath $mysqld -ArgumentList ('--defaults-file="' + $ini + '" --no-monitor --init-file="' + $init + '"') -PassThru -WindowStyle Hidden
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    $pattern = '127\.0\.0\.1:' + $port + '\s+\S+\s+LISTENING\s+' + $process.Id + '\s*$'
    do {
        if ($process.HasExited) { throw 'The disposable MySQL process stopped during startup.' }
        $listening = @(netstat -ano -p tcp | Select-String $pattern).Count -eq 1
        if (-not $listening) { Start-Sleep -Milliseconds 250 }
    } until ($listening -or [DateTimeOffset]::UtcNow -ge $deadline)
    if (-not $listening -or (Get-Content -LiteralPath $pidFile -Raw).Trim() -ne [string]$process.Id) { throw 'The disposable listener ownership could not be proved.' }
    [IO.File]::Delete($init)
    $auto = @(Get-Content -LiteralPath (Join-Path $data 'auto.cnf') | Where-Object { $_ -cmatch '^server-uuid=' })
    if ($auto.Count -ne 1) { throw 'The disposable server UUID is missing.' }
    $uuid = $auto[0].Substring('server-uuid='.Length)
    $parsed = [Guid]::Empty
    if (-not [Guid]::TryParse($uuid, [ref]$parsed) -or $uuid -in $liveUuid,$retainedUuid) { throw 'The disposable UUID is invalid.' }
    $client = @("--defaults-file=$clientProfile",'--batch','--skip-column-names','--connect-timeout=4')
    $inside = @(& $mysql @client '--execute=SELECT @@server_uuid, @@port, @@datadir')
    if ($LASTEXITCODE -or $inside.Count -ne 1) { throw 'Disposable MySQL authentication failed.' }
    $reported = $inside[0] -split '\t'
    if ($reported.Count -ne 3 -or $reported[0] -cne $uuid -or $reported[1] -ne [string]$port -or
        [IO.Path]::GetFullPath($reported[2]).TrimEnd('\') -ine $data) { throw 'Connected MySQL is outside the disposable directory.' }
    $confirmed = $true
    $payload = @{ Port=$port; ServerUuid=$uuid; DataDirectory=$data; Password=$password; ExpectedHistory=$history; ExpectedEmployees=@($identityEvidence.ids) }
    $env:HRMS_ANEVRA_CLONE_QA = '1'
    $testOutput = @(ConvertTo-Json -InputObject $payload -Depth 5 -Compress |
        & $dotnet $testDll -class '*AnevraInvitationCloneQaTests' -nocolor)
    $testExit = $LASTEXITCODE
    $summary = @($testOutput | Where-Object { $_ -match 'Total:\s*1, Errors:\s*0, Failed:\s*0, Skipped:\s*0, Not Run:\s*0' })
    if ($testExit -ne 0 -or $summary.Count -ne 1) {
        $testOutput | ForEach-Object { $_ -replace '(?i)(password|token)\s*=\s*[^\s;&]+', '$1=<redacted>' }
        throw 'The disposable invitation workflow did not pass exactly one executed test.'
    }
    $proof = [ordered]@{
        approval=$approvalId; archiveSha256=$archiveSha; result='PASS'; completedAtUtc=[DateTimeOffset]::UtcNow.ToString('o')
        serverUuid=$uuid; port=$port; observedTestCount=1; passed=1; failed=0; skipped=0
        authorizedApiSubmission=$true; originalEmployeesUnchanged=$true; migrationCount=92
        delivery='In-process recording email sender; no SMS sender or hosted worker'
    }
}
finally {
    $env:HRMS_ANEVRA_CLONE_QA = $priorQa
    if (Test-Path -LiteralPath $init) { [IO.File]::Delete($init) }
    try {
        if ($process -and -not $process.HasExited) {
            if ($confirmed -and @(netstat -ano -p tcp | Select-String $pattern).Count -eq 1) {
                [IO.File]::WriteAllText($shutdownProbe, @'
import json, os, sys
d = json.load(sys.stdin)
if d["port"] < 49152 or d["port"] in (54198, 53774, 62530):
    sys.exit(1)
s = mysql.get_session({"host":"127.0.0.1", "port":d["port"], "user":"root", "password":d["password"],
                       "ssl-mode":"VERIFY_CA", "ssl-ca":d["ca"]})
try:
    uid, port, data = tuple(s.run_sql("SELECT @@server_uuid,@@port,@@datadir").fetch_one())
    if uid != d["uuid"] or port != d["port"] or os.path.normcase(os.path.normpath(data)) != os.path.normcase(os.path.normpath(d["dir"])):
        sys.exit(1)
    s.run_sql("SHUTDOWN")
finally:
    s.close()
'@, $utf8)
                $stopInput = @{ port=$port; uuid=$uuid; dir=$data; ca=$ca; password=$password }
                try {
                    $null = ConvertTo-Json -InputObject $stopInput -Compress |
                        & $mysqlShell --no-defaults --py --no-wizard --quiet-start=2 --log-level=1 --log-sql=off "--file=$shutdownProbe"
                }
                finally { $stopInput.Clear() }
                $null = $process.WaitForExit(12000)
            }
            if (-not $process.HasExited -and $process.Path -ieq $mysqld -and (Test-Path -LiteralPath $pidFile) -and
                (Get-Content -LiteralPath $pidFile -Raw).Trim() -eq [string]$process.Id) {
                $process.Kill()
                $null = $process.WaitForExit(12000)
            }
        }
    }
    finally {
        $env:MYSQL_TEST_LOGIN_FILE = $priorLogins
        $env:MYSQL_PWD = $priorPassword
        $env:MYSQLSH_USER_CONFIG_HOME = $priorShellHome
        if (Get-Variable payload -ErrorAction SilentlyContinue) { $payload.Clear() }
        if (Test-Path -LiteralPath $clientProfile) { [IO.File]::Delete($clientProfile) }
        if (-not $process -or $process.HasExited) {
            $directory = Get-Item -LiteralPath $work -Force
            if ($directory.FullName -ceq $work -and $directory.Parent.FullName -ceq $sandbox -and
                $directory.Name -cmatch '^anevra-invitation-qa-[a-f0-9]{32}$' -and
                -not ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Remove-Item -LiteralPath $work -Recurse -Force }
        }
    }
}
if (-not $proof -or -not $process.HasExited) { throw 'The test receipt requires a passing result and a stopped disposable listener.' }
$proof['disposableServerStopped'] = $true
[IO.File]::WriteAllText((Join-Path $package 'welcome-invitation-mysql-clone-qa.json'), ((ConvertTo-Json -InputObject $proof -Depth 5) + [Environment]::NewLine), $utf8)
& (Join-Path $PSScriptRoot 'Collect-AnevraPostMigrationEvidence.ps1') -ManifestOnly
'DISPOSABLE_INVITATION_QA_PASS 1 0 0'
