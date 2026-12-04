"""Guarded administration for the exact ANEVRA01 reader."""

import hashlib
import json
import re
import sys


UUID = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222"
PORT = 54198
LOGIN = "anevra_recovery_readonly"
EFFECTIVE_ACCOUNT = LOGIN + "@127.0.0.1"
ACCOUNT = "'anevra_recovery_readonly'@'127.0.0.1'"
CATALOG = "hrms_catalog_anevra01_recovery"
TENANT = "hrms_anevra01"
TENANT_ID = "f92b6b9a-512a-42b2-b653-907cc2c1f70e"
FINAL_MIGRATION = "20261013133934_AddWelcomeInvitationOutboxProcessing"
PLUGIN = "caching_sha2_password"


class GuardRejected(Exception):
    pass


def require(condition, marker):
    if not condition:
        raise GuardRejected(marker)


def rows(session, query, parameters=()):
    return [tuple(row) for row in session.run_sql(query, list(parameters)).fetch_all()]


def one(session, query, parameters=()):
    result = rows(session, query, parameters)
    require(len(result) == 1, "UNEXPECTED_RESULT")
    return result[0]


def connect(username, password, ca, schema=None):
    options = {"host": "127.0.0.1", "port": PORT, "user": username, "password": password,
               "ssl-mode": "VERIFY_CA", "ssl-ca": ca}
    if schema:
        options["schema"] = schema
    return mysql.get_session(options)


def verify_session(session, account, schema=None):
    require(one(session, "SELECT @@server_uuid, @@port, CURRENT_USER(), DATABASE(), CURRENT_ROLE()")
            == (UUID, PORT, account, schema, "NONE"), "SERVER_OR_ACCOUNT_MISMATCH")
    cipher = one(session, "SHOW SESSION STATUS LIKE 'Ssl_cipher'")[1]
    require(bool(cipher), "TLS_NOT_NEGOTIATED")
    return cipher


def quoted(value):
    return chr(96) + value + chr(96)


def verify_admin(session):
    cipher = verify_session(session, "root@localhost")
    require(one(session, "SELECT COUNT(*) FROM information_schema.USER_PRIVILEGES "
                "WHERE GRANTEE=? AND PRIVILEGE_TYPE='CREATE USER'", ("'root'@'localhost'",))[0] == 1,
            "ROOT_ALTER_USER_PRIVILEGE_NOT_PROVEN")
    settings = one(session, """
        SELECT VERSION(), @@global.require_secure_transport, @@global.log_raw, @@global.mandatory_roles,
               @@global.read_only, @@global.super_read_only, @@global.general_log, @@global.slow_query_log,
               @@global.log_bin, @@global.partial_revokes, (SELECT COUNT(*) FROM mysql.component)
    """)
    plugins = rows(session, """
        SELECT PLUGIN_NAME, PLUGIN_VERSION, PLUGIN_TYPE_VERSION, PLUGIN_LIBRARY
        FROM information_schema.PLUGINS WHERE PLUGIN_TYPE='AUDIT' AND PLUGIN_STATUS='ACTIVE' ORDER BY PLUGIN_NAME
    """)
    require(settings[:6] == ("8.0.46", 1, 0, "", 0, 0) and settings[10] == 0
            and plugins == [("mysqlx_cache_cleaner", "1.0", "4.1", None),
                            ("sha2_cache_cleaner", "1.0", "4.1", None)], "AUDIT_OR_SERVER_SETTINGS_CHANGED")
    statement_history_long = one(session, "SELECT ENABLED FROM performance_schema.setup_consumers "
                                 "WHERE NAME='events_statements_history_long'")[0]
    return {"cipher": cipher, "admin": "root@localhost", "alterUserPrivilege": True,
            "generalLog": settings[6], "slowLog": settings[7], "binaryLog": settings[8],
            "crossSessionStatementHistory": statement_history_long,
            "partialRevokes": settings[9], "auditPlugins": [row[0] for row in plugins]}


