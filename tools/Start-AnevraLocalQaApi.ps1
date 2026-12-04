[CmdletBinding()]
param(
    [switch]$VerifyOnly, [switch]$EnrollCredential, [Security.SecureString]$EnrollmentPassword,
    [switch]$VerifyStartup, [switch]$Runtime, [switch]$SkipBuild, [Guid]$PasswordRecoveryQaUserId = [Guid]::Empty,
    [string]$EmployeeImportTenantCode, [Guid]$EmployeeImportOperationId = [Guid]::Empty,
    [switch]$DisablePasswordRecoverySmtp, [switch]$DisableWelcomeInvitations,
    [Guid]$WelcomeInvitationAttemptId = [Guid]::Empty
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($EnrollmentPassword -and -not $EnrollCredential) { throw 'EnrollmentPassword requires EnrollCredential.' }
if ($Runtime -and $EnrollCredential) { throw 'EnrollCredential is for the verification account. Runtime uses a runtime profile or a protected prompt.' }
if ($PasswordRecoveryQaUserId -ne [Guid]::Empty -and -not $Runtime) { throw 'PasswordRecoveryQaUserId requires Runtime mode.' }
$employeeImportWorker = $PSBoundParameters.ContainsKey('EmployeeImportTenantCode') -or $PSBoundParameters.ContainsKey('EmployeeImportOperationId')
if ($employeeImportWorker -and (-not $Runtime -or $VerifyOnly -or
        $EmployeeImportTenantCode -cnotmatch '^[A-Z0-9][A-Z0-9_-]{0,19}$' -or $EmployeeImportOperationId -eq [Guid]::Empty)) {
    throw 'A scoped employee import worker requires Runtime mode, an exact tenant code and a non-empty operation ID.'
}
$normalRuntime = $Runtime -and -not $VerifyOnly -and -not $employeeImportWorker
$singleWelcomeAttempt = $PSBoundParameters.ContainsKey('WelcomeInvitationAttemptId')
if ($singleWelcomeAttempt -and (-not $normalRuntime -or $DisableWelcomeInvitations -or $WelcomeInvitationAttemptId -eq [Guid]::Empty)) {
    throw 'A single Welcome Invitation attempt requires normal Runtime mode, an enabled worker, and a non-empty attempt ID.'
}
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run from the normal amitk Windows account to access the protected ANEVRA01 configuration.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).ProviderPath
$api = Join-Path $repo 'Backend\HRMS.API'
$dll = Join-Path $api 'bin\Release\net10.0\HRMS.API.dll'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$mysql = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe'
$ca = [string](Join-Path $repo '.anevra01-september-recovery\recovery-mysql-ca.pem')
$port = if ($employeeImportWorker) { 15081 } else { 5080 }
$url = "http://127.0.0.1:$port"
$tenantHost = "anevra01.localhost:$port"
if ((Get-FileHash -LiteralPath $ca).Hash -cne '03FD52CC05464078B7BBB61A07347C350DCCB1B7B13936A98B8D7BFFD3343833') {
    throw 'The recovery CA does not match the verified source.'
}
if (@(netstat -ano -p tcp | Select-String ":$port\s+\S+\s+LISTENING").Count) { throw "Local port $port is already in use." }

$probeSql = @'
START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY;
SELECT @@server_uuid,@@port,CURRENT_USER();
SHOW SESSION STATUS LIKE 'Ssl_cipher';
SELECT LOWER(Id),TenantCode,Host,ShardKey,DatabaseProvider,Status
FROM hrms_catalog_anevra01_recovery.Tenants WHERE Host='anevra01.localhost';
SELECT LOWER(Id),TenantCode,ShardKey,Status FROM hrms_anevra01.Tenants;
ROLLBACK;
'@
$nativeOptions = @('--no-defaults','--login-path=anevra_recovery_readonly','--protocol=TCP','--host=127.0.0.1',
    '--port=54198','--ssl-mode=VERIFY_CA',"--ssl-ca=$ca",'--connect-timeout=4','--batch','--raw','--skip-column-names','--skip-reconnect')
