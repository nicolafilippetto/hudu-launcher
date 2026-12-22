using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Gruppi: clienti visibili (consentiti o negati) e permessi, nel portale e verso il Launcher.</summary>
public sealed partial class IntegrationTests
{
    /// <summary>Tecnico approvato in un gruppo nuovo, con l'elenco e i permessi indicati.</summary>
    private async Task<(string Email, int GroupId)> TechnicianInGroupAsync(
        GroupListMode mode, int[] companies, bool canEdit = true, bool canOpenInHudu = true,
        GroupListMode layoutMode = GroupListMode.Deny, int[]? layouts = null)
    {
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        var group = new UserGroup
        {
            Name = "Gruppo " + suffix, Mode = mode, LayoutMode = layoutMode, CanEditConnections = canEdit, CanOpenInHudu = canOpenInHudu,
            CreatedAt = now, UpdatedAt = now,
        };
        db.UserGroups.Add(group);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.GroupCompanies.AddRange(companies.Select(c => new GroupCompany { GroupId = group.Id, CompanyId = c }));
        db.GroupLayouts.AddRange((layouts ?? []).Select(l => new GroupLayout { GroupId = group.Id, LayoutId = l }));
        var email = $"gruppo-{suffix}@example.com";
        db.PortalUsers.Add(new PortalUser
        {
            TenantId = LauncherFactory.TenantId, ObjectId = LauncherFactory.ObjectIdOf(email), Email = email,
            Status = PortalUserStatus.Approved, GroupId = group.Id, FirstSeenAt = now,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (email, group.Id);
    }

    private async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await AntiforgeryTokenAsync(client);
        using var form = new FormUrlEncodedContent(fields);
        return await client.PostAsync(new Uri(path, UriKind.Relative), form, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Default_group_exists_and_existing_technicians_still_see_everything()
    {
        await factory.SeedAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var group = await db.UserGroups.SingleAsync(g => g.IsDefault, TestContext.Current.CancellationToken);
            Assert.Equal("Default", group.Name);
            Assert.Equal(GroupListMode.Deny, group.Mode);
            Assert.True(group.CanEditConnections && group.CanOpenInHudu);
        }

        // Tecnico senza gruppo esplicito: gruppo predefinito, tutti i clienti.
        var client = await SignedInClientAsync("tecnico@example.com");
        var results = await client.GetStringAsync(new Uri("/?handler=Search&q=srv", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Contains("SRV-DC01", results, StringComparison.Ordinal);
        Assert.Contains("SRV-NOGW", results, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Allow_list_shows_only_the_listed_customers_everywhere()
    {
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Allow, [1]);
        var client = await SignedInClientAsync(email);
        var ct = TestContext.Current.CancellationToken;

        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        Assert.Contains("Cliente Uno", home, StringComparison.Ordinal);
        Assert.DoesNotContain("Cliente Due", home, StringComparison.Ordinal);

        var results = await client.GetStringAsync(new Uri("/?handler=Search&q=srv", UriKind.Relative), ct);
        Assert.Contains("SRV-DC01", results, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-NOGW", results, StringComparison.Ordinal);
        // Anche cercando per IP.
        Assert.DoesNotContain("SRV-NOGW", await client.GetStringAsync(new Uri("/?handler=Search&q=10.0.0.20", UriKind.Relative), ct), StringComparison.Ordinal);

        var hiddenCompany = await client.GetStringAsync(new Uri("/?c=2", UriKind.Relative), ct);
        Assert.Contains("Cliente non trovato", hiddenCompany, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-NOGW", hiddenCompany, StringComparison.Ordinal);

        // Connessione, preferito ed editor di un asset nascosto: come se non esistesse.
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = 20, key = "primary", mode = "direct" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/favorites/20", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/?handler=Editor&assetId=20", UriKind.Relative), ct)).StatusCode);
        var save = await PostFormAsync(client, "/?handler=SaveAsset", new() { ["AssetId"] = "20", ["Note"] = "non mio" });
        Assert.Equal(HttpStatusCode.NotFound, save.StatusCode);
        var offline = await PostApiAsync(client, "/api/offline", new { assetIds = new[] { 20 } });
        Assert.Equal(HttpStatusCode.NotFound, offline.StatusCode);

        // Il cliente visibile funziona normalmente.
        var ticket = await CreateTicketAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(ticket, factory.CreateConnectorToken(email))).StatusCode);
    }

    [Fact]
    public async Task Deny_list_hides_only_the_listed_customers()
    {
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Deny, [2]);
        var client = await SignedInClientAsync(email);
        var results = await client.GetStringAsync(new Uri("/?handler=Search&q=srv", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Contains("SRV-DC01", results, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-NOGW", results, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changing_group_stops_a_ticket_already_issued()
    {
        var (email, groupId) = await TechnicianInGroupAsync(GroupListMode.Allow, [1]);
        var client = await SignedInClientAsync(email);
        var ticket = await CreateTicketAsync(client);

        // Nel frattempo il cliente esce dall'elenco: il riscatto si ricontrolla.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.GroupCompanies.Where(g => g.GroupId == groupId).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        }

        var response = await RedeemAsync(ticket, factory.CreateConnectorToken(email));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("P@ssw0rd!", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Group_without_edit_permission_cannot_change_connections()
    {
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Deny, [], canEdit: false);
        var client = await SignedInClientAsync(email);
        var ct = TestContext.Current.CancellationToken;

        var page = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct);
        Assert.Contains("SRV-DC01", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit=", page, StringComparison.Ordinal);
        Assert.DoesNotContain("asp-page-handler=\"CompanyGateway\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=CompanyGateway", page, StringComparison.Ordinal);
        Assert.Contains("data-can-edit=\"off\"", page, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/?handler=Editor&assetId=10", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/?handler=BulkEditor&ids=10", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(new Uri("/?handler=Peers", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostFormAsync(client, "/?handler=SaveAsset", new() { ["AssetId"] = "10", ["Hidden"] = "true" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostFormAsync(client, "/?handler=Bulk", new() { ["AssetIds"] = "10", ["Visibility"] = "hide" })).StatusCode);
        await PostFormAsync(client, "/?handler=CompanyGateway", new() { ["companyId"] = "1", ["noRustDesk"] = "true" });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.AssetSettings.AnyAsync(s => s.AssetId == 10 && s.Hidden, ct));
        Assert.False(await db.CompanySettings.AnyAsync(s => s.CompanyId == 1 && s.NoRustDesk, ct));

        // Connettersi resta possibile.
        var ticket = await CreateTicketAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(ticket, factory.CreateConnectorToken(email))).StatusCode);
    }

    [Fact]
    public async Task Group_without_hudu_links_gets_none_in_portal_and_launcher()
    {
        using (var scope = factory.Services.CreateScope())
        {
            await factory.SeedAsync();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var asset = await db.Assets.SingleAsync(a => a.Id == 10, TestContext.Current.CancellationToken);
            asset.HuduUrl = "https://hudu.test/a/srv-dc01";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Deny, [], canOpenInHudu: false);
        var client = await SignedInClientAsync(email);
        var page = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("https://hudu.test/a/srv-dc01", page, StringComparison.Ordinal);

        var ticket = await CreateTicketAsync(client);
        var response = await RedeemAsync(ticket, factory.CreateConnectorToken(email));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("huduUrl").ValueKind);

        // Con il permesso il collegamento c'è.
        var allowed = await SignedInClientAsync("tecnico@example.com");
        Assert.Contains("https://hudu.test/a/srv-dc01", await allowed.GetStringAsync(new Uri("/?c=1", UriKind.Relative), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_manages_groups_and_approves_into_a_group()
    {
        var admin = await SignedInClientAsync("capo@example.com", confirmed: 0);
        var ct = TestContext.Current.CancellationToken;
        var name = "Esterni " + Guid.NewGuid().ToString("N")[..6];

        var created = await PostFormAsync(admin, "/Admin/Groups?handler=Create", new() { ["name"] = name });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var duplicate = await PostFormAsync(admin, "/Admin/Groups?handler=Create", new() { ["name"] = name.ToUpperInvariant() });
        Assert.Equal(HttpStatusCode.Redirect, duplicate.StatusCode);

        int groupId;
        int pendingId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var group = await db.UserGroups.SingleAsync(g => g.Name == name, ct);
            groupId = group.Id;
            // Un gruppo nuovo non vede nulla finché non si aggiungono clienti.
            Assert.Equal(GroupListMode.Allow, group.Mode);
            var pending = new PortalUser
            {
                TenantId = LauncherFactory.TenantId, ObjectId = "oid-nuovo-" + name, Email = $"nuovo-{groupId}@example.com",
                Status = PortalUserStatus.Pending, FirstSeenAt = DateTimeOffset.UtcNow,
            };
            db.PortalUsers.Add(pending);
            await db.SaveChangesAsync(ct);
            pendingId = pending.Id;
        }

        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=AddCompanies", new() { ["companyIds"] = "2" });
        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=Permissions", new() { ["canOpenInHudu"] = "true" });
        await PostFormAsync(admin, "/Admin/Users?handler=Approve", new() { ["id"] = pendingId.ToString(System.Globalization.CultureInfo.InvariantCulture), ["admin"] = "false", ["groupId"] = groupId.ToString(System.Globalization.CultureInfo.InvariantCulture) });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var group = await db.UserGroups.SingleAsync(g => g.Id == groupId, ct);
            Assert.False(group.CanEditConnections);
            Assert.True(group.CanOpenInHudu);
            Assert.True(await db.GroupCompanies.AnyAsync(g => g.GroupId == groupId && g.CompanyId == 2, ct));
            var user = await db.PortalUsers.SingleAsync(u => u.Id == pendingId, ct);
            Assert.Equal(PortalUserStatus.Approved, user.Status);
            Assert.Equal(groupId, user.GroupId);
            Assert.Equal(1, await db.UserGroups.CountAsync(g => g.Name.ToLower() == name.ToLower(), ct));
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "group.update" && e.Target == name, ct));
        }

        // Il gruppo predefinito non si elimina; un altro sì, e i suoi tecnici tornano nel predefinito.
        var defaultId = await DefaultGroupIdAsync();
        await PostFormAsync(admin, $"/Admin/Group/{defaultId}?handler=Delete", []);
        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=Delete", []);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await db.UserGroups.AnyAsync(g => g.Id == defaultId, ct));
            Assert.False(await db.UserGroups.AnyAsync(g => g.Id == groupId, ct));
            Assert.False(await db.GroupCompanies.AnyAsync(g => g.GroupId == groupId, ct));
            Assert.Equal(defaultId, (await db.PortalUsers.SingleAsync(u => u.Id == pendingId, ct)).GroupId);
        }

        var groupsPage = await admin.GetStringAsync(new Uri("/Admin/Groups", UriKind.Relative), ct);
        Assert.Contains("Default", groupsPage, StringComparison.Ordinal);
        var usersPage = await admin.GetStringAsync(new Uri("/Admin/Users?group=admin", UriKind.Relative), ct);
        Assert.Contains("capo@example.com", usersPage, StringComparison.Ordinal);
        Assert.DoesNotContain(">tecnico@example.com<", usersPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Technicians_cannot_manage_groups()
    {
        var client = await SignedInClientAsync("tecnico@example.com");
        var response = await client.GetAsync(new Uri("/Admin/Groups", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("AccessDenied", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    private async Task<int> DefaultGroupIdAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.UserGroups.Where(g => g.IsDefault).Select(g => g.Id).SingleAsync(TestContext.Current.CancellationToken);
    }
}
