using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HRMS.Infrastructure.MySqlMigrations.Migrations;

[DbContext(typeof(HrmsDbContext))]
[Migration("20261202223700_AddLeaveApplicabilitySelectionGroups")]
public sealed class AddLeaveApplicabilitySelectionGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<Guid>("SelectionGroupId", "LeavePolicyApplicabilitySets", type: "char(36)", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Dropping the selection group key would change how multi-select policies match employees.");
}