$probe = @($probeSql | & $mysql @nativeOptions)
if ($LASTEXITCODE -ne 0 -or $probe.Count -ne 4 -or
    $probe[0] -cne "b67ecfdc-ea69-11f1-883e-a82bdd4e8222`t54198`tanevra_recovery_readonly@127.0.0.1" -or
    $probe[1] -notmatch '^Ssl_cipher\s+\S+' -or
    $probe[2] -cne "f92b6b9a-512a-42b2-b653-907cc2c1f70e`tANEVRA01`tanevra01.localhost`tanevra01`tMySql`t1" -or
    $probe[3] -cne "f92b6b9a-512a-42b2-b653-907cc2c1f70e`tANEVRA01`tanevra01`t1") {
    throw 'The CA-verified read-only probe did not confirm the exact ANEVRA01 route.'
}

if (-not $VerifyOnly -and -not $SkipBuild) {
    & $dotnet build (Join-Path $api 'HRMS.API.csproj') -c Release --nologo -v:q
    if ($LASTEXITCODE) { throw 'The local API build failed.' }
}
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'Build HRMS.API in Release before verification.' }

$login = 'anevra_recovery_readonly'
$expectedAccount = "$login@127.0.0.1"
$profileRoot = [Environment]::GetFolderPath('LocalApplicationData')
if ([string]::IsNullOrWhiteSpace($profileRoot)) { throw 'The current Windows profile is unavailable.' }
$credentialDirectory = Join-Path $profileRoot 'HRMS-AnevraLocalQa'
$credentialName = if ($Runtime) { 'anevra01-runtime.credential.xml' } else { "$login.dpapi" }
$credentialPath = Join-Path $credentialDirectory $credentialName
$provisioningPath = Join-Path $credentialDirectory 'tenant-provisioning.credential.xml'
$employeeImportStoragePath = Join-Path $credentialDirectory 'employee-import-storage.profile.xml'
$smtpPath = Join-Path $credentialDirectory 'welcome-smtp.credential.xml'
$recoveryQaPath = Join-Path $credentialDirectory 'tenant-recovery-qa.user-id'
$welcomeCutoffPath = Join-Path $credentialDirectory 'web4-welcome-requested-from-utc'
foreach ($path in $credentialDirectory, $credentialPath, $provisioningPath, $employeeImportStoragePath, $smtpPath, $recoveryQaPath, $welcomeCutoffPath) {
    if ((Test-Path -LiteralPath $path) -and
        ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The local QA credential location is a reparse point.'
    }
}
$credentialExists = Test-Path -LiteralPath $credentialPath -PathType Leaf
$saveCredential = -not $Runtime -and ($EnrollCredential.IsPresent -or -not $credentialExists)
if ($Runtime) {
    $runtimeCredential = $null
    if ($credentialExists) {
        try { $runtimeCredential = Import-Clixml -LiteralPath $credentialPath }
        catch { Write-Warning 'The protected runtime profile could not be opened. Use the current runtime credential at the prompt.' }
    }
    if ($runtimeCredential -isnot [PSCredential]) {
        $runtimeCredential = Get-Credential -Message 'Enter the existing ANEVRA01 HRMS MySQL runtime credential. Use the exact MySQL user@host as the username.'
    }
    if ($runtimeCredential -isnot [PSCredential] -or $runtimeCredential.UserName -notmatch '^([A-Za-z0-9_.-]{1,32})@(127\.0\.0\.1|localhost)$') {
        throw 'The existing runtime credential must identify the exact loopback MySQL account as user@host.'
    }
    $login = $Matches[1]
    $expectedAccount = $runtimeCredential.UserName
    if ($login -in 'root','anevra_recovery_readonly','anevra_maintenance_recovery','anevra_cutover_emergency','anevra_cutover_migrator' -or $login -like 'mysql.*') {
        $runtimeCredential.Password.Dispose()
        throw 'Use the dedicated HRMS runtime account. The administrator, recovery and verification accounts are separate.'
    }
    $password = $runtimeCredential.Password
} elseif ($saveCredential) {
    $password = if ($EnrollmentPassword) { $EnrollmentPassword.Copy() } else {
        Read-Host 'Enter the exact current MySQL password for anevra_recovery_readonly' -AsSecureString
    }
} else {
    try {
        $password = ConvertTo-SecureString -String ([IO.File]::ReadAllText($credentialPath))
    } catch {
        throw 'The local QA credential could not be opened. Use -EnrollCredential with the current account password.'
    }
}
if ($password -isnot [Security.SecureString] -or $password.Length -eq 0) { throw 'A protected MySQL credential is required.' }

