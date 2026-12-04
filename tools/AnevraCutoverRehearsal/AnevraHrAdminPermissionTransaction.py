"""Apply the reviewed HRAdmin delta in one MySQL transaction after owner approval."""

import hashlib
import json
import sys
import uuid


ACTION = "ANEVRA01-HRADMIN-WELCOME-INVITATION-PERMISSIONS"
TENANT_ID = "f92b6b9a-512a-42b2-b653-907cc2c1f70e"
DATABASE = "hrms_anevra01"
CATALOG = "hrms_catalog_anevra01_recovery"
SOURCE_UUID = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222"
ROLE_ID = 3
PERMISSIONS = tuple(
    (permission_id, "WelcomeInvitation." + suffix, "WelcomeInvitation " + suffix)
    for permission_id, suffix in enumerate(("View", "Send", "Resend", "Retry", "ViewHistory"), start=305)
)


class GuardRejected(Exception):
    pass


def require(condition, reason):
    if not condition:
        raise GuardRejected(reason)


def rows(session, sql, args=()):
    return [tuple(row) for row in session.run_sql(sql, list(args)).fetch_all()]


def one(session, sql):
    return session.run_sql(sql).fetch_one()[0]


def frozen_rows(session, sql):
    return [tuple(None if value is None else str(value) for value in row)
            for row in rows(session, sql)]


def verify_scope(session, lock=True):
    suffix = " FOR UPDATE" if lock else ""
    route = rows(session, f"""
        SELECT LOWER(Id),TenantCode,Host,ShardKey,Status,DatabaseProvider FROM {CATALOG}.Tenants
        WHERE LOWER(Id)=? OR UPPER(TenantCode)='ANEVRA01' OR LOWER(Host)='anevra01.localhost'
          OR LOWER(ShardKey)='anevra01'
    """ + suffix, (TENANT_ID,))
    tenant = rows(session, "SELECT LOWER(Id),TenantCode,Host,ShardKey,Status FROM Tenants ORDER BY Id" + suffix)
    require(route == [(TENANT_ID, "ANEVRA01", "anevra01.localhost", "anevra01", 1, "MySql")] and
            tenant == [(TENANT_ID, "ANEVRA01", "anevra01.localhost", "anevra01", 1)], "TENANT_OR_ROUTE_CHANGED")
    require(not rows(session, "SELECT Id FROM UserRoles WHERE TenantId IS NULL OR LOWER(TenantId)<>?" + suffix,
                     (TENANT_ID,)), "FOREIGN_ROLE_ASSIGNMENT")


def snapshot(session, lock):
    suffix = " FOR UPDATE" if lock else ""
    return {
        "roles": rows(session, "SELECT Id,Name FROM Roles ORDER BY Id" + suffix),
        "permissions": rows(session, "SELECT Id,Name,Description FROM Permissions ORDER BY Id" + suffix),
        "grants": rows(session, "SELECT RoleId,PermissionId FROM RolePermissions ORDER BY RoleId,PermissionId" + suffix),
        "assignments": frozen_rows(session, "SELECT * FROM UserRoles ORDER BY Id" + suffix),
        "audit": {entry[0]: entry for entry in frozen_rows(session,
                  "SELECT e.Id,e.* FROM AuthorizationConfigurationEvents e ORDER BY e.Id" + suffix)},
    }


