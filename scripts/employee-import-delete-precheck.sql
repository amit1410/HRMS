-- READ-ONLY PRECHECK ONLY. No DML is present in this file.
-- Run on the tenant shard, not the catalog. Replace the NULL variables only after
-- verifying them from the live catalog/shard connection and import history.
SET @tenant_id = '16313e68-2e72-4a6a-b689-79b271cec295';
SET @operation_id = '4872bc21-fdb4-483a-9db0-9f08151453da';

SELECT 'STOP: tenant and operation must be supplied' AS status
WHERE @tenant_id IS NULL OR @operation_id IS NULL;

SELECT DATABASE() AS target_database, @tenant_id AS tenant_id, @operation_id AS operation_id;

-- Physical-schema gate. Historical WEB1 logs show the deployed schema had no
-- ImportMode or PreparedTargetEmployeeId columns, which caused the prior
-- Unknown column 'e.ImportMode' failure. Do not select either column directly
-- until this result proves it exists.
SELECT TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION, IS_NULLABLE, DATA_TYPE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('EmployeeImportOperations','EmployeeImportRows')
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SET @has_import_mode = (
    SELECT COUNT(*) FROM information_schema.COLUMNS
    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='EmployeeImportOperations'
      AND COLUMN_NAME='ImportMode');
SET @has_prepared_target = (
    SELECT COUNT(*) FROM information_schema.COLUMNS
    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='EmployeeImportRows'
      AND COLUMN_NAME='PreparedTargetEmployeeId');

SELECT @has_import_mode AS has_import_mode_column,
       @has_prepared_target AS has_prepared_target_column,
       CASE WHEN @has_import_mode=1 AND @has_prepared_target=1
            THEN 'Upsert-capable schema'
            ELSE 'Legacy/CreateOnly schema: Upsert distinction is unavailable; stop'
       END AS schema_gate;

SELECT 'VERIFIED_INPUT' AS evidence, DATABASE() AS target_database,
       @tenant_id AS tenant_id, @operation_id AS operation_id,
       10000 AS supplied_import_rows, 10000 AS supplied_succeeded_rows,
       0 AS supplied_failed_rows, 0 AS supplied_skipped_rows,
       10000 AS supplied_distinct_matching_employee_ids,
       152 AS supplied_fk_column_entries;

SELECT o.Id AS operation_id, o.TenantId AS tenant_id, o.ImportBatchId,
       o.State, o.TotalRows, o.SucceededRows, o.FailedRows, o.SkippedRows,
       o.PreparedAtUtc, o.StartedAtUtc, o.CompletedAtUtc
FROM EmployeeImportOperations o
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND o.TenantId = @tenant_id AND o.Id = @operation_id;

SET @mode_sql = IF(@has_import_mode=1,
  'SELECT Id AS operation_id, ImportMode FROM EmployeeImportOperations WHERE TenantId = @tenant_id AND Id = @operation_id',
  'SELECT CAST(NULL AS CHAR(36)) AS operation_id, NULL AS ImportMode');
PREPARE mode_stmt FROM @mode_sql; EXECUTE mode_stmt; DEALLOCATE PREPARE mode_stmt;

SELECT t.Id AS tenant_id, t.TenantCode, t.Name, t.ShardKey
FROM Tenants t
WHERE @tenant_id IS NOT NULL AND t.Id = @tenant_id;

SELECT r.Status, COUNT(*) AS row_count
FROM EmployeeImportRows r
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND r.TenantId = @tenant_id AND r.OperationId = @operation_id
GROUP BY r.Status ORDER BY r.Status;

SELECT r.ExcelRowNumber, r.Status, r.EmployeeId, r.EmployeeCode,
       r.ErrorCode, r.SanitizedErrorMessage
FROM EmployeeImportRows r
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND r.TenantId = @tenant_id AND r.OperationId = @operation_id
ORDER BY r.ExcelRowNumber;

