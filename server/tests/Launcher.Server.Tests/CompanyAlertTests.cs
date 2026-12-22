using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Avvisi dei clienti (flag di Hudu): visibili nel portale e, per i tipi scelti, da confermare.</summary>
public sealed partial class IntegrationTests
{
    [Fact]
    public async Task A_company_alert_is_shown_and_must_be_confirmed_before_connecting()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        await AddFlagsAsync(ct);
        // Utente proprio: le sue connessioni non consumano il limite per utente degli altri test.
        var client = await AlertUserClientAsync(ct);
        try
        {
            // Visibile nel cliente, nell'elenco e accanto all'asset nei risultati.
            var company = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct);
            Assert.Contains("flag-banner is-confirm", company, StringComparison.Ordinal);
            Assert.Contains("Manutenzione in corso, sentire il referente", company, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>", company, StringComparison.Ordinal);
            Assert.Contains("company-flag is-confirm", company, StringComparison.Ordinal);
            var search = await client.GetStringAsync(new Uri("/?q=srv-dc01", UriKind.Relative), ct);
            Assert.Contains("chip-flag is-confirm", search, StringComparison.Ordinal);

            // Senza conferma: niente biglietto, e la risposta dice cosa confermare.
            var refused = await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary" });
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
            var alert = problem.GetProperty("confirm")[0].GetProperty("alerts")[0];
            Assert.Equal(80, alert.GetProperty("id").GetInt32());
            Assert.Equal("Critical", alert.GetProperty("type").GetString());
            // Il flag di un tipo che non chiede conferma non blocca e non va confermato.
            Assert.Equal(1, problem.GetProperty("confirm")[0].GetProperty("alerts").GetArrayLength());

            // Un flag diverso da quello mostrato non vale come conferma.
            var wrong = await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary", confirmedFlags = new[] { 81 } });
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
            var offline = await PostApiAsync(client, "/api/offline", new { assetIds = new[] { 10 } });
            Assert.Equal(HttpStatusCode.Conflict, offline.StatusCode);

            var confirmed = await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary", confirmedFlags = new[] { 80 } });
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var entry = await db.AuditEvents.AsNoTracking().Where(e => e.Action == "ticket.create" && e.AssetId == 10).OrderByDescending(e => e.Id).FirstAsync(ct);
            Assert.Contains("avviso confermato: Critical (Cliente Uno)", entry.Details, StringComparison.Ordinal);

            // Un altro cliente senza avvisi si collega come sempre.
            Assert.Equal(HttpStatusCode.OK, (await PostApiAsync(client, "/api/connect", new { assetId = 20, key = "primary", mode = "direct" })).StatusCode);
        }
        finally
        {
            await SetSettingAsync(SettingKeys.HuduConfirmFlagTypes, "");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.CompanyFlags.ExecuteDeleteAsync(ct);
            await db.FlagTypes.ExecuteDeleteAsync(ct);
        }
    }

    [Fact]
    public async Task A_company_alert_of_a_type_not_chosen_is_only_shown()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        await AddFlagsAsync(ct, confirmTypes: "");
        var client = await AlertUserClientAsync(ct);
        try
        {
            var company = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct);
            Assert.Contains("Manutenzione in corso, sentire il referente", company, StringComparison.Ordinal);
            Assert.DoesNotContain("flag-banner is-confirm", company, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, (await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary" })).StatusCode);
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.CompanyFlags.ExecuteDeleteAsync(ct);
            await db.FlagTypes.ExecuteDeleteAsync(ct);
        }
    }

    [Fact]
    public async Task Admins_choose_which_flag_types_need_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        await AddFlagsAsync(ct, confirmTypes: "");
        var admin = await SignedInClientAsync("capo@example.com");
        try
        {
            var page = await admin.GetStringAsync(new Uri("/Admin/Settings", UriKind.Relative), ct);
            Assert.Contains("Avvisi dei clienti", page, StringComparison.Ordinal);
            Assert.Contains("Da rivedere", page, StringComparison.Ordinal);

            // Il tipo 99 non esiste in Hudu: non si salva.
            using var form = new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", await AntiforgeryTokenAsync(admin)),
                new("confirmTypes", "3"),
                new("confirmTypes", "99"),
            ]);
            var saved = await admin.PostAsync(new Uri("/Admin/Settings?handler=Flags", UriKind.Relative), form, ct);
            Assert.True(saved.IsSuccessStatusCode || saved.StatusCode == HttpStatusCode.Redirect, saved.StatusCode.ToString());
            using var scope = factory.Services.CreateScope();
            Assert.Equal([3], scope.ServiceProvider.GetRequiredService<SettingsService>().ConfirmFlagTypes);
        }
        finally
        {
            await SetSettingAsync(SettingKeys.HuduConfirmFlagTypes, "");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.CompanyFlags.ExecuteDeleteAsync(ct);
            await db.FlagTypes.ExecuteDeleteAsync(ct);
        }
    }

    private async Task<HttpClient> AlertUserClientAsync(CancellationToken ct)
    {
        const string email = "avvisi@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.PortalUsers.AnyAsync(u => u.Email == email, ct))
            {
                db.PortalUsers.Add(new PortalUser
                {
                    TenantId = LauncherFactory.TenantId, ObjectId = LauncherFactory.ObjectIdOf(email), Email = email,
                    Status = PortalUserStatus.Approved, FirstSeenAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync(ct);
            }
        }

        return await SignedInClientAsync(email);
    }

    private async Task AddFlagsAsync(CancellationToken ct, string confirmTypes = "3")
    {
        await SetSettingAsync(SettingKeys.HuduConfirmFlagTypes, confirmTypes);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Si parte da zero: altri test (es. "Aggiorna da Hudu") possono aver già letto i flag del finto Hudu.
        await db.CompanyFlags.ExecuteDeleteAsync(ct);
        await db.FlagTypes.ExecuteDeleteAsync(ct);
        db.FlagTypes.Add(new CachedFlagType { Id = 3, Name = "Critical" });
        db.FlagTypes.Add(new CachedFlagType { Id = 4, Name = "Da rivedere" });
        db.CompanyFlags.Add(new CachedCompanyFlag { Id = 80, CompanyId = 1, FlagTypeId = 3, Description = "<p><b>Manutenzione in corso</b>, sentire il referente</p>", CreatedAt = DateTimeOffset.UtcNow });
        db.CompanyFlags.Add(new CachedCompanyFlag { Id = 81, CompanyId = 1, FlagTypeId = 4, Description = "Documentazione da completare" });
        await db.SaveChangesAsync(ct);
    }
}

