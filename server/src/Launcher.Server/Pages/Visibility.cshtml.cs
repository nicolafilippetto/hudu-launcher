using Launcher.Server.Inventory;
using Microsoft.AspNetCore.Mvc;

namespace Launcher.Server.Pages;

/// <summary>Riepilogo delle deleghe dell'utente: clienti e gruppi gestiti, con quanti asset si vedono.</summary>
public sealed class VisibilityModel(VisibilityService visibility) : LauncherPageModel
{
    public IReadOnlyList<VisibilityOverview> Delegations { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        Delegations = await visibility.GetOverviewAsync(Email, ct);
        // Chi non è responsabile di nulla non deve sapere che la pagina esiste.
        return Delegations.Count == 0 && !User.IsInRole(Security.Roles.Admin) ? NotFound() : Page();
    }
}
