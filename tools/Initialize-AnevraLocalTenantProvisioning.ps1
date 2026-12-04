[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run under the normal local Windows account to access its protected MySQL profiles.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ca = [string](Join-Path $repo '.anevra01-september-recovery\recovery-mysql-ca.pem')
$mysql = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
$uuid = 'b67ecfdc-ea69-11f1-883e-a82bdd4e8222'
$catalog = 'hrms_catalog_anevra01_recovery'
$runtime = "'anevra_hrms_runtime'@'127.0.0.1'"
$provisionUser = 'anevra_hrms_provisioning'
$provisioner = "'$provisionUser'@'127.0.0.1'"
$local = [Environment]::GetFolderPath('LocalApplicationData')
$profileDirectory = Join-Path $local 'HRMS-AnevraLocalQa'
$profile = Join-Path $profileDirectory 'tenant-provisioning.credential.xml'
$rootProfile = Join-Path $local 'Temp\anevra01-recovery-credential.xml'
if ((Get-FileHash -LiteralPath $ca).Hash -cne '03FD52CC05464078B7BBB61A07347C350DCCB1B7B13936A98B8D7BFFD3343833') {
    throw 'The recovery CA fingerprint changed.'
}
foreach ($path in $profileDirectory, $profile, $rootProfile) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'A protected profile path is a reparse point.'
    }
}

