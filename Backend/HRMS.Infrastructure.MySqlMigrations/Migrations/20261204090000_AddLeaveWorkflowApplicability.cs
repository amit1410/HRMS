using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HRMS.Infrastructure.MySqlMigrations.Migrations;

public partial class AddLeaveWorkflowApplicability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ApplicabilityJson", table: "LeaveWorkflowVersions", type: "longtext", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "Priority", table: "LeaveWorkflowAssignments", type: "int", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>(
            name: "Slot", table: "LeaveWorkflowAssignments", type: "varchar(40)",
            maxLength: 40, nullable: false, defaultValue: "");

        migrationBuilder.DropIndex("IX_LeaveWorkflowAssignments_TenantId_Target_TargetId", "LeaveWorkflowAssignments");
        migrationBuilder.CreateIndex(
            name: "IX_LeaveWorkflowAssignments_TenantId_Target_TargetId_Slot", table: "LeaveWorkflowAssignments",
            columns: new[] { "TenantId", "Target", "TargetId", "Slot" }, unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Guard the published configuration before changing the legacy target constraint.
        migrationBuilder.Sql("ALTER TABLE LeaveWorkflowVersions ADD CONSTRAINT CK_LeaveWorkflowVersions_LegacyScope CHECK (ApplicabilityJson IS NULL)");
        migrationBuilder.Sql("ALTER TABLE LeaveWorkflowVersions DROP CHECK CK_LeaveWorkflowVersions_LegacyScope");
        migrationBuilder.Sql("ALTER TABLE LeaveWorkflowAssignments ADD CONSTRAINT CK_LeaveWorkflowAssignments_LegacySlot CHECK (Slot = '' AND Priority = 0)");
        migrationBuilder.Sql("ALTER TABLE LeaveWorkflowAssignments DROP CHECK CK_LeaveWorkflowAssignments_LegacySlot");
        migrationBuilder.CreateIndex(
            name: "IX_LeaveWorkflowAssignments_TenantId_Target_TargetId", table: "LeaveWorkflowAssignments",
            columns: new[] { "TenantId", "Target", "TargetId" }, unique: true);
        migrationBuilder.DropIndex("IX_LeaveWorkflowAssignments_TenantId_Target_TargetId_Slot", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("Slot", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("Priority", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("ApplicabilityJson", "LeaveWorkflowVersions");
    }
}