def account_state(session, partial_revokes):
    status = one(session, """
        SELECT Host, plugin, ssl_type, account_locked, password_expired, authentication_string <> '',
               COALESCE(JSON_CONTAINS_PATH(User_attributes,'one','$.additional_password'),0),
               COALESCE(JSON_CONTAINS_PATH(User_attributes,'one','$.multi_factor_authentication'),0),
               max_questions, max_updates, max_connections, max_user_connections,
               CONVERT(HEX(authentication_string) USING ascii) REGEXP '^244124[0-9A-F]{132,190}$'
        FROM mysql.user WHERE User=?
    """, (LOGIN,))
    require(status[:8] == ("127.0.0.1", PLUGIN, "ANY", "N", "N", 1, 0, 0) and status[-1] == 1,
            "READER_ACCOUNT_STATE_CHANGED")
    require(one(session, """
        SELECT (SELECT COUNT(*) FROM mysql.role_edges WHERE TO_USER=? AND TO_HOST='127.0.0.1') +
               (SELECT COUNT(*) FROM mysql.default_roles WHERE USER=? AND HOST='127.0.0.1') +
               (SELECT COUNT(*) FROM mysql.proxies_priv WHERE User=? AND Host='127.0.0.1')
    """, (LOGIN, LOGIN, LOGIN))[0] == 0, "READER_ROLE_OR_PROXY_PRIVILEGE")
    grantee = quoted(LOGIN) + "@" + quoted("127.0.0.1")
    grant_rows = sorted(row[0] for row in rows(session, "SHOW GRANTS FOR " + ACCOUNT))
    schemas = [TENANT, CATALOG] if partial_revokes else [name.replace("_", r"\_") for name in (TENANT, CATALOG)]
    expected = sorted(["GRANT USAGE ON *.* TO " + grantee]
                      + ["GRANT SELECT ON " + quoted(name) + ".* TO " + grantee for name in schemas])
    require(grant_rows == expected, "READER_GRANTS_CHANGED")
    return {"account": EFFECTIVE_ACCOUNT, "plugin": status[1], "requireTls": True, "locked": False, "expired": False,
            "primaryPresent": True, "secondaryPresent": False, "limits": list(status[8:-1]), "grants": grant_rows}


def recovery_state(session):
    route = rows(session, "SELECT LOWER(Id),TenantCode,Host,ShardKey,DatabaseProvider,Status FROM "
                 + CATALOG + ".Tenants WHERE Host='anevra01.localhost' OR TenantCode='ANEVRA01'")
    tenant = rows(session, "SELECT LOWER(Id),TenantCode,Host,ShardKey,Status FROM " + TENANT + ".Tenants")
    require(route == [(TENANT_ID, "ANEVRA01", "anevra01.localhost", "anevra01", "MySql", 1)]
            and tenant == [(TENANT_ID, "ANEVRA01", "anevra01.localhost", "anevra01", 1)], "TENANT_ROUTE_CHANGED")
    history = rows(session, "SELECT MigrationId,ProductVersion FROM " + TENANT + ".__EFMigrationsHistory ORDER BY MigrationId")
    employees = rows(session, "SELECT * FROM " + TENANT + ".Employees ORDER BY Id")
    require(len(history) == 92 and history[-1][0] == FINAL_MIGRATION and len(employees) == 5, "RECOVERY_BASELINE_CHANGED")
    return {"migrations": len(history), "finalMigration": history[-1][0], "employees": len(employees),
            "digest": hashlib.sha256(json.dumps([route, tenant, history, employees], default=str).encode()).hexdigest()}


def inspect(session):
    admin = verify_admin(session)
    account = account_state(session, admin["partialRevokes"])
    sessions = one(session, "SELECT COUNT(*) FROM performance_schema.threads WHERE PROCESSLIST_USER=?", (LOGIN,))[0]
    session.run_sql("START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY")
    try:
        state = recovery_state(session)
    finally:
        session.run_sql("ROLLBACK")
    return {"serverUuid": UUID, "port": PORT, "admin": admin, "target": account,
            "readerSessions": sessions, "recovery": state}


def verifier(session):
    value = one(session, "SELECT HEX(authentication_string) FROM mysql.user WHERE User=? AND Host='127.0.0.1'",
                (LOGIN,))[0]
    require(isinstance(value, str) and bool(re.fullmatch(r"244124[0-9A-F]{132,190}", value)),
            "UNEXPECTED_PASSWORD_VERIFIER_FORMAT")
    return value


