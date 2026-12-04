-- Anevra HRMS WEB1 employee-import deletion script.
-- FINAL TARGET: operation 4872bc21-fdb4-483a-9db0-9f08151453da
-- DATABASE: hrms_web1
-- TENANT: 16313e68-2e72-4a6a-b689-79b271cec295
-- VERIFIED ID ARTIFACT:
-- D:\HRMS\artifacts\employee-deletion-precheck\20261121-175801\07-import-rows.tsv
-- ARTIFACT SHA-256:
-- 7279BE8FAED6B39239576C5A9FAD6A724D9F83E53C5801B41425A6665D4CCB5B
-- Verify that hash outside MySQL before execution.
-- This script does not execute deletion while @approved remains 0.
-- Run through mysql without --force. The installed client has no
-- --abort-source-on-error option; validation failures set pass flags to zero,
-- keep @safe_to_delete at zero, and produce FAIL_OR_INCOMPLETE output.

SET @tenant_id = '16313e68-2e72-4a6a-b689-79b271cec295';
SET @operation_id = '4872bc21-fdb4-483a-9db0-9f08151453da';
SET @approved = 0;
SET @protected_reviewed = 0;
SET @target_validation_pass = 0;
SET @membership_validation_pass = 0;
SET @missing_employee_validation_pass = 0;
SET @protected_validation_pass = 0;
SET @direct_count_pass = 0;
SET @validation_complete = 0;

-- Validation uses bounded session waits only. These settings do not change
-- server configuration; a timeout must abort the client, not be retried.
SET SESSION lock_wait_timeout = 5;
SET SESSION innodb_lock_wait_timeout = 5;

DROP TEMPORARY TABLE IF EXISTS hrms_delete_targets;
DROP TEMPORARY TABLE IF EXISTS hrms_delete_target_lookup;
DROP TEMPORARY TABLE IF EXISTS hrms_dependency_counts;
DROP TEMPORARY TABLE IF EXISTS hrms_protected_references;
CREATE TEMPORARY TABLE hrms_delete_targets
(
    EmployeeId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY (EmployeeId)
) ENGINE = InnoDB;

-- LOAD DATA LOCAL INFILE is intentionally not used. The authorized PowerShell
-- helper verifies the TSV hash and writes exact INSERT statements to this path.
-- The MySQL client SOURCE command reads that generated file locally; the server
-- does not read the TSV and local_infile remains disabled.
SOURCE D:/HRMS/artifacts/employee-deletion-precheck/20261121-175801/07-target-inserts.sql;

-- MySQL cannot reopen the same temporary table twice in one statement. Keep a
-- second read-only lookup copy for cross-reference predicates that also join
-- hrms_delete_targets.
DROP TEMPORARY TABLE IF EXISTS hrms_delete_target_lookup;
CREATE TEMPORARY TABLE hrms_delete_target_lookup
(
    EmployeeId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY (EmployeeId)
) ENGINE = InnoDB;
INSERT INTO hrms_delete_target_lookup (EmployeeId)
SELECT EmployeeId FROM hrms_delete_targets;

-- Target-load mismatch is reported as FAIL and keeps every destructive gate at
-- zero. The client must be run without --force and its exit code must be zero.
SET @target_validation_failed = (
    SELECT CASE WHEN COUNT(*) <> 10000 THEN 1 ELSE 0 END
    FROM hrms_delete_targets
);
SET @target_validation_pass = IF(@target_validation_failed = 0, 1, 0);

-- Required target-set invariants. Any mismatch blocks approval.
SELECT 'TARGET_COUNT' AS check_name, COUNT(*) AS actual, 10000 AS expected
FROM hrms_delete_targets;

