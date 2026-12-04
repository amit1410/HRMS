[CmdletBinding()]
param(
    [string]$ConnectionStringEnvironmentVariable = 'ConnectionStrings__MySql',
    [string]$Database = 'hrms_web1',
    [string]$TenantId = '16313e68-2e72-4a6a-b689-79b271cec295',
    [string]$OperationId = '4872bc21-fdb4-483a-9db0-9f08151453da',
    [string]$OutputRoot = 'D:\HRMS\artifacts\employee-deletion-precheck'
)

# Host-side, read-only verifier. It intentionally does not read or execute any deletion SQL file.
$ErrorActionPreference = 'Stop'
if ($env:CODEX_SANDBOX_NETWORK_DISABLED -eq '1') {
    throw 'Run this script from the Windows host PowerShell session, not from the Codex sandbox.'
}

function Assert-Identifier([string]$Value, [string]$Name) {
    if ($Value -notmatch '^[A-Za-z0-9_]+$') { throw "$Name is not a simple SQL identifier." }
}
Assert-Identifier $Database 'Database'

$mysqlClient = (Get-Command mysql.exe -ErrorAction SilentlyContinue).Source
if (-not $mysqlClient) { $mysqlClient = 'C:\Program Files\MySQL\MySQL Server 8.0\bin\mysql.exe' }
if (-not (Test-Path -LiteralPath $mysqlClient)) { $mysqlClient = 'C:\Program Files\MySQL\MySQL Workbench 8.0\mysql.exe' }
if (-not (Test-Path -LiteralPath $mysqlClient)) { throw 'mysql.exe was not found. Install/use the MySQL Server 8.0 client on the Windows host.' }

$connectionString = [Environment]::GetEnvironmentVariable($ConnectionStringEnvironmentVariable, 'Process')
if ([string]::IsNullOrWhiteSpace($connectionString)) { $connectionString = [Environment]::GetEnvironmentVariable($ConnectionStringEnvironmentVariable, 'User') }
if ([string]::IsNullOrWhiteSpace($connectionString)) { $connectionString = [Environment]::GetEnvironmentVariable($ConnectionStringEnvironmentVariable, 'Machine') }
if ([string]::IsNullOrWhiteSpace($connectionString)) {
    throw "The approved connection string was not found in environment variable '$ConnectionStringEnvironmentVariable'. It was not printed or exported. Set it in the host session and rerun."
}

function Get-ConnectionValue([string]$Key, [string]$Text) {
    $m = [regex]::Match($Text, "(?i)(?:^|;)\s*$([regex]::Escape($Key))\s*=\s*([^;]*)")
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return $null
}

$hostName = Get-ConnectionValue 'Server' $connectionString
if (-not $hostName) { $hostName = Get-ConnectionValue 'Host' $connectionString }
$portText = Get-ConnectionValue 'Port' $connectionString
$userName = Get-ConnectionValue 'User Id' $connectionString
if (-not $userName) { $userName = Get-ConnectionValue 'Uid' $connectionString }
if (-not $userName) { $userName = Get-ConnectionValue 'User' $connectionString }
$catalogDatabase = Get-ConnectionValue 'Database' $connectionString
if (-not $hostName) { throw 'The approved connection string has no Server/Host value.' }
if (-not $portText) { $portText = '3306' }
if ($portText -notmatch '^\d+$') { throw 'The approved connection string has an invalid Port value.' }
if (-not $userName) { throw 'The approved connection string has no user value.' }
if ($hostName -notmatch '^[A-Za-z0-9_.:-]+$' -or $userName -notmatch '^[A-Za-z0-9_.@-]+$') { throw 'Server or user contains unsupported characters.' }
if (-not $catalogDatabase) { $catalogDatabase = 'hrms_catalog' }
Assert-Identifier $catalogDatabase 'Catalog database'

