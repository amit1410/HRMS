"""Fixed-target MySQL Shell control actions. Credentials arrive only on stdin."""

import datetime
import json
import sys


UUID = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222"
PORT = 54198
HOSTNAME = "DESKTOP-CO7URUL"
APPROVAL = "ANEVRA01-SEPTEMBER-CUTOVER-20261128-04-EAE943"
RESCUE = "anevra_maintenance_recovery"
IST = datetime.timezone(datetime.timedelta(minutes=330))
START = datetime.datetime(2026, 11, 28, 21, 5, tzinfo=IST)
END = datetime.datetime(2026, 11, 28, 22, 5, tzinfo=IST)
LOCK = "hrms-migration:tenant-f92b6b9a-512a-42b2-b653-907cc2c1f70e"
ROOT = "'root'@'localhost'"
SCHEMA = "anevra_cutover_control"
BACKUP_GRANTS = {
    "GRANT USAGE ON *.* TO `anevra_recovery_readonly`@`127.0.0.1`",
    r"GRANT SELECT ON `hrms\_anevra01`.* TO `anevra_recovery_readonly`@`127.0.0.1`",
    r"GRANT SELECT ON `hrms\_catalog\_anevra01\_recovery`.* TO `anevra_recovery_readonly`@`127.0.0.1`",
}
RESCUE_GRANTS = {
    "GRANT USAGE ON *.* TO `anevra_maintenance_recovery`@`127.0.0.1`",
    "GRANT EXECUTE ON PROCEDURE `anevra_cutover_control`.`restore_root_quota` TO `anevra_maintenance_recovery`@`127.0.0.1`",
}


def require(condition):
    if not condition:
        raise ValueError("Cutover guard rejected the selected step")


def window():
    require(START <= datetime.datetime.now(IST) < END)


def scalar(session, query):
    return session.run_sql(query).fetch_one()[0]


def rows(session, query):
    return [tuple(row) for row in session.run_sql(query).fetch_all()]


def connect(user, password, ca):
    session = mysql.get_session({"host": "127.0.0.1", "port": PORT, "user": user,
                                 "password": password, "ssl-mode": "VERIFY_CA", "ssl-ca": ca})
    try:
        account = "root@localhost" if user == "root" else RESCUE + "@127.0.0.1"
        require(rows(session, "SELECT @@server_uuid,@@port,@@hostname,@@require_secure_transport,CURRENT_USER()")
                == [(UUID, PORT, HOSTNAME, 1, account)])
        return session
    except Exception:
        session.close()
        raise


def audit(session):
    require(rows(session, "SELECT VERSION(),@@global.log_raw,@@global.mandatory_roles,"
                 "(SELECT COUNT(*) FROM mysql.component)") == [("8.0.46", 0, "", 0)])
    require(rows(session, "SELECT PLUGIN_NAME,PLUGIN_VERSION,PLUGIN_TYPE_VERSION,PLUGIN_LIBRARY "
                 "FROM information_schema.PLUGINS WHERE PLUGIN_TYPE='AUDIT' AND PLUGIN_STATUS='ACTIVE' ORDER BY PLUGIN_NAME")
            == [("mysqlx_cache_cleaner", "1.0", "4.1", None), ("sha2_cache_cleaner", "1.0", "4.1", None)])


def history(session, expected):
    require([row[0] for row in rows(session, "SELECT MigrationId FROM hrms_anevra01.__EFMigrationsHistory ORDER BY MigrationId")]
            == expected)
    require(scalar(session, "SELECT COUNT(*) FROM hrms_anevra01.Employees") == 5)
    require(rows(session, "SELECT LOWER(Id),TenantCode,Host,ShardKey,Status,DatabaseProvider "
                 "FROM hrms_catalog_anevra01_recovery.Tenants WHERE TenantCode='ANEVRA01' OR Host='anevra01.localhost' "
                 "OR Id='f92b6b9a-512a-42b2-b653-907cc2c1f70e'")
            == [("f92b6b9a-512a-42b2-b653-907cc2c1f70e", "ANEVRA01", "anevra01.localhost", "anevra01", 1, "MySql")])


def protection(session, quota, has_rescue):
    expected = [("anevra_recovery_readonly", "127.0.0.1", 0), ("root", "localhost", quota)]
    if has_rescue:
        expected.insert(0, (RESCUE, "127.0.0.1", 0))
    require(rows(session, "SELECT User,Host,max_user_connections FROM mysql.user WHERE account_locked='N' ORDER BY User,Host") == expected)
    require({row[0] for row in rows(session, "SHOW GRANTS FOR 'anevra_recovery_readonly'@'127.0.0.1'")} == BACKUP_GRANTS)
    require(rows(session, "SELECT @@global.bind_address,COALESCE(@@global.admin_address,''),@@global.named_pipe,"
                 "@@global.shared_memory,@@global.event_scheduler,@@global.read_only,@@global.super_read_only,"
                 "@@global.offline_mode,@@global.max_user_connections,@@global.partial_revokes,"
                 "@@global.activate_all_roles_on_login,@@global.performance_schema")
            == [("127.0.0.1", "", 0, 0, "OFF", 0, 0, 0, 0, 0, 0, 1)])
    require(scalar(session, "SELECT COUNT(*) FROM performance_schema.replication_connection_status") == 0)
    require(scalar(session, "SELECT COUNT(*) FROM performance_schema.replication_applier_status") == 0)
    require(scalar(session, "SELECT COUNT(*) FROM information_schema.PLUGINS "
                   "WHERE PLUGIN_NAME IN ('group_replication','mysqlx') AND PLUGIN_STATUS='ACTIVE'") == 0)
    require(scalar(session, "SELECT COUNT(*) FROM performance_schema.threads WHERE TYPE='FOREGROUND' "
                   "AND PROCESSLIST_ID<>CONNECTION_ID() AND PROCESSLIST_USER IS NOT NULL") == 0)
    require(scalar(session, "SELECT COUNT(*) FROM information_schema.innodb_trx "
                   "WHERE trx_mysql_thread_id<>CONNECTION_ID() AND trx_rows_modified>0") == 0)
    require(not rows(session, "XA RECOVER"))
    require(session.run_sql("SELECT IS_FREE_LOCK(?)", [LOCK]).fetch_one()[0] == 1)


