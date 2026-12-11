using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazorWebForms.Infrastructure.SqlServer.Migrations;

[DbContext(typeof(BlazorWebFormsDbContext))]
[Migration("20261211150000_AddWorkflowEvents")]
public partial class AddWorkflowEvents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WorkflowEvents",
            schema: "dbo",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EntryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Trigger = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                OccurredUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                SnapshotJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkflowEvents", x => x.Id);
                table.ForeignKey("FK_WorkflowEvents_Entries_EntryId", x => x.EntryId, "Entries", "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(name: "IX_WorkflowEvents_EntryId", schema: "dbo", table: "WorkflowEvents", column: "EntryId");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "WorkflowEvents", schema: "dbo");
}
