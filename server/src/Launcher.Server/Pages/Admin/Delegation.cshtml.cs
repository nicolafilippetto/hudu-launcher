using Launcher.Server.Audit;
using Launcher.Server.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Cliente della delega; <see cref="Name"/> null se non è più in Hudu.</summary>
public sealed record DelegationCompanyRow(int Id, string? Name, bool HiddenByDefault);

/// <summary>Una delega di visibilità: gruppo responsabile, gruppi gestiti e clienti con il loro predefinito.</summary>
public sealed class DelegationModel(AppDbContext db, AuditService audit) : LauncherPageModel
{
    public VisibilityDelegation Delegation { get; private set; } = null!;
    /// <summary>Gruppi che possono fare da responsabile: non gestiti da alcuna delega e non predefiniti.</summary>
    public IReadOnlyList<UserGroup> ManagerOptions { get; private set; } = [];
    public IReadOnlyList<UserGroup> Groups { get; private set; } = [];
    /// <summary>Gruppi che si possono aggiungere: non gestiti altrove e non responsabili.</summary>
    public IReadOnlyList<UserGroup> GroupOptions { get; private set; } = [];
    public IReadOnlyList<DelegationCompanyRow> Companies { get; private set; } = [];
    public IReadOnlyList<CachedCompany> OtherCompanies { get; private set; } = [];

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

        var companies = await db.Companies.AsNoTracking().ToListAsync(ct);
        var names = companies.ToDictionary(c => c.Id, c => c.Name);
        var listed = await db.DelegationCompanies.AsNoTracking().Where(c => c.DelegationId == id).ToListAsync(ct);
        Companies = listed.Select(c => new DelegationCompanyRow(c.CompanyId, names.GetValueOrDefault(c.CompanyId), c.HiddenByDefault))
            .OrderBy(c => c.Name ?? "~", StringComparer.CurrentCultureIgnoreCase).ToList();
        var listedIds = listed.Select(c => c.CompanyId).ToHashSet();
        OtherCompanies = companies.Where(c => !listedIds.Contains(c.Id)).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return Page();
    }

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

            db.DelegationGroups.Remove(row);
            db.GroupAssetRules.RemoveRange(await db.GroupAssetRules.Where(r => r.GroupId == groupId).ToListAsync(ct));
            var name = await db.UserGroups.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Name).FirstOrDefaultAsync(ct);
            Flash = $"\"{name}\" non è più gestito: vede di nuovo tutti gli asset dei suoi clienti e layout.";
            return $"gruppo tolto: {name}";
        }, ct);

    public Task<IActionResult> OnPostAddCompaniesAsync(int id, int[] companyIds, string? mode, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var existing = await db.DelegationCompanies.Where(c => c.DelegationId == id).Select(c => c.CompanyId).ToListAsync(ct);
            var wanted = companyIds.Distinct().Except(existing).ToList();
            var added = await db.Companies.AsNoTracking().Where(c => wanted.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync(ct);
            if (added.Count == 0 || mode is not ("hidden" or "visible"))
            {
                FlashError = "Scegli almeno un cliente e il predefinito.";
                return null;
            }

            var hidden = mode == "hidden";
            db.DelegationCompanies.AddRange(added.Select(c => new DelegationCompany { DelegationId = id, CompanyId = c.Id, HiddenByDefault = hidden }));
            Flash = added.Count == 1 ? $"{added[0].Name} aggiunto alla delega." : $"{added.Count} clienti aggiunti alla delega.";
            return $"clienti aggiunti (asset {Describe(hidden)}): " + string.Join(", ", added.Select(c => c.Name));
        }, ct);

    public Task<IActionResult> OnPostCompanyDefaultAsync(int id, int companyId, string? mode, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var row = await db.DelegationCompanies.FindAsync([id, companyId], ct);
            if (row is null || mode is not ("hidden" or "visible") || row.HiddenByDefault == (mode == "hidden"))
            {
                return null;
            }

            row.HiddenByDefault = mode == "hidden";
            var name = await CompanyNameAsync(companyId, ct);
            Flash = $"{name}: asset {Describe(row.HiddenByDefault)} finché il responsabile non sceglie. Le scelte già fatte restano.";
            return $"{name}: asset {Describe(row.HiddenByDefault)}";
        }, ct);

    public Task<IActionResult> OnPostRemoveCompanyAsync(int id, int companyId, CancellationToken ct) =>
        ChangeAsync(id, async delegation =>
        {
            var row = await db.DelegationCompanies.FindAsync([id, companyId], ct);
            if (row is null)
            {
                return null;
            }

            db.DelegationCompanies.Remove(row);
            // Le scelte di questo cliente non servono più: se torna nella delega si riparte dal predefinito.
            db.GroupAssetRules.RemoveRange(await db.GroupAssetRules
                .Where(r => db.DelegationGroups.Any(g => g.GroupId == r.GroupId && g.DelegationId == id)
                            && db.Assets.Any(a => a.Id == r.AssetId && a.CompanyId == companyId))
                .ToListAsync(ct));
            var name = await CompanyNameAsync(companyId, ct);
            Flash = $"{name} tolto dalla delega: i gruppi che lo hanno in elenco ne vedono di nuovo tutti gli asset.";
            return "cliente tolto: " + name;
        }, ct);

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        var delegation = await db.Delegations.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (delegation is null)
        {
            return NotFound();
        }

        var groups = await db.DelegationGroups.Where(g => g.DelegationId == id).ToListAsync(ct);
        var groupIds = groups.Select(g => g.GroupId).ToList();
        db.GroupAssetRules.RemoveRange(await db.GroupAssetRules.Where(r => groupIds.Contains(r.GroupId)).ToListAsync(ct));
        db.DelegationGroups.RemoveRange(groups);
        db.DelegationCompanies.RemoveRange(await db.DelegationCompanies.Where(c => c.DelegationId == id).ToListAsync(ct));
        db.Delegations.Remove(delegation);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("delegation.delete", Email, Target: delegation.Name), HttpContext, ct);
        Flash = $"Delega \"{delegation.Name}\" eliminata: i gruppi vedono di nuovo tutti gli asset dei loro clienti e layout.";
        return RedirectToPage("/Admin/Delegations");
    }

    private static string Describe(bool hidden) => hidden ? "nascosti" : "visibili";

    private async Task<string> CompanyNameAsync(int companyId, CancellationToken ct) =>
        await db.Companies.AsNoTracking().Where(c => c.Id == companyId).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? $"cliente {companyId}";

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

        return RedirectToPage(new { id });
    }
}
