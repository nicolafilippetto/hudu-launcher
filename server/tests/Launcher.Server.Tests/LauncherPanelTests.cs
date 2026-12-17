using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Launcher.Server.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Pannello del Launcher: preferiti e recenti del portale, solo nomi e con le regole dei gruppi.</summary>
public sealed partial class IntegrationTests
{
    private async Task<HttpResponseMessage> LauncherConnectionsAsync(string? bearer)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/connector/connections", UriKind.Relative)) { Content = JsonContent.Create(new { }) };
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Launcher_panel_lists_only_visible_favorites_without_addresses()
    {
        var ct = TestContext.Current.CancellationToken;
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Allow, [1]);
        using (var scope = factory.Services.CreateScope())
        {
            // Preferito anche un asset di un cliente non consentito: non deve uscire.
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Favorites.Add(new Favorite { UserEmail = email, AssetId = 10, CreatedAt = DateTimeOffset.UtcNow });
            db.Favorites.Add(new Favorite { UserEmail = email, AssetId = 20, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await LauncherConnectionsAsync(null)).StatusCode);

        var response = await LauncherConnectionsAsync(factory.CreateConnectorToken(email));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(ct);
        var body = JsonDocument.Parse(text).RootElement;
        var favorites = body.GetProperty("favorites").EnumerateArray().ToList();
        var favorite = Assert.Single(favorites);
        Assert.Equal(10, favorite.GetProperty("assetId").GetInt32());
        Assert.Equal(1, favorite.GetProperty("companyId").GetInt32());
        Assert.Equal("SRV-DC01", favorite.GetProperty("name").GetString());
        Assert.Equal("Cliente Uno", favorite.GetProperty("company").GetString());
        Assert.Equal(JsonValueKind.Array, body.GetProperty("recent").ValueKind);
        // Né indirizzi né credenziali.
        Assert.DoesNotContain("SRV-NOGW", text, StringComparison.Ordinal);
        Assert.DoesNotContain("10.0.0.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }
}
