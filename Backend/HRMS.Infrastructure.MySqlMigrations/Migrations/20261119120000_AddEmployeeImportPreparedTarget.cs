using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HRMS.Infrastructure.MySqlMigrations.Migrations;

[DbContext(typeof(HrmsDbContext))]
[Migration("20261119120000_AddEmployeeImportPreparedTarget")]
public partial class AddEmployeeImportPreparedTarget : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<Guid>(
            name: "PreparedTargetEmployeeId",
            table: "EmployeeImportRows",
            type: "char(36)",
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "PreparedTargetEmployeeId", table: "EmployeeImportRows");
}