def verify_emergency(root, expected_body):
    require(rows(root, "SELECT Host,account_locked,ssl_type,plugin,max_user_connections "
                       "FROM mysql.user WHERE User='anevra_maintenance_recovery'")
            == [("127.0.0.1", "N", "ANY", "caching_sha2_password", 0)])
    require({row[0] for row in rows(root, "SHOW GRANTS FOR 'anevra_maintenance_recovery'@'127.0.0.1'")} == RESCUE_GRANTS)
    routine = rows(root, "SELECT DEFINER,SECURITY_TYPE,ROUTINE_TYPE,ROUTINE_DEFINITION FROM information_schema.ROUTINES "
                        "WHERE ROUTINE_SCHEMA='anevra_cutover_control' AND ROUTINE_NAME='restore_root_quota'")
    require(len(routine) == 1 and routine[0][:3] == ("root@localhost", "DEFINER", "PROCEDURE")
            and routine[0][3].replace("\r\n", "\n").strip() == expected_body.replace("\r\n", "\n").strip())
    require(rows(root, "SELECT ORDINAL_POSITION,PARAMETER_MODE,PARAMETER_NAME,DATA_TYPE,DTD_IDENTIFIER "
                       "FROM information_schema.PARAMETERS WHERE SPECIFIC_SCHEMA='anevra_cutover_control' "
                       "AND SPECIFIC_NAME='restore_root_quota'") == [(1, "IN", "probe_only", "tinyint", "tinyint(1)")])


stage = "input"
try:
    mode = sys.argv[1]
    data = json.load(sys.stdin)
    require(data["approval"] == APPROVAL and mode in {"preflight", "activate", "verify-complete", "recover"})
    if mode in {"preflight", "activate"}:
        window()
    ca = data["ca"]
    if mode == "recover":
        stage = "independent emergency rollback"
        emergency = connect(RESCUE, data["emergency"], ca)
        try:
            require(scalar(emergency, "CALL anevra_cutover_control.restore_root_quota(FALSE)") == "QUOTA_RESTORED")
        finally:
            emergency.close()
        print("QUOTA_RESTORED")
    else:
        stage = "root connection"
        root = connect("root", data["root"], ca)
        try:
            stage = "live identity and baseline"
            audit(root)
            if mode == "verify-complete":
                history(root, data["finalHistory"])
                require(scalar(root, "SELECT max_user_connections FROM mysql.user WHERE User='root' AND Host='localhost'") == 0)
                print("LIVE_VERIFIED 92 5 0")
            else:
                history(root, data["startingHistory"])
                protection(root, quota=0, has_rescue=True)
                stage = "existing emergency account and procedure"
                verify_emergency(root, data["rollbackBody"])
                emergency = connect(RESCUE, data["emergency"], ca)
                try:
                    require(emergency.run_sql("SELECT IS_FREE_LOCK(?)", [LOCK]).fetch_one()[0] == 1)
                    if mode == "activate":
                        require(scalar(emergency, "CALL anevra_cutover_control.restore_root_quota(TRUE)") == "PROBE_OK")
                finally:
                    emergency.close()
                if mode == "preflight":
                    print("PREFLIGHT_OK 22 5 0")
                else:
                    print("EMERGENCY_OK", flush=True)
                    stage = "quota activation"
                    protection(root, quota=0, has_rescue=True)
                    window()
                    root.run_sql("ALTER USER " + ROOT + " WITH MAX_USER_CONNECTIONS 1")
                    print("QUOTA_APPLIED", flush=True)
        finally:
            root.close()

        if mode == "activate":
            stage = "independent proof of sole administrator slot"
            window()
            root = connect("root", data["root"], ca)
            try:
                require(scalar(root, "SELECT @@session.max_user_connections") == 1)
                protection(root, quota=1, has_rescue=True)
                try:
                    duplicate = connect("root", data["root"], ca)
                except Exception as exc:
                    require(getattr(exc, "code", None) == 1226)
                else:
                    duplicate.close()
                    raise ValueError("A second administrator connection was admitted")
                print("EXCLUSIVE_ROOT_OK")
            finally:
                root.close()
except Exception as exc:
    print("CONTROL_FAILURE:%s:%s:%s" % (stage, type(exc).__name__, getattr(exc, "code", 0)))
    sys.exit(1)