function Invoke-VerifiedMySql([string]$User, [Security.SecureString]$Password, [string]$Sql) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $mysql
    $start.Arguments = "--no-defaults --protocol=TCP --host=127.0.0.1 --port=54198 --user=$User --ssl-mode=VERIFY_CA --ssl-ca=`"$ca`" --connect-timeout=5 --batch --raw --skip-column-names --skip-reconnect"
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.EnvironmentVariables['MYSQL_PWD'] = [Net.NetworkCredential]::new('', $Password).Password
    $process = [Diagnostics.Process]::Start($start)
    $start.EnvironmentVariables.Remove('MYSQL_PWD')
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine($Sql)
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(30000)) { throw 'The local MySQL query timed out.' }
        if ($process.ExitCode -ne 0) {
            $code = [regex]::Match($errors.GetAwaiter().GetResult(), 'ERROR \d+').Value
            throw "The recovery MySQL query failed ($code)."
        }
        $output.GetAwaiter().GetResult().Trim()
    } finally {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}

$rootPassword = $null
$provisionCredential = $null
try {
    if (Test-Path -LiteralPath $rootProfile -PathType Leaf) {
        try { $rootPassword = Import-Clixml -LiteralPath $rootProfile }
        catch { $rootPassword = $null }
    }
    if ($rootPassword -isnot [Security.SecureString]) {
        $admin = Get-Credential -UserName 'root' -Message 'Enter the local recovery MySQL administrator password for port 54198.'
        if (-not $admin -or $admin.UserName -cne 'root') { throw 'The recovery administrator credential is required.' }
        $rootPassword = $admin.Password
    }

    $proof = (Invoke-VerifiedMySql 'root' $rootPassword @"
SELECT @@server_uuid,@@port,@@log_bin,@@general_log,@@partial_revokes;
SHOW SESSION STATUS LIKE 'Ssl_cipher';
SELECT COUNT(*) FROM $catalog.Tenants
 WHERE UPPER(TenantCode)='WEB2' OR LOWER(Host)='web2.localhost' OR LOWER(ShardKey)='web2';
SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME IN ('hrms_web2','hrms_managed_web2');
SELECT COUNT(*) FROM mysql.user WHERE User='anevra_hrms_runtime' AND Host='127.0.0.1';
"@) -split '\r?\n'
    if ($proof.Count -ne 5 -or $proof[0] -cne "$uuid`t54198`t0`t0`t0" -or
        $proof[1] -notmatch '^Ssl_cipher\s+\S+' -or $proof[4] -ne '1') {
        throw 'The TLS-verified server, log settings, wildcard-grant support, or runtime account did not match.'
    }
    if ($proof[2] -ne '0' -or $proof[3] -ne '0') {
        throw "WEB2 already has $($proof[2]) catalog match(es) and $($proof[3]) schema(s). Preserve and inspect them before retry."
    }
    "RECOVERY_VERIFY_CA UUID=$uuid WEB2_CATALOG=0 WEB2_SCHEMAS=0"
    $previousRuntimeGrants = Invoke-VerifiedMySql 'root' $rootPassword "SHOW GRANTS FOR $runtime;"

    if (Test-Path -LiteralPath $profile -PathType Leaf) {
        $saved = Import-Clixml -LiteralPath $profile
        $provisionCredential = $saved.Credential
        if ($provisionCredential -isnot [PSCredential] -or $provisionCredential.UserName -cne "$provisionUser@127.0.0.1") {
            throw 'The protected tenant provisioning profile does not identify the correct MySQL account.'
        }
    } else {
        $existing = Invoke-VerifiedMySql 'root' $rootPassword @"
SELECT COUNT(*) FROM mysql.user WHERE User='$provisionUser';
SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE LEFT(SCHEMA_NAME,13)='hrms_managed_';
"@
        if ((($existing -split '\r?\n') -join ',') -ne '0,0') {
            throw 'The provisioning account or managed schema namespace already exists, and no matching profile was found.'
        }
        $legacy = (Invoke-VerifiedMySql 'root' $rootPassword "SELECT ShardKey FROM $catalog.Tenants WHERE DatabaseProvider='MySql' ORDER BY ShardKey;") -split '\r?\n' |
            Where-Object { $_ -ne '' }
        if (@($legacy | Where-Object { $_ -cnotmatch '^[a-z0-9][a-z0-9_-]{0,63}$' }).Count) {
            throw 'An existing MySQL shard key needs review before enabling managed routing.'
        }
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        $bytes = New-Object byte[] 36
        try {
            $random.GetBytes($bytes)
            $text = [Convert]::ToBase64String($bytes)
            $password = ConvertTo-SecureString -String $text -AsPlainText -Force
            $provisionCredential = [PSCredential]::new("$provisionUser@127.0.0.1", $password)
            $null = Invoke-VerifiedMySql 'root' $rootPassword "CREATE USER $provisioner IDENTIFIED BY '$text' REQUIRE SSL;"
            [pscustomobject]@{ Credential = $provisionCredential; LegacyShardKeys = @($legacy) } |
                Export-Clixml -LiteralPath $profile -NoClobber
        } finally {
            $text = $null
            [Array]::Clear($bytes, 0, $bytes.Length)
            $random.Dispose()
        }
    }

    # The scope is distinct from hrms_anevra01, hrms_web1 and the recovery catalog.
    $managedScope = '`hrms\_managed\_%`.*'
    $null = Invoke-VerifiedMySql 'root' $rootPassword @"
GRANT SELECT, INSERT, UPDATE (Status, ModifiedDate) ON $catalog.Tenants TO $provisioner;
GRANT SELECT, INSERT ON $catalog.TenantBranding TO $provisioner;
GRANT ALTER, ALTER ROUTINE, CREATE, CREATE ROUTINE, EXECUTE, INDEX, INSERT, REFERENCES, SELECT, TRIGGER, UPDATE ON $managedScope TO $provisioner;
GRANT SELECT, INSERT, UPDATE, DELETE ON $managedScope TO $runtime;
"@
    $currentRuntimeGrants = Invoke-VerifiedMySql 'root' $rootPassword "SHOW GRANTS FOR $runtime;"
    $outsideManaged = { $_ -notmatch '\\_managed\\_%' }
    if ((($previousRuntimeGrants -split '\r?\n' | Where-Object $outsideManaged) -join "`n") -cne
        (($currentRuntimeGrants -split '\r?\n' | Where-Object $outsideManaged) -join "`n")) {
        throw 'The normal runtime grants outside the managed namespace differ from the preflight inventory.'
    }
    $identity = (Invoke-VerifiedMySql $provisionUser $provisionCredential.Password @'
SELECT @@server_uuid,@@port,CURRENT_USER();
SHOW SESSION STATUS LIKE 'Ssl_cipher';
'@) -split '\r?\n'
    if ($identity[0] -cne "$uuid`t54198`t$provisionUser@127.0.0.1" -or $identity[1] -notmatch '^Ssl_cipher\s+\S+') {
        throw 'The configured provisioner did not verify over TLS.'
    }
    'TENANT_PROVISIONING_READY MANAGED_SCHEMA_PREFIX=hrms_managed_ PROVISIONER_VERIFY_CA=PASS LEGACY_RUNTIME_GRANTS=UNCHANGED'
} finally {
    if ($provisionCredential) { $provisionCredential.Password.Dispose() }
    if ($rootPassword -is [Security.SecureString]) { $rootPassword.Dispose() }
}