SELECT 'IMPORT_MEMBERSHIP' AS check_name,
       COUNT(t.EmployeeId) AS target_rows,
       COUNT(DISTINCT r.EmployeeId) AS distinct_import_ids,
       COUNT(DISTINCT CASE WHEN r.TenantId = @tenant_id AND r.OperationId = @operation_id AND r.Status = 2 THEN r.EmployeeId END) AS approved_import_ids,
       SUM(r.EmployeeId IS NULL) AS missing_import_rows,
       SUM(r.TenantId = @tenant_id AND r.OperationId = @operation_id AND r.Status = 2) AS successful_rows,
       SUM(r.TenantId <> @tenant_id) AS wrong_tenant_rows,
       SUM(r.OperationId <> @operation_id) AS wrong_operation_rows,
       SUM(r.Status <> 2) AS non_success_rows
FROM hrms_delete_targets t
LEFT JOIN EmployeeImportRows r ON r.EmployeeId = t.EmployeeId;

SET @membership_validation_failed = (
    SELECT CASE WHEN COUNT(*) <> 10000
                     OR COUNT(DISTINCT r.EmployeeId) <> 10000
                     OR COUNT(DISTINCT CASE WHEN r.TenantId = @tenant_id AND r.OperationId = @operation_id AND r.Status = 2 THEN r.EmployeeId END) <> 10000
                     OR SUM(r.EmployeeId IS NULL) <> 0
                     OR SUM(r.TenantId <> @tenant_id) <> 0
                     OR SUM(r.OperationId <> @operation_id) <> 0
                     OR SUM(r.Status <> 2) <> 0
                THEN 1 ELSE 0 END
    FROM hrms_delete_targets t
    LEFT JOIN EmployeeImportRows r ON r.EmployeeId = t.EmployeeId
);
SET @membership_validation_pass = IF(@membership_validation_failed = 0, 1, 0);

SELECT 'MISSING_EMPLOYEES' AS check_name, COUNT(*) AS missing_rows
FROM hrms_delete_targets t
LEFT JOIN Employees e
  ON e.TenantId = @tenant_id AND e.Id = t.EmployeeId
WHERE e.Id IS NULL;

SET @missing_employee_validation_pass = IF(
    (SELECT COUNT(*)
     FROM hrms_delete_targets t
     LEFT JOIN Employees e ON e.TenantId = @tenant_id AND e.Id = t.EmployeeId
     WHERE e.Id IS NULL) = 0,
    1, 0
);

SELECT 'WRONG_TENANT_EMPLOYEES' AS check_name, COUNT(*) AS wrong_tenant_rows
FROM hrms_delete_targets t
JOIN Employees e ON e.Id = t.EmployeeId
WHERE e.TenantId <> @tenant_id;

-- Build a read-only count for every direct FK whose child belongs to the
-- target employee. This includes employeeemploymenthistory, the FK that
-- previously blocked the parent DELETE. The table/column names come only from
-- information_schema in the current database; no FK checks are disabled.
SET SESSION group_concat_max_len = 1048576;
DROP TEMPORARY TABLE IF EXISTS hrms_dependency_counts;
CREATE TEMPORARY TABLE hrms_dependency_counts
(
    child_table VARCHAR(128) NOT NULL,
    dependent_rows BIGINT NOT NULL,
    pass_marker TINYINT NOT NULL
) ENGINE = InnoDB;