-- Candidate and existing-target queries are emitted only when the physical
-- prepared-target column exists. Legacy WEB1 rows are not eligible for deletion
-- because CreateOnly/Upsert cannot be distinguished from this schema.
SET @candidate_sql = IF(@has_prepared_target=1,
  'SELECT e.Id AS employee_id, e.EmployeeCode, e.TenantId, r.ExcelRowNumber, r.Status, r.PreparedTargetEmployeeId, e.CreatedDate, e.ModifiedDate FROM EmployeeImportRows r JOIN Employees e ON e.TenantId=r.TenantId AND e.Id=r.EmployeeId WHERE r.TenantId=@tenant_id AND r.OperationId=@operation_id AND r.Status=2 AND r.EmployeeId IS NOT NULL AND r.PreparedTargetEmployeeId IS NULL ORDER BY r.ExcelRowNumber',
  'SELECT CAST(NULL AS CHAR(36)) AS employee_id, NULL AS EmployeeCode, @tenant_id AS TenantId, NULL AS ExcelRowNumber, NULL AS Status, NULL AS PreparedTargetEmployeeId, NULL AS CreatedDate, NULL AS ModifiedDate WHERE 1=0');
PREPARE candidate_stmt FROM @candidate_sql; EXECUTE candidate_stmt; DEALLOCATE PREPARE candidate_stmt;

SET @candidate_count_sql = IF(@has_prepared_target=1,
  'SELECT COUNT(*) AS eligible_created_employee_count FROM EmployeeImportRows r WHERE r.TenantId=@tenant_id AND r.OperationId=@operation_id AND r.Status=2 AND r.EmployeeId IS NOT NULL AND r.PreparedTargetEmployeeId IS NULL',
  'SELECT NULL AS eligible_created_employee_count, ''BLOCKED: prepared target column absent'' AS reason');
PREPARE candidate_count_stmt FROM @candidate_count_sql; EXECUTE candidate_count_stmt; DEALLOCATE PREPARE candidate_count_stmt;

SET @updated_count_sql = IF(@has_prepared_target=1,
  'SELECT COUNT(*) AS updated_existing_row_count, COUNT(DISTINCT r.PreparedTargetEmployeeId) AS distinct_existing_employee_count, SUM(CASE WHEN EXISTS (SELECT 1 FROM EmployeeAuditLogs a WHERE a.TenantId=r.TenantId AND a.ImportBatchId=r.OperationId AND a.EmployeeId=r.PreparedTargetEmployeeId) THEN 1 ELSE 0 END) AS updated_existing_changed_row_count FROM EmployeeImportRows r WHERE r.TenantId=@tenant_id AND r.OperationId=@operation_id AND r.Status=2 AND r.PreparedTargetEmployeeId IS NOT NULL',
  'SELECT NULL AS updated_existing_row_count, NULL AS distinct_existing_employee_count, NULL AS updated_existing_changed_row_count, ''BLOCKED: prepared target column absent'' AS reason');
PREPARE updated_count_stmt FROM @updated_count_sql; EXECUTE updated_count_stmt; DEALLOCATE PREPARE updated_count_stmt;