public sealed class CompanyAlertUnitTests
{
    [Theory]
    [InlineData("<p>In corso &amp; urgente</p>", "In corso & urgente")]
    [InlineData("  riga   con\\n spazi ", "riga con\\n spazi")]
    [InlineData("<br/>", null)]
    [InlineData("<div>Prima</div><div><b>Seconda</b> riga</div>", "Prima Seconda riga")]
    [InlineData(null, null)]
    public void Descriptions_become_plain_text(string? html, string? expected) =>
        Assert.Equal(expected, CompanyAlerts.PlainText(html));

    [Fact]
    public void Long_descriptions_are_cut()
    {
        var text = CompanyAlerts.PlainText(new string('a', 2000))!;
        Assert.Equal(CompanyAlerts.MaxDescription + 1, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_alert_to_confirm_must_be_confirmed()
    {
        var alerts = new[]
        {
            new CompanyAlert(1, "Critical", null, null, null, true),
            new CompanyAlert(2, "Critical", null, null, null, true),
            new CompanyAlert(3, "Info", null, null, null, false),
        };
        Assert.False(CompanyAlerts.Confirmed(alerts, null));
        Assert.False(CompanyAlerts.Confirmed(alerts, [1]));
        Assert.True(CompanyAlerts.Confirmed(alerts, [1, 2]));
        Assert.True(CompanyAlerts.Confirmed([alerts[2]], null));
    }
}
