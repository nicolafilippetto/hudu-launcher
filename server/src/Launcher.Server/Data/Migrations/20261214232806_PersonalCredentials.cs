using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Launcher.Server.Data.Migrations;

/// <inheritdoc />
public partial class PersonalCredentials : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PersonalCredentialCompanies",
            columns: table => new
            {
                CredentialId = table.Column<int>(type: "INTEGER", nullable: false),
                CompanyId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalCredentialCompanies", x => new { x.CredentialId, x.CompanyId });
            });

        migrationBuilder.CreateTable(
            name: "PersonalCredentialEntries",
            columns: table => new
            {
                CredentialId = table.Column<int>(type: "INTEGER", nullable: false),
                UserEmail = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                HasOtp = table.Column<bool>(type: "INTEGER", nullable: false),
                SavedAt = table.Column<long>(type: "INTEGER", nullable: false),
                ReportedAt = table.Column<long>(type: "INTEGER", nullable: false),
                DeleteRequested = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalCredentialEntries", x => new { x.CredentialId, x.UserEmail });
            });

        migrationBuilder.CreateTable(
            name: "PersonalCredentials",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Label = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedBy = table.Column<string>(type: "TEXT", nullable: true),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalCredentials", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "PersonalVaults",
            columns: table => new
            {
                UserEmail = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                VaultId = table.Column<string>(type: "TEXT", nullable: false),
                ProtectedKey = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                LastSyncAt = table.Column<long>(type: "INTEGER", nullable: true),
                LastSyncMachine = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalVaults", x => x.UserEmail);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PersonalCredentialCompanies_CompanyId",
            table: "PersonalCredentialCompanies",
            column: "CompanyId");

        migrationBuilder.CreateIndex(
            name: "IX_PersonalCredentialEntries_UserEmail",
            table: "PersonalCredentialEntries",
            column: "UserEmail");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PersonalCredentialCompanies");

        migrationBuilder.DropTable(
            name: "PersonalCredentialEntries");

        migrationBuilder.DropTable(
            name: "PersonalCredentials");

        migrationBuilder.DropTable(
            name: "PersonalVaults");
    }
}