$builder = [Data.Common.DbConnectionStringBuilder]::new()
$child = [Diagnostics.ProcessStartInfo]::new()
$child.FileName = $dotnet
$entryPoint = '"' + $dll + '"'
$apiArguments = ' --urls ' + $url + ' --EmployeeImportStorage:ConfigurationFile='
$child.WorkingDirectory = $api
$child.UseShellExecute = $false
$child.CreateNoWindow = $true
$settings = @{
    ASPNETCORE_ENVIRONMENT = 'Development'
    DOTNET_ENVIRONMENT = 'Development'
    Database__Provider = 'MySql'
    Database__CatalogProvider = 'MySql'
    Database__StartupMode = 'Disabled'
    LeaveApprovalWorkflow__EnabledTenantIds__0 = '892a2f98-105a-4126-96d6-046237931332'
    Database__LegacyRoleSchemaShardKeys__0 = 'anevra01'
    Database__LegacyRoleSchemaShardKeys__1 = 'web1'
    Database__LegacyRoleSchemaShardKeys__2 = 'web2'
    Database__LegacyRoleSchemaShardKeys__3 = 'web3'
    LocalQa__ReadOnly = 'true'
    LocalQa__HealthChecksOnly = [string]($employeeImportWorker -or ($VerifyOnly.IsPresent -and -not $Runtime))
    LocalQa__RestrictPasswordRecovery = 'true'
    LocalQa__PasswordRecoveryQaUserId = [string]$PasswordRecoveryQaUserId
    LocalQa__RealEmailRecoveryTenantCode = ''
    LocalQa__Expected__ServerUuid = 'b67ecfdc-ea69-11f1-883e-a82bdd4e8222'
    LocalQa__Expected__Port = '54198'
    LocalQa__Expected__Account = $expectedAccount
    LocalQa__Expected__Login = $login
    LocalQa__Expected__Catalog = 'hrms_catalog_anevra01_recovery'
    LocalQa__Expected__Database = 'hrms_anevra01'
    LocalQa__Expected__Ca = $ca
    LocalQa__Expected__TenantId = 'f92b6b9a-512a-42b2-b653-907cc2c1f70e'
    LocalQa__Expected__TenantCode = 'ANEVRA01'
    LocalQa__Expected__Host = 'anevra01.localhost'
    LocalQa__Expected__ShardKey = 'anevra01'
    AllowedHosts = if ($Runtime) { 'anevra01.localhost;platform.localhost;web1.localhost' } else { 'anevra01.localhost;platform.localhost' }
    Email__Provider = 'Fake'
    PasswordRecoveryProviders__TenantEmailProvider = 'Fake'
    Sms__Provider = 'Fake'
    WelcomeInvitations__Enabled = 'false'
    WelcomeInvitations__Email__Provider = 'Fake'
    WelcomeInvitations__TargetTenantCode = 'WEB4'
    EmployeeBulkImportWorker__Enabled = 'false'
    LeaveReminders__Enabled = 'false'
    ConfirmationReminders__Enabled = 'false'
    LeaveAccrual__Enabled = 'false'
    AttendanceDeviceWorker__Enabled = 'false'
    'Serilog__MinimumLevel__Override__HRMS.API.Middleware.TenantShardResolutionMiddleware' = 'Debug'
}
$process = $null
$provisioningProfile = $null
$smtpCredential = $null
$http = $null
$stdout = $null
$stderr = $null
$random = [Security.Cryptography.RandomNumberGenerator]::Create()
$key = New-Object byte[] 32
try {
    $random.GetBytes($key)
    if ($Runtime) {
        # Local platform sessions use a per-launch key independent of the configured tenant key.
        $settings['PlatformJwt__SecretKey'] = [Convert]::ToBase64String($key)
    } else {
        $settings['Jwt__SecretKey'] = [Convert]::ToBase64String($key)
    }
    $builder['Server'] = '127.0.0.1'
    $builder['Port'] = 54198
    $builder['User ID'] = [string]$login
    $builder['Password'] = [Net.NetworkCredential]::new('', $password).Password
    $builder['SslMode'] = 'VerifyCA'
    $builder['SslCa'] = $ca
    $builder['Database'] = 'hrms_catalog_anevra01_recovery'
    $settings['ConnectionStrings__Catalog'] = $builder.ConnectionString
    $builder['Database'] = 'hrms_{shardKey}'
    $settings['Sharding__MySqlConnectionStringTemplate'] = $builder.ConnectionString
    if ($Runtime -and (Test-Path -LiteralPath $provisioningPath -PathType Leaf)) {
        if ($expectedAccount -cne 'anevra_hrms_runtime@127.0.0.1') {
            throw 'Managed tenant provisioning requires the normal ANEVRA01 runtime account.'
        }
        $provisioningProfile = Import-Clixml -LiteralPath $provisioningPath
        $provisioningCredential = $provisioningProfile.Credential
        if ($provisioningCredential -isnot [PSCredential] -or
            $provisioningCredential.UserName -cne 'anevra_hrms_provisioning@127.0.0.1') {
            throw 'The protected tenant provisioning profile is invalid.'
        }
        $settings['TenantProvisioning__MySqlUser'] = 'anevra_hrms_provisioning'
        $settings['TenantProvisioning__MySqlPassword'] = $provisioningCredential.GetNetworkCredential().Password
        $builder['Database'] = 'hrms_managed_{shardKey}'
        $settings['Sharding__ManagedMySqlConnectionStringTemplate'] = $builder.ConnectionString
        $index = 0
        foreach ($legacyKey in $provisioningProfile.LegacyShardKeys) {
            $settings["Sharding__LegacyMySqlShardKeys__$index"] = [string]$legacyKey
            $index++
        }
        $settings['AllowedHosts'] = '*.localhost;platform.localhost'
    }
    if ($Runtime -and (Test-Path -LiteralPath $employeeImportStoragePath -PathType Leaf)) {
        . (Join-Path $PSScriptRoot 'LocalEmployeeImportStorage.ps1')
        Set-LocalEmployeeImportStorageSettings $employeeImportStoragePath $settings
        'EMPLOYEE_IMPORT_STORAGE_PROFILE_LOADED FILE_SYSTEM'
    } elseif ($employeeImportWorker) {
        throw 'The scoped employee import worker requires the API protected workbook storage profile.'
    }
    if ($employeeImportWorker) {
        $settings['EmployeeBulkImportWorker__Enabled'] = 'true'
        $settings['EmployeeBulkImportWorker__TargetTenantCode'] = $EmployeeImportTenantCode
        $settings['EmployeeBulkImportWorker__TargetOperationId'] = $EmployeeImportOperationId.ToString('D')
        $settings['Serilog__MinimumLevel__Override__Microsoft.EntityFrameworkCore.Database.Command'] = 'Error'
        $settings['Serilog__WriteTo__1__Args__path'] = Join-Path $credentialDirectory 'employee-import-worker-.log'
    }
    if ($normalRuntime -and (-not $DisablePasswordRecoverySmtp -or -not $DisableWelcomeInvitations) -and
        (Test-Path -LiteralPath $smtpPath -PathType Leaf)) {
        $smtpCredential = Import-Clixml -LiteralPath $smtpPath
        if ($smtpCredential -isnot [PSCredential] -or
            $smtpCredential.UserName -cne 'amit@anevratechnologies.com' -or $smtpCredential.Password.Length -eq 0) {
            throw 'The protected Anevra SMTP credential is invalid.'
        }
    }
    $smtpSections = @()
    if ($smtpCredential -and -not $DisablePasswordRecoverySmtp) {
        $smtpSections += 'Email'
        $settings['PasswordRecoveryProviders__TenantEmailProvider'] = 'Smtp'
        $settings['LocalQa__RealEmailRecoveryTenantCode'] = 'WEB4'
        $qaUser = $PasswordRecoveryQaUserId
        if ($qaUser -eq [Guid]::Empty -and (Test-Path -LiteralPath $recoveryQaPath -PathType Leaf)) {
            if (-not [Guid]::TryParse([IO.File]::ReadAllText($recoveryQaPath).Trim(), [ref]$qaUser) -or $qaUser -eq [Guid]::Empty) {
                throw 'The local password recovery QA account profile is invalid.'
            }
        }
        $settings['LocalQa__PasswordRecoveryQaUserId'] = $qaUser.ToString('D')
        $settings['LocalQa__PasswordRecoveryQaRegisteredEmail'] = $smtpCredential.UserName
        'TENANT_PASSWORD_RECOVERY_SMTP_PROFILE_LOADED'
    }
    if ($smtpCredential -and -not $DisableWelcomeInvitations) {
        $smtpSections += 'WelcomeInvitations__Email'
        $settings['WelcomeInvitations__Enabled'] = 'true'
        $settings['WelcomeInvitations__Email__Provider'] = 'Smtp'
        $settings['WelcomeInvitations__TargetAttemptId'] = ''
        $settings['WelcomeInvitations__RequestedFromUtc'] = ''
        if ($singleWelcomeAttempt) {
            $settings['WelcomeInvitations__TargetAttemptId'] = $WelcomeInvitationAttemptId.ToString('D')
        } else {
            # Keep the pre-activation backlog outside the automatic worker scope across restarts.
            if (-not (Test-Path -LiteralPath $welcomeCutoffPath)) {
                $temporaryCutoff = $welcomeCutoffPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
                try {
                    [IO.File]::WriteAllText($temporaryCutoff, [DateTimeOffset]::UtcNow.ToString('O'))
                    [IO.File]::Move($temporaryCutoff, $welcomeCutoffPath)
                } finally {
                    if ([IO.File]::Exists($temporaryCutoff)) { [IO.File]::Delete($temporaryCutoff) }
                }
            }
            $cutoff = [DateTimeOffset]::ParseExact([IO.File]::ReadAllText($welcomeCutoffPath).Trim(), 'O',
                [Globalization.CultureInfo]::InvariantCulture)
            if ($cutoff.Offset -ne [TimeSpan]::Zero -or $cutoff -gt [DateTimeOffset]::UtcNow -or $cutoff -eq [DateTimeOffset]::MinValue) {
                throw 'The WEB4 automatic Welcome Invitation cutoff must be a valid UTC timestamp.'
            }
            $settings['WelcomeInvitations__RequestedFromUtc'] = $cutoff.ToString('O')
        }
        'WEB4_WELCOME_INVITATION_SMTP_PROFILE_LOADED'
    } elseif ($singleWelcomeAttempt) {
        throw 'The protected Anevra SMTP profile is required for a single Welcome Invitation attempt.'
    }
    foreach ($section in $smtpSections) {
        $settings["${section}__FromEmail"] = $smtpCredential.UserName
        $settings["${section}__FromName"] = 'Anevra Technologies HRMS'
        $settings["${section}__Smtp__Host"] = 'smtp.hostinger.com'
        $settings["${section}__Smtp__Port"] = '587'
        $settings["${section}__Smtp__EnableSsl"] = 'true'
        $settings["${section}__Smtp__Username"] = $smtpCredential.UserName
        $settings["${section}__Smtp__Password"] = $smtpCredential.GetNetworkCredential().Password
    }
    foreach ($setting in $settings.GetEnumerator()) { $child.EnvironmentVariables[[string]$setting.Key] = [string]$setting.Value }

    # Probe mode loads the same configuration and EF provider but exits before starting the host.
    $child.Arguments = $entryPoint + ' --local-qa-connection-preflight' + $apiArguments
    $child.RedirectStandardOutput = $true
    $child.RedirectStandardError = $true
    $preflight = [Diagnostics.Process]::Start($child)
    try {
        $probeOutput = $preflight.StandardOutput.ReadToEndAsync()
        $probeError = $preflight.StandardError.ReadToEndAsync()
        if (-not $preflight.WaitForExit(120000)) { throw 'Secure MySQL preflight timed out. The API was not started.' }
        $marker = $probeOutput.GetAwaiter().GetResult().Trim()
        $failure = $probeError.GetAwaiter().GetResult().Trim()
        if ($preflight.ExitCode -ne 0 -or $marker -cne 'LOCAL_QA_PREFLIGHT_PASS') {
            if ($failure -cmatch '^LOCAL_QA_PREFLIGHT_FAILED (?:CATALOG|TENANT) MYSQL_1045$') {
                if ($Runtime) { throw "Secure MySQL preflight failed ($failure). Supply the current HRMS runtime credential." }
                throw "Secure MySQL preflight failed ($failure). The API was not started. Use -EnrollCredential with the current account password."
            }
            if ($failure -cmatch '^LOCAL_QA_PREFLIGHT_FAILED (?:STARTUP|CONFIGURATION|CATALOG|ROUTE|TENANT)(?: MYSQL_\d+)?$') {
                throw "Secure MySQL preflight failed ($failure). The API was not started."
            }
            throw 'Secure MySQL preflight failed. The API was not started.'
        }
    } finally {
        if (-not $preflight.HasExited) { $preflight.Kill(); $preflight.WaitForExit() }
        $preflight.Dispose()
    }
    'MYSQL_PREFLIGHT_PASS CATALOG TENANT VERIFY_CA'

    if ($saveCredential) {
        $null = [IO.Directory]::CreateDirectory($credentialDirectory)
        $temporaryCredential = Join-Path $credentialDirectory ([Guid]::NewGuid().ToString('N') + '.dpapi.tmp')
        try {
            # Windows PowerShell uses DPAPI CurrentUser when no encryption key is supplied.
            [IO.File]::WriteAllText($temporaryCredential, (ConvertFrom-SecureString -SecureString $password))
            if ($credentialExists) {
                [IO.File]::Replace($temporaryCredential, $credentialPath, [NullString]::Value)
            } else {
                [IO.File]::Move($temporaryCredential, $credentialPath)
            }
        } finally {
            if ([IO.File]::Exists($temporaryCredential)) { [IO.File]::Delete($temporaryCredential) }
        }
        'MYSQL_QA_CREDENTIAL_SAVED DPAPI_CURRENT_USER'
    }

    $child.Arguments = $entryPoint + $apiArguments
    $child.RedirectStandardOutput = $VerifyOnly.IsPresent
    $child.RedirectStandardError = $VerifyOnly.IsPresent
    if ($normalRuntime) { $child.EnvironmentVariables['LocalQa__ReadOnly'] = 'false' }

    $process = [Diagnostics.Process]::Start($child)
    if ($VerifyOnly -or $VerifyStartup -or $Runtime) {
        if ($VerifyOnly) {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
        }
        Add-Type -AssemblyName System.Net.Http
        $handler = [Net.Http.HttpClientHandler]::new()
        $handler.UseProxy = $false
        $http = [Net.Http.HttpClient]::new($handler)
        $http.Timeout = [TimeSpan]::FromSeconds(35)
        $http.DefaultRequestHeaders.Host = $tenantHost
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(40)
        $listenerPattern = "127\.0\.0\.1:$port\s+\S+\s+LISTENING\s+" + $process.Id + '\s*$'
        do {
            $listening = netstat -ano -p tcp | Select-String $listenerPattern
            if (-not $listening -and -not $process.HasExited) { Start-Sleep -Milliseconds 300 }
        } until ($listening -or $process.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline)
        if (-not $listening) { throw 'The local API did not reach its expected listener.' }

        $response = $http.GetAsync($url + '/health').GetAwaiter().GetResult()
        try {
            $healthStatus = [int]$response.StatusCode
            if ($healthStatus -ne 200) { throw "The local API health check failed (HTTP $healthStatus)." }
        } finally { $response.Dispose() }

        $response = $http.GetAsync($url + '/ready').GetAwaiter().GetResult()
        try { if ([int]$response.StatusCode -ne 200) { throw 'The API could not reach the recovery catalog.' } }
        finally { $response.Dispose() }
        if ($Runtime -and -not $employeeImportWorker) {
            $origin = 'http://anevra01.localhost:5173'
            $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $url + '/api/tenants/current/branding')
            try {
                $null = $request.Headers.TryAddWithoutValidation('Origin', $origin)
                $response = $http.SendAsync($request).GetAwaiter().GetResult()
                try {
                    $status = [int]$response.StatusCode
                    if ($status -ne 200) { throw "ANEVRA01 branding verification failed (HTTP $status)." }
                    if (-not $response.Headers.Contains('Access-Control-Allow-Origin') -or
                        (@($response.Headers.GetValues('Access-Control-Allow-Origin')) -join ',') -cne $origin) {
                        throw 'ANEVRA01 branding response did not allow the expected frontend origin.'
                    }
                    $branding = ConvertFrom-Json ($response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
                    if (-not $branding.success -or [string]::IsNullOrWhiteSpace($branding.data.displayName)) {
                        throw 'The branding response did not contain a usable login display name.'
                    }
                } finally { $response.Dispose() }
            } finally { $request.Dispose() }
            "ANEVRA01_BRANDING_HTTP_200 ACCESS_CONTROL_ALLOW_ORIGIN $origin"
        } else {
            $body = [Net.Http.StringContent]::new('{}')
            try {
                $response = $http.PostAsync($url + '/api/auth/forgot-password', $body).GetAwaiter().GetResult()
                try { if ([int]$response.StatusCode -ne 405) { throw 'Local QA write rejection did not verify.' } }
                finally { $response.Dispose() }
            } finally { $body.Dispose() }
        }
        if (-not (netstat -ano -p tcp | Select-String $listenerPattern)) {
            throw 'The expected local listener is not owned by this API process.'
        }
        if ($VerifyOnly) {
            $process.Kill()
            $process.WaitForExit()
            $log = $stdout.GetAwaiter().GetResult()
            $null = $stderr.GetAwaiter().GetResult()
            if ($log -notmatch 'resolved to organization ANEVRA01 on shard anevra01' -or
                $log -notmatch 'DevelopmentEmailSender' -or
                $log -notmatch 'Database startup work is disabled' -or
                $log -notmatch 'Welcome invitation worker starting\. Enabled=False') {
                throw 'API logs did not confirm the intended route, fake delivery and disabled startup work.'
            }
        }
        "API_LISTENING_VERIFIED $url"
        if ($employeeImportWorker) { "EMPLOYEE_IMPORT_WORKER_READY TENANT=$EmployeeImportTenantCode OPERATION=$EmployeeImportOperationId" }
        elseif ($Runtime) { 'ANEVRA01_ROUTE_VERIFIED HEALTH_200 READY_200 BRANDING_200' }
        else { 'ANEVRA01_ROUTE_VERIFIED HEALTH_200 READY_200 RECOVERY_POST_405 FAKE_DELIVERY' }
    }
    if (-not $VerifyOnly) {
        $process.WaitForExit()
        if ($process.ExitCode) { throw 'The local API exited with a startup error.' }
    }
}
catch {
    if ($VerifyOnly -and $process -and $stdout -and $stderr) {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        $errorTypes = [regex]::Matches($output, '\b([\w.]+Exception)(?: \(0x[\da-fA-F]+\))?:') |
            ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
        if ($errorTypes) { Write-Warning ('API error types: ' + ($errorTypes -join ', ')) }
        Write-Warning ('API reached Kestrel: ' + ($output -match 'Now listening on:'))
    }
    throw
}
finally {
    if ($http) { $http.Dispose() }
    if ($process) {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    foreach ($name in $settings.Keys) { $child.EnvironmentVariables.Remove([string]$name) }
    $settings.Clear()
    $builder.Clear()
    [Array]::Clear($key,0,$key.Length)
    $random.Dispose()
    $password.Dispose()
    if ($provisioningProfile -and $provisioningProfile.Credential -is [PSCredential]) {
        $provisioningProfile.Credential.Password.Dispose()
    }
    if ($smtpCredential -is [PSCredential]) {
        $smtpCredential.Password.Dispose()
    }
}
