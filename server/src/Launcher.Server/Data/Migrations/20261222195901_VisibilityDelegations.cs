using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Launcher.Server.Data.Migrations;

/// <inheritdoc />
public partial class VisibilityDelegations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DelegationCompanies",
            columns: table => new
            {
                DelegationId = table.Column<int>(type: "INTEGER", nullable: false),
                CompanyId = table.Column<int>(type: "INTEGER", nullable: false),
                HiddenByDefault = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DelegationCompanies", x => new { x.DelegationId, x.CompanyId });
            });

        migrationBuilder.CreateTable(
            name: "DelegationGroups",
            columns: table => new
            {
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                DelegationId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DelegationGroups", x => x.GroupId);
            });

        migrationBuilder.CreateTable(
            name: "Delegations",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                ManagerGroupId = table.Column<int>(type: "INTEGER", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Delegations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "GroupAssetRules",
            columns: table => new
            {
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                Visible = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GroupAssetRules", x => new { x.GroupId, x.AssetId });
            });

        migrationBuilder.CreateIndex(
            name: "IX_DelegationGroups_DelegationId",
            table: "DelegationGroups",
            column: "DelegationId");

        migrationBuilder.CreateIndex(
            name: "IX_Delegations_ManagerGroupId",
            table: "Delegations",
            column: "ManagerGroupId");

        migrationBuilder.CreateIndex(
            name: "IX_Delegations_Name",
            table: "Delegations",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DelegationCompanies");

        migrationBuilder.DropTable(
            name: "DelegationGroups");

        migrationBuilder.DropTable(
            name: "Delegations");

        migrationBuilder.DropTable(
            name: "GroupAssetRules");
    }
}
