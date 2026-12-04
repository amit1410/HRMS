# MySQL-only Development runtime

Development is explicitly configured with `Database:CatalogProvider=MySql`. It does not use the SQL Server
catalog, shared SQL Server tenant fallback, or demo tenant startup seeding. The catalog is `hrms_catalog`; every
MySQL tenant is `hrms_<shardKey>`.

## Local configuration

Keep credentials outside Git. In the PowerShell session used to start the API, provide these exact environment
variables (the double underscore maps to `:` in .NET configuration):

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
$env:Database__CatalogProvider = 'MySql'
$env:ConnectionStrings__Catalog = 'Server=127.0.0.1;Port=3306;Database=hrms_catalog;User ID=<local-user>;Password=<local-password>;'
$env:Sharding__MySqlConnectionStringTemplate = 'Server=127.0.0.1;Port=3306;Database=hrms_{shardKey};User ID=<local-user>;Password=<local-password>;'
```

Use a local secret manager or replace the placeholders only in the current shell/session. Do not put the values in
`appsettings*.json`, scripts committed to Git, or command-line arguments. The checked-in Development settings leave
both connection-string values empty so startup fails closed when the required local configuration is missing.

Create the catalog database without putting the password in shell history:

```powershell
.\tools\Initialize-MySqlDevelopment.ps1 -MySqlHost 127.0.0.1 -MySqlPort 3306 -MySqlUser <local-user>
```

Start the API once the variables are set. Its normal Development initializer applies the complete MySQL catalog
migration chain and seeds only platform reference identity data; it does not create DEMO01 or DEMO02:

```powershell
dotnet run --project Backend/HRMS.API
```

The catalog migration history table is `__EFMigrationsHistory` and must contain, in order:

1. `20260905181639_InitialMySqlCatalogSchema`
2. `20260906130913_AddPlatformIdentity`

The resulting catalog tables are `Tenants`, `TenantBranding`, `PlatformUsers`, `PlatformRoles`,
`PlatformPermissions`, `PlatformUserRoles`, `PlatformRolePermissions`, and `PlatformRefreshTokens`.

## Bootstrap and onboarding

After the API initializer has completed and the catalog still has zero tenant rows, bootstrap the platform admin.
The password is entered interactively and is never a command-line argument or log value:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project tools/PlatformAdminBootstrap -- --confirm-platform-bootstrap
```

For dashboard onboarding, provide `TenantProvisioning:MySqlUser` and `TenantProvisioning:MySqlPassword`
through the deployment's secret provider. Configure CA-verified MySQL connections for the catalog and
`Sharding:ManagedMySqlConnectionStringTemplate`. The managed template uses the runtime account, with a
database name formed from a dedicated prefix followed by `{shardKey}`. Before enabling it on an existing
catalog, inventory the existing MySQL keys in `Sharding:LegacyMySqlShardKeys` so they continue using
`Sharding:MySqlConnectionStringTemplate`.

The provisioning account needs `SELECT`, `INSERT`, and `UPDATE (Status, ModifiedDate)` on catalog
`Tenants`, plus `SELECT` and `INSERT` on catalog `TenantBranding`. Scope its schema and migration
privileges to the managed database prefix. Give the runtime account application read and write access
on that prefix. It continues to use the existing catalog and legacy shard grants. MySQL 8.0 supports
such prefix grants when `partial_revokes` is disabled. This grant syntax is deprecated and must be
reviewed before a MySQL upgrade. See the [MySQL privilege reference](https://dev.mysql.com/doc/refman/8.0/en/partial-revokes.html).

For the local recovery instance on port 54198, run `tools/Initialize-AnevraLocalTenantProvisioning.ps1`
once under the normal Windows account. It checks the server UUID, CA and WEB2 state, then stores the
provisioning credential in the user's DPAPI profile. The normal `tools/Start-AnevraLocalQaApi.ps1 -Runtime`
launcher loads that profile at startup. Existing shards stay on their legacy route. New shards use
`hrms_managed_<shardKey>`.

Open the platform UI at `http://platform.localhost:5173`, sign in with that administrator, and choose
MySQL in Create Tenant. The API registers the catalog row as Inactive, migrates and seeds the shard,
creates the initial TenantAdmin, and activates both copies. Retry Provisioning can resume an Inactive
tenant when the existing shard's owner and migration history can be verified. An unrelated or
unverifiable shard requires operator inspection.

The frontend runs with:

```powershell
cd Frontend/HRMS.Web
npm run dev
```

## Cleanup before first onboarding

Verify the databases are obsolete and no active catalog row references them, then run these commands manually from a
MySQL client. They are intentionally not part of application startup:

```sql
DROP DATABASE IF EXISTS hrms_anevratechnologies;
DROP DATABASE IF EXISTS hrms_mysqladapter_test_20260905;
DROP DATABASE IF EXISTS hrms_mysqlcatalogadapter_test_20260906;
DROP DATABASE IF EXISTS hrms_platformcatalog_rehearsal_20260906;
DROP DATABASE IF EXISTS hrms_platformcatalog_rehearsal_20260906_r2;
DROP DATABASE IF EXISTS hrms_platformcatalog_rehearsal_20260906_r3;
```

Do not drop `hrms_catalog` or MySQL system/sample databases (`information_schema`, `mysql`,
`performance_schema`, `sys`, `sakila`, `world`). SQL Server HRMS databases used by provider tests can remain until
the SQL Server-off acceptance has passed; they must not be referenced by Development configuration.
