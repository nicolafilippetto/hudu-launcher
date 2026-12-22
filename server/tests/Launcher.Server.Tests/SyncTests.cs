using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

[Collection("Server")]
public sealed class SyncTests
{
    [Fact]
    public async Task Hudu_sync_completes_even_if_rustdesk_times_out()
    {
        // Istanza dedicata: la sincronizzazione sostituisce la cache e non deve toccare gli altri test.
        using var factory = new LauncherFactory();
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Peers.Add(new CachedPeer { Id = "999", Hostname = "VECCHIO" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await scope.ServiceProvider.GetRequiredService<SyncService>().RunAsync("test", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("RustDesk non raggiungibile", result.Message, StringComparison.Ordinal);
        var state = await db.SyncStates.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(state.LastSuccessAt);
        Assert.Contains("RustDesk", state.LastError, StringComparison.Ordinal);
        // La rubrica precedente resta valida.
        Assert.True(await db.Peers.AnyAsync(p => p.Id == "999", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Address_book_is_read_with_get_and_the_console_token()
    {
        using var factory = new ConsoleTokenFactory();
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<SyncService>().RunAsync("test", TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var peers = await db.Peers.AsNoTracking().OrderBy(p => p.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["100200300", "987654321"], peers.Select(p => p.Id));
        Assert.Equal("Clienti", peers[0].AddressBook);
        Assert.Equal("JUMP01", peers[0].Hostname);
    }

    [Fact]
    public async Task Related_passwords_are_read_from_hudu_relations()
    {
        using var factory = new ConsoleTokenFactory();
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<SyncService>().RunAsync("test", TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var password = await db.Passwords.AsNoTracking().SingleAsync(p => p.Id == 601, TestContext.Current.CancellationToken);
        Assert.Equal("20,21", password.RelatedAssets);
        Assert.Null(password.AssetId);
    }

    [Fact]
    public async Task Company_flags_are_read_from_hudu_and_only_company_flags_are_kept()
    {
        using var factory = new ConsoleTokenFactory();
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<SyncService>().RunAsync("test", TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var flag = Assert.Single(await db.CompanyFlags.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal((70, 2, 3), (flag.Id, flag.CompanyId, flag.FlagTypeId));
        Assert.Equal("Intervento in corso: sentire il referente", flag.Description);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero), flag.CreatedAt);
        Assert.Equal(["Critical", "Da rivedere"], await db.FlagTypes.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Name).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task New_customers_join_the_delegation_hidden_and_removed_ones_stay_out()
    {
        using var factory = new ConsoleTokenFactory { HuduCompanies = [1, 2, 3] };
        await factory.SeedAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sync = scope.ServiceProvider.GetRequiredService<SyncService>();
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        db.UserGroups.AddRange(
            new UserGroup { Id = 501, Name = "Consentiti", Mode = GroupListMode.Allow, CreatedAt = now, UpdatedAt = now },
            new UserGroup { Id = 502, Name = "Negati", Mode = GroupListMode.Deny, CreatedAt = now, UpdatedAt = now });
        // I clienti 1-3 sono già noti e l'amministratore li ha lasciati fuori.
        db.Delegations.AddRange(
            new VisibilityDelegation { Id = 51, Name = "Automatica", NewCompaniesAfterId = 3, CreatedAt = now, UpdatedAt = now },
            new VisibilityDelegation { Id = 52, Name = "Manuale", CreatedAt = now, UpdatedAt = now });
        db.DelegationGroups.AddRange(new DelegationGroup { GroupId = 501, DelegationId = 51 }, new DelegationGroup { GroupId = 502, DelegationId = 51 });
        await db.SaveChangesAsync(ct);

        async Task<List<(int Delegation, int Company, bool Hidden)>> DelegatedAsync() =>
            (await db.DelegationCompanies.AsNoTracking().OrderBy(c => c.CompanyId).ToListAsync(ct)).Select(c => (c.DelegationId, c.CompanyId, c.HiddenByDefault)).ToList();

        Assert.True((await sync.RunAsync("test", ct)).Success);
        Assert.Empty(await DelegatedAsync());

        // Arriva il 7: nella sola delega automatica, nascosto; solo il gruppo dei consentiti ne ha bisogno in elenco.
        factory.HuduCompanies = [1, 2, 3, 7];
        Assert.True((await sync.RunAsync("test", ct)).Success);
        Assert.Equal([(51, 7, true)], await DelegatedAsync());
        Assert.Equal([(501, 7)], (await db.GroupCompanies.AsNoTracking().ToListAsync(ct)).Select(c => (c.GroupId, c.CompanyId)));
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "delegation.update" && e.Target == "Automatica", ct));

        // Tolto a mano, sparito da Hudu e poi tornato: non rientra.
        await db.DelegationCompanies.ExecuteDeleteAsync(ct);
        await db.GroupCompanies.ExecuteDeleteAsync(ct);
        factory.HuduCompanies = [1, 2, 3];
        Assert.True((await sync.RunAsync("test", ct)).Success);
        factory.HuduCompanies = [1, 2, 3, 7];
        Assert.True((await sync.RunAsync("test", ct)).Success);
        Assert.Empty(await DelegatedAsync());
        Assert.Empty(await db.GroupCompanies.AsNoTracking().ToListAsync(ct));
    }

    /// <summary>Come RustDesk Server Pro con un token della console: GET sì, POST no.</summary>
    private sealed class ConsoleTokenFactory : LauncherFactory
    {
        protected override HttpMessageHandler CreateRustDeskHandler() => new ConsoleApi();

        private sealed class ConsoleApi : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method != HttpMethod.Get || request.Headers.Authorization?.Parameter != "token")
                {
                    return Task.FromResult(Json(System.Net.HttpStatusCode.Unauthorized, "{\"error\":\"Invalid token\"}"));
                }

                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
                return Task.FromResult(request.RequestUri.AbsolutePath switch
                {
                    "/api/ab/shared/profiles" => Json(System.Net.HttpStatusCode.OK, "{\"total\":1,\"data\":[{\"guid\":\"ab-1\",\"name\":\"Clienti\"}]}"),
                    "/api/ab/peers" when query["ab"] == "ab-1" => Json(System.Net.HttpStatusCode.OK,
                        "{\"total\":2,\"data\":[{\"id\":\"100200300\",\"hostname\":\"JUMP01\",\"alias\":\"JUMP 01\",\"tags\":[\"OTS\"]},{\"id\":\"987654321\",\"hostname\":\"SRV\"}]}"),
                    _ => Json(System.Net.HttpStatusCode.NotFound, "{}"),
                });
            }

            private static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
