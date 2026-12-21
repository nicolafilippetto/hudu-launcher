using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Launcher.Server.Data.Migrations;

/// <inheritdoc />
public partial class GroupLayouts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "LayoutMode",
            table: "UserGroups",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.CreateTable(
            name: "GroupLayouts",
            columns: table => new
            {
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                LayoutId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GroupLayouts", x => new { x.GroupId, x.LayoutId });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "GroupLayouts");

        migrationBuilder.DropColumn(
            name: "LayoutMode",
            table: "UserGroups");
    }
}
