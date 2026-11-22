using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HRMS.Infrastructure.Persistence.Migrations;

[DbContext(typeof(HrmsDbContext))]
[Migration("20261120190000_ReconcileWelcomeInvitationOutboxSql")]
public sealed class ReconcileWelcomeInvitationOutboxSql : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The original SQL Server outbox source has no migration metadata. Some databases
        // may already have equivalent columns, so add only what is missing.
        migrationBuilder.Sql("""
            IF COL_LENGTH(N'WelcomeInvitationBatches', N'CompletedAtUtc') IS NULL
                ALTER TABLE [WelcomeInvitationBatches] ADD [CompletedAtUtc] datetime2 NULL;
            IF COL_LENGTH(N'WelcomeInvitationBatches', N'IdempotencyKey') IS NULL
            BEGIN
                ALTER TABLE [WelcomeInvitationBatches] ADD [IdempotencyKey] nvarchar(128) NOT NULL DEFAULT N'';
                EXEC(N'UPDATE [WelcomeInvitationBatches]
                    SET [IdempotencyKey] = CONCAT(N''legacy-'', CONVERT(nvarchar(36), [Id]))');
            END;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'LastAttemptAtUtc') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [LastAttemptAtUtc] datetime2 NULL;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'LeaseExpiresAtUtc') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [LeaseExpiresAtUtc] datetime2 NULL;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'LeaseId') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [LeaseId] nvarchar(64) NULL;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'MaxAttempts') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [MaxAttempts] int NOT NULL DEFAULT 3;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'NextAttemptAtUtc') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [NextAttemptAtUtc] datetime2 NULL;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'ProcessingStartedAtUtc') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [ProcessingStartedAtUtc] datetime2 NULL;
            IF COL_LENGTH(N'WelcomeInvitationAttempts', N'RetryCount') IS NULL
                ALTER TABLE [WelcomeInvitationAttempts] ADD [RetryCount] int NOT NULL DEFAULT 0;
            """);
        migrationBuilder.Sql("""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'WelcomeInvitationBatches')
                AND name = N'IX_WelcomeInvitationBatches_TenantId_IdempotencyKey')
                CREATE UNIQUE INDEX [IX_WelcomeInvitationBatches_TenantId_IdempotencyKey]
                    ON [WelcomeInvitationBatches] ([TenantId], [IdempotencyKey]);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'WelcomeInvitationAttempts')
                AND name = N'IX_WelcomeInvitationAttempts_Tenant_Status_Next_LeaseExp')
                CREATE INDEX [IX_WelcomeInvitationAttempts_Tenant_Status_Next_LeaseExp]
                    ON [WelcomeInvitationAttempts] ([TenantId], [DeliveryStatus], [NextAttemptAtUtc], [LeaseExpiresAtUtc]);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Keep the existing invitation outbox schema during application rollback.");
}
