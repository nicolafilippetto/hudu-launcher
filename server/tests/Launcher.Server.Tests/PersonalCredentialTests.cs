using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Credenziali personali: nel portale solo nomi e utenti, i segreti restano nel Launcher.</summary>
public sealed partial class IntegrationTests
{
    private async Task<HttpResponseMessage> ConnectorPostAsync(string path, object body, string? bearer, string? version = "1.6.0")
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (version is not null)
        {
            request.Headers.Add("X-Launcher-Version", version);
            request.Headers.Add("X-Launcher-Machine", "PC-TECNICO-01");
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Biglietto del link che la pagina apre subito (dopo "Crea" o "Salva la mia copia").</summary>
    private static string LaunchTicket(string page, string action = "credential")
    {
        var match = LaunchRegex().Match(page);
        Assert.True(match.Success, "Nessun link del Launcher nella pagina");
        var url = new Uri(WebUtility.HtmlDecode(match.Groups[1].Value));
        Assert.Equal(action, url.Host);
        return System.Web.HttpUtility.ParseQueryString(url.Query)["ticket"]!;
    }

    [GeneratedRegex("data-launch href=\"([^\"]+)\"")]
    private static partial Regex LaunchRegex();

    [Fact]
    public async Task Personal_credentials_are_off_by_default_and_blocked_when_off()
    {
        var client = await SignedInClientAsync("tecnico@example.com");
        var ct = TestContext.Current.CancellationToken;
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        Assert.DoesNotContain("href=\"/credenziali\"", home, StringComparison.Ordinal);
        Assert.Contains("disattivate", await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await ConnectorPostAsync("/api/connector/personal/key", new { }, factory.CreateConnectorToken("tecnico@example.com"))).StatusCode);
    }

    [Fact]
    public async Task Personal_credential_lifecycle_from_portal_to_launcher_and_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await SignedInClientAsync("tecnico@example.com");
        await SetSettingAsync(SettingKeys.PersonalCredentials, "True");
        var token = factory.CreateConnectorToken("tecnico@example.com");
        int id = 0;
        try
        {
            // Nuova credenziale per un cliente: il nome è quello scritto (la pagina propone "Cliente - Tipo") e il Launcher si apre per salvarla.
            var created = await PostFormAsync(client, "/credenziali?handler=Create", new() { ["label"] = "Cliente Uno - Domain Admin", ["companyIds"] = "1" });
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            var page = await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct);
            Assert.Contains("Cliente Uno - Domain Admin", page, StringComparison.Ordinal);
            var ticket = LaunchTicket(page);
            using (var scope = factory.Services.CreateScope())
            {
                id = await scope.ServiceProvider.GetRequiredService<AppDbContext>().PersonalCredentials.Where(c => c.Label == "Cliente Uno - Domain Admin").Select(c => c.Id).SingleAsync(ct);
            }

