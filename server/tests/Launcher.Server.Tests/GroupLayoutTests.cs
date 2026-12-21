using System.Net;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Gruppi: elenco dei layout, che si somma a quello dei clienti.</summary>
public sealed partial class IntegrationTests
{
    private const int SwitchLayoutId = 77;
    private const int SwitchAssetId = 77;

    /// <summary>Un layout in più (switch) con un asset nel cliente 1, tolto alla fine del test.</summary>
    private async Task<IAsyncDisposable> SwitchLayoutAsync()
    {
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Layouts.Add(new CachedLayout { Id = SwitchLayoutId, Name = "Switches" });
        db.LayoutConfigs.Add(new LayoutConfig { LayoutId = SwitchLayoutId, LayoutName = "Switches", Enabled = true, IpFieldLabel = "IP Address" });
        db.Assets.Add(new CachedAsset
        {
            Id = SwitchAssetId, CompanyId = 1, LayoutId = SwitchLayoutId, LayoutName = "Switches", Name = "SW-CORE01",
            PrimaryIp = "10.0.0.77", IpamAddresses = "10.0.0.77", SearchText = "sw-core01",
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return new Cleanup(factory);
    }

    private sealed class Cleanup(LauncherFactory factory) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Assets.Where(a => a.Id == SwitchAssetId).ExecuteDeleteAsync();
            await db.LayoutConfigs.Where(l => l.LayoutId == SwitchLayoutId).ExecuteDeleteAsync();
            await db.Layouts.Where(l => l.Id == SwitchLayoutId).ExecuteDeleteAsync();
            await db.GroupLayouts.Where(l => l.LayoutId == SwitchLayoutId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Layout_allow_list_adds_to_the_customer_list_everywhere()
    {
        await using var _ = await SwitchLayoutAsync();
        // Tutti i clienti, ma solo gli switch.
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Deny, [], layoutMode: GroupListMode.Allow, layouts: [SwitchLayoutId]);
        var client = await SignedInClientAsync(email);
        var ct = TestContext.Current.CancellationToken;

        Assert.Contains("SW-CORE01", await client.GetStringAsync(new Uri("/?handler=Search&q=sw-core", UriKind.Relative), ct), StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-DC01", await client.GetStringAsync(new Uri("/?handler=Search&q=srv", UriKind.Relative), ct), StringComparison.Ordinal);

        var company = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct);
        Assert.Contains("SW-CORE01", company, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-DC01", company, StringComparison.Ordinal);

        // Il cliente 2 ha solo macchine virtuali: non compare nell'elenco dei clienti.
        var home = await client.GetStringAsync(new Uri("/", UriKind.Relative), ct);
        Assert.Contains("Cliente Uno", home, StringComparison.Ordinal);
        Assert.DoesNotContain("Cliente Due", home, StringComparison.Ordinal);

        // Un asset di un layout escluso: come se non esistesse, anche per il Launcher.
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary", mode = "direct" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/?handler=Editor&assetId=10", UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/offline", new { assetIds = new[] { 10 } })).StatusCode);
    }

    [Fact]
    public async Task Layout_deny_list_hides_only_those_layouts_within_the_allowed_customers()
    {
        await using var _ = await SwitchLayoutAsync();
        // Solo il cliente 1, senza le macchine virtuali.
        var (email, _) = await TechnicianInGroupAsync(GroupListMode.Allow, [1], layoutMode: GroupListMode.Deny, layouts: [28]);
        var client = await SignedInClientAsync(email);
        var ct = TestContext.Current.CancellationToken;

        var company = await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct);
        Assert.Contains("SW-CORE01", company, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-DC01", company, StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-NOGW", await client.GetStringAsync(new Uri("/?handler=Search&q=srv", UriKind.Relative), ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ticket_stops_when_the_layout_leaves_the_group()
    {
        var (email, groupId) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var client = await SignedInClientAsync(email);
        var ticket = await CreateTicketAsync(client);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.GroupLayouts.Add(new GroupLayout { GroupId = groupId, LayoutId = 28 });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var response = await RedeemAsync(ticket, factory.CreateConnectorToken(email));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain("P@ssw0rd!", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_manages_the_layout_list_of_a_group()
    {
        await using var _ = await SwitchLayoutAsync();
        var (email, groupId) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var admin = await SignedInClientAsync("capo@example.com");
        var ct = TestContext.Current.CancellationToken;

        var tab = await admin.GetStringAsync(new Uri($"/Admin/Group/{groupId}?tab=layouts", UriKind.Relative), ct);
        Assert.Contains("Switches", tab, StringComparison.Ordinal);
        Assert.Contains("Il gruppo vede gli asset di tutti i layout", tab, StringComparison.Ordinal);

        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=LayoutMode", new() { ["mode"] = "allow" });
        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=AddLayouts", new() { ["layoutIds"] = SwitchLayoutId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var groups = await admin.GetStringAsync(new Uri("/Admin/Groups", UriKind.Relative), ct);
        Assert.Contains("Layout: solo 1 layout", groups, StringComparison.Ordinal);

        var client = await SignedInClientAsync(email);
        Assert.DoesNotContain("SRV-DC01", await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct), StringComparison.Ordinal);

        // La modalità è salvata; togliendo il layout e tornando ai negati si rivede tutto.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var group = await db.UserGroups.AsNoTracking().SingleAsync(g => g.Id == groupId, ct);
            Assert.Equal(GroupListMode.Allow, group.LayoutMode);
        }

        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=RemoveLayout", new() { ["layoutId"] = SwitchLayoutId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        await PostFormAsync(admin, $"/Admin/Group/{groupId}?handler=LayoutMode", new() { ["mode"] = "deny" });
        Assert.Contains("SRV-DC01", await client.GetStringAsync(new Uri("/?c=1", UriKind.Relative), ct), StringComparison.Ordinal);
    }
}
