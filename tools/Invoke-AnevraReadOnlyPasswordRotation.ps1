[CmdletBinding()]
param([switch]$Rotate, [switch]$Rollback)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Rotate -and $Rollback) { throw 'Choose either rotation or rollback.' }
if ($Rotate -and [Console]::IsInputRedirected) { throw 'Run in an interactive Windows console for the protected password prompts.' }
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run under the normal Windows account amitk.'
}
if ($env:MYSQL_TEST_LOGIN_FILE -or $env:MYSQL_PWD) { throw 'Use a normal PowerShell session without MySQL credential overrides.' }
$recovery = Join-Path (Split-Path -Parent $PSScriptRoot) '.anevra01-september-recovery'
$ca = [string](Join-Path $recovery 'recovery-mysql-ca.pem')
if ((Get-FileHash -LiteralPath $ca).Hash -cne '03FD52CC05464078B7BBB61A07347C350DCCB1B7B13936A98B8D7BFFD3343833') {
    throw 'The recovery CA pin does not match.'
}
$shell = Join-Path $recovery 'mysql-shell-8.0.46-windows-x86-64bit\bin\mysqlsh.exe'
$worker = Join-Path $PSScriptRoot 'AnevraReadOnlyPasswordRotation.py'
$mysql = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
$editor = Join-Path (Split-Path -Parent $mysql) 'mysql_config_editor.exe'
$launcher = Join-Path $PSScriptRoot 'Start-AnevraLocalQaApi.ps1'
$login = 'anevra_recovery_readonly'
$profileRoot = [Environment]::GetFolderPath('LocalApplicationData')
$loginFile = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'MySQL\.mylogin.cnf'
$apiCredentialFile = Join-Path $profileRoot 'HRMS-AnevraLocalQa\anevra_recovery_readonly.dpapi'
$work = Join-Path $profileRoot 'HRMS-AnevraReadOnlyRotation'
$receipt = Join-Path $work 'pending.dpapi'
$stagedLoginFile = Join-Path $work 'staged.cnf'
$credential = Import-Clixml -LiteralPath 'C:\Users\amitk\AppData\Local\Temp\anevra01-recovery-credential.xml'
if ($credential -is [PSCredential] -and $credential.UserName -ceq 'root') { $credential = $credential.Password }
if ($credential -isnot [Security.SecureString] -or !$credential.Length) { throw 'The existing administrator credential is unavailable.' }

function Invoke-RotationWorker([hashtable]$Request) {
    $Request['ca'] = $ca
    $Request['adminPassword'] = [Net.NetworkCredential]::new('', $credential).Password
    $temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\')
    $shellHome = Join-Path $temp ('anevra-reader-shell-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($shellHome)
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $shell
    $start.Arguments = '--no-defaults --py --no-wizard --quiet-start=2 --log-level=1 --log-sql=off --file="' + $worker + '"'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.EnvironmentVariables['MYSQLSH_USER_CONFIG_HOME'] = $shellHome
    $start.EnvironmentVariables['MYSQL_TEST_LOGIN_FILE'] = Join-Path $shellHome 'unused.cnf'
    $process = $null
    try {
        $process = [Diagnostics.Process]::Start($start)
        $output = $process.StandardOutput.ReadToEndAsync()
        $diagnostics = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine((ConvertTo-Json $Request -Depth 12 -Compress))
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(60000)) { throw 'Administrator verification timed out. Inspect the live state before a retry.' }
        $text = $output.GetAwaiter().GetResult().Trim()
        $null = $diagnostics.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            $marker = [regex]::Match($text, '(?m)^ROTATION_STOPPED [A-Z0-9_]+$').Value
            throw "Administrator verification failed. $marker"
        }
        ConvertFrom-Json $text
    } finally {
        $Request.Remove('adminPassword')
        if ($process) {
            if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
            $process.Dispose()
        }
        $item = Get-Item -LiteralPath $shellHome
        if ($item.FullName -ceq $shellHome -and $item.Parent.FullName -ceq $temp -and
            $item.Name -cmatch '^anevra-reader-shell-[a-f0-9]{32}$' -and
            -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $shellHome -Recurse -Force
        }
    }
}

