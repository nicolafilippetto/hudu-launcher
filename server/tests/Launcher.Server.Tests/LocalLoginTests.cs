using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Accesso locale di emergenza: password, poi MFA.</summary>
public sealed partial class IntegrationTests
{
    [Fact]
    public async Task Pending_mfa_step_stops_working_when_password_or_mfa_are_reset()
    {
        await factory.SeedAsync();
        const string email = "emergenza-mfa@example.com";
        const string password = "Password-Di-Prova-1";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Admins.Add(new AdminEntry { Email = email, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            var created = await users.CreateAsync(new IdentityUser { UserName = email, Email = email, EmailConfirmed = true }, password);
            Assert.True(created.Succeeded, string.Join(" ", created.Errors.Select(e => e.Description)));
        }

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        var loginPage = await client.GetStringAsync(new Uri("/Account/LocalLogin", UriKind.Relative), TestContext.Current.CancellationToken);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = TokenRegex().Match(loginPage).Groups[1].Value,
            ["LoginEmail"] = email,
            ["Password"] = password,
        });
        var login = await client.PostAsync(new Uri("/Account/LocalLogin", UriKind.Relative), form, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/Account/EnrollMfa", login.Headers.Location!.ToString());

        // La configurazione genera una nuova chiave (e cambia lo stamp): il passo resta valido per questa sessione.
        var enroll = await client.GetAsync(new Uri("/Account/EnrollMfa", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, enroll.StatusCode);
        var again = await client.GetAsync(new Uri("/Account/EnrollMfa", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        // Un admin reimposta la password: il passo MFA avviato con la vecchia non vale più.
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            var user = (await users.FindByEmailAsync(email))!;
            var reset = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), "Nuova-Password-Prova-2");
            Assert.True(reset.Succeeded);
        }

        var stale = await client.GetAsync(new Uri("/Account/EnrollMfa", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        Assert.Equal("/Account/LocalLogin", stale.Headers.Location!.ToString());
        var mfa = await client.GetAsync(new Uri("/Account/Mfa", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, mfa.StatusCode);
    }

    [Fact]
    public async Task Local_admin_web_login_stops_when_the_network_is_no_longer_allowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await SignedInClientAsync("capo@example.com", LauncherClaims.MethodLocal);
        await SetSettingAsync(SettingKeys.AllowLocalAdminConnections, "True");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AssetSettings.Add(new AssetSetting { AssetId = 10, Protocol = ConnectionProtocol.Https });
            (await db.Assets.FindAsync([10], ct))!.IpamFqdns = "10.0.0.10 https://srv-dc01.cliente.local/ui";
            await db.SaveChangesAsync(ct);
        }

        try
        {
            var redeem = await RedeemAsync(await CreateTicketAsync(client, auth: LauncherClaims.MethodLocal), null);
            Assert.Equal(HttpStatusCode.OK, redeem.StatusCode);
            var grant = (await redeem.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("webLogin").GetProperty("grant").GetString();
            Assert.Equal(HttpStatusCode.OK, (await WebLoginAsync(grant, 501, null)).StatusCode);

            // L'admin toglie la rete da quelle dell'accesso locale: le schede già aperte non compilano più.
            await SetSettingAsync(SettingKeys.LocalLoginNetworks, "10.99.0.0/16");
            Assert.Equal(HttpStatusCode.Forbidden, (await WebLoginAsync(grant, 501, null)).StatusCode);
        }
        finally
        {
            await SetSettingAsync(SettingKeys.LocalLoginNetworks, "127.0.0.1/32, ::1/128, 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16");
            await SetSettingAsync(SettingKeys.AllowLocalAdminConnections, "False");
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AssetSettings.Where(a => a.AssetId == 10).ExecuteDeleteAsync(ct);
            await db.Assets.Where(a => a.Id == 10).ExecuteUpdateAsync(a => a.SetProperty(x => x.IpamFqdns, (string?)null), ct);
        }
    }
}
