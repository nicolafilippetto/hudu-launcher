using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using Launcher.Server.Data;
using Launcher.Server.Pages;
using Launcher.Server.Pages.Admin;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

public sealed class IdentityConfirmationUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private static ClaimsPrincipal Admin() =>
        PortalPrincipalFactory.Create("capo@example.com", null, LauncherClaims.MethodEntra, isAdmin: true, "tenant", "oid");

    private static string Seconds(DateTimeOffset at) => at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    [Fact]
    public void A_confirmation_lasts_fifteen_minutes_and_pages_ask_again_earlier()
    {
        var user = Admin();
        Assert.False(IdentityConfirmation.IsValid(user, Now));

        IdentityConfirmation.Set(user, Now);
        Assert.True(IdentityConfirmation.IsValid(user, Now));
        Assert.True(IdentityConfirmation.IsValid(user, Now.AddMinutes(14)));
        Assert.False(IdentityConfirmation.IsValid(user, Now.AddMinutes(15)));
        Assert.True(IdentityConfirmation.IsValid(user, Now.AddMinutes(9), IdentityConfirmation.PageMargin));
        Assert.False(IdentityConfirmation.IsValid(user, Now.AddMinutes(11), IdentityConfirmation.PageMargin));

        // Una nuova conferma sostituisce la precedente; un orario nel futuro non allunga la validità.
        IdentityConfirmation.Set(user, Now.AddHours(1));
        Assert.Single(user.FindAll(LauncherClaims.ConfirmedAt));
        Assert.False(IdentityConfirmation.IsValid(user, Now));
    }

    [Fact]
    public void Entra_authentication_time_wins_over_the_request()
    {
        // Login silenzioso (sessione Microsoft di stamattina): entra, ma non vale come conferma, neanche se richiesta.
        var silent = Admin();
        IdentityConfirmation.SetFromEntra(silent, Seconds(Now.AddHours(-3)), requested: true, Now);
        Assert.False(IdentityConfirmation.IsValid(silent, Now));
        Assert.False(silent.HasClaim(c => c.Type == LauncherClaims.AuthTimeMissing));

        // Credenziali appena inserite: vale, per il tempo che resta.
        var fresh = Admin();
        IdentityConfirmation.SetFromEntra(fresh, Seconds(Now.AddMinutes(-2)), requested: false, Now);
        Assert.True(IdentityConfirmation.IsValid(fresh, Now));
        Assert.False(IdentityConfirmation.IsValid(fresh, Now.AddMinutes(13)));

        // Valori senza senso non contano.
        foreach (var value in new[] { "domani", "-5", Seconds(Now.AddHours(1)) })
        {
            var wrong = Admin();
            IdentityConfirmation.SetFromEntra(wrong, value, requested: true, Now);
            Assert.False(IdentityConfirmation.IsValid(wrong, Now));
        }
    }

    [Fact]
    public void Without_authentication_time_only_an_explicit_confirmation_counts()
    {
        var login = Admin();
        IdentityConfirmation.SetFromEntra(login, null, requested: false, Now);
        Assert.False(IdentityConfirmation.IsValid(login, Now));
        Assert.True(login.HasClaim(c => c.Type == LauncherClaims.AuthTimeMissing));

        var confirmed = Admin();
        IdentityConfirmation.SetFromEntra(confirmed, null, requested: true, Now);
        Assert.True(IdentityConfirmation.IsValid(confirmed, Now));
    }

    [Theory]
    [InlineData("https://hudu.example.com", "https://HUDU.example.com/", true)]
    [InlineData("https://hudu.example.com", "https://hudu.example.com:443/api/v1", true)]
    [InlineData("https://hudu.example.com", "http://hudu.example.com", false)]
    [InlineData("https://hudu.example.com", "https://hudu.example.com:8443", false)]
    [InlineData("https://hudu.example.com", "https://hudu.example.com.altro.example", false)]
    [InlineData("https://hudu.example.com", "https://hudu.example.com@altro.example", false)]
    [InlineData("https://hudu.example.com", "https://altro.example/hudu.example.com", false)]
    [InlineData(null, "https://hudu.example.com", false)]
    [InlineData("https://hudu.example.com", "non un indirizzo", false)]
    public void Saved_secrets_are_tied_to_the_server(string? saved, string updated, bool same) =>
        Assert.Equal(same, ServerAddress.IsSameServer(saved, updated));
}