function Test-SavedLogin {
    $sql = @'
SELECT @@server_uuid,@@port,CURRENT_USER(),CURRENT_ROLE();
SHOW SESSION STATUS LIKE 'Ssl_cipher';
SELECT COUNT(*) FROM hrms_catalog_anevra01_recovery.Tenants WHERE TenantCode='ANEVRA01';
SELECT COUNT(*) FROM hrms_anevra01.Tenants WHERE TenantCode='ANEVRA01';
SELECT COUNT(*) FROM hrms_anevra01.Employees;
SELECT COUNT(*) FROM hrms_anevra01.__EFMigrationsHistory;
'@
    $target = @('--no-defaults',"--login-path=$login",'--protocol=TCP','--host=127.0.0.1','--port=54198',
        "--user=$login",'--ssl-mode=VERIFY_CA',"--ssl-ca=$ca",'--connect-timeout=5','--batch','--skip-column-names','--skip-reconnect')
    $result = @($sql | & $mysql @target)
    $expected = @('b67ecfdc-ea69-11f1-883e-a82bdd4e8222','54198',"$login@127.0.0.1",'NONE') -join [char]9
    if ($LASTEXITCODE -or $result.Count -ne 6 -or $result[0] -cne $expected -or $result[1] -notmatch '^Ssl_cipher\s+\S+$' -or
        ($result[2..5] -join ',') -cne '1,1,5,92') { throw 'The saved CLI login did not verify both approved schemas.' }
}

function Assert-PlainPath([string]$Path) {
    if ((Test-Path -LiteralPath $Path) -and ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'An ANEVRA01 credential path is a reparse point.'
    }
}

function Get-FileSnapshot([string]$Path) {
    Assert-PlainPath $Path
    if ([IO.File]::Exists($Path)) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) }
}

function Set-FileSnapshot([string]$Path, [string]$Value) {
    Assert-PlainPath $Path
    if (-not $Value) {
        if ([IO.File]::Exists($Path)) { [IO.File]::Delete($Path) }
        return
    }
    $temporary = Join-Path (Split-Path -Parent $Path) ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllBytes($temporary, [Convert]::FromBase64String($Value))
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $Path) }
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Initialize-RotationStore {
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    Assert-PlainPath $work
    if (-not (Test-Path -LiteralPath $work)) {
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetOwner($owner)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in $owner,$system) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
        }
        $null = [IO.Directory]::CreateDirectory($work, $acl)
    }
    $acl = Get-Acl -LiteralPath $work
    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    if (-not $acl.AreAccessRulesProtected -or $rules.Count -ne 2 -or
        $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $owner.Value -or
        @($rules | Where-Object { $_.IdentityReference.Value -notin $owner.Value,$system.Value -or
                $_.AccessControlType -ne 'Allow' -or $_.FileSystemRights -ne 'FullControl' }).Count) {
        throw 'The rotation directory is not restricted to the current Windows user and SYSTEM.'
    }
    foreach ($path in $receipt,$stagedLoginFile,(Split-Path -Parent $loginFile),(Split-Path -Parent $apiCredentialFile)) {
        Assert-PlainPath $path
    }
}

function Invoke-PreparedRollback {
    if (-not [IO.File]::Exists($receipt)) { throw 'No protected rollback receipt is available.' }
    $sealed = ConvertTo-SecureString -String ([IO.File]::ReadAllText($receipt))
    try {
        $state = ConvertFrom-Json ([Net.NetworkCredential]::new('', $sealed).Password)
        $currentLogin = Get-FileSnapshot $loginFile
        if ($currentLogin -cne $state.originalLogin -and $currentLogin -cne $state.stagedLogin) {
            throw 'The Windows login file changed independently. Preserve the receipt and inspect before restoring it.'
        }
        $currentApi = Get-FileSnapshot $apiCredentialFile
        if ($currentApi -and $currentApi -cne $state.originalApi) {
            $currentPassword = ConvertTo-SecureString -String ([IO.File]::ReadAllText($apiCredentialFile))
            try {
                if ([Net.NetworkCredential]::new('', $currentPassword).Password -cne $state.newPassword) {
                    throw 'The API credential changed independently. Preserve the receipt and inspect before restoring it.'
                }
            } finally { $currentPassword.Dispose() }
        }
        $response = Invoke-RotationWorker @{
            mode='rollback'; baseline=$state.baseline; oldVerifier=$state.oldVerifier; newPassword=$state.newPassword
        }
        if (-not $response.originalPasswordRestored) { throw 'The server credential rollback could not be verified.' }
        if ($currentLogin -cne $state.originalLogin) { Set-FileSnapshot $loginFile $state.originalLogin }
        if ($currentApi -cne $state.originalApi) { Set-FileSnapshot $apiCredentialFile $state.originalApi }
        Test-SavedLogin
        [IO.File]::Delete($receipt)
        if ([IO.File]::Exists($stagedLoginFile)) { [IO.File]::Delete($stagedLoginFile) }
        'ROLLBACK_VERIFIED ORIGINAL_MYSQL_PASSWORD AND_CLI_PROFILE'
    } finally { $sealed.Dispose() }
}