def verify_storage(session):
    servers = rows(session, """
        SELECT TABLE_SCHEMA,LOWER(TABLE_NAME),ENGINE FROM information_schema.TABLES
        WHERE (TABLE_SCHEMA='hrms_anevra01'
          AND LOWER(TABLE_NAME) IN ('tenants','users','roles','permissions','rolepermissions','userroles','authorizationconfigurationevents'))
          OR (TABLE_SCHEMA='hrms_catalog_anevra01_recovery' AND LOWER(TABLE_NAME)='tenants')
    """)
    expected = {(DATABASE, table, "InnoDB") for table in (
        "tenants", "users", "roles", "permissions", "rolepermissions", "userroles", "authorizationconfigurationevents")}
    expected.add((CATALOG, "tenants", "InnoDB"))
    require(set(servers) == expected, "TARGET_TABLE_NOT_TRANSACTIONAL")
    require(one(session, """
        SELECT COUNT(*) FROM information_schema.TRIGGERS
        WHERE EVENT_OBJECT_SCHEMA='hrms_anevra01'
          AND LOWER(EVENT_OBJECT_TABLE) IN ('permissions','rolepermissions','authorizationconfigurationevents')
    """) == 0, "UNEXPECTED_PERMISSION_TRIGGER")


def read_activation_audit(session, correlation, actor_id, reason):
    audit_rows = rows(session, """
        SELECT Id,LOWER(TenantId),EventType,EntityType,RoleId,PermissionId,PermissionCode,
          Action,NewValue,Reason,LOWER(ActorUserId),OccurredAtUtc IS NOT NULL
        FROM AuthorizationConfigurationEvents WHERE CorrelationId=? ORDER BY PermissionId
    """, (correlation,))
    require([record[1:] for record in audit_rows] ==
            [(TENANT_ID, 0, "RolePermission", ROLE_ID, permission_id, code, "Granted", "Granted", reason, actor_id, 1)
             for permission_id, code, _ in PERMISSIONS], "AUDIT_POSTCONDITION_FAILED")
    return {row[0] for row in audit_rows}


def audit_reason(reference):
    return "Owner-approved ANEVRA01 HRAdmin Welcome Invitation activation " + reference


