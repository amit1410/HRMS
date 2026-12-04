using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HRMS.Infrastructure.MySqlMigrations.Migrations
{
    /// <inheritdoc />
    public partial class AddLeaveApprovalWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LeaveWorkflowAudits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<Guid>(type: "char(36)", nullable: false),
                    RequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Action = table.Column<string>(type: "varchar(30)", maxLength: 30, nullable: false),
                    Reason = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Before = table.Column<string>(type: "longtext", nullable: false),
                    After = table.Column<string>(type: "longtext", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    CreatedDate = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ModifiedDate = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveWorkflowAudits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LeaveWorkflowAudits_LeaveRequests_TenantId_RequestId",
                        columns: x => new { x.TenantId, x.RequestId },
                        principalTable: "LeaveRequests",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "LeaveWorkflowVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Code = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "varchar(120)", maxLength: 120, nullable: false),
                    VersionNumber = table.Column<int>(type: "int", nullable: false),
                    Sequence = table.Column<string>(type: "varchar(180)", maxLength: 180, nullable: false),
                    PublishedByUserId = table.Column<Guid>(type: "char(36)", nullable: false),
                    CreatedDate = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ModifiedDate = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveWorkflowVersions", x => x.Id);
                    table.UniqueConstraint("AK_LeaveWorkflowVersions_TenantId_Id", x => new { x.TenantId, x.Id });
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "LeaveRequestApprovalSteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<Guid>(type: "char(36)", nullable: false),
                    RequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                    VersionId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ApproverUserId = table.Column<Guid>(type: "char(36)", nullable: true),
                    ApproverEmployeeId = table.Column<Guid>(type: "char(36)", nullable: true),
                    Issue = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    ActivatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    DecidedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    DecidedByUserId = table.Column<Guid>(type: "char(36)", nullable: true),
                    Reason = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: true),
                    CreatedDate = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ModifiedDate = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveRequestApprovalSteps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LeaveRequestApprovalSteps_LeaveRequests_TenantId_RequestId",
                        columns: x => new { x.TenantId, x.RequestId },
                        principalTable: "LeaveRequests",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LeaveRequestApprovalSteps_LeaveWorkflowVersions_TenantId_Ver~",
                        columns: x => new { x.TenantId, x.VersionId },
                        principalTable: "LeaveWorkflowVersions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "LeaveWorkflowAssignments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    TenantId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Target = table.Column<int>(type: "int", nullable: false),
                    TargetId = table.Column<Guid>(type: "char(36)", nullable: false),
                    VersionId = table.Column<Guid>(type: "char(36)", nullable: false),
                    CreatedDate = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ModifiedDate = table.Column<DateTime>(type: "datetime(6)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveWorkflowAssignments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LeaveWorkflowAssignments_LeaveWorkflowVersions_TenantId_Vers~",
                        columns: x => new { x.TenantId, x.VersionId },
                        principalTable: "LeaveWorkflowVersions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_LeaveRequestApprovalSteps_TenantId_ApproverUserId_Status_Req~",
                table: "LeaveRequestApprovalSteps",
                columns: new[] { "TenantId", "ApproverUserId", "Status", "RequestId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveRequestApprovalSteps_TenantId_RequestId_Position",
                table: "LeaveRequestApprovalSteps",
                columns: new[] { "TenantId", "RequestId", "Position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeaveRequestApprovalSteps_TenantId_VersionId",
                table: "LeaveRequestApprovalSteps",
                columns: new[] { "TenantId", "VersionId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveWorkflowAssignments_TenantId_Target_TargetId",
                table: "LeaveWorkflowAssignments",
                columns: new[] { "TenantId", "Target", "TargetId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeaveWorkflowAssignments_TenantId_VersionId",
                table: "LeaveWorkflowAssignments",
                columns: new[] { "TenantId", "VersionId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveWorkflowAudits_TenantId_RequestId_OccurredAtUtc",
                table: "LeaveWorkflowAudits",
                columns: new[] { "TenantId", "RequestId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveWorkflowVersions_TenantId_Code_VersionNumber",
                table: "LeaveWorkflowVersions",
                columns: new[] { "TenantId", "Code", "VersionNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LeaveRequestApprovalSteps");

            migrationBuilder.DropTable(
                name: "LeaveWorkflowAssignments");

            migrationBuilder.DropTable(
                name: "LeaveWorkflowAudits");

            migrationBuilder.DropTable(
                name: "LeaveWorkflowVersions");
        }
    }
}
