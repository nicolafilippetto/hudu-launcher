using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Launcher.Server.Data.Migrations;

/// <inheritdoc />
public partial class Groups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "GroupId",
            table: "PortalUsers",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "GroupCompanies",
            columns: table => new
            {
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                CompanyId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GroupCompanies", x => new { x.GroupId, x.CompanyId });
            });

        migrationBuilder.CreateTable(
            name: "UserGroups",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Mode = table.Column<int>(type: "INTEGER", nullable: false),
                IsDefault = table.Column<bool>(type: "INTEGER", nullable: false),
                CanEditConnections = table.Column<bool>(type: "INTEGER", nullable: false),
                CanOpenInHudu = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserGroups", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PortalUsers_GroupId",
            table: "PortalUsers",
            column: "GroupId");

        migrationBuilder.CreateIndex(
            name: "IX_UserGroups_Name",
            table: "UserGroups",
            column: "Name",
            unique: true);

        // Gruppo predefinito: elenco dei negati vuoto, cioè tutti i clienti e tutti i permessi.
        // Tutti i tecnici già approvati ci entrano: per loro non cambia nulla.
        var now = DateTimeOffset.UtcNow.UtcTicks;
        migrationBuilder.InsertData(
            table: "UserGroups",
            columns: ["Id", "Name", "Mode", "IsDefault", "CanEditConnections", "CanOpenInHudu", "CreatedAt", "UpdatedAt", "UpdatedBy"],
            values: [1, "Default", 0, true, true, true, now, now, "aggiornamento"]);
        migrationBuilder.Sql("UPDATE PortalUsers SET GroupId = 1 WHERE IsAdmin = 0;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "GroupCompanies");

        migrationBuilder.DropTable(
            name: "UserGroups");

        migrationBuilder.DropIndex(
            name: "IX_PortalUsers_GroupId",
            table: "PortalUsers");

        migrationBuilder.DropColumn(
            name: "GroupId",
            table: "PortalUsers");
    }
}
