using System.Globalization;
using System.Net;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>Deleghe di visibilità: scelta dei singoli asset da parte di un gruppo responsabile.</summary>
public sealed partial class IntegrationTests
{
    private const int ExtraVmId = 78;

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);

    private async Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Un secondo asset nel cliente 1; con le deleghe si toglie alla fine del test.</summary>
    private async Task<IAsyncDisposable> ExtraVmAsync()
    {
        await factory.SeedAsync();
        await DbAsync(db =>
        {
            db.Assets.Add(new CachedAsset
            {
                Id = ExtraVmId, CompanyId = 1, LayoutId = 28, LayoutName = "Virtual Machines", Name = "VM-RISERVATA",
                PrimaryIp = "10.0.0.78", IpamAddresses = "10.0.0.78", SearchText = "vm-riservata 10.0.0.78",
            });
            return db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        return new DelegationCleanup(factory);
    }

    private sealed class DelegationCleanup(LauncherFactory factory) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Assets.Where(a => a.Id == ExtraVmId).ExecuteDeleteAsync();
            await db.GroupAssetRules.ExecuteDeleteAsync();
            await db.DelegationCompanies.ExecuteDeleteAsync();
            await db.DelegationGroups.ExecuteDeleteAsync();
            await db.Delegations.ExecuteDeleteAsync();
        }
    }

    private Task<int> DelegationAsync(int? managerGroup, int[] groups, params (int Company, bool Hidden)[] companies) => DbAsync(async db =>
    {
        var now = DateTimeOffset.UtcNow;
        var delegation = new VisibilityDelegation { Name = "Delega " + Guid.NewGuid().ToString("N")[..8], ManagerGroupId = managerGroup, CreatedAt = now, UpdatedAt = now };
        db.Delegations.Add(delegation);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.DelegationGroups.AddRange(groups.Select(g => new DelegationGroup { GroupId = g, DelegationId = delegation.Id }));
        db.DelegationCompanies.AddRange(companies.Select(c => new DelegationCompany { DelegationId = delegation.Id, CompanyId = c.Company, HiddenByDefault = c.Hidden }));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return delegation.Id;
    });

    private Task<List<GroupAssetRule>> RulesAsync(int groupId) =>
        DbAsync(db => db.GroupAssetRules.AsNoTracking().Where(r => r.GroupId == groupId).ToListAsync(TestContext.Current.CancellationToken));

    private static Task<string> PageAsync(HttpClient client, string path) =>
        client.GetStringAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path) =>
        (await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode;

    [Fact]
    public async Task Manager_opens_single_assets_of_a_customer_hidden_by_default()
    {
        await using var _ = await ExtraVmAsync();
        var (manager, managerGroup) = await TechnicianInGroupAsync(GroupListMode.Deny, [], canEdit: false);
        var (member, group) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var id = await DelegationAsync(managerGroup, [group], (1, true));
        var client = await SignedInClientAsync(member);

        // Finché nessuno sceglie, il cliente non esiste: nemmeno il nome.
        Assert.DoesNotContain("Cliente Uno", await PageAsync(client, "/"), StringComparison.Ordinal);
        Assert.Contains("Cliente non trovato", await PageAsync(client, "/?c=1"), StringComparison.Ordinal);
        Assert.Contains("SRV-NOGW", await PageAsync(client, "/?c=2"), StringComparison.Ordinal);

        var boss = await SignedInClientAsync(manager);
        Assert.Contains(" 0/2<", await PageAsync(boss, "/visibilita"), StringComparison.Ordinal);
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["groupIds"] = Text(group), ["assetIds"] = "10", ["choice"] = "show" });
        var overview = await PageAsync(boss, "/visibilita");
        Assert.Contains(" 1/2<", overview, StringComparison.Ordinal);
        Assert.Contains("1 da valutare", overview, StringComparison.Ordinal);

        var company = await PageAsync(client, "/?c=1");
        Assert.Contains("SRV-DC01", company, StringComparison.Ordinal);
        Assert.DoesNotContain("VM-RISERVATA", company, StringComparison.Ordinal);
        Assert.DoesNotContain("VM-RISERVATA", await PageAsync(client, "/?handler=Search&q=10.0.0.78"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(await CreateTicketAsync(client), factory.CreateConnectorToken(member))).StatusCode);

        // L'asset non scelto non si raggiunge da nessuna strada, conoscendone anche l'ID.
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = ExtraVmId, key = "primary", mode = "direct" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/offline", new { assetIds = new[] { ExtraVmId } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, $"/api/favorites/{ExtraVmId}", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/?handler=Editor&assetId={ExtraVmId}"));
        Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(client, "/?handler=SaveAsset", new() { ["AssetId"] = Text(ExtraVmId), ["Note"] = "x" })).StatusCode);

        // Il gateway vale per tutto il cliente: chi ne vede una parte non lo cambia.
        Assert.DoesNotContain("handler=CompanyGateway", company, StringComparison.Ordinal);
        await PostFormAsync(client, "/?handler=CompanyGateway", new() { ["companyId"] = "1", ["noRustDesk"] = "true" });
        Assert.False(await DbAsync(db => db.CompanySettings.AnyAsync(s => s.CompanyId == 1 && s.NoRustDesk, TestContext.Current.CancellationToken)));

        Assert.True(await DbAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "visibility.update" && e.UserEmail == manager, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Hiding_an_asset_stops_a_ticket_already_issued()
    {
        await using var _ = await ExtraVmAsync();
        var (manager, managerGroup) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var (member, group) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var id = await DelegationAsync(managerGroup, [group], (1, false));
        var client = await SignedInClientAsync(member);
        Assert.Contains("VM-RISERVATA", await PageAsync(client, "/?c=1"), StringComparison.Ordinal);
        var ticket = await CreateTicketAsync(client);

        var boss = await SignedInClientAsync(manager);
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["toggle"] = $"{group}:10:hide" });

        var response = await RedeemAsync(ticket, factory.CreateConnectorToken(member));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain("P@ssw0rd!", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain("SRV-DC01", await PageAsync(client, "/?c=1"), StringComparison.Ordinal);

        // "Predefinito" toglie la scelta.
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["groupIds"] = Text(group), ["assetIds"] = "10", ["choice"] = "default" });
        Assert.Empty(await RulesAsync(group));
        Assert.Contains("SRV-DC01", await PageAsync(client, "/?c=1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Manager_cannot_act_outside_the_delegation_or_beyond_what_they_see()
    {
        await using var _ = await ExtraVmAsync();
        // Il responsabile vede solo il cliente 1; la delega comprende anche il 2.
        var (manager, managerGroup) = await TechnicianInGroupAsync(GroupListMode.Allow, [1]);
        var (_, group) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var (_, stranger) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var id = await DelegationAsync(managerGroup, [group], (1, true), (2, true));
        var other = await DelegationAsync(null, [stranger], (1, true));
        var boss = await SignedInClientAsync(manager);

        Assert.DoesNotContain("Cliente Due", await PageAsync(boss, "/visibilita"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(boss, $"/visibilita/{id}/2"));
        Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(boss, $"/visibilita/{id}/2", new() { ["toggle"] = $"{group}:20:show" })).StatusCode);
        // Asset di un altro cliente, gruppo di un'altra delega, il proprio gruppo: ignorati.
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["toggle"] = $"{group}:20:show" });
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["toggle"] = $"{stranger}:10:show" });
        await PostFormAsync(boss, $"/visibilita/{id}/1", new() { ["toggle"] = $"{managerGroup}:10:show" });
        Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(boss, $"/visibilita/{other}/1", new() { ["toggle"] = $"{stranger}:10:show" })).StatusCode);
        Assert.Empty(await RulesAsync(group));
        Assert.Empty(await RulesAsync(stranger));
        Assert.Empty(await RulesAsync(managerGroup));

        // Essere responsabile non apre l'amministrazione.
        Assert.Equal(HttpStatusCode.Redirect, await StatusAsync(boss, "/Admin/Delegations"));
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(boss, $"/Admin/Delegation/{id}?handler=Companies", new() { ["ids"] = "1", ["operation"] = "exclude" })).StatusCode);
        Assert.True(await DbAsync(db => db.DelegationCompanies.AnyAsync(c => c.DelegationId == id && c.CompanyId == 1, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Managed_technicians_and_others_cannot_use_the_visibility_pages()
    {
        await using var _ = await ExtraVmAsync();
        var (_, managerGroup) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var (member, group) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var id = await DelegationAsync(managerGroup, [group], (1, false));
        foreach (var email in new[] { member, "tecnico@example.com" })
        {
            var client = await SignedInClientAsync(email);
            Assert.DoesNotContain("/visibilita", await PageAsync(client, "/?c=1"), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, "/visibilita"));
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/visibilita/{id}/1"));
            Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(client, $"/visibilita/{id}/1", new() { ["toggle"] = $"{group}:10:hide" })).StatusCode);
        }

        Assert.Empty(await RulesAsync(group));
    }

    [Fact]
    public async Task Showing_an_asset_never_overrides_the_lists_of_the_group()
    {
        await using var _ = await ExtraVmAsync();
        var (noCustomer, closed) = await TechnicianInGroupAsync(GroupListMode.Allow, [2]);
        var (noLayout, filtered) = await TechnicianInGroupAsync(GroupListMode.Deny, [], layouts: [28]);
        var id = await DelegationAsync(null, [closed, filtered], (1, true));
        var admin = await SignedInClientAsync("capo@example.com");
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["toggle"] = $"{closed}:10:show" });
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["toggle"] = $"{filtered}:10:show" });
        Assert.Empty(await RulesAsync(closed));
        Assert.Empty(await RulesAsync(filtered));

        // Anche con la scelta già scritta nel database vincono gli elenchi del gruppo.
        await DbAsync(db =>
        {
            db.GroupAssetRules.AddRange(new GroupAssetRule { GroupId = closed, AssetId = 10, Visible = true }, new GroupAssetRule { GroupId = filtered, AssetId = 10, Visible = true });
            return db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        foreach (var email in new[] { noCustomer, noLayout })
        {
            var client = await SignedInClientAsync(email);
            Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = 10, key = "primary", mode = "direct" })).StatusCode);
        }
    }

    [Fact]
    public async Task Admin_configures_a_delegation_with_safe_roles()
    {
        await using var _ = await ExtraVmAsync();
        var (_, managerGroup) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var (_, group) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var admin = await SignedInClientAsync("capo@example.com");
        var ct = TestContext.Current.CancellationToken;
        var name = "Area " + Guid.NewGuid().ToString("N")[..6];
        await PostFormAsync(admin, "/Admin/Delegations?handler=Create", new() { ["name"] = name });
        var id = await DbAsync(db => db.Delegations.Where(d => d.Name == name).Select(d => d.Id).SingleAsync(ct));
        var url = $"/Admin/Delegation/{id}?handler=";
        Task<int?> ManagerAsync() => DbAsync(db => db.Delegations.Where(d => d.Id == id).Select(d => d.ManagerGroupId).SingleAsync(ct));

        // Il gruppo predefinito riceve i nuovi utenti: non può essere responsabile.
        await PostFormAsync(admin, url + "Manager", new() { ["groupId"] = Text(await DefaultGroupIdAsync()) });
        Assert.Null(await ManagerAsync());
        await PostFormAsync(admin, url + "Manager", new() { ["groupId"] = Text(managerGroup) });
        Assert.Equal(managerGroup, await ManagerAsync());
        await PostFormAsync(admin, $"/Admin/Group/{managerGroup}?handler=MakeDefault", []);
        Assert.NotEqual(managerGroup, await DefaultGroupIdAsync());

        // Il responsabile non può essere gestito, e un gestito non può diventare responsabile.
        await PostFormAsync(admin, url + "AddGroup", new() { ["groupId"] = Text(managerGroup) });
        await PostFormAsync(admin, url + "AddGroup", new() { ["groupId"] = Text(group) });
        await PostFormAsync(admin, url + "Manager", new() { ["groupId"] = Text(group) });
        Assert.Equal(managerGroup, await ManagerAsync());
        Assert.Equal([group], await DbAsync(db => db.DelegationGroups.Where(g => g.DelegationId == id).Select(g => g.GroupId).ToListAsync(ct)));

        await PostFormAsync(admin, url + "Companies", new() { ["ids"] = "1", ["operation"] = "hidden" });
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["toggle"] = $"{group}:10:show" });
        Assert.Single(await RulesAsync(group));
        var page = await PageAsync(admin, $"/Admin/Delegation/{id}");
        Assert.Contains("Cliente Uno", page, StringComparison.Ordinal);
        Assert.Contains(name, await PageAsync(admin, "/Admin/Delegations"), StringComparison.Ordinal);
        Assert.Contains(name, await PageAsync(admin, $"/Admin/Group/{group}"), StringComparison.Ordinal);

        // La copia di un gruppo gestito non vede più dell'originale.
        var copyUrl = (await PostFormAsync(admin, $"/Admin/Group/{group}?handler=Duplicate", [])).Headers.Location!.ToString();
        var copy = int.Parse(copyUrl.Split('/')[^1].Split('?')[0], CultureInfo.InvariantCulture);
        Assert.True(await DbAsync(db => db.DelegationGroups.AnyAsync(g => g.GroupId == copy && g.DelegationId == id, ct)));
        Assert.Equal(10, Assert.Single(await RulesAsync(copy)).AssetId);

        // Eliminato il gruppo responsabile, i limiti restano.
        await PostFormAsync(admin, $"/Admin/Group/{managerGroup}?handler=Delete", []);
        Assert.Null(await ManagerAsync());
        Assert.True(await DbAsync(db => db.DelegationCompanies.AnyAsync(c => c.DelegationId == id, ct)));

        await PostFormAsync(admin, url + "Companies", new() { ["ids"] = "1", ["operation"] = "exclude" });
        Assert.Empty(await RulesAsync(group));
        // Nascosto ai gruppi gestiti, copia compresa.
        foreach (var managed in new[] { group, copy })
        {
            Assert.True(await DbAsync(db => db.GroupCompanies.AnyAsync(c => c.GroupId == managed && c.CompanyId == 1, ct)));
        }

        await PostFormAsync(admin, url + "Delete", []);
        Assert.False(await DbAsync(db => db.DelegationGroups.AnyAsync(g => g.DelegationId == id, ct)));
        Assert.True(await DbAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "delegation.delete" && e.Target == name, ct)));
    }

    [Fact]
    public async Task Taking_a_delegation_apart_never_reopens_what_it_hid()
    {
        await using var _ = await ExtraVmAsync();
        var admin = await SignedInClientAsync("capo@example.com");
        var (removed, first) = await TechnicianInGroupAsync(GroupListMode.Allow, [1, 2]);
        var (deleted, second) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        // Cliente 1 visibile di default, con un asset nascosto a mano; cliente 2 nascosto di default.
        var id = await DelegationAsync(null, [first, second], (1, false), (2, true));
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["groupIds"] = "all", ["assetIds"] = Text(ExtraVmId), ["choice"] = "hide" });
        Assert.Single(await RulesAsync(first));
        Assert.Single(await RulesAsync(second));

        await PostFormAsync(admin, $"/Admin/Delegation/{id}?handler=RemoveGroup", new() { ["groupId"] = Text(first) });
        await PostFormAsync(admin, $"/Admin/Delegation/{id}?handler=Delete", []);
        foreach (var email in new[] { removed, deleted })
        {
            var client = await SignedInClientAsync(email);
            Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = ExtraVmId, key = "primary", mode = "direct" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await PostApiAsync(client, "/api/connect", new { assetId = 20, key = "primary", mode = "direct" })).StatusCode);
        }
    }

    [Fact]
    public async Task Customers_outside_the_delegation_follow_the_group_rules()
    {
        await using var _ = await ExtraVmAsync();
        var ct = TestContext.Current.CancellationToken;
        var admin = await SignedInClientAsync("capo@example.com");
        var (member, group) = await TechnicianInGroupAsync(GroupListMode.Allow, [1, 2]);
        var id = await DelegationAsync(null, [group], (1, true), (2, true));
        var client = await SignedInClientAsync(member);
        async Task<bool> SeesAsync(string asset) => (await PageAsync(client, "/?handler=Search&q=srv")).Contains(asset, StringComparison.Ordinal);
        Task BulkAsync(string operation, string companies) =>
            PostFormAsync(admin, $"/Admin/Delegation/{id}?handler=Companies", new() { ["ids"] = companies, ["operation"] = operation });
        Assert.False(await SeesAsync("SRV-NOGW"));

        // Fuori dalla delega: l'elenco del gruppo non cambia e il gruppo lo vede per intero.
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["toggle"] = $"{group}:{ExtraVmId}:show" });
        await BulkAsync("remove", "1");
        await BulkAsync("remove", "2");
        Assert.True(await SeesAsync("SRV-NOGW"));
        Assert.Empty(await RulesAsync(group));
        Assert.Equal([1, 2], await DbAsync(db => db.GroupCompanies.Where(c => c.GroupId == group).Select(c => c.CompanyId).OrderBy(c => c).ToListAsync(ct)));

        // Fuori anche dagli elenchi: non lo vede più, e l'altro cliente resta com'era.
        await BulkAsync("exclude", "2");
        Assert.False(await SeesAsync("SRV-NOGW"));
        Assert.Equal([1], await DbAsync(db => db.GroupCompanies.Where(c => c.GroupId == group).Select(c => c.CompanyId).ToListAsync(ct)));

        // Dentro con un predefinito, poi con l'altro.
        await BulkAsync("visible", "1");
        await BulkAsync("hidden", "1");
        Assert.True((await DbAsync(db => db.DelegationCompanies.SingleAsync(c => c.DelegationId == id, ct))).HiddenByDefault);

        // Un'operazione sconosciuta o un cliente inesistente non cambiano nulla.
        await BulkAsync("altro", "1");
        await BulkAsync("hidden", "987654");
        Assert.Equal(1, await DbAsync(db => db.DelegationCompanies.CountAsync(c => c.DelegationId == id, ct)));
    }

    [Fact]
    public async Task Delegation_customers_can_be_searched_and_filtered()
    {
        var admin = await SignedInClientAsync("capo@example.com");
        var (_, group) = await TechnicianInGroupAsync(GroupListMode.Allow, [2]);
        var id = await DelegationAsync(null, [group], (1, true));
        async Task<(bool One, bool Two)> ListedAsync(string filter)
        {
            var page = await PageAsync(admin, $"/Admin/Delegation/{id}?tab=customers&{filter}");
            return (page.Contains("aria-label=\"Seleziona Cliente Uno\"", StringComparison.Ordinal), page.Contains("aria-label=\"Seleziona Cliente Due\"", StringComparison.Ordinal));
        }

        Assert.Equal((true, true), await ListedAsync(""));
        Assert.Equal((false, true), await ListedAsync("q=due+cliente"));
        Assert.Equal((true, false), await ListedAsync("state=hidden"));
        Assert.Equal((false, false), await ListedAsync("state=visible"));
        Assert.Equal((false, true), await ListedAsync("state=open"));
        Assert.Equal((false, false), await ListedAsync("state=closed"));

        // Dopo un'azione si torna allo stesso filtro.
        var response = await PostFormAsync(admin, $"/Admin/Delegation/{id}?handler=Companies",
            new() { ["ids"] = "1", ["operation"] = "visible", ["tab"] = "customers", ["state"] = "hidden", ["q"] = "uno" });
        Assert.Contains("state=hidden", response.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Contains("q=uno", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirming_the_rest_hides_only_undecided_assets()
    {
        await using var _ = await ExtraVmAsync();
        var admin = await SignedInClientAsync("capo@example.com");
        var (_, first) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var (_, second) = await TechnicianInGroupAsync(GroupListMode.Deny, []);
        var id = await DelegationAsync(null, [first, second], (1, true));
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["toggle"] = $"{first}:10:show" });
        await PostFormAsync(admin, $"/visibilita/{id}/1", new() { ["choice"] = "rest" });
        Assert.Equal([(10, true), (ExtraVmId, false)], (await RulesAsync(first)).OrderBy(r => r.AssetId).Select(r => (r.AssetId, r.Visible)));
        Assert.Equal([(10, false), (ExtraVmId, false)], (await RulesAsync(second)).OrderBy(r => r.AssetId).Select(r => (r.AssetId, r.Visible)));
        Assert.DoesNotContain("da valutare", await PageAsync(admin, $"/visibilita/{id}/1"), StringComparison.Ordinal);
    }
}