/// <summary>Conferma d'identità, chiavi legate al server e righe anonime del registro, dal vero (pagine e API).</summary>
public sealed partial class IntegrationTests
{
    /// <summary>Operazioni di quelle pagine che non chiedono la conferma: chi ne aggiunge una deve decidere qui.</summary>
    private static readonly string[] WithoutConfirmation =
    [
        "Settings/Flags", "Settings/Personal", "Settings/Rdp", "Settings/RdpReset", "Settings/Web", "Settings/WebReset", "Settings/Terminal",
        "Settings/TestHudu", "Settings/TestRustDesk", "Settings/TestEntra",
        "Users/SetGroup", "Users/BulkGroup", "Users/BulkBlock", "Users/Block", "Users/Remove",
    ];

    private static List<string> PostHandlers(Type page) => page.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
        .Where(m => m.Name.StartsWith("OnPost", StringComparison.Ordinal))
        .Select(m => page.Name.Replace("Model", "", StringComparison.Ordinal) + "/" + m.Name["OnPost".Length..].Replace("Async", "", StringComparison.Ordinal))
        .ToList();

    [Fact]
    public async Task Sensitive_operations_need_a_recent_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        var all = new[] { typeof(SettingsModel), typeof(AdminsModel), typeof(UsersModel) }.SelectMany(PostHandlers).ToList();
        Assert.Empty(WithoutConfirmation.Except(all));
        var sensitive = all.Except(WithoutConfirmation).ToList();
        Assert.Equal(15, sensitive.Count);

        // Mai confermata, oppure confermata troppo tempo fa: nessuna operazione, si viene mandati alla conferma.
        foreach (var admin in new[] { await SignedInClientAsync("capo@example.com"), await SignedInClientAsync("capo@example.com", confirmed: 16) })
        {
            foreach (var operation in sensitive)
            {
                var parts = operation.Split('/');
                var response = await PostFormAsync(admin, $"/Admin/{parts[0]}?q=mario&handler={parts[1]}", new() { ["id"] = "1", ["admin"] = "true" });
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                var expected = "/Admin/Confirm?returnUrl=" + Uri.EscapeDataString($"/Admin/{parts[0]}?q=mario");
                Assert.True(expected == response.Headers.Location!.ToString(), $"{operation} -> {response.Headers.Location}");
            }

            var page = await admin.GetStringAsync(new Uri("/Admin/Confirm", UriKind.Relative), ct);
            Assert.Contains("Operazione non eseguita", page, StringComparison.Ordinal);
            Assert.Contains("Conferma con Microsoft 365", page, StringComparison.Ordinal);
        }

        // Le altre restano come prima.
        var plain = await SignedInClientAsync("capo@example.com");
        var free = await PostFormAsync(plain, "/Admin/Settings?handler=WebReset", new());
        Assert.Equal("/Admin/Settings#web", free.Headers.Location!.ToString());