$runDir = Join-Path $OutputRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
$script:Failures = [System.Collections.Generic.List[string]]::new()
$script:Files = [System.Collections.Generic.List[string]]::new()
$script:StageStatus = [ordered]@{}
$script:WorkflowError = $null
$approvedReadOnlyPassword = Read-Host 'Enter the approved MySQL password for the read-only precheck' -AsSecureString
if ($null -eq $approvedReadOnlyPassword) { throw 'A nonempty approved MySQL password is required.' }
$passwordValidationPtr = [IntPtr]::Zero
try {
    $passwordValidationPtr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($approvedReadOnlyPassword)
    $passwordValidation = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($passwordValidationPtr)
    if ([string]::IsNullOrEmpty($passwordValidation)) { throw 'A nonempty approved MySQL password is required.' }
} finally {
    if ($passwordValidationPtr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordValidationPtr) }
    $passwordValidation = $null
}
$script:UseMysqlPasswordEnvironment = $null

function Write-Stage([string]$Message) {
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Message)
}

function Sanitize([string]$Text) {
    if ($null -eq $Text) { return '' }
    $Text = [regex]::Replace($Text, '(?i)(password|pwd)\s*=\s*[^;\r\n]*', '$1=<redacted>')
    return $Text
}

function Assert-ReadOnlySql([string]$Sql) {
    $upper = $Sql.ToUpperInvariant()
    $blocked = @('\bDELETE\b','\bUPDATE\b','\bINSERT\b','\bREPLACE\b','\bTRUNCATE\b','\bDROP\b','\bALTER\b','\bCREATE\b','\bRENAME\b','\bGRANT\b','\bREVOKE\b','\bCALL\b','\bDO\b','\bLOAD\b','\bINSTALL\b','\bUNINSTALL\b','\bSTART\s+TRANSACTION\b','\bCOMMIT\b','\bROLLBACK\b','SET\s+[^;]*FOREIGN_KEY_CHECKS')
    foreach ($pattern in $blocked) { if ($upper -match $pattern) { throw "Read-only guard rejected SQL containing a prohibited token: $pattern" } }
}

function Invoke-ReadOnlyQuery([string]$Name, [string]$Sql, [string]$Schema, [switch]$AllowFailure) {
    Write-Stage "START $Name"
    Assert-ReadOnlySql $Sql
    $file = Join-Path $runDir "$Name.tsv"
    $stderrFile = Join-Path $runDir "$Name.stderr.txt"
    $connectionArgs = @('--batch','--default-character-set=utf8mb4','--host',$hostName,'--port',$portText,'--user',$userName,'--database',$Schema,'--execute',$Sql)
    $directArgs = @('--no-defaults') + $connectionArgs
    $oldMysqlPassword = $env:MYSQL_PWD
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($approvedReadOnlyPassword)
    $optionFile = $null
    try {
        $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
        if ([string]::IsNullOrEmpty($plain)) { throw 'A nonempty approved MySQL password is required.' }
        # Probe inheritance without displaying output or using option files. The direct
        # authentication settings remain the known-good host/port/user arguments.
        $env:MYSQL_PWD = $plain
        if ($null -eq $script:UseMysqlPasswordEnvironment) {
            $probeArgs = @('--no-defaults','--batch','--skip-column-names','--host',$hostName,'--port',$portText,'--user',$userName,'--execute','SELECT 1')
            & $mysqlClient @probeArgs 2>&1 | Out-Null
            $script:UseMysqlPasswordEnvironment = ($LASTEXITCODE -eq 0)
        }
        if ($script:UseMysqlPasswordEnvironment) {
            $args = $directArgs
        } else {
            # MYSQL_PWD was not usable by mysql.exe. Use a password-only option file;
            # direct arguments still control the connection and option-file settings.
            $optionFile = Join-Path ([IO.Path]::GetTempPath()) ('hrms-mysql-' + [IO.Path]::GetRandomFileName() + '.cnf')
            New-Item -ItemType File -LiteralPath $optionFile -Force | Out-Null
            $acl = Get-Acl -LiteralPath $optionFile
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($accessRule in @($acl.Access)) { [void]$acl.RemoveAccessRule($accessRule) }
            $currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($currentUser, 'FullControl', 'Allow')))
            Set-Acl -LiteralPath $optionFile -AclObject $acl
            Set-Content -LiteralPath $optionFile -Value @('[client]', ('password=' + $plain)) -Encoding ASCII
            $args = @('--defaults-extra-file=' + $optionFile) + $connectionArgs
        }
        $result = (& $mysqlClient @args 2> $stderrFile | Out-String)
        $exitCode = $LASTEXITCODE
    } finally {
        if ($ptr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
        $plain = $null
        if ($optionFile -and (Test-Path -LiteralPath $optionFile)) { Remove-Item -LiteralPath $optionFile -Force -ErrorAction Stop }
        if ($null -eq $oldMysqlPassword) { Remove-Item Env:MYSQL_PWD -ErrorAction SilentlyContinue } else { $env:MYSQL_PWD = $oldMysqlPassword }
    }
    if (Test-Path -LiteralPath $stderrFile) {
        Set-Content -LiteralPath $stderrFile -Value (Sanitize (Get-Content -LiteralPath $stderrFile -Raw)) -Encoding UTF8
        $script:Files.Add($stderrFile)
    }
    if ($exitCode -ne 0) {
        $script:Failures.Add("$Name (mysql.exe exit $exitCode)")
        $script:StageStatus[$Name] = 'FAILED'
        Set-Content -LiteralPath $file -Value '' -Encoding UTF8
        $script:Files.Add($file)
        Write-Stage "FAIL $Name (mysql.exe exit $exitCode)"
        return ''
    }
    $safe = Sanitize $result
    Set-Content -LiteralPath $file -Value $safe -Encoding UTF8
    $script:Files.Add($file)
    $script:StageStatus[$Name] = 'COMPLETED'
    Write-Stage "DONE $Name"
    return $safe
}

