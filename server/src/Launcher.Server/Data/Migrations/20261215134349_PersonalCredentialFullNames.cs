using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Launcher.Server.Data.Migrations;

/// <summary>
/// Il nome delle credenziali personali si salva per intero, come lo scrive il tecnico: quelle di un solo
/// cliente, finora mostrate come "Cliente - Nome", prendono il nome completo (al massimo 100 caratteri).
/// </summary>
public partial class PersonalCredentialFullNames : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE "PersonalCredentials"
            SET "Label" = substr(
                (SELECT c."Name" FROM "PersonalCredentialCompanies" pc JOIN "Companies" c ON c."Id" = pc."CompanyId"
                 WHERE pc."CredentialId" = "PersonalCredentials"."Id") || ' - ' || "Label", 1, 100)
            WHERE (SELECT COUNT(*) FROM "PersonalCredentialCompanies" pc WHERE pc."CredentialId" = "PersonalCredentials"."Id") = 1
              AND EXISTS (SELECT 1 FROM "PersonalCredentialCompanies" pc JOIN "Companies" c ON c."Id" = pc."CompanyId"
                          WHERE pc."CredentialId" = "PersonalCredentials"."Id");
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // I nomi completi restano: sono comunque nomi validi.
    }
}
