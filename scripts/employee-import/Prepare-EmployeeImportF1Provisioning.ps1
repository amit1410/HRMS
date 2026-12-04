[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9-]{12,41}$')] [string] $RunId,
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9_]{1,64}$')] [string] $CatalogDatabase,
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9_]{1,64}$')] [string] $TenantDatabase,
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9_]{1,64}$')] [string] $MigrationDownDatabase,
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9_]{1,32}$')] [string] $ApplicationUser,
    [Parameter(Mandatory)] [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })] [string] $StorageRoot,
    [Parameter(Mandatory)] [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })] [string] $OutputDirectory
)

# Operator-reviewed procedure only. This file intentionally does not invoke mysql, docker,
# dotnet ef, application workers, or cleanup. Review the generated plan and execute each step
# through the approved change process with secrets supplied out-of-band.
$protected = @('hrms_web1', 'hrms_catalog', 'mysql', 'information_schema', 'performance_schema', 'sys')
$databases = @($CatalogDatabase, $TenantDatabase, $MigrationDownDatabase)
$uniqueDatabaseCount = @($databases | Sort-Object -Unique).Count
if ($databases.Count -ne 3 -or $uniqueDatabaseCount -ne 3) {
    throw 'The three disposable database names must be unique.'
}
if ($databases | Where-Object {
        $protected -contains $_ -or
        $_ -match '(?i)(^|_)hrms_(web1|catalog)($|_)' -or
        $_ -match '(?i)(^|_)web1($|_)'
    }) {
    throw 'Protected or ambiguous HRMS database names are not permitted.'
}
$runDatabasePrefix = "hrms_ei1_$($RunId.Replace('-', '_'))_"
if (@($databases | Where-Object { $_ -notmatch "^$runDatabasePrefix" }).Count -ne 0) {
    throw 'Each database must use the exact run-scoped hrms_ei1_<run>_ prefix.'
}

$planPath = Join-Path (Resolve-Path -LiteralPath $OutputDirectory) "employee-import-f1-$RunId-provisioning-review.txt"
$verificationPath = Join-Path (Resolve-Path -LiteralPath $OutputDirectory) "employee-import-f1-$RunId-verification-review.txt"
$storagePath = Join-Path (Resolve-Path -LiteralPath $OutputDirectory) "employee-import-f1-$RunId-storage.example.json"
$sql = @"
-- REVIEW ONLY. Do not execute automatically.
-- Run once with an explicitly approved local DBA/provisioning identity (for example
-- root@localhost), after confirming the three names are externally provisioned,
-- exist, and are empty. This plan does not create databases or grant the runner
-- account any global privilege.
CREATE USER 'f1_admin'@'127.0.0.1' IDENTIFIED BY '<SUPPLY-OUT-OF-BAND-READ-ONLY-PROBE-PASSWORD>';
-- The three databases are provisioned externally and adopted by the harness.
CREATE USER '$ApplicationUser'@'127.0.0.1' IDENTIFIED BY '<SUPPLY-OUT-OF-BAND-TEST-ONLY-PASSWORD>';
GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, CREATE ROUTINE, ALTER ROUTINE, EXECUTE, TRIGGER ON ``$($CatalogDatabase)``.* TO '$ApplicationUser'@'127.0.0.1';
GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, CREATE ROUTINE, ALTER ROUTINE, EXECUTE, TRIGGER ON ``$($TenantDatabase)``.* TO '$ApplicationUser'@'127.0.0.1';
GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, CREATE ROUTINE, ALTER ROUTINE, EXECUTE, TRIGGER ON ``$($MigrationDownDatabase)``.* TO '$ApplicationUser'@'127.0.0.1';
FLUSH PRIVILEGES;
-- The acceptance runner must use DatabaseMode=AdoptExistingEmpty after this step.
-- Do not grant the application account global privileges, FILE, SUPER, CREATE USER,
-- GRANT OPTION, or access to hrms_web1, hrms_catalog, or retained QA databases.
"@
$sql | Set-Content -LiteralPath $planPath -Encoding UTF8

$verification = @"
-- REVIEW ONLY: read-only verification commands. Do not modify these statements.
SELECT @@hostname, @@port, VERSION(), CURRENT_USER();
SELECT User, Host FROM mysql.user WHERE (User = 'f1_admin' AND Host IN ('127.0.0.1', 'localhost')) OR (User = '$ApplicationUser' AND Host = '127.0.0.1');
SHOW GRANTS FOR 'f1_admin'@'127.0.0.1';
SHOW GRANTS FOR '$ApplicationUser'@'127.0.0.1';
SELECT User, Host, Select_priv, Insert_priv, Update_priv, Delete_priv, Create_priv, Alter_priv, Drop_priv, Index_priv, Grant_priv, Create_user_priv, File_priv, Super_priv
FROM mysql.user WHERE User IN ('f1_admin', '$ApplicationUser');
SELECT User, Host, Db, Select_priv, Insert_priv, Update_priv, Delete_priv, Create_priv, Alter_priv, Drop_priv, Index_priv, References_priv, Create_routine_priv, Alter_routine_priv, Execute_priv, Trigger_priv, Grant_priv
FROM mysql.db WHERE User = '$ApplicationUser' ORDER BY Db;
SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME IN ('$CatalogDatabase', '$TenantDatabase', '$MigrationDownDatabase', 'hrms_web1', 'hrms_catalog') ORDER BY SCHEMA_NAME;
SELECT TABLE_SCHEMA, COUNT(*) AS TableCount FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA IN ('$CatalogDatabase', '$TenantDatabase', '$MigrationDownDatabase') GROUP BY TABLE_SCHEMA ORDER BY TABLE_SCHEMA;
-- Expected before acceptance: exactly the three run-scoped names, each with TableCount = 0;
-- f1_admin has no database grants and only connects for the identity probe;
-- hrms_f1_app has exactly three mysql.db rows, with no global or GRANT OPTION privileges;
-- hrms_web1 and hrms_catalog are not touched by this plan.
"@
$verification | Set-Content -LiteralPath $verificationPath -Encoding UTF8

@"
{
  "EmployeeImportStorage": {
    "Provider": "FileSystem",
    "RootPath": "$($StorageRoot.Replace('\', '\\'))",
    "Encryption": {
      "ActiveKeyId": "f1-$RunId-v1",
      "Keys": {
        "f1-$RunId-v1": "<SUPPLY-32-BYTE-BASE64-TEST-KEY-OUT-OF-BAND>",
        "f1-$RunId-v2": "<SUPPLY-32-BYTE-BASE64-TEST-KEY-OUT-OF-BAND>"
      }
    }
  }
}
"@ | Set-Content -LiteralPath $storagePath -Encoding UTF8

Write-Output "Prepared review artifacts: $planPath, $verificationPath and $storagePath"
Write-Output 'Before operator execution: verify loopback endpoint, exact database absence, protected storage ACLs, non-root account, and test-only keys.'
