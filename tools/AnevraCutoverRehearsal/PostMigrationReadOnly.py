"""MySQL Shell probe. Input and results containing employee IDs use private process pipes."""

import datetime
import json
import os
import sys


LIVE_UUID = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222"
LIVE_PORT = 54198
TENANT_ID = "f92b6b9a-512a-42b2-b653-907cc2c1f70e"
DATABASE = "hrms_anevra01"
CATALOG = "hrms_catalog_anevra01_recovery"
BATCHES = "WelcomeInvitationBatches"
ATTEMPTS = "WelcomeInvitationAttempts"
FIRST = "20261013132338_AddWelcomeInvitationCenter"
FINAL = "20261013133934_AddWelcomeInvitationOutboxProcessing"
LOCK = "hrms-migration:tenant-" + TENANT_ID

# Exact types, nullability and defaults in the two approved MySQL migrations.
REQUIRED = {
    BATCHES: {
        "Id": "char(36)", "TenantId": "char(36)", "RequestedByUserId": "char(36)",
        "RequestedAtUtc": "datetime(6)", "TotalRequested": "int", "TotalAccepted": "int",
        "TotalRejected": "int", "Status": "int", "CorrelationId": "varchar(64)",
        "IdempotencyKey": "varchar(128)",
    },
    ATTEMPTS: {
        "Id": "char(36)", "TenantId": "char(36)", "EmployeeId": "char(36)", "AttemptType": "int",
        "DeliveryStatus": "int", "RequestedByUserId": "char(36)", "RequestedAtUtc": "datetime(6)",
        "RecipientEmailSnapshot": "varchar(320)", "CorrelationId": "varchar(64)",
        "IdempotencyKey": "varchar(128)", "MaxAttempts": "int", "RetryCount": "int",
    },
}
OPTIONAL = {
    BATCHES: {"CompletedAtUtc": "datetime(6)"},
    ATTEMPTS: {
        "PortalUserId": "char(36)", "BatchId": "char(36)", "ErrorCategory": "varchar(64)",
        "ErrorSummary": "varchar(500)", "SentAtUtc": "datetime(6)", "CompletedAtUtc": "datetime(6)",
        "LastAttemptAtUtc": "datetime(6)", "LeaseExpiresAtUtc": "datetime(6)", "LeaseId": "varchar(64)",
        "NextAttemptAtUtc": "datetime(6)", "ProcessingStartedAtUtc": "datetime(6)",
    },
}
DEFAULTS = {(BATCHES, "IdempotencyKey"): "", (ATTEMPTS, "MaxAttempts"): "3", (ATTEMPTS, "RetryCount"): "0"}
OUTBOX = {
    (BATCHES, "CompletedAtUtc"), (BATCHES, "IdempotencyKey"),
    *((ATTEMPTS, name) for name in ("LastAttemptAtUtc", "LeaseExpiresAtUtc", "LeaseId", "MaxAttempts",
                                   "NextAttemptAtUtc", "ProcessingStartedAtUtc", "RetryCount")),
}
INDEXES = {
    (BATCHES, "PRIMARY"): (0, "Id"),
    (BATCHES, "IX_WelcomeInvitationBatches_TenantId_RequestedAtUtc"): (1, "TenantId,RequestedAtUtc"),
    (BATCHES, "IX_WelcomeInvitationBatches_TenantId_IdempotencyKey"): (0, "TenantId,IdempotencyKey"),
    (ATTEMPTS, "PRIMARY"): (0, "Id"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_BatchId"): (1, "BatchId"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_EmployeeId"): (1, "EmployeeId"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_PortalUserId"): (1, "PortalUserId"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_TenantId_EmployeeId_RequestedAtUtc"): (1, "TenantId,EmployeeId,RequestedAtUtc"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_TenantId_IdempotencyKey"): (0, "TenantId,IdempotencyKey"),
    (ATTEMPTS, "IX_WelcomeInvitationAttempts_Tenant_Status_Next_LeaseExp"): (1, "TenantId,DeliveryStatus,NextAttemptAtUtc,LeaseExpiresAtUtc"),
}
FOREIGN_KEYS = {
    (BATCHES, "TenantId", "Tenants", "Id", "CASCADE"),
    (ATTEMPTS, "TenantId", "Tenants", "Id", "CASCADE"),
    (ATTEMPTS, "EmployeeId", "Employees", "Id", "RESTRICT"),
    (ATTEMPTS, "PortalUserId", "Users", "Id", "SET NULL"),
    (ATTEMPTS, "BatchId", BATCHES, "Id", "SET NULL"),
}


def rows(session, sql):
    return [tuple(row) for row in session.run_sql(sql).fetch_all()]


def require(condition):
    if not condition:
        raise ValueError("The database or backup baseline failed verification")


def baseline_records(session):
    history = rows(session, "SELECT MigrationId,ProductVersion FROM hrms_anevra01.__EFMigrationsHistory ORDER BY MigrationId")
    ids = rows(session, "SELECT LOWER(CAST(Id AS CHAR)),LOWER(CAST(TenantId AS CHAR)) FROM hrms_anevra01.Employees ORDER BY Id")
    return history, ids


def live_health(session, data, identity, cipher):
    checks = {}
    def check(name, condition, detail):
        checks[name] = {"status": "PASS" if condition else "FAIL", "detail": detail}

    history, employee_rows = baseline_records(session)
    ids = sorted(row[0] for row in employee_rows)
    applied = [row[0] for row in history]
    excluded = data["excluded"]
    check("MySQL endpoint, UUID and TLS", True, "Fixed loopback target, expected UUID, pinned CA, and nonempty session TLS cipher verified.")
    check("92 migration records and final ID", len(applied) == 92 and applied[-1:] == [FINAL],
          f"Observed {len(applied)} records. The last ID is recorded in migration-history.json.")
    check("Exact applied history", applied == data["expectedHistory"],
          "Ordered comparison against the 22 backed-up baseline IDs, 68 rehearsed prerequisites and two approved migrations.")
    check("Both Welcome Invitation migrations", FIRST in applied and FINAL in applied, "Checked both exact MySQL migration IDs.")
    check("Six later migrations unapplied", len(set(excluded)) == 6 and not set(excluded).intersection(applied),
          "Compared every later ID in the current MySQL migration assembly with the applied history.")
    employee_scope = len(set(ids)) == len(ids) and all(row[1] == TENANT_ID for row in employee_rows)
    check("Five distinct ANEVRA01 employee IDs", len(ids) == 5 and employee_scope, f"Observed {len(ids)} employee rows.")
    if data["baselineIds"] is None:
        checks["Original employee IDs unchanged"] = {"status": "BLOCKED", "detail": "The verified backup baseline was unavailable."}
    else:
        check("Original employee IDs unchanged", len(ids) == 5 and employee_scope and ids == data["baselineIds"],
              "Compared the actual IDs against the verified encrypted backup's isolated restoration.")

    route = rows(session, "SELECT LOWER(Id),TenantCode,Host,ShardKey,Status,DatabaseProvider "
                          "FROM hrms_catalog_anevra01_recovery.Tenants WHERE TenantCode='ANEVRA01' "
                          "OR Host='anevra01.localhost' OR Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e'")
    tenant = rows(session, "SELECT LOWER(Id),TenantCode FROM hrms_anevra01.Tenants "
                           "WHERE Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e'")
    check("Tenant identity and MySQL routing", route == [(TENANT_ID, "ANEVRA01", "anevra01.localhost", "anevra01", 1, "MySql")]
          and tenant == [(TENANT_ID, "ANEVRA01")] and identity[4] == DATABASE,
          "Catalog route, active MySql provider, shard template hrms_{shardKey}, and connected tenant schema checked.")
    quota = rows(session, "SELECT max_user_connections FROM mysql.user WHERE User='root' AND Host='localhost'")
    lock = session.run_sql("SELECT IS_USED_LOCK(?)", [LOCK]).fetch_one()[0]
    check("Root connection quota restored", quota == [(0,)], "Queried MAX_USER_CONNECTIONS for root@localhost.")
    check("Migration lock released", lock is None, "IS_USED_LOCK returned NULL when the lock was free.")

    table_names = {name.lower(): name for name in (BATCHES, ATTEMPTS, "Tenants", "Users", "Employees")}
    filter_tables = "TABLE_SCHEMA='hrms_anevra01' AND LOWER(TABLE_NAME) IN ('welcomeinvitationbatches','welcomeinvitationattempts')"
    tables = rows(session, "SELECT TABLE_NAME,ENGINE FROM information_schema.TABLES WHERE " + filter_tables + " ORDER BY TABLE_NAME")
    has_tables = {table_names[t.lower()]: e for t, e in tables} == {BATCHES: "InnoDB", ATTEMPTS: "InnoDB"}
    check("Welcome Invitation tables", has_tables, "Both required tables must exist with the InnoDB engine.")
    columns = rows(session, "SELECT TABLE_NAME,COLUMN_NAME,COLUMN_TYPE,IS_NULLABLE,COLUMN_DEFAULT "
                            "FROM information_schema.COLUMNS WHERE " + filter_tables + " ORDER BY TABLE_NAME,ORDINAL_POSITION")
    observed = {(table_names[t.lower()], n): (typ, nullable, None if default is None else str(default))
                for t, n, typ, nullable, default in columns}
    expected = {(t, n): (typ, nullable, DEFAULTS.get((t, n)))
                for group, nullable in ((REQUIRED, "NO"), (OPTIONAL, "YES"))
                for t, fields in group.items() for n, typ in fields.items()}
    check("Column types, nullability and defaults", observed == expected, "Compared all declared columns against both MySQL migrations.")
    check("Outbox processing fields", all(observed.get(k) == expected[k] for k in OUTBOX),
          "Checked retry count, maximum attempts, due time, lease, processing and completion fields.")
    indexes = rows(session, "SELECT TABLE_NAME,INDEX_NAME,MIN(NON_UNIQUE),"
                            "GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ',') "
                            "FROM information_schema.STATISTICS WHERE " + filter_tables + " "
                            "GROUP BY TABLE_NAME,INDEX_NAME ORDER BY TABLE_NAME,INDEX_NAME")
    index_map = {(table_names[t.lower()], n): (u, c) for t, n, u, c in indexes}
    check("Indexes and uniqueness", all(index_map.get(k) == v for k, v in INDEXES.items()),
          "Compared both primary keys, ordered idempotency keys, relationship and worker queue indexes.")
    fks = rows(session, "SELECT k.TABLE_NAME,k.COLUMN_NAME,k.REFERENCED_TABLE_SCHEMA,k.REFERENCED_TABLE_NAME,"
                        "k.REFERENCED_COLUMN_NAME,r.DELETE_RULE FROM information_schema.KEY_COLUMN_USAGE k "
                        "JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA=k.CONSTRAINT_SCHEMA "
                        "AND r.CONSTRAINT_NAME=k.CONSTRAINT_NAME AND r.TABLE_NAME=k.TABLE_NAME "
                        "WHERE k.TABLE_SCHEMA='hrms_anevra01' AND LOWER(k.TABLE_NAME) IN "
                        "('welcomeinvitationbatches','welcomeinvitationattempts') ORDER BY k.TABLE_NAME,k.COLUMN_NAME")
    fk_match = len(fks) == len(FOREIGN_KEYS) and all(row[2] == DATABASE for row in fks) and {
        (table_names[t.lower()], c, table_names.get(target.lower(), target), col, rule)
        for t, c, _, target, col, rule in fks} == FOREIGN_KEYS
    check("Foreign keys and delete rules", fk_match, "Compared FK target schemas, columns and CASCADE, SET NULL or RESTRICT rules.")
    if has_tables and set(expected).issubset(observed):
        relationship_issues = rows(session, """
          SELECT
            (SELECT COUNT(*) FROM WelcomeInvitationBatches b LEFT JOIN Tenants t ON t.Id=b.TenantId
             WHERE t.Id IS NULL),
            (SELECT COUNT(*) FROM WelcomeInvitationAttempts a LEFT JOIN Tenants t ON t.Id=a.TenantId
             LEFT JOIN Employees e ON e.Id=a.EmployeeId LEFT JOIN Users u ON u.Id=a.PortalUserId
             LEFT JOIN WelcomeInvitationBatches b ON b.Id=a.BatchId
             WHERE t.Id IS NULL OR e.Id IS NULL OR NOT (e.TenantId <=> a.TenantId)
               OR (a.PortalUserId IS NOT NULL AND (u.Id IS NULL OR NOT (u.TenantId <=> a.TenantId)))
               OR (a.BatchId IS NOT NULL AND (b.Id IS NULL OR NOT (b.TenantId <=> a.TenantId))))
        """)[0]
        check("Invitation relationship integrity", relationship_issues == (0, 0),
              f"Invalid batch relationships: {relationship_issues[0]}. Invalid or cross-tenant attempt relationships: {relationship_issues[1]}.")
    else:
        checks["Invitation relationship integrity"] = {"status": "BLOCKED", "detail": "A required table or column was absent."}
    check("EF entity mapping compatibility", observed == expected and fk_match and all(index_map.get(k) == v for k, v in INDEXES.items()),
          "Compared migrated metadata to the reviewed entity properties and relationship/index configurations.")
    return {
        "checkedAtUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "readOnlyTransaction": True,
        "connection": {"host": "127.0.0.1", "port": identity[1], "serverUuid": identity[0],
                       "serverHostname": identity[2], "tlsMode": "VerifyCA", "tlsCipher": cipher},
        "tenantRoute": [list(row) for row in route if row[0] == TENANT_ID],
        "rootQuota": quota[0][0] if len(quota) == 1 else None,
        "migrationLockFree": lock is None,
        "migrationCount": len(history), "finalMigration": applied[-1] if applied else None,
        "employeeCount": len(ids), "checks": checks, "employeeIds": ids,
        "migrationHistory": [{"id": migration_id, "productVersion": version} for migration_id, version in history],
        "excludedMigrations": excluded, "tables": tables, "columns": columns, "indexes": indexes, "foreignKeys": fks,
    }


def run(data):
    mode = data["mode"]
    port = data["port"]
    if mode == "live":
        require(port == LIVE_PORT and data["uuid"] == LIVE_UUID)
    else:
        require(mode == "baseline" and port not in (3306, LIVE_PORT) and data["uuid"] != LIVE_UUID)
    session = mysql.get_session({"host": "127.0.0.1", "port": port, "user": "root", "schema": DATABASE,
                                 "password": data["password"], "ssl-mode": "VERIFY_CA", "ssl-ca": data["ca"]})
    try:
        identity = rows(session, "SELECT @@server_uuid,@@port,@@hostname,@@require_secure_transport,DATABASE(),CURRENT_USER(),@@datadir")[0]
        cipher = rows(session, "SHOW SESSION STATUS LIKE 'Ssl_cipher'")[0][1]
        require(identity[0] == data["uuid"] and identity[1] == port and identity[3:6] == (1, DATABASE, "root@localhost") and cipher)
        if mode == "live":
            require(identity[2] == "DESKTOP-CO7URUL")
        else:
            require(os.path.normcase(os.path.normpath(identity[6])) == os.path.normcase(os.path.normpath(data["dataDirectory"])))
        session.run_sql("START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY")
        try:
            if mode == "live":
                return live_health(session, data, identity, cipher)
            history, ids = baseline_records(session)
            require([row[0] for row in history] == data["expectedBaseline"] and len(ids) == 5)
            require(len({row[0] for row in ids}) == 5 and all(row[1] == TENANT_ID for row in ids))
            return {"employeeIds": sorted(row[0] for row in ids)}
        finally:
            session.run_sql("ROLLBACK")
    finally:
        session.close()


if __name__ == "__main__":
    try:
        print(json.dumps(run(json.load(sys.stdin))))
    except Exception as exc:
        print(json.dumps({"probeError": type(exc).__name__, "mysqlError": getattr(exc, "code", None)}))
        sys.exit(1)
