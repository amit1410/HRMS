[CmdletBinding()]
param(
    [string]$TestRoot = 'D:\HRMS-Synthetic-Test',
    [switch]$RunDryRun,
    [switch]$AclRegressionOnly
)

$ErrorActionPreference = 'Stop'

function Fail([string]$Message) {
    throw [InvalidOperationException]::new("FAIL: $Message")
}

function Resolve-ExistingPath([string]$Path, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { Fail "$Label does not exist: $Path" }
    $item = Get-Item -LiteralPath $Path -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Fail "$Label is reparse-linked: $Path" }
    return $item.FullName.TrimEnd('\')
}

function Get-RuleSid($Rule) {
    try { return $Rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value }
    catch { return $Rule.IdentityReference.Value }
}

function Assert-RestrictedAcl([string]$Path, [string]$Label, [string]$OwnerSid) {
    $acl = Get-Acl -LiteralPath $Path
    if ($acl.AreAccessRulesProtected -ne $true) { Fail "$Label ACL still inherits permissions: $Path" }
    $rules = @($acl.Access | Where-Object { $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow })
    $expected = @($OwnerSid, 'S-1-5-18', 'S-1-5-32-544')
    $actual = @($rules | ForEach-Object { Get-RuleSid $_ } | Sort-Object -Unique)
    if (($actual -join '|') -ne (($expected | Sort-Object -Unique) -join '|')) { Fail "$Label ACL principals are not exactly the current user, SYSTEM, and Administrators: $($actual -join ', ')" }
    foreach ($rule in $rules) {
        if ((Get-RuleSid $rule) -notin $expected -or $rule.IsInherited -or $rule.AccessControlType -ne 'Allow' -or (($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne [Security.AccessControl.FileSystemRights]::FullControl)) {
            Fail "$Label ACL contains an unexpected or non-full-control rule: $Path"
        }
    }
}

function Set-RestrictedAcl([string]$Path, [bool]$Directory, [string]$OwnerSid) {
    $ownerGrant = if ($Directory) { "*${OwnerSid}:(OI)(CI)F" } else { "*${OwnerSid}:F" }
    $systemGrant = if ($Directory) { '*S-1-5-18:(OI)(CI)F' } else { '*S-1-5-18:F' }
    $adminGrant = if ($Directory) { '*S-1-5-32-544:(OI)(CI)F' } else { '*S-1-5-32-544:F' }
    & icacls.exe $Path /inheritance:r /grant:r $ownerGrant $systemGrant $adminGrant | Out-Host
    if ($LASTEXITCODE -ne 0) { Fail "Could not apply the restricted ACL to $Path" }
}

function Remove-OwnedPrepDirectory([string]$Path, [string]$MarkerPath, [string]$OwnerSid, [string]$Machine) {
    if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) { return }
    if ((Get-Item -LiteralPath $MarkerPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    try { $marker = Get-Content -LiteralPath $MarkerPath -Raw | ConvertFrom-Json } catch { return }
    if ($marker.Purpose -ne 'synthetic-owner-authorization-preparation' -or $marker.OwnerSid -ne $OwnerSid -or $marker.MachineName -ne $Machine -or $marker.RunRoot -ne $Path) { return }
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
}

function Test-SidAclProvisioning([string]$Root, [string]$OwnerSid, [string]$Machine) {
    $fixture = Join-Path $Root "sid-acl-regression-$([Guid]::NewGuid().ToString('N'))"
    $markerPath = Join-Path $fixture '.hrms-owner-authorization-preparation.json'
    New-Item -ItemType Directory -Path $fixture | Out-Null
    try {
        Set-RestrictedAcl $fixture $true $OwnerSid
        $marker = [ordered]@{ Purpose = 'synthetic-owner-authorization-preparation'; OwnerSid = $OwnerSid; MachineName = $Machine; RunRoot = (Get-Item -LiteralPath $fixture -Force).FullName }
        $marker | ConvertTo-Json | Set-Content -LiteralPath $markerPath -Encoding UTF8 -NoNewline
        Set-RestrictedAcl $markerPath $false $OwnerSid
        Assert-RestrictedAcl $fixture 'SID ACL regression fixture' $OwnerSid
        Assert-RestrictedAcl $markerPath 'SID ACL regression marker' $OwnerSid
        Write-Host 'PASS: raw-SID icacls ACL regression fixture verified.' -ForegroundColor Green
    }
    finally {
        Remove-OwnedPrepDirectory $fixture $markerPath $OwnerSid $Machine
    }
}

function Test-FreePort([int]$Port) {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
    try { $listener.Start(); return $true }
    catch [System.Net.Sockets.SocketException] { return $false }
    finally { $listener.Stop() }
}

try {
    if ($env:OS -ne 'Windows_NT') { Fail 'This helper requires Windows ACL enforcement.' }
    $repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\')
    $root = Resolve-ExistingPath $TestRoot 'Synthetic test root'
    if ($root.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase) -or $root.Equals($repo, [StringComparison]::OrdinalIgnoreCase)) { Fail 'Synthetic test root must be outside the repository.' }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if ($null -eq $identity.User) { Fail 'Current Windows SID is unavailable.' }
    $ownerSid = $identity.User.Value
    $machine = [Environment]::MachineName
    Assert-RestrictedAcl $root 'Synthetic test root' $ownerSid
    Test-SidAclProvisioning $root $ownerSid $machine
    if ($AclRegressionOnly) {
        Write-Host 'PASS: SID ACL regression completed; no authorization record was created.' -ForegroundColor Green
        return
    }

    $mysqlBin = 'C:\Program Files\MySQL\MySQL Server 8.0\bin'
    foreach ($name in @('mysqld.exe', 'mysql.exe', 'mysqladmin.exe', 'mysql_config_editor.exe')) {
        $path = Join-Path $mysqlBin $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "Required MySQL executable is missing: $path" }
        $item = Get-Item -LiteralPath $path -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Fail "Required MySQL executable is reparse-linked: $path" }
    }

    $stamp = [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')
    $runRoot = Join-Path $root "owner-run-$stamp-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    $dataDir = Join-Path $runRoot 'mysql-data'
    $liveSentinel = Join-Path $runRoot 'live-datadir-sentinel'
    $authPath = Join-Path $runRoot 'owner-authorization.json'
    $ownershipMarker = Join-Path $runRoot '.hrms-owner-authorization-preparation.json'
    $instanceId = "hrms-synthetic-$stamp"
    $database = "hrms_restore_synthetic_$stamp"
    $ownerId = "$machine\$env:USERNAME"
    $port = @(34060..34063 | Where-Object { Test-FreePort $_ } | Select-Object -First 1)
    if ($port.Count -ne 1) { Fail 'No reserved disposable port is free in 34060..34063.' }
    $port = [int]$port[0]

    New-Item -ItemType Directory -Path $runRoot | Out-Null
    try {
        Set-RestrictedAcl $runRoot $true $ownerSid
        Assert-RestrictedAcl $runRoot 'Run directory' $ownerSid
        $marker = [ordered]@{ Purpose = 'synthetic-owner-authorization-preparation'; OwnerSid = $ownerSid; MachineName = $machine; RunRoot = (Get-Item -LiteralPath $runRoot -Force).FullName }
        $marker | ConvertTo-Json | Set-Content -LiteralPath $ownershipMarker -Encoding UTF8 -NoNewline
        Set-RestrictedAcl $ownershipMarker $false $ownerSid
        Assert-RestrictedAcl $ownershipMarker 'Ownership marker' $ownerSid
        if (Test-Path -LiteralPath $dataDir) { Fail 'Disposable datadir unexpectedly already exists before dry-run.' }
        Write-Host 'PASS: disposable datadir remains absent; restricted permissions will come from the owned parent at provisioning.' -ForegroundColor Green
        if (Test-Path -LiteralPath $authPath) { Fail 'Authorization file unexpectedly already exists.' }

        Write-Host ''
        Write-Host 'Exact synthetic scope to authorize:' -ForegroundColor Cyan
        Write-Host "  Owner SID:       $ownerSid"
        Write-Host "  Machine:         $machine"
        Write-Host "  Test root:       $runRoot"
        Write-Host "  Datadir:         $dataDir"
        Write-Host "  Live sentinel:   $liveSentinel"
        Write-Host "  Port:            $port (loopback only)"
        Write-Host "  Instance ID:     $instanceId"
        Write-Host "  Database:        $database"
        Write-Host '  Purpose/scope:   synthetic-disposable-mysql-test / synthetic-only'
        Write-Host '  Expiry:          15 minutes from record creation'
        Write-Host "  Cleanup owner:   $ownerId"
        Write-Host ''
        $approval = Read-Host 'Type APPROVE SYNTHETIC SCOPE to create this one-time authorization record'
        if ($approval -cne 'APPROVE SYNTHETIC SCOPE') { Fail 'Scope was not explicitly approved; no authorization record was created.' }

        $record = [ordered]@{
            Approved = $true
            AuthorizationId = [Guid]::NewGuid().ToString()
            OwnerSid = $ownerSid
            MachineName = $machine
            Purpose = 'synthetic-disposable-mysql-test'
            Scope = 'synthetic-only'
            TestRoot = (Get-Item -LiteralPath $runRoot -Force).FullName
            DataDirectory = $dataDir
            Port = $port
            InstanceId = $instanceId
            Database = $database
            ExpiresUtc = [DateTimeOffset]::UtcNow.AddMinutes(15).ToString('O')
            CleanupOwner = $ownerId
        }
        $record | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $authPath -Encoding UTF8 -NoNewline
        Set-RestrictedAcl $authPath $false $ownerSid
        Assert-RestrictedAcl $authPath 'Authorization file' $ownerSid
        if ((Get-Item -LiteralPath $authPath).Length -le 0) { Fail 'Authorization file is empty.' }
        Write-Host "PASS: owner authorization created with 15-minute expiry: $authPath" -ForegroundColor Green
        Write-Host 'PASS: record is outside source control, ACL-restricted, SID/machine-bound, synthetic-only, and one-time.' -ForegroundColor Green

        $dryRunArgs = @('--project', 'tools/HRMSBackupPublisher/HRMSBackupPublisher.csproj', '-c', 'Release', '--no-build', '--', '--disposable-mysql-integration-test', '--dry-run', 'true', '--synthetic-only', 'true', '--test-root', $runRoot, '--datadir', $dataDir, '--live-datadir', $liveSentinel, '--port', $port, '--instance-id', $instanceId, '--database', $database, '--owner-id', $ownerId, '--base-dir', 'C:\Program Files\MySQL\MySQL Server 8.0', '--mysql-bin', $mysqlBin, '--live-server-uuid', 'synthetic-live-server-sentinel')
        Write-Host ''
        Write-Host 'Matching dry-run command:' -ForegroundColor Cyan
        $displayArgs = $dryRunArgs | ForEach-Object { if ($_ -match '[\s"]') { "'$(($_ -replace "'", "''"))'" } else { $_ } }
        Write-Host "dotnet run $($displayArgs -join ' ')"
        if ($RunDryRun) {
            Push-Location $repo
            try { & dotnet run @dryRunArgs; if ($LASTEXITCODE -ne 0) { Fail 'Disposable CLI dry-run failed.' } }
            finally { Pop-Location }
            Write-Host 'PASS: disposable CLI dry-run completed; MySQL was not started.' -ForegroundColor Green
        }
    }
    catch {
        Remove-OwnedPrepDirectory $runRoot $ownershipMarker $ownerSid $machine
        throw
    }
}
catch {
    Write-Host "FAIL: $($_.Exception.Message -replace '^FAIL: ', '')" -ForegroundColor Red
    exit 1
}
