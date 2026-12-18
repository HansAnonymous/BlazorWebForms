using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazorWebForms.Infrastructure.SqlServer.Migrations;

[DbContext(typeof(BlazorWebFormsDbContext))]
[Migration("20261216150000_AddWorkflowConversationMessages")]
public partial class AddWorkflowConversationMessages : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WorkflowConversationMessages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                StageId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                AuthorEmail = table.Column<string>(type: "nvarchar(max)", nullable: false),
                AuthorName = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Body = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkflowConversationMessages", x => x.Id);
                table.ForeignKey("FK_WorkflowConversationMessages_Entries_EntryId", x => x.EntryId, "Entries", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "IX_WorkflowConversationMessages_EntryId_CreatedUtc", table: "WorkflowConversationMessages", columns: new[] { "EntryId", "CreatedUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "WorkflowConversationMessages");
}