def require_rotation_safety(baseline):
    admin = baseline["admin"]
    require(not any(admin[key] for key in ("generalLog", "slowLog", "binaryLog"))
            and admin["crossSessionStatementHistory"] == "NO", "ROLLBACK_LOGGING_BASELINE_CHANGED")
    require(baseline["readerSessions"] == 0, "ACTIVE_READER_SESSIONS")


def verify_reader(password, ca):
    for schema in (CATALOG, TENANT):
        reader = connect(LOGIN, password, ca, schema)
        try:
            verify_session(reader, EFFECTIVE_ACCOUNT, schema)
            require(rows(reader, "SELECT LOWER(Id) FROM Tenants WHERE TenantCode='ANEVRA01'") == [(TENANT_ID,)],
                    "READER_TENANT_MISMATCH")
        finally:
            reader.close()


def require_same_state(before, after):
    require(after["target"] == before["target"] and after["recovery"] == before["recovery"],
            "GRANTS_OR_RECOVERY_STATE_CHANGED")


def rotate(session, request, before):
    require_rotation_safety(before)
    require_same_state(request["baseline"], before)
    old_verifier = request["oldVerifier"]
    require(verifier(session) == old_verifier, "ORIGINAL_PASSWORD_CHANGED")
    new_password = request["newPassword"]
    require(re.fullmatch(r"[A-Za-z0-9!@#%^*_.+\-]{24,64}", new_password) is not None, "INVALID_PASSWORD_FORMAT")
    session.run_sql("ALTER USER " + ACCOUNT + " IDENTIFIED WITH " + PLUGIN + " BY ?", [new_password])
    require(verifier(session) != old_verifier, "PASSWORD_VERIFIER_NOT_CHANGED")
    verify_reader(new_password, request["ca"])
    after = inspect(session)
    require_same_state(before, after)
    return {"rotationApplied": True, "newPasswordVerified": True, "baseline": after}


def rollback(session, request, current):
    original = request["baseline"]
    require_rotation_safety(current)
    require(current["target"] == original["target"], "ACCOUNT_CHANGED_DURING_RECOVERY")
    old_verifier = request["oldVerifier"]
    require(isinstance(old_verifier, str) and re.fullmatch(r"244124[0-9A-F]{132,190}", old_verifier),
            "INVALID_PROTECTED_ROLLBACK_VERIFIER")
    if verifier(session) != old_verifier:
        verify_reader(request["newPassword"], request["ca"])
        session.run_sql("ALTER USER " + ACCOUNT + " IDENTIFIED WITH " + PLUGIN + " AS 0x" + old_verifier)
    require(verifier(session) == old_verifier, "ORIGINAL_PASSWORD_NOT_RESTORED")
    require(account_state(session, current["admin"]["partialRevokes"]) == original["target"], "ROLLBACK_ACCOUNT_MISMATCH")
    return {"originalPasswordRestored": True}


def main():
    request = json.load(sys.stdin)
    session = connect("root", request.pop("adminPassword"), request["ca"])
    try:
        mode = request.get("mode", "inspect")
        require(mode in ("inspect", "prepare", "rotate", "rollback", "verify"), "UNSUPPORTED_OPERATION")
        if mode in ("rotate", "rollback"):
            require(one(session, "SELECT GET_LOCK('hrms_anevra01_readonly_password_rotation',0)")[0] == 1,
                    "ROTATION_LOCK_BUSY")
        baseline = inspect(session)
        if mode == "prepare":
            require_rotation_safety(baseline)
            result = {"baseline": baseline, "oldVerifier": verifier(session)}
        elif mode == "rotate":
            result = rotate(session, request, baseline)
        elif mode == "rollback":
            result = rollback(session, request, baseline)
        elif mode == "verify":
            require_same_state(request["baseline"], baseline)
            verify_reader(request["newPassword"], request["ca"])
            result = {"newPasswordVerified": True, "baseline": baseline}
        else:
            result = baseline
        # The PowerShell parent reads this private pipe and protects the prepare receipt with DPAPI.
        print(json.dumps(result, separators=(",", ":")))
    finally:
        session.close()


try:
    main()
except GuardRejected as exc:
    print("ROTATION_STOPPED " + str(exc))
    sys.exit(1)
except Exception as exc:
    code = getattr(exc, "code", 0)
    print("ROTATION_STOPPED MYSQL_" + str(code if isinstance(code, int) else 0))
    sys.exit(1)
