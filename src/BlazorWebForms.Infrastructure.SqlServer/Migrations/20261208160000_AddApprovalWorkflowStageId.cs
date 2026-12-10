using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazorWebForms.Infrastructure.SqlServer.Migrations;

[DbContext(typeof(BlazorWebFormsDbContext))]
[Migration("20261208160000_AddApprovalWorkflowStageId")]
public partial class AddApprovalWorkflowStageId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "WorkflowStageId",
            table: "ApprovalSteps",
            type: "nvarchar(max)",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "WorkflowStageId", table: "ApprovalSteps");
    }
}