SELECT GROUP_CONCAT(statement_text SEPARATOR ' UNION ALL ')
INTO @direct_count_sql
FROM
(
    SELECT CONCAT(
        'SELECT ',
        QUOTE(k.TABLE_NAME), ', COUNT(*), @direct_count_pass := 1 FROM `', REPLACE(k.TABLE_NAME, '`', '``'), '` c JOIN hrms_delete_targets t ON ',
        CASE WHEN COUNT(*) = 1
             THEN 'c.`EmployeeId` = t.`EmployeeId`'
             ELSE 'c.`TenantId` = @tenant_id AND c.`EmployeeId` = t.`EmployeeId`'
        END
    ) AS statement_text
    FROM information_schema.KEY_COLUMN_USAGE k
    WHERE k.CONSTRAINT_SCHEMA = DATABASE()
      AND k.REFERENCED_TABLE_NAME = 'Employees'
      AND LOWER(k.TABLE_NAME) <> 'employees'
    GROUP BY k.CONSTRAINT_NAME, k.TABLE_NAME
    HAVING (COUNT(*) = 2
            AND SUM(k.COLUMN_NAME = 'TenantId') = 1
            AND SUM(k.COLUMN_NAME = 'EmployeeId') = 1
            AND SUM(k.REFERENCED_COLUMN_NAME = 'TenantId') = 1
            AND SUM(k.REFERENCED_COLUMN_NAME = 'Id') = 1)
        OR (COUNT(*) = 1
            AND MAX(k.COLUMN_NAME = 'EmployeeId') = 1
            AND MAX(k.REFERENCED_COLUMN_NAME = 'Id') = 1)
) direct_fk_statements;
SET @direct_count_sql = NULLIF(TRIM(@direct_count_sql), '');
SET @direct_count_sql = IF(
    @direct_count_sql IS NULL,
    'SELECT ''NO_DIRECT_DEPENDENCY'', 0, @direct_count_pass := 1',
    CONCAT('INSERT INTO hrms_dependency_counts(child_table, dependent_rows, pass_marker) ', @direct_count_sql)
);
PREPARE hrms_direct_counts FROM @direct_count_sql;
EXECUTE hrms_direct_counts;
DEALLOCATE PREPARE hrms_direct_counts;

SELECT 'DIRECT_DEPENDENCY_COUNTS' AS check_name, child_table, dependent_rows
FROM hrms_dependency_counts
WHERE dependent_rows <> 0
ORDER BY child_table;

-- Cross-employee references are protected. Rows owned by a target employee
-- may be removed with that employee; rows owned outside the target set block.
DROP TEMPORARY TABLE IF EXISTS hrms_protected_references;
CREATE TEMPORARY TABLE hrms_protected_references
(
    reference_name VARCHAR(160) NOT NULL,
    reference_rows BIGINT NOT NULL
) ENGINE = InnoDB;