-- Complete physical FK inventory touching Employees. This is the authoritative
-- dependency list for the installed schema; it intentionally does not assume the
-- model snapshot is identical to the live database.
SELECT kcu.CONSTRAINT_NAME, kcu.TABLE_NAME AS child_table,
       GROUP_CONCAT(kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS child_columns,
       GROUP_CONCAT(kcu.REFERENCED_COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS parent_columns,
       rc.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME = kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA = DATABASE()
  AND kcu.REFERENCED_TABLE_NAME = 'Employees'
GROUP BY kcu.CONSTRAINT_NAME, kcu.TABLE_NAME, rc.DELETE_RULE
ORDER BY kcu.TABLE_NAME, kcu.CONSTRAINT_NAME;

-- Protected references: anything other than the direct TenantId/EmployeeId
-- relationship must be reviewed manually (for example supervisor, actor,
-- reviewer, recipient, payroll snapshot, or self-reference links).
SELECT kcu.CONSTRAINT_NAME, kcu.TABLE_NAME AS child_table,
       GROUP_CONCAT(kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS child_columns,
       rc.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME = kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA = DATABASE()
  AND kcu.REFERENCED_TABLE_NAME = 'Employees'
GROUP BY kcu.CONSTRAINT_NAME, kcu.TABLE_NAME, rc.DELETE_RULE
HAVING SUM(kcu.COLUMN_NAME NOT IN ('TenantId','EmployeeId')) > 0
    OR rc.DELETE_RULE NOT IN ('CASCADE','SET NULL');

-- Operation-scoped staging/history counts. These are not employee deletion
-- targets and should be cleaned only in a separately approved retention step.
SELECT 'EmployeeImportOperations' AS table_name, COUNT(*) AS row_count
FROM EmployeeImportOperations
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND TenantId=@tenant_id AND Id=@operation_id
UNION ALL
SELECT 'EmployeeImportRows', COUNT(*) FROM EmployeeImportRows
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND TenantId=@tenant_id AND OperationId=@operation_id
UNION ALL
SELECT 'EmployeeImportRecoveryAudits', COUNT(*) FROM EmployeeImportRecoveryAudits
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND TenantId=@tenant_id AND OperationId=@operation_id;

-- Generate read-only count statements for every physical FK constraint that
-- references Employees. The generated predicates preserve composite keys and
-- count each FK separately, including self-references and tables with multiple
-- employee FKs. The target expression is provisional until ImportMode and
-- PreparedTargetEmployeeId evidence proves the rows are creates.
SET SESSION group_concat_max_len = 1048576;
SET @target_source = CONCAT(
  '(SELECT r.TenantId, r.EmployeeId AS Id FROM EmployeeImportRows r WHERE r.TenantId=''',
  @tenant_id, ''' AND r.OperationId=''', @operation_id,
  ''' AND r.Status=2 AND r.EmployeeId IS NOT NULL',
  IF(@has_prepared_target=1, ' AND r.PreparedTargetEmployeeId IS NULL', ''),
  ' GROUP BY r.TenantId, r.EmployeeId)');

SELECT IFNULL(GROUP_CONCAT(
  CONCAT(
    'SELECT ''', kcu.TABLE_NAME, ''' AS child_table, ''', kcu.CONSTRAINT_NAME,
    ''' AS constraint_name, ''', rc.DELETE_RULE,
    ''' AS delete_rule, COUNT(*) AS dependent_row_count FROM `',
    kcu.TABLE_NAME, '` c JOIN ', @target_source, ' t ON ',
    (SELECT GROUP_CONCAT(CONCAT('c.`', k2.COLUMN_NAME, '` = t.`',
      CASE WHEN k2.REFERENCED_COLUMN_NAME='Id' THEN 'Id' ELSE 'TenantId' END, '`')
      ORDER BY k2.ORDINAL_POSITION SEPARATOR ' AND ')
     FROM information_schema.KEY_COLUMN_USAGE k2
     WHERE k2.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
       AND k2.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
       AND k2.TABLE_NAME=kcu.TABLE_NAME
       AND k2.REFERENCED_TABLE_NAME='Employees'),
    ''
  ) SEPARATOR ' UNION ALL '),
  'SELECT ''NO_EMPLOYEE_FKS'' AS child_table, NULL AS constraint_name, NULL AS delete_rule, 0 AS dependent_row_count'
) AS generated_dependency_count_sql
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME=kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA=DATABASE()
  AND kcu.REFERENCED_TABLE_NAME='Employees';

-- Protected cross-employee references: this generated read-only SQL identifies
-- rows where any employee FK points to a selected employee through a non-primary
-- employee role (manager, actor, reviewer, approver, recipient, referral, etc.).
SELECT IFNULL(GROUP_CONCAT(
  CONCAT(
    'SELECT ''', kcu.TABLE_NAME, ''' AS child_table, ''', kcu.CONSTRAINT_NAME,
    ''' AS constraint_name, COUNT(*) AS protected_reference_count FROM `',
    kcu.TABLE_NAME, '` c JOIN ', @target_source, ' t ON ',
    (SELECT GROUP_CONCAT(CONCAT('c.`', k2.COLUMN_NAME, '` = t.`',
      CASE WHEN k2.REFERENCED_COLUMN_NAME='Id' THEN 'Id' ELSE 'TenantId' END, '`')
      ORDER BY k2.ORDINAL_POSITION SEPARATOR ' AND ')
     FROM information_schema.KEY_COLUMN_USAGE k2
     WHERE k2.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
       AND k2.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
       AND k2.TABLE_NAME=kcu.TABLE_NAME
       AND k2.REFERENCED_TABLE_NAME='Employees'),
    ' WHERE 1=1'
  ) SEPARATOR ' UNION ALL '),
  'SELECT ''NO_PROTECTED_REFS'' AS child_table, NULL AS constraint_name, 0 AS protected_reference_count'
) AS generated_protected_reference_sql
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME=kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA=DATABASE()
  AND kcu.REFERENCED_TABLE_NAME='Employees'
  AND kcu.COLUMN_NAME NOT IN ('TenantId','EmployeeId');

-- Supplied live aggregates are recorded above; this file still requires the
-- generated statements and employee-ID output to be executed/reviewed on WEB1.