def execute(session, plan, actor_id, reference, rehearsal=False, correlation=None):
    require(plan["action"] == ACTION and plan["tenantId"] == TENANT_ID and plan["roleId"] == ROLE_ID and
            plan["serverUuid"] == SOURCE_UUID and plan["tenantDatabase"] == DATABASE and
            plan["catalogDatabase"] == CATALOG and plan["port"] == 54198 and
            tuple(map(tuple, plan["insertPermissions"])) == PERMISSIONS, "PLAN_SCOPE_MISMATCH")
    correlation = correlation or str(uuid.uuid4())
    reason = audit_reason(reference)
    session.run_sql("SET SESSION innodb_lock_wait_timeout=5")
    session.run_sql("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE")
    session.run_sql("START TRANSACTION")
    commit_attempted = False
    try:
        verify_scope(session)
        before = snapshot(session, lock=True)
        require(before["roles"] == list(map(tuple, plan["existingRoles"])), "ROLE_BASELINE_CHANGED")
        require(before["permissions"] == list(map(tuple, plan["existingPermissions"])), "PERMISSION_CATALOG_CHANGED")
        require(before["grants"] == list(map(tuple, plan["existingRolePermissions"])), "EXISTING_GRANTS_CHANGED")
        require(not rows(session, """
            SELECT Id FROM AuthorizationConfigurationEvents
            WHERE LOWER(TenantId)=? AND (EventType=1 OR
                (RoleId=3 AND (PermissionId BETWEEN 305 AND 309 OR PermissionCode LIKE 'WelcomeInvitation.%')))
            FOR UPDATE
        """, (TENANT_ID,)), "REVOCATION_OR_TARGET_AUDIT_FOUND")
        require(len(rows(session, "SELECT Id FROM AuthorizationConfigurationEvents WHERE LOWER(TenantId)=? FOR UPDATE",
                         (TENANT_ID,))) == plan["existingTenantAuditCount"], "TENANT_AUDIT_BASELINE_CHANGED")
        require(rows(session, """
            SELECT LOWER(u.Id) FROM Users u
            WHERE LOWER(u.Id)=? AND LOWER(u.TenantId)=? AND u.IsActive=1
              AND EXISTS (SELECT 1 FROM UserRoles ur JOIN Roles r ON r.Id=ur.RoleId
                WHERE ur.UserId=u.Id AND ur.TenantId=u.TenantId AND BINARY r.Name='TenantAdmin'
                  AND ur.EffectiveFrom<=UTC_DATE() AND (ur.EffectiveTo IS NULL OR ur.EffectiveTo>=UTC_DATE()))
            FOR UPDATE
        """, (actor_id, TENANT_ID)) == [(actor_id,)], "OPERATOR_NOT_ACTIVE_TENANT_ADMIN")
        # Locking reads above also hold metadata locks on the three modified tables.
        verify_storage(session)

        values = [field for item in PERMISSIONS for field in item]
        session.run_sql("INSERT INTO Permissions (Id,Name,Description) VALUES " + ",".join(["(?,?,?)"] * 5), values)
        require(one(session, "SELECT ROW_COUNT()") == 5, "PERMISSION_INSERT_COUNT")
        session.run_sql("""
            INSERT INTO RolePermissions (RoleId,PermissionId)
            SELECT 3,Id FROM Permissions WHERE Id BETWEEN 305 AND 309
        """)
        require(one(session, "SELECT ROW_COUNT()") == 5, "GRANT_INSERT_COUNT")
        session.run_sql("""
            INSERT INTO AuthorizationConfigurationEvents
              (Id,TenantId,EventType,EntityType,RoleId,PermissionId,PermissionCode,Action,NewValue,Reason,ActorUserId,OccurredAtUtc,CorrelationId)
            SELECT UUID(),?,0,'RolePermission',3,Id,Name,'Granted','Granted',?,?,UTC_TIMESTAMP(6),?
            FROM Permissions WHERE Id BETWEEN 305 AND 309
        """, [TENANT_ID, reason, actor_id, correlation])
        require(one(session, "SELECT ROW_COUNT()") == 5, "AUDIT_INSERT_COUNT")

        verify_scope(session)
        after = snapshot(session, lock=False)
        require(after["roles"] == before["roles"] and after["assignments"] == before["assignments"] and
                after["permissions"] == sorted(before["permissions"] + list(PERMISSIONS)) and
                after["grants"] == sorted(before["grants"] + [(ROLE_ID, row[0]) for row in PERMISSIONS]),
                "POSTCONDITION_GRANTS_OR_ASSIGNMENTS_CHANGED")
        new_ids = read_activation_audit(session, correlation, actor_id, reason)
        require(new_ids.isdisjoint(before["audit"]) and after["audit"].keys() - before["audit"].keys() == new_ids and
                {key: value for key, value in after["audit"].items() if key not in new_ids} == before["audit"],
                "UNRELATED_AUDIT_CHANGED")

        if rehearsal:
            session.run_sql("ROLLBACK")
            require(snapshot(session, lock=False) == before, "REHEARSAL_ROLLBACK_VERIFICATION_FAILED")
            return "ROLLBACK_VERIFIED"

        commit_attempted = True
        session.run_sql("COMMIT")
        return "COMMITTED_5_DEFINITIONS_5_HRADMIN_GRANTS_5_AUDIT_EVENTS"
    except Exception:
        if commit_attempted:
            raise GuardRejected("COMMIT_OUTCOME_UNCERTAIN_CHECK_BEFORE_RETRYING") from None
        try:
            session.run_sql("ROLLBACK")
        except Exception:
            raise GuardRejected("ROLLBACK_NOT_CONFIRMED_CHECK_BEFORE_RETRYING") from None
        raise