INSERT INTO hrms_protected_references VALUES
('accountemployeelinkevents.after', (SELECT COUNT(*) FROM accountemployeelinkevents c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.AfterEmployeeId = t.EmployeeId)),
('accountemployeelinkevents.before', (SELECT COUNT(*) FROM accountemployeelinkevents c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.BeforeEmployeeId = t.EmployeeId)),
('confirmationreminderdeliveries.outside_owner', (SELECT COUNT(*) FROM confirmationreminderdeliveries c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.RecipientEmployeeId = t.EmployeeId WHERE NOT (c.TenantId = @tenant_id AND c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('confirmationreviewcases.hrbp_outside_owner', (SELECT COUNT(*) FROM confirmationreviewcases c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.HrbpReviewerEmployeeId = t.EmployeeId WHERE NOT (c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('confirmationreviewcases.manager_outside_owner', (SELECT COUNT(*) FROM confirmationreviewcases c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.ManagerReviewerEmployeeId = t.EmployeeId WHERE NOT (c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('employeeemploymenthistory.manager_outside_owner', (SELECT COUNT(*) FROM employeeemploymenthistory c JOIN hrms_delete_targets t ON c.ManagerId = t.EmployeeId WHERE NOT (c.TenantId = @tenant_id AND c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('employeeemployments.referred_by_outside_owner', (SELECT COUNT(*) FROM employeeemployments c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.ReferredByEmployeeId = t.EmployeeId WHERE NOT (c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('employees.reporting_manager', (SELECT COUNT(*) FROM Employees c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.ReportingManagerId = t.EmployeeId)),
('leavebalancetransactions.actor_outside_owner', (SELECT COUNT(*) FROM leavebalancetransactions c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.ActorEmployeeId = t.EmployeeId WHERE NOT (c.EmployeeId IN (SELECT EmployeeId FROM hrms_delete_target_lookup)))),
('leavereminderdeliveries.recipient', (SELECT COUNT(*) FROM leavereminderdeliveries c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.RecipientEmployeeId = t.EmployeeId)),
('leaverequestevents.actor', (SELECT COUNT(*) FROM leaverequestevents c JOIN hrms_delete_targets t ON c.TenantId = @tenant_id AND c.ActorEmployeeId = t.EmployeeId)),
('protected_audit_or_payroll', (SELECT COALESCE(SUM(dependent_rows), 0) FROM hrms_dependency_counts WHERE child_table = 'employeeauditlogs' OR child_table LIKE 'payroll%' OR child_table LIKE '%payslip%' OR child_table LIKE '%salary%'));

SELECT 'PROTECTED_REFERENCES' AS check_name, reference_name, reference_rows
FROM hrms_protected_references
WHERE reference_rows <> 0
ORDER BY reference_name;

SET @protected_failure = (
    SELECT CASE WHEN COALESCE(SUM(reference_rows), 0) <> 0 THEN 1 ELSE 0 END
    FROM hrms_protected_references
);
SET @protected_validation_pass = IF(@protected_failure = 0, 1, 0);

-- Protected/dependent rows must be reviewed immediately before any separately
-- authorized deletion. This query is read-only.
SELECT kcu.CONSTRAINT_NAME,
       kcu.TABLE_NAME AS child_table,
       GROUP_CONCAT(DISTINCT kcu.COLUMN_NAME ORDER BY kcu.ORDINAL_POSITION SEPARATOR ',') AS child_columns,
       rc.DELETE_RULE
FROM information_schema.KEY_COLUMN_USAGE kcu
JOIN information_schema.REFERENTIAL_CONSTRAINTS rc
  ON rc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA
 AND rc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
 AND rc.TABLE_NAME = kcu.TABLE_NAME
WHERE kcu.CONSTRAINT_SCHEMA = DATABASE()
  AND kcu.REFERENCED_TABLE_NAME = 'Employees'
  AND kcu.TABLE_NAME <> 'Employees'
GROUP BY kcu.CONSTRAINT_NAME, kcu.TABLE_NAME, rc.DELETE_RULE;

SET @missing_employee_count = (
    SELECT COUNT(*)
    FROM hrms_delete_targets t
    LEFT JOIN Employees e ON e.TenantId = @tenant_id AND e.Id = t.EmployeeId
    WHERE e.Id IS NULL
);
SET @validation_complete = IF(
    @target_validation_pass = 1
    AND @membership_validation_pass = 1
    AND @missing_employee_validation_pass = 1
    AND @protected_validation_pass = 1
    AND @direct_count_pass = 1
    AND @target_validation_failed = 0
    AND @membership_validation_failed = 0
    AND @missing_employee_count = 0
    AND @protected_failure = 0,
    1, 0
);
SET @safe_to_delete = IF(
    @validation_complete = 1
    AND @approved = 1
    AND @protected_reviewed = 1
    AND @target_validation_failed = 0
    AND @membership_validation_failed = 0
    AND @missing_employee_count = 0
    AND @protected_failure = 0,
    1, 0
);

-- Validation has completed outside a transaction. Start a transaction only
-- for an explicitly approved destructive run; the current flags do not start
-- one and therefore cannot retain row locks during validation.
SET @destructive_transaction_sql = IF(
    @safe_to_delete = 1,
    'START TRANSACTION',
    'SELECT 1 AS destructive_transaction_not_started'
);
PREPARE hrms_destructive_transaction FROM @destructive_transaction_sql;
EXECUTE hrms_destructive_transaction;
DEALLOCATE PREPARE hrms_destructive_transaction;
SET @destructive_transaction_started = @safe_to_delete;
SET SESSION innodb_lock_wait_timeout = 5;

-- Direct child rows are deleted before Employees. All predicates include the
-- exact target table and tenant where the live FK has TenantId. No FK checks
-- are disabled. @safe_to_delete remains 0 with the current flags.
DELETE FROM accountemployeecurrentlinks WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendanceadjustments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendanceadmincorrections WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendancedeviceemployeemappings WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendancedeviceingestionevents WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendanceexceptionresolutions WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendanceondutyrequests WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendancepunches WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM attendanceregularizationrequests WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM bankadvicepayments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM compoffearnings WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM confirmationprobationcycles WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM confirmationreminderdeliveries WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM confirmationreviewcases WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeadditionalinfo WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeaddresses WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeattendancedays WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeattendancemonthlysummaries WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeauditlogs WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeebankdetails WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeecontacts WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeedocuments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeeducationrecords WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeemploymenthistory WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeemployments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeefamilymembers WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeleavebalances WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeloans WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeemonthlyovertimes WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeepreviousemployments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeerosterdays WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeesalaryassignments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeeseparations WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeestatutoryprofiles WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeesupervisors WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM employeetaxdeclarations WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM finalsettlementcases WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM gratuitycalculations WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM leaveaccrualoccurrences WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM leavebalanceimportrows WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM leavebalancetransactions WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM leaveencashmentcalculations WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM leaverequests WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM noticesettlementcalculations WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM overtimerequests WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrolladjustments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollattendancesnapshots WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollcalculationerrors WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollinputlines WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollovertimesnapshots WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollresults WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollretrocases WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollretroresults WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollrunemployees WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollstatutoryresults WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payrollstatutoryreturnemployees WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM payslips WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM reimbursementclaims WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM separationbenefithistories WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM separationgenerateddocuments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM shiftapplicabilityrules WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM welcomeinvitationattempts WHERE @safe_to_delete = 1 AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM yearendtaxadjustments WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM yearendtaxemployees WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM yearendtaxpreviousemployerinputs WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);
DELETE FROM yearendtaxstatements WHERE @safe_to_delete = 1 AND TenantId = @tenant_id AND EmployeeId IN (SELECT EmployeeId FROM hrms_delete_targets);

DELETE FROM Employees
WHERE @safe_to_delete = 1
  AND TenantId = @tenant_id
  AND Id IN (SELECT EmployeeId FROM hrms_delete_targets);

SELECT 'POST_DELETE_TARGETS_REMAINING' AS check_name, COUNT(*) AS remaining_rows
FROM Employees e JOIN hrms_delete_targets t ON t.EmployeeId = e.Id
WHERE e.TenantId = @tenant_id;

SET @post_delete_remaining = (
    SELECT COUNT(*)
    FROM Employees e JOIN hrms_delete_targets t ON t.EmployeeId = e.Id
    WHERE e.TenantId = @tenant_id
);
SET @post_delete_pass = IF(@safe_to_delete = 0 OR @post_delete_remaining = 0, 1, 0);

SELECT 'DELETION_DISABLED' AS check_name,
       @approved AS approved,
       @protected_reviewed AS protected_reviewed,
       @tenant_id AS tenant_id,
       @operation_id AS operation_id,
       COUNT(*) AS loaded_target_ids
FROM hrms_delete_targets;

SELECT 'DELETION_RESULT' AS check_name,
       CASE WHEN @destructive_transaction_started = 1 THEN 'DESTRUCTIVE_STATEMENTS_ALLOWED_BY_GATES' ELSE 'DELETION_NOT_ATTEMPTED' END AS result,
       @destructive_transaction_started AS destructive_transaction_started,
       @safe_to_delete AS safe_to_delete;

SELECT 'VALIDATION_RESULT' AS check_name,
       CASE WHEN @validation_complete = 1 THEN 'PASS' ELSE 'FAIL_OR_INCOMPLETE' END AS result,
       @target_validation_pass AS target_count_pass,
       @membership_validation_pass AS membership_pass,
       @missing_employee_validation_pass AS employee_existence_pass,
       @direct_count_pass AS dependency_count_pass,
       @protected_validation_pass AS protected_reference_pass,
       @post_delete_pass AS post_delete_pass;

-- The transaction remains intentionally rolled back for review. Do not replace
-- this with COMMIT until backup/restore, retention, dependency, and written
-- operator approvals are complete.
ROLLBACK;

DROP TEMPORARY TABLE IF EXISTS hrms_delete_targets;
DROP TEMPORARY TABLE IF EXISTS hrms_delete_target_lookup;
DROP TEMPORARY TABLE IF EXISTS hrms_dependency_counts;
DROP TEMPORARY TABLE IF EXISTS hrms_protected_references;
