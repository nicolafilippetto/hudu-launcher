using Launcher.Server.Audit;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Cliente nell'elenco della delega.</summary>
/// <param name="Name">null se il cliente non è più in Hudu.</param>
/// <param name="HiddenByDefault">Predefinito dei suoi asset; null = fuori dalla delega, valgono le regole dei gruppi.</param>
/// <param name="Groups">Gruppi gestiti che hanno il cliente secondo il proprio elenco.</param>
public sealed record DelegationCompanyRow(int Id, string? Name, bool? HiddenByDefault, IReadOnlyList<string> Groups);

/// <summary>Una delega di visibilità: gruppo responsabile, gruppi gestiti e clienti con il loro predefinito.</summary>
// Una casella per cliente: il limite predefinito dei campi (1024) può non bastare.
[RequestFormLimits(ValueCountLimit = 20_000)]
public sealed class DelegationModel(AppDbContext db, AuditService audit) : LauncherPageModel
{
    public VisibilityDelegation Delegation { get; private set; } = null!;
    /// <summary>Gruppi che possono fare da responsabile: non gestiti da alcuna delega e non predefiniti.</summary>
    public IReadOnlyList<UserGroup> ManagerOptions { get; private set; } = [];
    public IReadOnlyList<UserGroup> Groups { get; private set; } = [];
    /// <summary>Gruppi che si possono aggiungere: non gestiti altrove e non responsabili.</summary>
    public IReadOnlyList<UserGroup> GroupOptions { get; private set; } = [];
    public IReadOnlyList<DelegationCompanyRow> Companies { get; private set; } = [];
    public int CompaniesTotal { get; private set; }
    public int Managed { get; private set; }
    /// <summary>Clienti fuori dalla delega che almeno un gruppo gestito vede per intero, per le proprie regole.</summary>
    public int Open { get; private set; }

    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    [BindProperty(Name = "q", SupportsGet = true)]
    public string? Query { get; set; }

    [BindProperty(Name = "state", SupportsGet = true)]
    public string? StateFilter { get; set; }

    /// <summary>Il responsabile usa l'elenco dei consentiti: i clienti nuovi non li vede finché non gli si aggiungono.</summary>
    public UserGroup? ManagerWithAllowList { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        if (await db.Delegations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct) is not { } delegation)
        {
            return NotFound();
        }

        Delegation = delegation;
        var groups = (await db.UserGroups.AsNoTracking().ToListAsync(ct)).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var managed = await db.DelegationGroups.AsNoTracking().ToDictionaryAsync(g => g.GroupId, g => g.DelegationId, ct);
        var managers = await db.Delegations.AsNoTracking().Where(d => d.ManagerGroupId != null).Select(d => d.ManagerGroupId!.Value).ToListAsync(ct);
        ManagerOptions = groups.Where(g => !managed.ContainsKey(g.Id) && !g.IsDefault).ToList();
        Groups = groups.Where(g => managed.TryGetValue(g.Id, out var d) && d == id).ToList();
        GroupOptions = groups.Where(g => !managed.ContainsKey(g.Id) && !managers.Contains(g.Id)).ToList();

        // Una delega appena creata parte dai gruppi: senza, i clienti non hanno effetto.
        Tab = Tab is "customers" or "groups" ? Tab : Groups.Count == 0 ? "groups" : "customers";
        var listed = await db.DelegationCompanies.AsNoTracking().Where(c => c.DelegationId == id).ToDictionaryAsync(c => c.CompanyId, c => c.HiddenByDefault, ct);
        var companies = await db.Companies.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        var visibleTo = await VisibleToAsync(id, ct);
        var rows = companies.Keys.Union(listed.Keys)
            .Select(c => new DelegationCompanyRow(c, companies.GetValueOrDefault(c)?.Name, listed.TryGetValue(c, out var hidden) ? hidden : null, visibleTo(c)))
            .OrderBy(c => c.Name ?? "~", StringComparer.CurrentCultureIgnoreCase).ToList();
        CompaniesTotal = rows.Count;
        Managed = listed.Count;
        Open = rows.Count(c => c.HiddenByDefault is null && c.Groups.Count > 0);
        var terms = (Query ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Companies = rows.Where(c => MatchesState(c) && terms.All((c.Name + " " + companies.GetValueOrDefault(c.Id)?.Nickname).ToLowerInvariant().Contains)).ToList();
        ManagerWithAllowList = await db.UserGroups.AsNoTracking()
            .FirstOrDefaultAsync(g => g.Id == delegation.ManagerGroupId && g.Mode == GroupListMode.Allow, ct);
        return Page();
    }

