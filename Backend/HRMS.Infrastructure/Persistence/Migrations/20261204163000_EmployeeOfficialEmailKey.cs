using HRMS.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HRMS.Infrastructure.Persistence.Migrations;

[DbContext(typeof(HrmsDbContext))]
[Migration("20261204163000_EmployeeOfficialEmailKey")]
public sealed class EmployeeOfficialEmailKey : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("OfficialEmailKey", "Employees", type: "nvarchar(256)", maxLength: 256, nullable: true);
        migrationBuilder.Sql("UPDATE Employees SET OfficialEmailKey = LOWER(TRIM(Email))");
        migrationBuilder.CreateIndex("IX_Employees_TenantId_OfficialEmailKey", "Employees",
            new[] { "TenantId", "OfficialEmailKey" }, unique: true, filter: "[OfficialEmailKey] IS NOT NULL");
        migrationBuilder.DropIndex("IX_Employees_TenantId_Email", "Employees");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Re-establish the old constraint first. Existing shared contacts must be resolved before rollback.
        migrationBuilder.CreateIndex("IX_Employees_TenantId_Email", "Employees", new[] { "TenantId", "Email" }, unique: true);
        migrationBuilder.DropIndex("IX_Employees_TenantId_OfficialEmailKey", "Employees");
        migrationBuilder.DropColumn("OfficialEmailKey", "Employees");
    }
}
