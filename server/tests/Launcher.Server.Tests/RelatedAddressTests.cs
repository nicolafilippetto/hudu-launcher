using System.Net;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Server.Tests;

/// <summary>IP correlati all'asset in Hudu: si scelgono nell'editor come quelli assegnati.</summary>
public sealed partial class IntegrationTests
{
    [Fact]
    public async Task A_related_ip_can_be_chosen_as_the_address_but_others_cannot()
    {
        var ct = TestContext.Current.CancellationToken;
        await factory.SeedAsync();
        var client = await SignedInClientAsync("tecnico@example.com");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Assets.Add(new CachedAsset
            {
                Id = 42, CompanyId = 1, LayoutId = 28, LayoutName = "Virtual Machines", Name = "SRV-WAF",
                IpamAddresses = "10.0.0.42", RelatedAddresses = "198.51.100.42", SearchText = "srv-waf",
            });
            await db.SaveChangesAsync(ct);
        }

        try
        {
            var editor = await client.GetStringAsync(new Uri("/?handler=Editor&assetId=42", UriKind.Relative), ct);
            Assert.Contains("198.51.100.42 (correlato in Hudu)", editor, StringComparison.Ordinal);

            var other = await PostFormAsync(client, "/?handler=SaveAsset", new()
            {
                ["AssetId"] = "42", ["Host"] = "198.51.100.99", ["NoGateway"] = "true", ["PasswordId"] = "none",
            });
            Assert.Contains("IPAM di Hudu per questo asset", await other.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            var saved = await PostFormAsync(client, "/?handler=SaveAsset", new()
            {
                ["AssetId"] = "42", ["Host"] = "198.51.100.42", ["NoGateway"] = "true", ["PasswordId"] = "none",
            });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var scope = factory.Services.CreateScope();
            var setting = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AssetSettings.AsNoTracking().SingleAsync(s => s.AssetId == 42, ct);
            Assert.Equal("198.51.100.42", setting.Host);
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AssetSettings.Where(s => s.AssetId == 42).ExecuteDeleteAsync(ct);
            await db.Assets.Where(a => a.Id == 42).ExecuteDeleteAsync(ct);
        }
    }
}
