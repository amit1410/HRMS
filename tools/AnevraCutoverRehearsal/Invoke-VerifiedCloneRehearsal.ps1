[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = 'D:\HRMS\.anevra01-september-recovery'
$scratch = 'C:\AnevraSecureRestore'
$operator = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($operator.Name.Split('\')[-1] -ine 'amitk') {
    throw 'Run as the backup custodian, amitk.'
}
$volume = Get-BitLockerVolume -MountPoint 'C:' -ErrorAction Stop
if ($volume.ProtectionStatus -ne 'On' -or $volume.VolumeStatus -ne 'FullyEncrypted') {
    throw 'BitLocker protection must be active and the scratch volume fully encrypted.'
}
$source = Join-Path $root 'Restore-AnevraEncryptedBackup.ps1'
$reviewedHash = 'E6FDCC0BA5EB3EF9422AB7E9B21666BBD3FD47884FC4C1FE91B5EDE6F88337BD'
if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -cne $reviewedHash) {
    throw 'The restore runbook differs from the reviewed source. Review integration before using it.'
}
$dotnet = Join-Path $root 'dotnet\dotnet.exe'
$project = Join-Path $PSScriptRoot 'AnevraCutoverRehearsal.csproj'
$executable = Join-Path $PSScriptRoot 'bin\Release\net10.0\AnevraCutoverRehearsal.dll'
$openssl = 'C:\Program Files\FireDaemon OpenSSL 4\bin\openssl.exe'
$rehearsal = Join-Path $root 'september-migration-rehearsal.json'
& $dotnet build $project -c Release -p:NuGetAudit=false -v:q
if ($LASTEXITCODE) { throw 'The disposable rehearsal runner did not build.' }

function New-DisposableClientCertificate([string]$Name, [string]$Subject, [string]$Workspace, [string]$Data) {
    $key = Join-Path $Workspace "$Name-key.pem"
    $csr = Join-Path $Workspace "$Name.csr"
    $pem = Join-Path $Workspace "$Name.pem"
    $extension = Join-Path $Workspace 'client.ext'
    [IO.File]::WriteAllText($extension, "extendedKeyUsage=clientAuth$([Environment]::NewLine)keyUsage=digitalSignature")
    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $openssl req -new -newkey rsa:2048 -nodes -keyout $key -out $csr -subj $Subject 2>$null
        if ($LASTEXITCODE) { throw 'Disposable certificate request failed.' }
        & $openssl x509 -req -in $csr -CA (Join-Path $Data 'ca.pem') -CAkey (Join-Path $Data 'ca-key.pem') -CAcreateserial -extfile $extension -days 1 -out $pem 2>$null
        if ($LASTEXITCODE) { throw 'Disposable certificate signing failed.' }
    } finally { $ErrorActionPreference = $previous }
}

function Invoke-DisposableIsolationRehearsal([string]$Workspace, [string]$Data, [int]$Port, [string]$Uuid, [string]$RootProfile) {
    $credentials = @{}
    try {
        New-DisposableClientCertificate 'migration' '/CN=ANEVRA01 Cutover Migration' $Workspace $Data
        New-DisposableClientCertificate 'emergency' '/CN=ANEVRA01 Emergency Rollback' $Workspace $Data
        $passwordLine = @(Get-Content -LiteralPath $RootProfile | Where-Object { $_ -cmatch '^password=' })
        if ($passwordLine.Count -ne 1) { throw 'Unexpected disposable admin profile.' }
        $credentials.Root = $passwordLine[0].Substring('password='.Length)
        $credentials.Migration = 'Aa1!' + [Guid]::NewGuid().ToString('N')
        $credentials.Emergency = 'Bb2!' + [Guid]::NewGuid().ToString('N')
        $credentials.Backup = 'Cc3!' + [Guid]::NewGuid().ToString('N')
        ($credentials | ConvertTo-Json -Compress) | & $dotnet $executable $Port $Uuid $Data $rehearsal
        if ($LASTEXITCODE) { throw 'Disposable isolation, migration, or rollback did not pass.' }
    } finally {
        $credentials.Clear()
        foreach ($name in 'migration-key.pem','emergency-key.pem') {
            [IO.File]::Delete((Join-Path $Workspace $name))
        }
    }
}

$scriptText = Get-Content -LiteralPath $source -Raw
$oldReportCheck = 'if (Test-Path -LiteralPath $reportPath) { throw ''A restore report already exists for this archive.'' }'
$evidenceCheck = @'
if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw 'Verified original restore evidence is required.' }
$prior = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
if ($prior.status -cne 'VERIFIED_ISOLATED' -or $prior.archiveSha256 -ne $retention.archiveSha256 -or
    $prior.backupId -ne $id -or $prior.sourceUuid -ne $sourceUuid -or $prior.employeeCount -ne 5 -or
    $prior.migrationCount -ne 22 -or -not $prior.schemaInventoryMatched -or -not $prior.isolatedServerStopped) {
    throw 'The original isolated restore evidence does not match the verified archive and baseline.'
}
'@
$writeReport = '[IO.File]::WriteAllText($reportPath, ($report | ConvertTo-Json -Depth 5), $utf8)'
if (-not $scriptText.Contains($oldReportCheck) -or -not $scriptText.Contains($writeReport)) {
    throw 'The reviewed evidence hooks are missing.'
}
$scriptText = $scriptText.Replace($oldReportCheck, $evidenceCheck).Replace($writeReport, 'Write-Output "Disposable clone shut down. Original restore evidence preserved."')
$anchor = [regex]::Matches($scriptText, '(?m)^\} finally \{\r?\n    try \{\r?\n        if \(\$clone -and -not \$clone\.HasExited\)')
if ($anchor.Count -ne 1) { throw 'The disposable restore verification hook is ambiguous.' }
$hook = '    Invoke-DisposableIsolationRehearsal $work $data $port $cloneUuid $adminProfile' + [Environment]::NewLine
$scriptText = $scriptText.Insert($anchor[0].Index, $hook)
& ([ScriptBlock]::Create($scriptText)) -EncryptedScratchRoot $scratch