def verify_committed(session, plan, actor, reference, correlation):
    session.run_sql("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ")
    session.run_sql("START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY")
    try:
        verify_scope(session, lock=False)
        persisted = snapshot(session, lock=False)
        granted = list(map(tuple, plan["existingRolePermissions"])) + [(ROLE_ID, permission[0]) for permission in PERMISSIONS]
        require(persisted["roles"] == list(map(tuple, plan["existingRoles"])) and
                persisted["permissions"] == sorted(list(map(tuple, plan["existingPermissions"])) + list(PERMISSIONS)) and
                persisted["grants"] == sorted(granted), "COMMITTED_PERMISSION_DELTA_MISMATCH")
        require([sum(role == role_id for role, _ in persisted["grants"]) for role_id in (3, 5, 6)] == [43, 6, 8],
                "COMMITTED_GRANT_COUNTS_MISMATCH")
        read_activation_audit(session, correlation, actor, audit_reason(reference))
        audit = rows(session, "SELECT EventType FROM AuthorizationConfigurationEvents WHERE LOWER(TenantId)=?", (TENANT_ID,))
        require(len(audit) == plan["existingTenantAuditCount"] + 5 and (1,) not in audit,
                "COMMITTED_AUDIT_BASELINE_MISMATCH")
    finally:
        session.run_sql("ROLLBACK")


def open_verified(payload):
    session = mysql.get_session({"host": "127.0.0.1", "port": 54198, "user": "root", "password": payload["password"],
                                 "schema": DATABASE, "ssl-mode": "VERIFY_CA", "ssl-ca": payload["ca"]})
    try:
        require(rows(session, "SELECT @@server_uuid,@@port,DATABASE(),@@require_secure_transport,CURRENT_USER()")
                == [(SOURCE_UUID, 54198, DATABASE, 1, "root@localhost")] and
                rows(session, "SHOW SESSION STATUS LIKE 'Ssl_cipher'")[0][1], "LIVE_TARGET_IDENTITY_MISMATCH")
        return session
    except Exception:
        session.close()
        raise


def main():
    payload = json.load(sys.stdin)
    approval = payload["approval"]
    with open(payload["planPath"], "rb") as stream:
        plan_bytes = stream.read()
    with open(__file__, "rb") as stream:
        transaction_digest = hashlib.sha256(stream.read()).hexdigest()
    require(approval.get("status") == "APPROVED" and approval.get("action") == ACTION and
            approval.get("planSha256", "").lower() == hashlib.sha256(plan_bytes).hexdigest() and
            approval.get("transactionSha256", "").lower() == transaction_digest and
            approval.get("tenantId") == TENANT_ID and approval.get("serverUuid") == SOURCE_UUID,
            "EXACT_OWNER_APPROVAL_REQUIRED")
    reference = approval["reference"]
    require(isinstance(reference, str) and reference.strip() == reference and
            1 <= len(reference) <= 120 and reference.isascii() and reference.isprintable() and
            reference.upper() not in {"PENDING", "PROPOSED", "DRAFT"}, "APPROVAL_REFERENCE_REQUIRED")
    actor = str(uuid.UUID(approval["actorUserId"]))
    actor_ref = hashlib.sha256(("ANEVRA01-HRAdmin-review-" + actor).encode("ascii")).hexdigest()[:12]
    require(approval.get("actorReviewReference") == actor_ref, "AUDIT_ACTOR_REFERENCE_MISMATCH")
    plan = json.loads(plan_bytes)
    correlation = str(uuid.uuid4())
    session = open_verified(payload)
    try:
        committed = execute(session, plan, actor, reference, correlation=correlation)
    finally:
        session.close()
    try:
        verifier = open_verified(payload)
        try:
            verify_committed(verifier, plan, actor, reference, correlation)
        finally:
            verifier.close()
    except Exception:
        raise GuardRejected("COMMITTED_POSTCHECK_FAILED_DO_NOT_RETRY") from None
    print(committed)
    print("VERIFIED_HRADMIN_43_MANAGER_6_EMPLOYEE_8_AUDIT_5")


if __name__ == "__main__":
    try:
        main()
    except GuardRejected as exc:
        print("ACTIVATION_STOPPED " + str(exc))
        sys.exit(1)
    except Exception as exc:
        print("ACTIVATION_STOPPED " + type(exc).__name__ + " MYSQL_CODE=" + str(getattr(exc, "code", 0)))
        sys.exit(1)