function Convert-TsvRows([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return @() }
    try {
        $lines = $Text -split "`r?`n" | Where-Object { $_.Trim().Length -gt 0 }
        if ($lines.Count -lt 2) { return @() }
        $parsed = $lines | ConvertFrom-Csv -Delimiter "`t"
        if ($null -eq $parsed) { return @() }
        return @($parsed)
    } catch {
        throw "mysql.exe returned invalid batch output. Inspect the corresponding .tsv and .stderr.txt files in $runDir. $($_.Exception.Message)"
    }
}

try {
$server = Invoke-ReadOnlyQuery '01-server' "SELECT VERSION() AS mysql_version,CURRENT_USER() AS authenticated_user,@@hostname AS server_hostname,@@port AS server_port,DATABASE() AS connected_database" $Database
$tenantSql = "SELECT Id,TenantCode,Host,ShardKey,DatabaseProvider,Status FROM $catalogDatabase.Tenants WHERE Id='$TenantId' OR UPPER(TenantCode)='WEB1' ORDER BY TenantCode,Id"
$tenant = Invoke-ReadOnlyQuery '02-web1-tenant' $tenantSql $catalogDatabase
$tenantRows = Convert-TsvRows $tenant
if (@($tenantRows).Count -ne 1 -or $tenantRows[0].Id -ne $TenantId -or $tenantRows[0].TenantCode -ne 'WEB1') { $script:StageStatus['tenant-verification'] = 'FAILED'; throw 'Tenant verification did not return exactly the verified WEB1 tenant.' }

$columnsSql = "SELECT TABLE_NAME,COLUMN_NAME,ORDINAL_POSITION,IS_NULLABLE,DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME IN ('EmployeeImportOperations','EmployeeImportRows','Employees') ORDER BY TABLE_NAME,ORDINAL_POSITION"
$columnsText = Invoke-ReadOnlyQuery '03-schema-columns' $columnsSql $Database
$columns = Convert-TsvRows $columnsText
if (@($columns).Count -eq 0) { $script:StageStatus['schema-verification'] = 'FAILED'; throw 'Schema verification returned no employee/import table columns.' }
$operationColumns = @($columns | Where-Object { $_.TABLE_NAME -eq 'EmployeeImportOperations' } | ForEach-Object COLUMN_NAME)
$rowColumns = @($columns | Where-Object { $_.TABLE_NAME -eq 'EmployeeImportRows' } | ForEach-Object COLUMN_NAME)
$hasMode = $operationColumns -contains 'ImportMode'
$hasPreparedTarget = $rowColumns -contains 'PreparedTargetEmployeeId'

$historyText = Invoke-ReadOnlyQuery '04-employee-migration-history' "SELECT MigrationId FROM $Database.__EFMigrationsHistory WHERE MigrationId IN ('20261118120000_AddEmployeeImportMode','20261119120000_AddEmployeeImportPreparedTarget') ORDER BY MigrationId" $Database -AllowFailure
$operationSql = "SELECT Id,TenantId,ImportBatchId,State,TotalRows,SucceededRows,FailedRows,SkippedRows,PreparedAtUtc,StartedAtUtc,CompletedAtUtc FROM EmployeeImportOperations WHERE TenantId='$TenantId' AND Id='$OperationId'"
$operation = Invoke-ReadOnlyQuery '05-operation' $operationSql $Database
$status = Invoke-ReadOnlyQuery '06-row-status-counts' "SELECT Status,COUNT(*) AS row_count FROM EmployeeImportRows WHERE TenantId='$TenantId' AND OperationId='$OperationId' GROUP BY Status ORDER BY Status" $Database
$rows = Invoke-ReadOnlyQuery '07-import-rows' "SELECT ExcelRowNumber,Status,EmployeeId,EmployeeCode,ErrorCode,SanitizedErrorMessage FROM EmployeeImportRows WHERE TenantId='$TenantId' AND OperationId='$OperationId' ORDER BY ExcelRowNumber" $Database
$operationRows = Convert-TsvRows $operation
$statusRows = Convert-TsvRows $status
$rowRows = Convert-TsvRows $rows
if (@($operationRows).Count -ne 1 -or $operationRows[0].Id -ne $OperationId -or $operationRows[0].TenantId -ne $TenantId) { $script:StageStatus['operation-and-status'] = 'FAILED'; throw 'Operation verification did not return the selected operation for the verified tenant.' }
if (@($statusRows).Count -eq 0) { $script:StageStatus['operation-and-status'] = 'FAILED'; throw 'Import row-status verification returned no status counts.' }
if (@($rowRows).Count -eq 0) { $script:StageStatus['row-detail-report'] = 'FAILED'; throw 'Import row detail verification returned no rows.' }

if ($hasMode) {
    $modeSql = "SELECT Id,TenantId,ImportMode,TotalRows,SucceededRows,FailedRows,SkippedRows,PreparedAtUtc,StartedAtUtc,CompletedAtUtc FROM EmployeeImportOperations WHERE TenantId='$TenantId' AND Id='$OperationId'"
} else {
    $modeSql = "SELECT Id,TenantId,NULL AS ImportMode,'LEGACY_SCHEMA_NO_IMPORTMODE_COLUMN' AS ModeEvidence,TotalRows,SucceededRows,FailedRows,SkippedRows,PreparedAtUtc,StartedAtUtc,CompletedAtUtc FROM EmployeeImportOperations WHERE TenantId='$TenantId' AND Id='$OperationId'"
}
$mode = Invoke-ReadOnlyQuery '08-import-mode' $modeSql $Database

if ($hasMode -and $hasPreparedTarget) {
    $classification = "SELECT r.ExcelRowNumber,r.EmployeeId,e.EmployeeCode,e.CreatedDate,e.ModifiedDate,r.Status,o.ImportMode,r.PreparedTargetEmployeeId,CASE WHEN o.ImportMode=0 AND r.Status=2 THEN 'CreateOnlyCreated' WHEN o.ImportMode=2 AND r.Status=2 AND r.PreparedTargetEmployeeId IS NULL THEN 'UpsertCreated' WHEN o.ImportMode=2 AND r.Status=2 AND r.PreparedTargetEmployeeId IS NOT NULL THEN 'UpsertUpdated' ELSE 'NotEligibleOrUnresolved' END AS Provenance FROM EmployeeImportRows r JOIN EmployeeImportOperations o ON o.Id=r.OperationId AND o.TenantId=r.TenantId LEFT JOIN Employees e ON e.Id=r.EmployeeId AND e.TenantId=r.TenantId WHERE r.TenantId='$TenantId' AND r.OperationId='$OperationId' ORDER BY r.ExcelRowNumber"
} elseif ($hasMode) {
    $classification = "SELECT r.ExcelRowNumber,r.EmployeeId,e.EmployeeCode,e.CreatedDate,e.ModifiedDate,r.Status,o.ImportMode,'COLUMN_ABSENT' AS PreparedTargetEvidence,'UNRESOLVED_NO_PREPARED_TARGET_COLUMN' AS Provenance FROM EmployeeImportRows r JOIN EmployeeImportOperations o ON o.Id=r.OperationId AND o.TenantId=r.TenantId LEFT JOIN Employees e ON e.Id=r.EmployeeId AND e.TenantId=r.TenantId WHERE r.TenantId='$TenantId' AND r.OperationId='$OperationId' ORDER BY r.ExcelRowNumber"
} else {
    $classification = "SELECT r.ExcelRowNumber,r.EmployeeId,e.EmployeeCode,e.CreatedDate,e.ModifiedDate,r.Status,'COLUMN_ABSENT' AS ImportMode,'COLUMN_ABSENT' AS PreparedTargetEvidence,'UNRESOLVED_LEGACY_SCHEMA_PROVENANCE_REQUIRED' AS Provenance FROM EmployeeImportRows r LEFT JOIN Employees e ON e.Id=r.EmployeeId AND e.TenantId=r.TenantId WHERE r.TenantId='$TenantId' AND r.OperationId='$OperationId' ORDER BY r.ExcelRowNumber"
}
$classifiedText = Invoke-ReadOnlyQuery '09-employee-provenance' $classification $Database
$classified = Convert-TsvRows $classifiedText
if (@($classified).Count -eq 0) { $script:StageStatus['import-provenance'] = 'FAILED'; throw 'Import provenance verification returned no rows.' }

$dateSql = "SELECT o.Id,o.PreparedAtUtc,o.StartedAtUtc,o.CompletedAtUtc,COUNT(e.Id) AS matched_employee_count,MIN(e.CreatedDate) AS min_employee_created_date,MAX(e.CreatedDate) AS max_employee_created_date,SUM(CASE WHEN e.CreatedDate>=COALESCE(o.StartedAtUtc,o.PreparedAtUtc) AND e.CreatedDate<=COALESCE(o.CompletedAtUtc,o.StartedAtUtc,NOW()) THEN 1 ELSE 0 END) AS created_within_operation_window,SUM(CASE WHEN e.CreatedDate<COALESCE(o.StartedAtUtc,o.PreparedAtUtc) OR e.CreatedDate>COALESCE(o.CompletedAtUtc,o.StartedAtUtc,NOW()) THEN 1 ELSE 0 END) AS created_outside_operation_window FROM EmployeeImportOperations o LEFT JOIN EmployeeImportRows r ON r.TenantId=o.TenantId AND r.OperationId=o.Id AND r.Status=2 AND r.EmployeeId IS NOT NULL LEFT JOIN Employees e ON e.TenantId=r.TenantId AND e.Id=r.EmployeeId WHERE o.TenantId='$TenantId' AND o.Id='$OperationId' GROUP BY o.Id,o.PreparedAtUtc,o.StartedAtUtc,o.CompletedAtUtc"
$dateEvidence = Invoke-ReadOnlyQuery '10-created-date-window' $dateSql $Database
$dateRows = Convert-TsvRows $dateEvidence
if (@($dateRows).Count -eq 0) { $script:StageStatus['created-date-evidence'] = 'FAILED'; throw 'CreatedDate evidence returned no operation window row.' }

if ($hasMode -and $hasPreparedTarget) {
    $candidateSql = "SELECT r.ExcelRowNumber,r.EmployeeId,e.EmployeeCode,e.TenantId,e.CreatedDate,e.ModifiedDate,CASE WHEN o.ImportMode=0 THEN 'CreateOnlyCreated' ELSE 'UpsertCreated' END AS deletion_provenance FROM EmployeeImportRows r JOIN EmployeeImportOperations o ON o.TenantId=r.TenantId AND o.Id=r.OperationId JOIN Employees e ON e.TenantId=r.TenantId AND e.Id=r.EmployeeId WHERE r.TenantId='$TenantId' AND r.OperationId='$OperationId' AND r.Status=2 AND r.EmployeeId IS NOT NULL AND ((o.ImportMode=0) OR (o.ImportMode=2 AND r.PreparedTargetEmployeeId IS NULL)) ORDER BY r.ExcelRowNumber"
    $candidateText = Invoke-ReadOnlyQuery '11-eligible-candidates' $candidateSql $Database
} else {
    $candidateText = "employee_id`temployee_code`teligibility`n"
    Set-Content -LiteralPath (Join-Path $runDir '11-eligible-candidates.tsv') -Value $candidateText -Encoding UTF8
    $script:Files.Add((Join-Path $runDir '11-eligible-candidates.tsv'))
}
$candidateRows = Convert-TsvRows $candidateText

$fkSql = "SELECT kcu.CONSTRAINT_NAME,kcu.TABLE_NAME AS child_table,kcu.ORDINAL_POSITION,kcu.COLUMN_NAME AS child_column,kcu.REFERENCED_TABLE_NAME AS parent_table,kcu.REFERENCED_COLUMN_NAME AS parent_column,rc.DELETE_RULE,rc.UPDATE_RULE FROM information_schema.KEY_COLUMN_USAGE kcu JOIN information_schema.REFERENTIAL_CONSTRAINTS rc ON rc.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA AND rc.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME AND rc.TABLE_NAME=kcu.TABLE_NAME WHERE kcu.CONSTRAINT_SCHEMA=DATABASE() AND kcu.REFERENCED_TABLE_NAME='Employees' ORDER BY kcu.TABLE_NAME,kcu.CONSTRAINT_NAME,kcu.ORDINAL_POSITION"
$fkText = Invoke-ReadOnlyQuery '11-employee-fk-inventory' $fkSql $Database
$fkRows = Convert-TsvRows $fkText

if ($hasMode -and $hasPreparedTarget) {
    $targetSource = "(SELECT r.TenantId,r.EmployeeId AS Id FROM EmployeeImportRows r JOIN EmployeeImportOperations o ON o.TenantId=r.TenantId AND o.Id=r.OperationId WHERE r.TenantId='$TenantId' AND r.OperationId='$OperationId' AND r.Status=2 AND r.EmployeeId IS NOT NULL AND ((o.ImportMode=0) OR (o.ImportMode=2 AND r.PreparedTargetEmployeeId IS NULL)) GROUP BY r.TenantId,r.EmployeeId)"
} else {
    # No provenance-safe target set exists until both additive columns are verified.
    $targetSource = "(SELECT CAST(NULL AS CHAR(36)) AS TenantId,CAST(NULL AS CHAR(36)) AS Id WHERE 1=0)"
}
$groups = @($fkRows | Group-Object { "$($_.child_table)|$($_.CONSTRAINT_NAME)" })
$depResults = [System.Collections.Generic.List[object]]::new()
$protectedResults = [System.Collections.Generic.List[object]]::new()
$i = 0
foreach ($group in $groups) {
    $parts = @($group.Group | Sort-Object { [int]$_.ORDINAL_POSITION })
    $child = $parts[0].child_table
    $constraint = $parts[0].CONSTRAINT_NAME
    if ($child -notmatch '^[A-Za-z0-9_]+$' -or $constraint -notmatch '^[A-Za-z0-9_]+$') { continue }
    $join = [System.Collections.Generic.List[string]]::new()
    $unsupported = $false
    foreach ($part in $parts) {
        if ($part.child_column -notmatch '^[A-Za-z0-9_]+$' -or $part.parent_column -notmatch '^[A-Za-z0-9_]+$') { $unsupported = $true; break }
        if ($part.parent_column -eq 'Id') { $targetColumn = 'Id' } elseif ($part.parent_column -eq 'TenantId') { $targetColumn = 'TenantId' } else { $unsupported = $true; break }
        $join.Add("c.$($part.child_column)=t.$targetColumn")
    }
    $columnsLabel = (($parts | ForEach-Object { $_.child_column }) -join '+')
    $deleteRule = $parts[0].DELETE_RULE
    if ($unsupported) {
        $protectedResults.Add([pscustomobject]@{ child_table=$child; constraint_name=$constraint; child_columns=$columnsLabel; delete_rule=$deleteRule; status='UNSUPPORTED_PARENT_COLUMN_REVIEW_REQUIRED' })
        continue
    }
    $i++
    $q = "SELECT '$child' AS child_table,'$constraint' AS constraint_name,'$columnsLabel' AS child_columns,'$deleteRule' AS delete_rule,COUNT(*) AS dependent_row_count FROM $child c JOIN $targetSource t ON $($join -join ' AND ')"
    try {
        $out = Invoke-ReadOnlyQuery ("12-dependency-{0:D3}" -f $i) $q $Database -AllowFailure
        $parsed = Convert-TsvRows $out
        foreach ($row in $parsed) { $depResults.Add($row) }
    } catch { $protectedResults.Add([pscustomobject]@{ child_table=$child; constraint_name=$constraint; child_columns=$columnsLabel; delete_rule=$deleteRule; status='QUERY_FAILED_REVIEW_REQUIRED' }) }
}
$depResults | Export-Csv (Join-Path $runDir 'dependency-counts.csv') -NoTypeInformation -Encoding UTF8
$protectedResults | Export-Csv (Join-Path $runDir 'protected-or-unresolved-fks.csv') -NoTypeInformation -Encoding UTF8

$outside = [System.Collections.Generic.List[object]]::new()
$outsideIndex = 0
foreach ($group in $groups) {
    $parts = @($group.Group | Sort-Object { [int]$_.ORDINAL_POSITION })
    $child = $parts[0].child_table
    $constraint = $parts[0].CONSTRAINT_NAME
    $employeeColumn = @($parts | Where-Object { $_.child_column -eq 'EmployeeId' })
    if ($employeeColumn.Count -eq 0) { continue }
    $managerParts = @($parts | Where-Object { $_.child_column -ne 'EmployeeId' })
    if ($managerParts.Count -eq 0) { continue }
    $join = @()
    foreach ($part in $parts) {
        if ($part.parent_column -eq 'Id') { $targetColumn='Id' } elseif ($part.parent_column -eq 'TenantId') { $targetColumn='TenantId' } else { $join=@(); break }
        $join += "c.$($part.child_column)=t.$targetColumn"
    }
    if ($join.Count -eq 0) { continue }
    $outsideIndex++
    $q = "SELECT '$child' AS child_table,'$constraint' AS constraint_name,COUNT(*) AS references_to_selected_employees,SUM(CASE WHEN NOT EXISTS (SELECT 1 FROM $targetSource t2 WHERE t2.TenantId=c.TenantId AND t2.Id=c.EmployeeId) THEN 1 ELSE 0 END) AS rows_owned_by_outside_employee FROM $child c JOIN $targetSource t ON $($join -join ' AND ')"
    $out = Invoke-ReadOnlyQuery ("13-cross-employee-{0:D3}" -f $outsideIndex) $q $Database -AllowFailure
    foreach ($row in (Convert-TsvRows $out)) { $outside.Add($row) }
}
$outside | Export-Csv (Join-Path $runDir 'cross-employee-protected-references.csv') -NoTypeInformation -Encoding UTF8

$candidateCounts = $classified | Group-Object Provenance | Select-Object Name,Count
$candidateCounts | Export-Csv (Join-Path $runDir 'provenance-counts.csv') -NoTypeInformation -Encoding UTF8
$script:StageStatus['report-files'] = 'COMPLETED'
Write-Stage 'DONE report generation'
} catch {
    $script:Failures.Add("workflow ($($_.Exception.Message))")
    $script:WorkflowError = $_.Exception.Message
    Write-Stage "FAIL workflow: $($_.Exception.Message)"
} finally {
$requiredStages = [ordered]@{
    'server-authentication' = @('01-server.tsv')
    'tenant-verification' = @('02-web1-tenant.tsv')
    'schema-verification' = @('03-schema-columns.tsv')
    'operation-and-status' = @('05-operation.tsv','06-row-status-counts.tsv')
    'row-detail-report' = @('07-import-rows.tsv')
    'import-provenance' = @('08-import-mode.tsv','09-employee-provenance.tsv')
    'created-date-evidence' = @('10-created-date-window.tsv')
    'candidate-employee-report' = @('11-eligible-candidates.tsv')
    'foreign-key-inventory' = @('11-employee-fk-inventory.tsv')
    'dependent-record-counts' = @('dependency-counts.csv')
    'protected-cross-employee-references' = @('cross-employee-protected-references.csv')
}
$stageResults = @()
$requiredFailure = $false
foreach ($stage in $requiredStages.Keys) {
    $missing = @($requiredStages[$stage] | Where-Object { -not (Test-Path -LiteralPath (Join-Path $runDir $_)) })
    $queryFailure = $false
    switch ($stage) {
        'server-authentication' { $queryFailure = @($script:Failures | Where-Object { $_ -like '01-server*' }).Count -gt 0 }
        'tenant-verification' { $queryFailure = @($script:Failures | Where-Object { $_ -like '02-web1-tenant*' }).Count -gt 0 }
        'schema-verification' { $queryFailure = @($script:Failures | Where-Object { $_ -like '03-schema-columns*' }).Count -gt 0 }
        'operation-and-status' { $queryFailure = @($script:Failures | Where-Object { $_ -like '05-operation*' -or $_ -like '06-row-status-counts*' }).Count -gt 0 }
        'row-detail-report' { $queryFailure = @($script:Failures | Where-Object { $_ -like '07-import-rows*' }).Count -gt 0 }
        'import-provenance' { $queryFailure = @($script:Failures | Where-Object { $_ -like '08-import-mode*' -or $_ -like '09-employee-provenance*' }).Count -gt 0 }
        'created-date-evidence' { $queryFailure = @($script:Failures | Where-Object { $_ -like '10-created-date-window*' }).Count -gt 0 }
        'candidate-employee-report' { $queryFailure = @($script:Failures | Where-Object { $_ -like '11-eligible-candidates*' }).Count -gt 0 }
        'foreign-key-inventory' { $queryFailure = @($script:Failures | Where-Object { $_ -like '11-employee-fk-inventory*' }).Count -gt 0 }
        'dependent-record-counts' { $queryFailure = @($script:Failures | Where-Object { $_ -like '12-dependency-*' }).Count -gt 0 }
        'protected-cross-employee-references' { $queryFailure = @($script:Failures | Where-Object { $_ -like '13-cross-employee-*' }).Count -gt 0 }
    }
    $status = if ($missing.Count -gt 0 -or $queryFailure) { $requiredFailure = $true; 'FAILED' } elseif ($stage -eq 'import-provenance' -and (-not $hasMode -or -not $hasPreparedTarget)) { 'COMPLETED_UNRESOLVED' } else { 'COMPLETED' }
    $stageResults += [pscustomobject]@{ stage=$stage; status=$status; missing_files=($missing -join ','); query_failure=$queryFailure }
}
$provenanceUnresolved = (-not $hasMode -or -not $hasPreparedTarget)
$blockingFailures = @($script:Failures | Where-Object { $_ -notlike '04-employee-migration-history*' })
$optionalFailures = @($script:Failures | Where-Object { $_ -like '04-employee-migration-history*' })
$finalStatus = if ($requiredFailure -or $blockingFailures.Count -gt 0) { 'FAILED' } elseif ($provenanceUnresolved) { 'COMPLETED_UNRESOLVED_PROVENANCE' } else { 'COMPLETED' }
$manifest = [ordered]@{
    generated_utc = [DateTime]::UtcNow.ToString('o')
    status = $finalStatus
    database = $Database
    tenant_id = $TenantId
    operation_id = $OperationId
    server = $hostName
    port = [int]$portText
    authenticated_user = $userName
    optional_import_mode_column_present = $hasMode
    optional_prepared_target_column_present = $hasPreparedTarget
    provenance = if ($provenanceUnresolved) { 'UNRESOLVED' } else { 'SCHEMA_SUPPORTED' }
    deletion_eligibility = if ($provenanceUnresolved) { 'UNVERIFIED' } else { 'REVIEW_REQUIRED' }
    read_only_guard = $true
    approved = 0
    deletion_executed = $false
    candidate_count = @($candidateRows).Count
    failed_query_names = @($script:Failures)
    optional_query_failures = $optionalFailures
    workflow_error = $script:WorkflowError
    query_stage_status = $script:StageStatus
    required_stage_results = $stageResults
}
$manifest | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $runDir 'manifest.json') -Encoding UTF8
@("Read-only employee import verification status: $finalStatus","Output directory: $runDir","Database: $Database","TenantId: $TenantId","OperationId: $OperationId","Client: mysql.exe batch mode; no MySQL Shell JSON parsing is used.","ImportMode column present: $hasMode","PreparedTargetEmployeeId column present: $hasPreparedTarget","Provenance: $($manifest.provenance)","Deletion eligibility: $($manifest.deletion_eligibility)","@approved=0; no write-capable SQL was executed.","Review manifest.json before using any other report.") | Set-Content (Join-Path $runDir 'README.txt') -Encoding UTF8
$approvedReadOnlyPassword.Dispose()
Write-Stage "FINAL $finalStatus; results: $runDir"
if ($finalStatus -eq 'FAILED') { exit 1 }
}