        // La conferma non dà ruoli: un tecnico resta fuori dall'amministrazione, conferma compresa.
        var technician = await SignedInClientAsync("tecnico@example.com", confirmed: 0);
        foreach (var path in new[] { "/Admin/Confirm", "/Admin/Settings", "/Admin/Admins" })
        {
            Assert.Contains("AccessDenied", (await technician.GetAsync(new Uri(path, UriKind.Relative), ct)).Headers.Location!.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Sensitive_pages_are_read_only_until_confirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = await SignedInClientAsync("capo@example.com");
        var confirmed = await SignedInClientAsync("capo@example.com", confirmed: 1);

        var locked = await plain.GetStringAsync(new Uri("/Admin/Settings", UriKind.Relative), ct);
        Assert.Equal(4, locked.Split("<fieldset class=\"fieldset-plain\" disabled=\"disabled\">").Length - 1);
        Assert.Contains("returnUrl=%2FAdmin%2FSettings%23hudu", locked, StringComparison.Ordinal);
        var open = await confirmed.GetStringAsync(new Uri("/Admin/Settings", UriKind.Relative), ct);
        Assert.Equal(4, open.Split("<fieldset class=\"fieldset-plain\">").Length - 1);
        Assert.DoesNotContain("/Admin/Confirm", open, StringComparison.Ordinal);

        Assert.Contains("Sola lettura", await plain.GetStringAsync(new Uri("/Admin/Admins", UriKind.Relative), ct), StringComparison.Ordinal);
        Assert.DoesNotContain("Sola lettura", await confirmed.GetStringAsync(new Uri("/Admin/Admins", UriKind.Relative), ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Microsoft_365_confirmation_asks_for_credentials_again()
    {
        var admin = await SignedInClientAsync("capo@example.com");
        var challenge = await PostFormAsync(admin, "/Admin/Confirm?handler=Entra", new() { ["returnUrl"] = "/Admin/Settings#hudu" });
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var location = challenge.Headers.Location!.ToString();
        Assert.StartsWith("https://login.test/authorize", location, StringComparison.Ordinal);
        Assert.Contains("prompt=login", location, StringComparison.Ordinal);
        Assert.Contains("login_hint=capo%40example.com", location, StringComparison.Ordinal);

        // Il login normale resta com'era: niente credenziali se la sessione Microsoft è aperta.
        var visitor = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        var loginPage = await visitor.GetStringAsync(new Uri("/Account/LocalLogin", UriKind.Relative), TestContext.Current.CancellationToken);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = TokenRegex().Match(loginPage).Groups[1].Value });
        var login = await visitor.PostAsync(new Uri("/Account/Login?handler=Entra", UriKind.Relative), form, TestContext.Current.CancellationToken);
        Assert.StartsWith("https://login.test/authorize", login.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("prompt=", login.Headers.Location!.ToString(), StringComparison.Ordinal);

        // Il codice dell'app non vale per chi entra con Microsoft 365.
        var code = await PostFormAsync(admin, "/Admin/Confirm?handler=Code", new() { ["code"] = "123456" });
        Assert.Equal(HttpStatusCode.OK, code.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(admin, "/Admin/Admins?handler=Unlock", new() { ["id"] = "1" })).StatusCode);
        Assert.Contains("Confirm", (await PostFormAsync(admin, "/Admin/Admins?handler=Unlock", new() { ["id"] = "1" })).Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Token_from_microsoft_decides_whether_the_identity_is_confirmed()
    {
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var events = new EntraOidcEvents(services.GetRequiredService<PortalPrincipalFactory>(), services.GetRequiredService<SettingsService>(), services.GetRequiredService<Audit.AuditService>());
        var scheme = new AuthenticationScheme(AuthSchemes.Entra, null, typeof(OpenIdConnectHandler));

        async Task<bool> ConfirmedAsync(bool requested, DateTimeOffset? authTime)
        {
            var claims = new List<Claim> { new("tid", LauncherFactory.TenantId), new("oid", LauncherFactory.ObjectIdOf("capo@example.com")), new("preferred_username", "capo@example.com") };
            if (authTime is { } at)
            {
                claims.Add(new Claim("auth_time", at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
            }

            var properties = new AuthenticationProperties();
            if (requested)
            {
                properties.Items[IdentityConfirmation.RequestKey] = "capo@example.com";
            }

            var context = new Microsoft.AspNetCore.Authentication.OpenIdConnect.TokenValidatedContext(new DefaultHttpContext { RequestServices = services }, scheme,
                new OpenIdConnectOptions(), new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), properties);
            await events.TokenValidated(context);
            Assert.Null(context.Result);
            Assert.True(context.Principal!.IsAdmin());
            Assert.False(properties.Items.ContainsKey(IdentityConfirmation.RequestKey));
            return IdentityConfirmation.IsValid(context.Principal!, DateTimeOffset.UtcNow);
        }

        var now = DateTimeOffset.UtcNow;
        Assert.True(await ConfirmedAsync(requested: true, now));
        Assert.True(await ConfirmedAsync(requested: true, null));
        Assert.False(await ConfirmedAsync(requested: false, null));
        // Richiesta di credenziali tolta dall'indirizzo: Microsoft dichiara l'orario vero e la conferma non vale.
        Assert.False(await ConfirmedAsync(requested: true, now.AddHours(-2)));

        // Annullata: si torna alla pagina di conferma, non al login.
        var cancelled = new RemoteFailureContext(new DefaultHttpContext { RequestServices = services }, scheme, new OpenIdConnectOptions(), new InvalidOperationException("annullato"))
        {
            Properties = new AuthenticationProperties(new Dictionary<string, string?> { [IdentityConfirmation.RequestKey] = "capo@example.com" }) { RedirectUri = "/Admin/Confirm?done=True" },
        };
        await events.RemoteFailure(cancelled);
        Assert.Equal("/Admin/Confirm?done=True", cancelled.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task Confirmation_survives_the_session_check_with_its_own_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        // La sessione si ricontrolla ogni minuto e l'identità si ricrea: la conferma resta, con l'orario di prima.
        var recent = await SignedInClientAsync("capo@example.com", stale: true, confirmed: 5);
        await recent.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        Assert.DoesNotContain("Sola lettura", await recent.GetStringAsync(new Uri("/Admin/Admins", UriKind.Relative), ct), StringComparison.Ordinal);

        var old = await SignedInClientAsync("capo@example.com", stale: true, confirmed: 16);
        await old.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        Assert.Contains("Sola lettura", await old.GetStringAsync(new Uri("/Admin/Admins", UriKind.Relative), ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emergency_admin_confirms_with_the_authenticator_code()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        const string email = "emergenza-conferma@example.com";
        string key;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Admins.Add(new AdminEntry { Email = email, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            var user = new IdentityUser { UserName = email, Email = email, EmailConfirmed = true, LockoutEnabled = true };
            Assert.True((await users.CreateAsync(user, "Password-Di-Prova-1")).Succeeded);
            await users.ResetAuthenticatorKeyAsync(user);
            await users.SetTwoFactorEnabledAsync(user, true);
            key = (await users.GetAuthenticatorKeyAsync(user))!;
        }

        async Task<int> FailuresAsync()
        {
            using var scope = factory.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByEmailAsync(email))!.AccessFailedCount;
        }

        var client = await SignedInClientAsync(email, LauncherClaims.MethodLocal);
        client.DefaultRequestHeaders.Add(LauncherFactory.TestClientIpHeader, "127.0.0.1");
        Assert.Contains("Codice dell'app", await client.GetStringAsync(new Uri("/Admin/Confirm", UriKind.Relative), ct), StringComparison.Ordinal);

        // Codice sbagliato: niente conferma, e conta per il blocco dell'account come al login.
        var wrong = await PostFormAsync(client, "/Admin/Confirm?handler=Code", new() { ["code"] = "12345" });
        Assert.Contains("Codice non valido", await wrong.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(1, await FailuresAsync());
        Assert.Contains("Confirm", (await PostFormAsync(client, "/Admin/Admins?handler=Unlock", new() { ["id"] = "1" })).Headers.Location!.ToString(), StringComparison.Ordinal);

        // Codice giusto: si torna dov'era, ma mai fuori dall'amministrazione.
        var code = Totp.Compute(key, DateTimeOffset.UtcNow)!.Value.Code;
        var right = await PostFormAsync(client, "/Admin/Confirm?handler=Code", new() { ["code"] = code[..3] + " " + code[3..], ["returnUrl"] = "/Admin/Settings#rustdesk" });
        Assert.Equal("/Admin/Settings#rustdesk", right.Headers.Location!.ToString());
        Assert.Equal(0, await FailuresAsync());
        var unlock = await PostFormAsync(client, "/Admin/Admins?handler=Unlock", new() { ["id"] = "1" });
        Assert.Equal("/Admin/Admins", unlock.Headers.Location!.ToString());

        foreach (var url in new[] { "https://altro.example/Admin", "//altro.example/Admin", "/Account/Logout", "/Admin/Confirm", "" })
        {
            var response = await client.GetAsync(new Uri("/Admin/Confirm?returnUrl=" + Uri.EscapeDataString(url), UriKind.Relative), ct);
            Assert.Equal("/Admin", response.Headers.Location!.ToString());
        }

        // Account bloccato: neanche il codice giusto vale.
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            await users.SetLockoutEndDateAsync((await users.FindByEmailAsync(email))!, DateTimeOffset.UtcNow.AddMinutes(10));
        }

        var other = await SignedInClientAsync(email, LauncherClaims.MethodLocal);
        var blocked = await PostFormAsync(other, "/Admin/Confirm?handler=Code", new() { ["code"] = Totp.Compute(key, DateTimeOffset.UtcNow)!.Value.Code });
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);

        using var audit = factory.Services.CreateScope();
        var rows = await audit.ServiceProvider.GetRequiredService<AppDbContext>().AuditEvents.Where(e => e.Action == "identity.confirm" && e.UserEmail == email).ToListAsync(ct);
        Assert.Equal(2, rows.Count(r => !r.Success));
        Assert.Single(rows, r => r.Success);
    }

    [Fact]
    public async Task Changing_server_needs_the_key_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await SignedInClientAsync("capo@example.com", confirmed: 0);
        var settings = factory.Services.GetRequiredService<SettingsService>();
        Dictionary<string, string> Hudu(string address, string key) => new() { ["baseUrl"] = address, ["apiKey"] = key, ["syncMinutes"] = "30", ["pageSize"] = "250" };
        Dictionary<string, string> RustDesk(string address, string token, string clear = "false") => new() { ["apiUrl"] = address, ["apiToken"] = token, ["clearToken"] = clear, ["enabled"] = "true" };

        try
        {
            // Solo l'indirizzo: non si salva nulla e la chiave resta legata al server di prima.
            await PostFormAsync(admin, "/Admin/Settings?handler=Hudu", Hudu("https://altro.example", ""));
            Assert.Equal("https://hudu.test", settings.Hudu.BaseUrl);
            Assert.Contains("scrivi anche la chiave API", WebUtility.HtmlDecode(await admin.GetStringAsync(new Uri("/Admin/Settings", UriKind.Relative), ct)), StringComparison.Ordinal);
            await PostFormAsync(admin, "/Admin/Settings?handler=RustDesk", RustDesk("https://altro.example", " "));
            Assert.Equal("https://rustdesk.test", settings.RustDesk.ApiUrl);

            // Neanche passando da un indirizzo vuoto.
            await PostFormAsync(admin, "/Admin/Settings?handler=Hudu", Hudu("", ""));
            Assert.Null(settings.Hudu.BaseUrl);
            await PostFormAsync(admin, "/Admin/Settings?handler=Hudu", Hudu("https://altro.example", ""));
            Assert.Null(settings.Hudu.BaseUrl);
            Assert.Equal("chiave", settings.Hudu.ApiKey);

            // Con la chiave nuova sì; sullo stesso server la chiave non serve.
            await PostFormAsync(admin, "/Admin/Settings?handler=Hudu", Hudu("https://altro.example", "nuova"));
            Assert.Equal(("https://altro.example", "nuova"), (settings.Hudu.BaseUrl, settings.Hudu.ApiKey));
            await PostFormAsync(admin, "/Admin/Settings?handler=Hudu", Hudu("https://altro.example/api/v1", ""));
            Assert.Equal(("https://altro.example/api/v1", "nuova"), (settings.Hudu.BaseUrl, settings.Hudu.ApiKey));
            await PostFormAsync(admin, "/Admin/Settings?handler=RustDesk", RustDesk("https://altro.example", "nuovo"));
            Assert.Equal(("https://altro.example", "nuovo"), (settings.RustDesk.ApiUrl, settings.RustDesk.ApiToken));
            // Cancellando il token non c'è nulla da proteggere.
            await PostFormAsync(admin, "/Admin/Settings?handler=RustDesk", RustDesk("https://terzo.example", "", clear: "true"));
            Assert.Equal(("https://terzo.example", null), (settings.RustDesk.ApiUrl, settings.RustDesk.ApiToken));
        }
        finally
        {
            await settings.SaveAsync(new Dictionary<string, string?>
            {
                [SettingKeys.HuduBaseUrl] = "https://hudu.test",
                [SettingKeys.HuduApiKey] = "chiave",
                [SettingKeys.RustDeskApiUrl] = "https://rustdesk.test",
                [SettingKeys.RustDeskApiToken] = "token",
            }, "test", ct);
        }
    }

    [Fact]
    public async Task Anonymous_rejections_write_one_audit_row_per_address()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

        async Task SendAsync(string path, object body, string ip)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
            request.Headers.Add(LauncherFactory.TestClientIpHeader, ip);
            using var response = await client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        foreach (var ip in new[] { "198.51.100.21", "198.51.100.22" })
        {
            for (var i = 0; i < 5; i++)
            {
                await SendAsync("/api/connector/redeem", new { ticket = "inventato-" + i }, ip);
                await SendAsync("/api/connector/web-login", new { grant = "inventato-" + i, credentialId = 1 }, ip);
            }
        }

        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditEvents
            .Where(e => e.Ip!.StartsWith("198.51.100.2")).Select(e => e.Ip + " " + e.Action).ToListAsync(ct);
        Assert.Equal(
            ["198.51.100.21 ticket.reject", "198.51.100.21 web.login.reject", "198.51.100.22 ticket.reject", "198.51.100.22 web.login.reject"],
            rows.Order(StringComparer.Ordinal));
    }
}
