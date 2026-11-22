using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Update;

namespace HRMS.Infrastructure.Persistence;

internal sealed class SqlServerTenantMigrationsSqlGenerator(
    MigrationsSqlGeneratorDependencies dependencies,
    ICommandBatchPreparer commandBatchPreparer)
    : SqlServerMigrationsSqlGenerator(dependencies, commandBatchPreparer)
{
    protected override void ForeignKeyConstraint(
        AddForeignKeyOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        // The historical SQL Server migration specifies SET NULL here. SQL Server rejects it
        // alongside both tenant cascades. Keep the migration ID and source intact and emit the
        // same non-cascading FK as the current SQL Server model when replaying the old DDL.
        if (operation.Name == "FK_WelcomeInvitationAttempts_WelcomeInvitationBatches_BatchId" &&
            operation.Table == "WelcomeInvitationAttempts" && operation.PrincipalTable == "WelcomeInvitationBatches" &&
            operation.OnDelete == ReferentialAction.SetNull)
        {
            operation = new AddForeignKeyOperation
            {
                Name = operation.Name,
                Schema = operation.Schema,
                Table = operation.Table,
                Columns = operation.Columns,
                PrincipalSchema = operation.PrincipalSchema,
                PrincipalTable = operation.PrincipalTable,
                PrincipalColumns = operation.PrincipalColumns,
                OnUpdate = operation.OnUpdate,
                OnDelete = ReferentialAction.NoAction
            };
        }

        base.ForeignKeyConstraint(operation, model, builder);
    }
}
