using System.Globalization;
using Launcher.Server.Audit;
using Launcher.Server.Inventory;
using Microsoft.AspNetCore.Mvc;

namespace Launcher.Server.Pages;

/// <summary>Scelta degli asset di un cliente che vedono i gruppi gestiti da una delega.</summary>
// Una casella per asset: il limite predefinito dei campi (1024) non basta ai clienti più grandi.
[RequestFormLimits(ValueCountLimit = 20_000)]
public sealed class VisibilityCompanyModel(VisibilityService visibility, AuditService audit) : LauncherPageModel
{
    public VisibilityCompanyView Item { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(int delegationId, int companyId, CancellationToken ct)
    {
        if (await visibility.GetCompanyAsync(Email, delegationId, companyId, ct) is not { } view)
        {
            return NotFound();
        }

        Item = view;
        return Page();
    }

    /// <summary>Asset e gruppi spuntati più l'azione, oppure un solo asset per un solo gruppo (pulsante nella tabella).</summary>
    public async Task<IActionResult> OnPostAsync(int delegationId, int companyId, string? choice, string? toggle, CancellationToken ct)
    {
        if (await visibility.GetCompanyAsync(Email, delegationId, companyId, ct) is not { } view)
        {
            return NotFound();
        }

        var groups = Ids("groupIds");
        var assets = Ids("assetIds");
        if (toggle?.Split(':') is [var g, var a, var single] && int.TryParse(g, out var groupId) && int.TryParse(a, out var assetId))
        {
            groups = [groupId];
            assets = [assetId];
            choice = single;
        }

        VisibilityChoice? parsed = choice switch
        {
            "show" => VisibilityChoice.Show,
            "hide" => VisibilityChoice.Hide,
            "default" => VisibilityChoice.Default,
            _ => null,
        };
        if (parsed is not { } wanted || groups.Count == 0 || assets.Count == 0)
        {
            FlashError = "Scegli almeno un asset e un gruppo.";
            return RedirectToPage(new { delegationId, companyId });
        }

        var changed = await visibility.ApplyAsync(view, groups, assets, wanted, Email, ct);
        var verb = wanted switch { VisibilityChoice.Show => "mostrati", VisibilityChoice.Hide => "nascosti", _ => "riportati al predefinito" };
        foreach (var (group, names) in changed)
        {
            await audit.WriteAsync(new AuditEntry("visibility.update", Email, CompanyName: view.Company.Name, Target: group.Name,
                Details: $"{view.Delegation.Name}: {verb} {string.Join(", ", names)}"), HttpContext, ct);
        }

        Flash = changed.Count == 0 ? "Nessuna modifica: era già così." : "Visibilità salvata: vale dalla prossima richiesta dei tecnici.";
        return RedirectToPage(new { delegationId, companyId });
    }

    private HashSet<int> Ids(string field) =>
        Request.Form[field].Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).ToHashSet();
}