    private bool MatchesState(DelegationCompanyRow row) => StateFilter switch
    {
        "managed" => row.HiddenByDefault is not null,
        "hidden" => row.HiddenByDefault == true,
        "visible" => row.HiddenByDefault == false,
        "outside" => row.HiddenByDefault is null,
        "open" => row.HiddenByDefault is null && row.Groups.Count > 0,
        "closed" => row.HiddenByDefault is null && row.Groups.Count == 0,
        _ => true,
    };

    /// <summary>Per ogni cliente, i gruppi gestiti che lo hanno secondo il proprio elenco, delega a parte.</summary>
    private async Task<Func<int, IReadOnlyList<string>>> VisibleToAsync(int id, CancellationToken ct)
    {
        var groups = await db.UserGroups.AsNoTracking().Where(g => db.DelegationGroups.Any(d => d.DelegationId == id && d.GroupId == g.Id)).ToListAsync(ct);
        var ids = groups.Select(g => g.Id).ToList();
        var listed = (await db.GroupCompanies.AsNoTracking().Where(c => ids.Contains(c.GroupId)).ToListAsync(ct)).ToLookup(c => c.GroupId, c => c.CompanyId);
        var lists = groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (g.Name, Allow: g.Mode == GroupListMode.Allow, Companies: listed[g.Id].ToHashSet())).ToList();
        return company => lists.Where(g => g.Companies.Contains(company) == g.Allow).Select(g => g.Name).ToList();
    }

    private Task<List<int>> GroupIdsAsync(int id, CancellationToken ct) =>
        db.DelegationGroups.Where(g => g.DelegationId == id).Select(g => g.GroupId).ToListAsync(ct);

    /// <summary>Clienti nuovi di Hudu: entrano da soli nella delega, con gli asset nascosti.</summary>
    public Task<IActionResult> OnPostNewCompaniesAsync(int id, bool enabled, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            if (enabled == delegation.NewCompaniesAfterId is not null)
            {
                return null;
            }

            // Senza clienti in cache "nuovi" sarebbero tutti, alla prima sincronizzazione.
            if (enabled && !await db.Companies.AnyAsync(ct))
            {
                FlashError = "Prima sincronizza i clienti da Hudu: senza, risulterebbero tutti nuovi.";
                return null;
            }

            // Solo quelli che arrivano da ora: i clienti di oggi restano come sono, dentro o fuori.
            delegation.NewCompaniesAfterId = enabled ? await DelegationLists.CurrentLimitAsync(db, ct) : null;
            Flash = enabled
                ? "I clienti nuovi di Hudu entreranno nella delega con gli asset nascosti. Quelli di oggi restano come sono."
                : "I clienti nuovi di Hudu non entrano più da soli nella delega.";
            return "clienti nuovi: " + (enabled ? "aggiunti in automatico, asset nascosti" : "non aggiunti");
        }, ct);

    public Task<IActionResult> OnPostRenameAsync(int id, string? name, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var (clean, error) = await DelegationRules.ValidateNameAsync(db, name, id, ct);
            if (error is not null)
            {
                FlashError = error;
                return null;
            }

            var old = delegation.Name;
            delegation.Name = clean!;
            Flash = "Delega rinominata.";
            return $"rinominata da \"{old}\"";
        }, ct);

    public Task<IActionResult> OnPostManagerAsync(int id, int? groupId, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            if (groupId is null)
            {
                delegation.ManagerGroupId = null;
                Flash = "Nessun gruppo responsabile: decidono solo gli amministratori.";
                return "responsabile: solo amministratori";
            }

            var group = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
            if (group is null || await db.DelegationGroups.AnyAsync(g => g.GroupId == groupId, ct))
            {
                // Un responsabile gestito potrebbe intervenire su chi decide per lui.
                FlashError = "Un gruppo gestito da una delega non può essere responsabile.";
                return null;
            }

            if (group.IsDefault)
            {
                // Nel predefinito finiscono i nuovi utenti e i tecnici dei gruppi eliminati: erediterebbero la delega.
                FlashError = "Il gruppo predefinito non può essere responsabile: ci finiscono anche i nuovi utenti.";
                return null;
            }

            delegation.ManagerGroupId = group.Id;
            Flash = $"I membri di \"{group.Name}\" sono ora responsabili della delega.";
            return $"responsabile: {group.Name}";
        }, ct);

    public Task<IActionResult> OnPostAddGroupAsync(int id, int groupId, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var group = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
            if (group is null
                || await db.DelegationGroups.AnyAsync(g => g.GroupId == groupId, ct)
                || await db.Delegations.AnyAsync(d => d.ManagerGroupId == groupId, ct))
            {
                FlashError = "Il gruppo è già gestito da una delega, oppure è responsabile di una delega.";
                return null;
            }

            db.DelegationGroups.Add(new DelegationGroup { GroupId = groupId, DelegationId = id });
            Flash = $"\"{group.Name}\" è ora gestito da questa delega.";
            return $"gruppo aggiunto: {group.Name}";
        }, ct);

    public Task<IActionResult> OnPostRemoveGroupAsync(int id, int groupId, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var row = await db.DelegationGroups.FirstOrDefaultAsync(g => g.GroupId == groupId && g.DelegationId == id, ct);
            if (row is null)
            {
                return null;
            }

            await DelegationLists.CloseAsync(db, [groupId], await DelegationLists.RestrictedCompaniesAsync(db, id, groupId, ct), ct);
            db.DelegationGroups.Remove(row);
            db.GroupAssetRules.RemoveRange(await db.GroupAssetRules.Where(r => r.GroupId == groupId).ToListAsync(ct));
            var name = await db.UserGroups.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Name).FirstOrDefaultAsync(ct);
            Flash = $"\"{name}\" non è più gestito. I clienti che la delega gli limitava sono usciti dal suo elenco: si riaggiungono dalla pagina del gruppo.";
            return $"gruppo tolto: {name}";
        }, ct);

    /// <summary>
    /// Clienti selezionati: "hidden" e "visible" li mettono nella delega (o ne cambiano il predefinito);
    /// "remove" li toglie e valgono di nuovo le regole dei gruppi; "exclude" li toglie anche dagli elenchi dei gruppi.
    /// </summary>
    public Task<IActionResult> OnPostCompaniesAsync(int id, int[] ids, string? operation, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var known = await db.Companies.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            var rows = await db.DelegationCompanies.Where(c => c.DelegationId == id && ids.Contains(c.CompanyId)).ToListAsync(ct);
            var selected = known.Keys.Union(rows.Select(r => r.CompanyId)).ToList();
            if (selected.Count == 0)
            {
                FlashError = "Seleziona almeno un cliente.";
                return null;
            }

            string Names(IEnumerable<int> companies) =>
                string.Join(", ", companies.Select(c => known.GetValueOrDefault(c) ?? $"cliente {c}").OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase));
            string Subject(IReadOnlyCollection<int> companies) => companies.Count == 1 ? Names(companies) : $"{companies.Count} clienti";

            switch (operation)
            {
                case "hidden" or "visible":
                    var hidden = operation == "hidden";
                    var changed = rows.Where(r => r.HiddenByDefault != hidden).ToList();
                    changed.ForEach(r => r.HiddenByDefault = hidden);
                    var added = selected.Except(rows.Select(r => r.CompanyId)).ToList();
                    db.DelegationCompanies.AddRange(added.Select(c => new DelegationCompany { DelegationId = id, CompanyId = c, HiddenByDefault = hidden }));
                    var touched = added.Concat(changed.Select(r => r.CompanyId)).ToList();
                    if (touched.Count == 0)
                    {
                        Flash = "Nessuna modifica: era già così.";
                        return null;
                    }

                    Flash = $"{Subject(touched)}: gestiti nella delega, asset {Describe(hidden)} finché il responsabile non sceglie. Le scelte già fatte restano.";
                    return $"clienti nella delega (asset {Describe(hidden)}): {Names(touched)}";

                case "remove":
                    if (rows.Count == 0)
                    {
                        Flash = "Nessuna modifica: erano già fuori dalla delega.";
                        return null;
                    }

                    var removed = rows.Select(r => r.CompanyId).ToList();
                    await RemoveCompaniesAsync(id, rows, ct);
                    var visibleTo = await VisibleToAsync(id, ct);
                    var open = removed.Count(c => visibleTo(c).Count > 0);
                    Flash = $"{Subject(removed)}: fuori dalla delega, valgono le regole dei gruppi. "
                            + (open == 0 ? (removed.Count == 1 ? "Nessun gruppo gestito lo vede." : "Nessun gruppo gestito li vede.")
                                : $"{(removed.Count == 1 ? "È visibile" : $"{open} sono visibili")} per intero ad almeno un gruppo gestito.");
                    return $"clienti tolti dalla delega (valgono le regole dei gruppi): {Names(removed)}";

                case "exclude":
                    await DelegationLists.CloseAsync(db, await GroupIdsAsync(id, ct), selected, ct);
                    await RemoveCompaniesAsync(id, rows, ct);
                    Flash = $"{Subject(selected)}: fuori dalla delega e dagli elenchi dei gruppi gestiti, che non li vedono più.";
                    return $"clienti tolti dalla delega e dai gruppi gestiti: {Names(selected)}";

                default:
                    return null;
            }
        }, ct);

    /// <summary>Toglie i clienti e le scelte sui loro asset: se tornano nella delega si riparte dal predefinito.</summary>
    private async Task RemoveCompaniesAsync(int id, List<DelegationCompany> rows, CancellationToken ct)
    {
        var companies = rows.Select(r => r.CompanyId).ToList();
        db.DelegationCompanies.RemoveRange(rows);
        db.GroupAssetRules.RemoveRange(await db.GroupAssetRules
            .Where(r => db.DelegationGroups.Any(g => g.GroupId == r.GroupId && g.DelegationId == id)
                        && db.Assets.Any(a => a.Id == r.AssetId && companies.Contains(a.CompanyId)))
            .ToListAsync(ct));
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        var delegation = await db.Delegations.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (delegation is null)
        {
            return NotFound();
        }

        var groups = await db.DelegationGroups.Where(g => g.DelegationId == id).ToListAsync(ct);
        var groupIds = groups.Select(g => g.GroupId).ToList();
        foreach (var groupId in groupIds)
        {
            await DelegationLists.CloseAsync(db, [groupId], await DelegationLists.RestrictedCompaniesAsync(db, id, groupId, ct), ct);
        }

        db.GroupAssetRules.RemoveRange(await db.GroupAssetRules.Where(r => groupIds.Contains(r.GroupId)).ToListAsync(ct));
        db.DelegationGroups.RemoveRange(groups);
        db.DelegationCompanies.RemoveRange(await db.DelegationCompanies.Where(c => c.DelegationId == id).ToListAsync(ct));
        db.Delegations.Remove(delegation);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("delegation.delete", Email, Target: delegation.Name), HttpContext, ct);
        Flash = $"Delega \"{delegation.Name}\" eliminata. I clienti che limitava sono usciti dagli elenchi dei gruppi: si riaggiungono dalla pagina di ogni gruppo.";
        return RedirectToPage("/Admin/Delegations");
    }

    private static string Describe(bool hidden) => hidden ? "nascosti" : "visibili";

    /// <summary>Come per i gruppi: <paramref name="change"/> restituisce la descrizione per il registro, o null se non c'è nulla da salvare.</summary>
    private async Task<IActionResult> ChangeAsync(int id, Func<VisibilityDelegation, Task<string?>> change, CancellationToken ct)
    {
        var delegation = await db.Delegations.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (delegation is null)
        {
            return NotFound();
        }

        if (await change(delegation) is { } detail)
        {
            delegation.UpdatedAt = DateTimeOffset.UtcNow;
            delegation.UpdatedBy = Email;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("delegation.update", Email, Target: delegation.Name, Details: detail), HttpContext, ct);
        }

        return RedirectToPage(new { id, tab = Tab, q = Query, state = StateFilter });
    }
}
