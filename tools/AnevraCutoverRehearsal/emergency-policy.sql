CREATE DEFINER='root'@'localhost' SQL SECURITY DEFINER VIEW anevra_cutover_control.emergency_isolation AS
SELECT
    EXISTS (
        SELECT 1 FROM mysql.user
        WHERE BINARY User = 'anevra_cutover_emergency' AND BINARY Host = '127.0.0.1'
          AND account_locked = 'N' AND ssl_type = 'SPECIFIED'
          AND BINARY x509_issuer = '/CN=MySQL_Server_8.0.46_Auto_Generated_CA_Certificate'
          AND BINARY x509_subject = '/CN=ANEVRA01 Emergency Rollback'
          AND 'N' = ALL (
              SELECT Select_priv UNION ALL SELECT Insert_priv UNION ALL SELECT Update_priv UNION ALL SELECT Delete_priv
              UNION ALL SELECT Create_priv UNION ALL SELECT Drop_priv UNION ALL SELECT Reload_priv UNION ALL SELECT Shutdown_priv
              UNION ALL SELECT Process_priv UNION ALL SELECT File_priv UNION ALL SELECT Grant_priv UNION ALL SELECT References_priv
              UNION ALL SELECT Index_priv UNION ALL SELECT Alter_priv UNION ALL SELECT Show_db_priv UNION ALL SELECT Super_priv
              UNION ALL SELECT Create_tmp_table_priv UNION ALL SELECT Lock_tables_priv UNION ALL SELECT Execute_priv
              UNION ALL SELECT Repl_slave_priv UNION ALL SELECT Repl_client_priv UNION ALL SELECT Create_view_priv
              UNION ALL SELECT Show_view_priv UNION ALL SELECT Create_routine_priv UNION ALL SELECT Alter_routine_priv
              UNION ALL SELECT Create_user_priv UNION ALL SELECT Event_priv UNION ALL SELECT Trigger_priv
              UNION ALL SELECT Create_tablespace_priv UNION ALL SELECT Create_role_priv UNION ALL SELECT Drop_role_priv))
    AND NOT EXISTS (SELECT 1 FROM mysql.global_grants WHERE BINARY User = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.db WHERE BINARY User = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.tables_priv WHERE BINARY User = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.columns_priv WHERE BINARY User = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.proxies_priv WHERE BINARY User = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.role_edges WHERE BINARY TO_USER = 'anevra_cutover_emergency')
    AND NOT EXISTS (SELECT 1 FROM mysql.default_roles WHERE BINARY USER = 'anevra_cutover_emergency')
    AND (SELECT COUNT(*) FROM mysql.procs_priv WHERE BINARY User = 'anevra_cutover_emergency') = 1
    AND EXISTS (
        SELECT 1 FROM mysql.procs_priv
        WHERE BINARY User = 'anevra_cutover_emergency' AND BINARY Host = '127.0.0.1'
          AND Db = 'anevra_cutover_control' AND Routine_name = 'restore_access'
          AND Routine_type = 'PROCEDURE' AND Proc_priv = 'Execute')
    AS Verified;
