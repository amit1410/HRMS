using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HRMS.Infrastructure.Persistence.Migrations;

public partial class AddLeaveWorkflowApplicability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ApplicabilityJson", table: "LeaveWorkflowVersions", type: "nvarchar(max)", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "Priority", table: "LeaveWorkflowAssignments", type: "int", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>(
            name: "Slot", table: "LeaveWorkflowAssignments", type: "nvarchar(40)",
            maxLength: 40, nullable: false, defaultValue: "");

        migrationBuilder.DropIndex("IX_LeaveWorkflowAssignments_TenantId_Target_TargetId", "LeaveWorkflowAssignments");
        migrationBuilder.CreateIndex(
            name: "IX_LeaveWorkflowAssignments_TenantId_Target_TargetId_Slot", table: "LeaveWorkflowAssignments",
            columns: new[] { "TenantId", "Target", "TargetId", "Slot" }, unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Guard the published configuration before changing the legacy target constraint.
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM LeaveWorkflowVersions WHERE ApplicabilityJson IS NOT NULL)
                OR EXISTS (SELECT 1 FROM LeaveWorkflowAssignments WHERE Slot <> '' OR Priority <> 0)
                THROW 50001, 'Workflow applicability configuration would be lost by downgrading.', 1;
            """);
        migrationBuilder.CreateIndex(
            name: "IX_LeaveWorkflowAssignments_TenantId_Target_TargetId", table: "LeaveWorkflowAssignments",
            columns: new[] { "TenantId", "Target", "TargetId" }, unique: true);
        migrationBuilder.DropIndex("IX_LeaveWorkflowAssignments_TenantId_Target_TargetId_Slot", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("Slot", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("Priority", "LeaveWorkflowAssignments");
        migrationBuilder.DropColumn("ApplicabilityJson", "LeaveWorkflowVersions");
    }
}