function Assert-NoKnownConsumers {
    if (netstat -ano -p tcp | Select-String ':5080\s+\S+\s+LISTENING') {
        throw 'Close the existing local QA API on port 5080 before rotation.'
    }
    $pattern = 'anevra_recovery_readonly|Start-AnevraLocalQaApi|Invoke-AnevraEncryptedBackup|HRMSBackupPublisher'
    $clients = @(Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match $pattern })
    if ($clients.Count) { throw 'A known QA or backup consumer is running. Pause it before rotation.' }
}

$mutex = $null
$mutexHeld = $false
$newPassword = $null
try {
    if ($Rotate -or $Rollback) {
        $mutex = [Threading.Mutex]::new($false, 'Local\HRMS-AnevraReadOnlyRotation')
        $mutexHeld = $mutex.WaitOne(0)
        if (-not $mutexHeld) { throw 'Another ANEVRA01 credential operator session is active.' }
        Initialize-RotationStore
    }
    if ($Rollback) {
        Assert-NoKnownConsumers
        Invoke-PreparedRollback
        return
    }
    Test-SavedLogin
    $baseline = Invoke-RotationWorker @{}
    'SAVED_CLI_LOGIN_PASS CATALOG TENANT VERIFY_CA'
    ConvertTo-Json $baseline -Depth 10
    if (-not $Rotate) { return }
    if ([IO.File]::Exists($receipt)) { throw 'A previous rotation has a pending receipt. Use -Rollback to recover it first.' }
    if ($baseline.readerSessions -ne 0) { throw 'Active reader sessions are present.' }
    Assert-NoKnownConsumers

    $newPassword = Read-Host 'Enter a fresh 24-64 character password from your password manager (letters, digits, or ! @ # % ^ * _ . + -)' -AsSecureString
    $plainNew = [Net.NetworkCredential]::new('', $newPassword).Password
    if ($plainNew -cnotmatch '^[A-Za-z0-9!@#%^*_.+-]{24,64}$') { throw 'The new password does not meet the approved character and length rules.' }
    $confirmation = Read-Host 'Confirm the same new password' -AsSecureString
    try {
        if ([Net.NetworkCredential]::new('', $confirmation).Password -cne $plainNew) { throw 'The two secure entries differ.' }
    } finally { $confirmation.Dispose() }

    $originalLogin = Get-FileSnapshot $loginFile
    if (-not $originalLogin) { throw 'The working default Windows login file could not be backed up.' }
    $originalApi = Get-FileSnapshot $apiCredentialFile
    try {
        Set-FileSnapshot $stagedLoginFile $originalLogin
        try {
            $env:MYSQL_TEST_LOGIN_FILE = $stagedLoginFile
            Write-Host 'At the MySQL credential prompt, enter the same new password. The working profile is still unchanged.'
            & $editor set "--login-path=$login" --host=127.0.0.1 --port=54198 "--user=$login" --password --skip-warn
            if ($LASTEXITCODE) { throw 'The staged mysql_config_editor update failed.' }
        } finally { $env:MYSQL_TEST_LOGIN_FILE = $null }

        Assert-NoKnownConsumers
        Test-SavedLogin
        if ((Get-FileSnapshot $loginFile) -cne $originalLogin -or (Get-FileSnapshot $apiCredentialFile) -cne $originalApi) {
            throw 'A local credential changed while preparing rollback.'
        }
        $prepared = Invoke-RotationWorker @{ mode='prepare' }
        $stagedLogin = Get-FileSnapshot $stagedLoginFile
        if (-not $stagedLogin -or $stagedLogin -ceq $originalLogin) { throw 'The staged CLI profile did not change.' }
        $recoveryState = @{
            baseline=$prepared.baseline; oldVerifier=$prepared.oldVerifier; newPassword=$plainNew
            originalLogin=$originalLogin; stagedLogin=$stagedLogin; originalApi=$originalApi
        }
        $secret = ConvertTo-SecureString -AsPlainText -Force -String (ConvertTo-Json $recoveryState -Depth 12 -Compress)
        try {
            $cipher = ConvertFrom-SecureString -SecureString $secret
            Set-FileSnapshot $receipt ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($cipher)))
        } finally { $secret.Dispose() }
        $verifiedReceipt = ConvertTo-SecureString -String ([IO.File]::ReadAllText($receipt))
        try {
            $verifiedState = ConvertFrom-Json ([Net.NetworkCredential]::new('', $verifiedReceipt).Password)
            if ($verifiedState.oldVerifier -cne $prepared.oldVerifier -or $verifiedState.originalLogin -cne $originalLogin -or
                $verifiedState.newPassword -cne $plainNew -or $verifiedState.stagedLogin -cne $stagedLogin) {
                throw 'The protected rollback receipt did not round-trip.'
            }
        } finally { $verifiedReceipt.Dispose() }
        'ROLLBACK_RECEIPT_VERIFIED DPAPI_CURRENT_USER'

        $applied = Invoke-RotationWorker @{
            mode='rotate'; baseline=$prepared.baseline; oldVerifier=$prepared.oldVerifier; newPassword=$plainNew
        }
        if (-not $applied.rotationApplied -or -not $applied.newPasswordVerified) { throw 'Server rotation could not be verified.' }
        try {
            $env:MYSQL_TEST_LOGIN_FILE = $stagedLoginFile
            Test-SavedLogin
        } finally { $env:MYSQL_TEST_LOGIN_FILE = $null }
        if ((Get-FileSnapshot $loginFile) -cne $originalLogin) { throw 'The login file changed before installation.' }
        Set-FileSnapshot $loginFile $stagedLogin
        Test-SavedLogin
        'NEW_CLI_LOGIN_VERIFIED CATALOG TENANT VERIFY_CA'

        $qa = @(& $launcher -VerifyOnly -EnrollCredential -EnrollmentPassword $newPassword)
        if ($qa -cnotcontains 'MYSQL_QA_CREDENTIAL_SAVED DPAPI_CURRENT_USER' -or
            $qa -cnotcontains 'ANEVRA01_ROUTE_VERIFIED HEALTH_200 READY_200 RECOVERY_POST_405 FAKE_DELIVERY') {
            throw 'DPAPI enrollment or the API smoke test did not verify.'
        }
        $qa
        $verified = Invoke-RotationWorker @{ mode='verify'; baseline=$prepared.baseline; newPassword=$plainNew }
        if (-not $verified.newPasswordVerified) { throw 'Post-rotation verification failed.' }
        [IO.File]::Delete($receipt)
        'ROTATION_COMMITTED GRANTS_UNCHANGED EMPLOYEES_5 MIGRATIONS_92'
    } catch {
        if ([IO.File]::Exists($receipt)) { Invoke-PreparedRollback }
        throw
    } finally {
        if ([IO.File]::Exists($stagedLoginFile)) { [IO.File]::Delete($stagedLoginFile) }
        $plainNew = $null
        $prepared = $null
        $recoveryState = $null
        $verifiedState = $null
        $cipher = $null
        $newPassword.Dispose()
        $newPassword = $null
    }
    $credential.Dispose()
    $credential = $null
    & $launcher -VerifyStartup
} finally {
    if ($newPassword) { $newPassword.Dispose() }
    if ($mutexHeld) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
    if ($credential) { $credential.Dispose() }
}