            // Stesso nome sugli stessi clienti: si propone quella esistente invece di duplicarla.
            await PostFormAsync(client, "/credenziali?handler=Create", new() { ["label"] = "cliente uno - domain admin", ["companyIds"] = "1" });
            Assert.Contains("Esiste già", await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct), StringComparison.Ordinal);

            // Il biglietto vale solo per il salvataggio, solo con il token 365 dello stesso utente.
            Assert.Equal(HttpStatusCode.Unauthorized, (await ConnectorPostAsync("/api/connector/personal/redeem", new { ticket }, null)).StatusCode);
            var redeemed = await ConnectorPostAsync("/api/connector/personal/redeem", new { ticket }, token);
            Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
            var info = await redeemed.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(id, info.GetProperty("id").GetInt32());
            Assert.Equal("Cliente Uno - Domain Admin", info.GetProperty("name").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await ConnectorPostAsync("/api/connector/personal/redeem", new { ticket }, token)).StatusCode);

            await PostFormAsync(client, $"/credenziali?handler=Save&id={id}", []);
            var wrongEndpoint = LaunchTicket(await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct));
            Assert.Equal(HttpStatusCode.BadRequest, (await RedeemAsync(wrongEndpoint, token)).StatusCode);

            // Chiave della cassaforte: stabile per l'utente, mai senza token.
            Assert.Equal(HttpStatusCode.Unauthorized, (await ConnectorPostAsync("/api/connector/personal/key", new { }, null)).StatusCode);
            var key1 = await (await ConnectorPostAsync("/api/connector/personal/key", new { }, token)).Content.ReadFromJsonAsync<JsonElement>(ct);
            var key2 = await (await ConnectorPostAsync("/api/connector/personal/key", new { }, token)).Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(32, Convert.FromBase64String(key1.GetProperty("key").GetString()!).Length);
            Assert.Equal(key1.GetProperty("key").GetString(), key2.GetProperty("key").GetString());
            Assert.Equal(key1.GetProperty("vaultId").GetString(), key2.GetProperty("vaultId").GetString());

            // Sincronizzazione: il Launcher dichiara utente e OTP, mai la password; ID sconosciuti da cancellare.
            var sync = await ConnectorPostAsync("/api/connector/personal/sync",
                new { items = new object[] { new { id, username = "DOM\\mario", hasOtp = true, savedAt = DateTimeOffset.UtcNow }, new { id = 999_999, username = "x", hasOtp = false } } }, token);
            Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
            var synced = await sync.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal([999_999], synced.GetProperty("remove").EnumerateArray().Select(e => e.GetInt32()));
            Assert.Equal("Cliente Uno - Domain Admin", synced.GetProperty("names")[0].GetProperty("name").GetString());
            page = await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct);
            Assert.Contains("DOM\\mario", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
            Assert.Contains("PC-TECNICO-01", page, StringComparison.Ordinal);

            // Il tecnico può correggere il nome: vale per tutti e i Launcher lo ricevono alla sincronizzazione.
            await PostFormAsync(client, $"/credenziali?handler=Rename&id={id}", new() { ["label"] = "Cliente Uno - Amministratore di dominio" });
            Assert.Contains("Cliente Uno - Amministratore di dominio", await client.GetStringAsync(new Uri("/credenziali", UriKind.Relative), ct), StringComparison.Ordinal);
            var renamed = await (await ConnectorPostAsync("/api/connector/personal/sync",
                new { items = new object[] { new { id, username = "DOM\\mario", hasOtp = true } } }, token)).Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("Cliente Uno - Amministratore di dominio", renamed.GetProperty("names")[0].GetProperty("name").GetString());

            // Scelta sull'asset: nell'editor tra le personali, al Launcher arriva quale usare e nessuna password.
            var editor = await client.GetStringAsync(new Uri("/?handler=Editor&assetId=10", UriKind.Relative), ct);
            Assert.Contains("Credenziali personali (ogni tecnico usa la sua)", editor, StringComparison.Ordinal);
            var saved = await PostFormAsync(client, "/?handler=SaveAsset", new() { ["AssetId"] = "10", ["PasswordId"] = (-id).ToString(System.Globalization.CultureInfo.InvariantCulture) });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var redeem = await RedeemWithVersionAsync(await CreateTicketAsync(client), "1.6.0");
            var connection = await redeem.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(JsonValueKind.Null, connection.GetProperty("credential").ValueKind);
            Assert.Equal(id, connection.GetProperty("personalCredential").GetProperty("id").GetInt32());
            var old = await (await RedeemWithVersionAsync(await CreateTicketAsync(client), "1.5.11")).Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(JsonValueKind.Null, old.GetProperty("personalCredential").ValueKind);
            Assert.Contains("1.6.0", old.GetProperty("warning").GetString(), StringComparison.Ordinal);

            // Un collega che non l'ha salvata viene invitato a farlo.
            var (colleague, _) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
            var other = await SignedInClientAsync(colleague);
            var results = await other.GetStringAsync(new Uri("/?handler=Search&q=srv-dc01", UriKind.Relative), ct);
            Assert.Contains("Salva la tua credenziale personale", results, StringComparison.Ordinal);

            // Eliminata dal portale: il Launcher la riceve da cancellare, poi sparisce dall'elenco.
            await PostFormAsync(client, $"/credenziali?handler=Delete&id={id}", []);
            var again = await (await ConnectorPostAsync("/api/connector/personal/sync", new { items = new object[] { new { id, username = "DOM\\mario", hasOtp = true } } }, token))
                .Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal([id], again.GetProperty("remove").EnumerateArray().Select(e => e.GetInt32()));
            await ConnectorPostAsync("/api/connector/personal/sync", new { items = Array.Empty<object>() }, token);

            // Nessuno la ha più (passato il tempo di grazia): si elimina e torna automatica sulla connessione.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Empty(await db.PersonalCredentialEntries.Where(e => e.CredentialId == id).ToListAsync(ct));
                await db.PersonalCredentials.Where(c => c.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.CreatedAt, DateTimeOffset.UtcNow.AddDays(-2)), ct);
                Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<PersonalCredentialService>().CleanupAsync(ct));
                Assert.False(await db.PersonalCredentials.AnyAsync(c => c.Id == id, ct));
                Assert.Null(await db.AssetSettings.Where(s => s.AssetId == 10).Select(s => s.PasswordId).FirstOrDefaultAsync(ct));
            }
        }
        finally
        {
            await SetSettingAsync(SettingKeys.PersonalCredentials, "");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AssetSettings.Where(s => s.AssetId == 10).ExecuteDeleteAsync(ct);
            await db.PersonalCredentialEntries.ExecuteDeleteAsync(ct);
            await db.PersonalCredentialCompanies.ExecuteDeleteAsync(ct);
            await db.PersonalCredentials.ExecuteDeleteAsync(ct);
        }
    }

    [Fact]
    public async Task Admin_overview_renames_and_deletes_personal_credentials_for_everyone()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        await SetSettingAsync(SettingKeys.PersonalCredentials, "True");
        try
        {
            int id;
            using (var scope = factory.Services.CreateScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<PersonalCredentialService>();
                var (credential, error) = await service.CreateAsync("Firewall", [1, 2], "tecnico@example.com", ct);
                Assert.Null(error);
                id = credential!.Id;
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ExtraConnections.Add(new ExtraConnection { AssetId = 20, Label = "Web", StoredProtocol = (int)ConnectionProtocol.Https, PasswordId = -id, UpdatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(ct);
            }

            var admin = await SignedInClientAsync("capo@example.com");
            var page = await admin.GetStringAsync(new Uri("/Admin/PersonalCredentials", UriKind.Relative), ct);
            Assert.Contains("<strong>Firewall</strong>", page, StringComparison.Ordinal);

            await PostFormAsync(admin, $"/Admin/PersonalCredentials?handler=Rename&id={id}", new() { ["label"] = "Firewall perimetrale" });
            await PostFormAsync(admin, $"/Admin/PersonalCredentials?handler=Companies&id={id}", new() { ["companyIds"] = "1" });
            page = await admin.GetStringAsync(new Uri("/Admin/PersonalCredentials", UriKind.Relative), ct);
            Assert.Contains("<strong>Firewall perimetrale</strong>", page, StringComparison.Ordinal);
            using (var scope = factory.Services.CreateScope())
            {
                // Tolto il cliente 2: la connessione di quel cliente torna senza credenziale.
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Null(await db.ExtraConnections.Where(e => e.AssetId == 20).Select(e => e.PasswordId).SingleAsync(ct));
            }

            await PostFormAsync(admin, $"/Admin/PersonalCredentials?handler=Delete&id={id}", []);
            using (var scope = factory.Services.CreateScope())
            {
                Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().PersonalCredentials.AnyAsync(c => c.Id == id, ct));
            }

            // I tecnici non gestiscono la panoramica.
            var technician = await SignedInClientAsync("tecnico@example.com");
            Assert.NotEqual(HttpStatusCode.OK, (await technician.GetAsync(new Uri("/Admin/PersonalCredentials", UriKind.Relative), ct)).StatusCode);
        }
        finally
        {
            await SetSettingAsync(SettingKeys.PersonalCredentials, "");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ExtraConnections.Where(e => e.AssetId == 20).ExecuteDeleteAsync(ct);
            await db.PersonalCredentialCompanies.ExecuteDeleteAsync(ct);
            await db.PersonalCredentials.ExecuteDeleteAsync(ct);
        }
    }

    [Fact]
    public async Task Personal_sync_reveals_nothing_about_customers_outside_the_group()
    {
        var ct = TestContext.Current.CancellationToken;
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Allow, [1]);
        await SetSettingAsync(SettingKeys.PersonalCredentials, "True");
        int hidden;
        int visible;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            var other = new PersonalCredential { Label = "Segreta", CreatedAt = now, UpdatedAt = now };
            var mine = new PersonalCredential { Label = "Visibile", CreatedAt = now, UpdatedAt = now };
            db.PersonalCredentials.AddRange(other, mine);
            await db.SaveChangesAsync(ct);
            (hidden, visible) = (other.Id, mine.Id);
            db.PersonalCredentialCompanies.AddRange(
                new PersonalCredentialCompany { CredentialId = hidden, CompanyId = 2 },
                new PersonalCredentialCompany { CredentialId = visible, CompanyId = 1 });
            db.PersonalCredentialEntries.Add(new PersonalCredentialEntry { CredentialId = hidden, UserEmail = "collega@example.com", SavedAt = now, ReportedAt = now });
            await db.SaveChangesAsync(ct);
        }

        try
        {
            // Un Launcher modificato che prova numeri a caso: quelli di clienti fuori dal gruppo vanno solo cancellati.
            var response = await ConnectorPostAsync("/api/connector/personal/sync",
                new { items = new[] { new { id = hidden, username = "x" }, new { id = visible, username = "y" } } }, factory.CreateConnectorToken(email));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("Segreta", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Cliente Due", body, StringComparison.Ordinal);
            Assert.Contains("\"Visibile\"", body, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(body);
            Assert.Equal([hidden], json.RootElement.GetProperty("remove").EnumerateArray().Select(e => e.GetInt32()));

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.PersonalCredentialEntries.AnyAsync(e => e.UserEmail == email && e.CredentialId == hidden, ct));

            // Rinominare: solo se si vedono tutti i clienti della credenziale.
            var now = DateTimeOffset.UtcNow;
            var shared = new PersonalCredential { Label = "Condivisa", CreatedAt = now, UpdatedAt = now };
            db.PersonalCredentials.Add(shared);
            await db.SaveChangesAsync(ct);
            db.PersonalCredentialCompanies.AddRange(
                new PersonalCredentialCompany { CredentialId = shared.Id, CompanyId = 1 },
                new PersonalCredentialCompany { CredentialId = shared.Id, CompanyId = 2 });
            await db.SaveChangesAsync(ct);
            var technician = await SignedInClientAsync(email);
            await PostFormAsync(technician, $"/credenziali?handler=Rename&id={shared.Id}", new() { ["label"] = "Altro nome" });
            await PostFormAsync(technician, $"/credenziali?handler=Rename&id={hidden}", new() { ["label"] = "Altro nome" });
            await PostFormAsync(technician, $"/credenziali?handler=Rename&id={visible}", new() { ["label"] = "Cliente Uno - Visibile" });
            var labels = await db.PersonalCredentials.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Label, ct);
            Assert.Equal("Condivisa", labels[shared.Id]);
            Assert.Equal("Segreta", labels[hidden]);
            Assert.Equal("Cliente Uno - Visibile", labels[visible]);

            // Credenziale anche di un cliente fuori dal gruppo: si vede, ma senza il nome di quel cliente
            // (né nella pagina né in quello che arriva al Launcher, che usa lo stesso elenco).
            var page = await technician.GetStringAsync("/credenziali", ct);
            Assert.Contains("Condivisa", page, StringComparison.Ordinal);
            Assert.Contains("1 cliente che non vedi", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Cliente Due", page, StringComparison.Ordinal);
            var listed = (await scope.ServiceProvider.GetRequiredService<PersonalCredentialService>()
                .ListAsync(email, id => id == 1, ct)).Single(v => v.Id == shared.Id);
            Assert.Equal([1], listed.Companies.Select(c => c.Id));
            Assert.Equal(1, listed.HiddenCompanies);

            // Email cambiata in Microsoft 365: la cassaforte segue l'utente; rimosso dal portale, si dimentica.
            var service = scope.ServiceProvider.GetRequiredService<PersonalCredentialService>();
            var (vaultId, _) = await service.GetVaultKeyAsync(email, ct);
            await PersonalCredentialService.MoveUserAsync(db, email, "nuovo-" + email, ct);
            Assert.Equal(vaultId, (await service.GetVaultAsync("nuovo-" + email, ct))?.VaultId);
            Assert.True(await db.PersonalCredentialEntries.AnyAsync(e => e.UserEmail == "nuovo-" + email && e.CredentialId == visible, ct));
            await service.ForgetUserAsync("nuovo-" + email, ct);
            Assert.Null(await service.GetVaultAsync("nuovo-" + email, ct));
        }
        finally
        {
            await SetSettingAsync(SettingKeys.PersonalCredentials, "");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.PersonalCredentialEntries.ExecuteDeleteAsync(ct);
            await db.PersonalCredentialCompanies.ExecuteDeleteAsync(ct);
            await db.PersonalCredentials.ExecuteDeleteAsync(ct);
            await db.PersonalVaults.ExecuteDeleteAsync(ct);
        }
    }
}
