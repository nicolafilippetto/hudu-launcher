using System.Globalization;
using Launcher.Server.Audit;
using Launcher.Server.Inventory;
using Launcher.Server.Security;
using Microsoft.AspNetCore.Mvc;

namespace Launcher.Server.Pages;

/// <summary>
/// Visibilità dei gruppi gestiti: elenco dei clienti a sinistra, come nelle connessioni; al centro il
/// riepilogo oppure gli asset del cliente scelto.
/// </summary>
// Una casella per asset: il limite predefinito dei campi (1024) non basta ai clienti più grandi.
[RequestFormLimits(ValueCountLimit = 20_000)]
public sealed class VisibilityModel(VisibilityService visibility, AuditService audit) : LauncherPageModel
{
    public const string AllGroups = "all";

    public IReadOnlyList<VisibilityOverview> Delegations { get; private set; } = [];
    /// <summary>Cliente aperto; null = riepilogo.</summary>
    public VisibilityCompanyView? Item { get; private set; }

    public async Task<IActionResult> OnGetAsync(int? delegationId, int? companyId, CancellationToken ct)
    {
        if (delegationId is { } delegation && companyId is { } company)
        {
            Item = await visibility.GetCompanyAsync(Email, delegation, company, ct);
            if (Item is null)
            {
                return NotFound();
            }
        }

        Delegations = await visibility.GetOverviewAsync(Email, ct);
        // Chi non è responsabile di nulla non deve sapere che la pagina esiste.
        return Delegations.Count == 0 && !User.IsInRole(Roles.Admin) ? NotFound() : Page();
    }

    /// <summary>
    /// Un asset per un gruppo (<paramref name="toggle"/>), gli asset spuntati per uno o tutti i gruppi, oppure
    /// "rest": conferma nascosti quelli su cui nessuno ha ancora scelto.
    /// </summary>
    public async Task<IActionResult> OnPostAsync(int? delegationId, int? companyId, string? choice, string? toggle, CancellationToken ct)
    {
        if (delegationId is not { } delegation || companyId is not { } company
            || await visibility.GetCompanyAsync(Email, delegation, company, ct) is not { } view)
        {
            return NotFound();
        }

        var groups = Request.Form["groupIds"].Contains(AllGroups) ? view.Groups.Select(g => g.Id).ToHashSet() : Ids("groupIds");
        var assets = Ids("assetIds");
        var rest = false;
        if (toggle?.Split(':') is [var g, var a, var single] && int.TryParse(g, out var groupId) && int.TryParse(a, out var assetId))
        {
            groups = [groupId];
            assets = [assetId];
            choice = single;
        }
        else if (choice == "rest")
        {
            rest = true;
            groups = view.Groups.Select(x => x.Id).ToHashSet();
            assets = view.Assets.Select(x => x.Asset.Id).ToHashSet();
        }

        VisibilityChoice? parsed = choice switch
        {
            "show" => VisibilityChoice.Show,
            "hide" => VisibilityChoice.Hide,
            "rest" when view.HiddenByDefault => VisibilityChoice.Hide,
            "default" => VisibilityChoice.Default,
            _ => null,
        };
        if (parsed is not { } wanted || groups.Count == 0 || assets.Count == 0)
        {
            FlashError = "Scegli almeno un asset e un gruppo.";
            return RedirectToPage(new { delegationId, companyId });
        }

        var changed = await visibility.ApplyAsync(view, groups, assets, wanted, rest, Email, ct);
        var verb = wanted switch { VisibilityChoice.Show => "mostrati", VisibilityChoice.Hide => "nascosti", _ => "riportati al predefinito" };
        foreach (var (group, names) in changed)
        {
            await audit.WriteAsync(new AuditEntry("visibility.update", Email, CompanyName: view.Company.Name, Target: group.Name,
                Details: $"{view.Delegation.Name}: {verb} {string.Join(", ", names)}"), HttpContext, ct);
        }

        Flash = changed.Count == 0 ? "Nessuna modifica: era già così."
            : toggle is not null ? $"{changed[0].Assets[0]}: {(wanted == VisibilityChoice.Show ? "visibile" : "nascosto")} per {changed[0].Group.Name}."
            : $"Visibilità salvata per {string.Join(", ", changed.Select(c => c.Group.Name))}.";
        return RedirectToPage(new { delegationId, companyId });
    }

    private HashSet<int> Ids(string field) =>
        Request.Form[field].Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0).ToHashSet();
}
