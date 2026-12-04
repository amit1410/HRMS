-- Review-only MySQL 8 DDL corresponding to the additive EF migrations:
--   20261118120000_AddEmployeeImportMode
--   20261119120000_AddEmployeeImportPreparedTarget
--
-- Preferred application path: HRMS.MigrationHost with the exact approved
-- migration IDs. Do not run this file as a substitute for EF migration
-- history management; it intentionally does not write __EFMigrationsHistory.
-- It contains no employee-data changes, deletes, updates, or schema drops.

SELECT DATABASE() AS database_name,
       TABLE_NAME,
       COLUMN_NAME,
       COLUMN_TYPE,
       IS_NULLABLE,
       COLUMN_DEFAULT
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND ((TABLE_NAME = 'EmployeeImportOperations' AND COLUMN_NAME = 'ImportMode')
    OR (TABLE_NAME = 'EmployeeImportRows' AND COLUMN_NAME = 'PreparedTargetEmployeeId'))
ORDER BY TABLE_NAME, ORDINAL_POSITION;

-- Equivalent provider DDL for operator review only:
ALTER TABLE `EmployeeImportOperations`
    ADD COLUMN `ImportMode` int NOT NULL DEFAULT 0;

ALTER TABLE `EmployeeImportRows`
    ADD COLUMN `PreparedTargetEmployeeId` char(36) NULL;

-- Post-apply verification (run only after the approved EF migration reports success).
SELECT TABLE_NAME,
       COLUMN_NAME,
       COLUMN_TYPE,
       IS_NULLABLE,
       COLUMN_DEFAULT
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = DATABASE()
  AND ((TABLE_NAME = 'EmployeeImportOperations' AND COLUMN_NAME = 'ImportMode')
    OR (TABLE_NAME = 'EmployeeImportRows' AND COLUMN_NAME = 'PreparedTargetEmployeeId'))
ORDER BY TABLE_NAME, ORDINAL_POSITION;

SELECT MigrationId, ProductVersion
FROM `__EFMigrationsHistory`
WHERE MigrationId IN (
    '20261118120000_AddEmployeeImportMode',
    '20261119120000_AddEmployeeImportPreparedTarget')
ORDER BY MigrationId;
