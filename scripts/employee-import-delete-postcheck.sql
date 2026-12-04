-- READ-ONLY POSTCHECK. Run after an approved deletion and committed transaction.
SET @tenant_id = '16313e68-2e72-4a6a-b689-79b271cec295';
SET @operation_id = '4872bc21-fdb4-483a-9db0-9f08151453da';

SELECT DATABASE() AS target_database, @tenant_id AS tenant_id, @operation_id AS operation_id;

SELECT TABLE_NAME, COLUMN_NAME, ORDINAL_POSITION, IS_NULLABLE, DATA_TYPE
FROM information_schema.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND TABLE_NAME IN ('EmployeeImportOperations','EmployeeImportRows')
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SELECT 'Postcheck candidate count requires a live verified PreparedTargetEmployeeId column' AS status;

SELECT r.ExcelRowNumber, r.EmployeeId, r.EmployeeCode, r.Status
FROM EmployeeImportRows r
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND r.TenantId=@tenant_id AND r.OperationId=@operation_id
ORDER BY r.ExcelRowNumber;

SELECT COUNT(*) AS remaining_employee_import_rows_for_operation
FROM EmployeeImportRows
WHERE @tenant_id IS NOT NULL AND @operation_id IS NOT NULL
  AND TenantId=@tenant_id AND OperationId=@operation_id;

-- Confirming surviving Upsert targets requires the physical
-- PreparedTargetEmployeeId column. If absent, the legacy operation must be
-- treated as CreateOnly or stopped; it cannot be inferred from employee codes.
SELECT 'Upsert target survival check blocked when PreparedTargetEmployeeId is absent' AS status;

-- Re-run the live FK inventory and verify zero references for the approved target
-- IDs. Protected references must be checked from the pre-deletion evidence set.
SELECT kcu.CONSTRAINT_NAME, kcu.TABLE_NAME AS child_table,
       GROUP_CONCAT(kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION) AS child_columns,
       rc.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA=kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME=kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME=kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA=DATABASE()
  AND kcu.REFERENCED_TABLE_NAME='Employees'
GROUP BY kcu.CONSTRAINT_NAME,kcu.TABLE_NAME,rc.DELETE_RULE
ORDER BY kcu.TABLE_NAME,kcu.CONSTRAINT_NAME;

-- Optional EmployeeImportOperations/Rows/RecoveryAudits cleanup is not part of
-- employee deletion and requires a separate retention decision.
