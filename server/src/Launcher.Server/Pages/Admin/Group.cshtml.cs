using Launcher.Server.Audit;
using Launcher.Server.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Cliente nell'elenco del gruppo; <see cref="Name"/> null se non è più in Hudu.</summary>
public sealed record GroupCompanyRow(int Id, string? Name);

/// <summary>Layout nell'elenco del gruppo; <see cref="Name"/> null se non è più in Hudu.</summary>
public sealed record GroupLayoutRow(int Id, string? Name);

/// <summary>Tecnico che si può aggiungere al gruppo, con il gruppo in cui si trova ora.</summary>
public sealed record MemberCandidate(PortalUser User, string CurrentGroup);

/// <summary>Un gruppo: membri, clienti e layout (consentiti o negati) e permessi, come in Hudu.</summary>
public sealed class GroupModel(AppDbContext db, AuditService audit) : LauncherPageModel
{
    public static readonly string[] Tabs = ["members", "customers", "layouts", "access"];

    public UserGroup Group { get; private set; } = null!;
    public string Tab { get; private set; } = "members";
    public IReadOnlyList<PortalUser> Members { get; private set; } = [];
    public IReadOnlyList<MemberCandidate> Candidates { get; private set; } = [];
    public IReadOnlyList<GroupCompanyRow> ListedCompanies { get; private set; } = [];
    public IReadOnlyList<CachedCompany> OtherCompanies { get; private set; } = [];
    public IReadOnlyList<GroupLayoutRow> ListedLayouts { get; private set; } = [];
    /// <summary>Layout collegabili (attivi nelle impostazioni) che non sono nell'elenco.</summary>
    public IReadOnlyList<GroupLayoutRow> OtherLayouts { get; private set; } = [];

    /// <summary>Delega che gestisce il gruppo, se c'è, e deleghe di cui è responsabile.</summary>
    public VisibilityDelegation? ManagedBy { get; private set; }
    public IReadOnlyList<VisibilityDelegation> Manages { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(int id, string? tab, CancellationToken ct)
    {
        if (await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) is not { } group)
        {
            return NotFound();
        }

        Group = group;
        Tab = Tabs.Contains(tab) ? tab! : "members";
        ManagedBy = await db.Delegations.AsNoTracking().FirstOrDefaultAsync(d => db.DelegationGroups.Any(g => g.GroupId == id && g.DelegationId == d.Id), ct);
        Manages = await db.Delegations.AsNoTracking().Where(d => d.ManagerGroupId == id).OrderBy(d => d.Name).ToListAsync(ct);
        var groups = await db.UserGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        var defaultId = groups.Values.FirstOrDefault(g => g.IsDefault)?.Id;
        var technicians = await db.PortalUsers.AsNoTracking()
            .Where(u => u.Status == PortalUserStatus.Approved && !u.IsAdmin)
            .ToListAsync(ct);
        int? EffectiveGroup(PortalUser u) => u.GroupId is { } g && groups.ContainsKey(g) ? g : defaultId;
        Members = technicians.Where(u => EffectiveGroup(u) == id).OrderBy(u => u.DisplayName ?? u.Email, StringComparer.CurrentCultureIgnoreCase).ToList();
        Candidates = technicians.Where(u => EffectiveGroup(u) != id)
            .OrderBy(u => u.DisplayName ?? u.Email, StringComparer.CurrentCultureIgnoreCase)
            .Select(u => new MemberCandidate(u, EffectiveGroup(u) is { } g ? groups[g].Name : "—"))
            .ToList();

        var listed = await db.GroupCompanies.AsNoTracking().Where(g => g.GroupId == id).Select(g => g.CompanyId).ToListAsync(ct);
        var companies = await db.Companies.AsNoTracking().ToListAsync(ct);
        var names = companies.ToDictionary(c => c.Id, c => c.Name);
        ListedCompanies = listed
            .Select(c => new GroupCompanyRow(c, names.GetValueOrDefault(c)))
            .OrderBy(c => c.Name ?? "~", StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        OtherCompanies = companies.Where(c => !listed.Contains(c.Id)).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var listedLayouts = await db.GroupLayouts.AsNoTracking().Where(g => g.GroupId == id).Select(g => g.LayoutId).ToListAsync(ct);
        var layoutNames = await LayoutNamesAsync(ct);
        ListedLayouts = listedLayouts
            .Select(l => new GroupLayoutRow(l, layoutNames.GetValueOrDefault(l)))
            .OrderBy(l => l.Name ?? "~", StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var enabled = await db.LayoutConfigs.AsNoTracking().Where(l => l.Enabled).Select(l => l.LayoutId).ToListAsync(ct);
        OtherLayouts = enabled.Where(l => !listedLayouts.Contains(l) && layoutNames.ContainsKey(l))
            .Select(l => new GroupLayoutRow(l, layoutNames[l]))
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Page();
    }

    public Task<IActionResult> OnPostRenameAsync(int id, string? name, CancellationToken ct) =>
        ChangeAsync(id, "members", async group =>
        {
            var (clean, error) = await GroupRules.ValidateNameAsync(db, name, id, ct);
            if (error is not null)
            {
                FlashError = error;
                return null;
            }

            var old = group.Name;
            group.Name = clean!;
            Flash = "Gruppo rinominato.";
            return $"rinominato da \"{old}\"";
        }, ct);

    public Task<IActionResult> OnPostModeAsync(int id, string? mode, CancellationToken ct) =>
        ChangeAsync(id, "customers", group =>
        {
            var allow = mode == "allow";
            if (!allow && mode != "deny")
            {
                return Task.FromResult<string?>(null);
            }

            group.Mode = allow ? GroupListMode.Allow : GroupListMode.Deny;
            // L'elenco resta: cambia solo il suo significato (come in Hudu).
            Flash = allow
                ? "Elenco dei consentiti: il gruppo vede solo i clienti dell'elenco."
                : "Elenco dei negati: il gruppo vede tutti i clienti tranne quelli dell'elenco.";
            return Task.FromResult<string?>(allow ? "elenco dei consentiti" : "elenco dei negati");
        }, ct);

    public Task<IActionResult> OnPostAddCompaniesAsync(int id, int[] companyIds, CancellationToken ct) =>
        ChangeAsync(id, "customers", async group =>
        {
            var existing = await db.GroupCompanies.Where(g => g.GroupId == id).Select(g => g.CompanyId).ToListAsync(ct);
            var wanted = companyIds.Distinct().Where(c => !existing.Contains(c)).ToList();
            var added = await db.Companies.AsNoTracking().Where(c => wanted.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync(ct);
            if (added.Count == 0)
            {
                FlashError = "Scegli almeno un cliente da aggiungere.";
                return null;
            }

            db.GroupCompanies.AddRange(added.Select(c => new GroupCompany { GroupId = id, CompanyId = c.Id }));
            Flash = added.Count == 1 ? $"{added[0].Name} aggiunto all'elenco." : $"{added.Count} clienti aggiunti all'elenco.";
            return "clienti aggiunti: " + string.Join(", ", added.Select(c => c.Name));
        }, ct);

    public Task<IActionResult> OnPostAddAllCompaniesAsync(int id, CancellationToken ct) =>
        ChangeAsync(id, "customers", async group =>
        {
            var existing = await db.GroupCompanies.Where(g => g.GroupId == id).Select(g => g.CompanyId).ToListAsync(ct);
            var added = await db.Companies.AsNoTracking().Where(c => !existing.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
            db.GroupCompanies.AddRange(added.Select(c => new GroupCompany { GroupId = id, CompanyId = c }));
            Flash = $"{added.Count} clienti aggiunti all'elenco.";
            return $"tutti i clienti aggiunti ({added.Count})";
        }, ct);

    public Task<IActionResult> OnPostRemoveCompanyAsync(int id, int companyId, CancellationToken ct) =>
        ChangeAsync(id, "customers", async group =>
        {
            var row = await db.GroupCompanies.FindAsync([id, companyId], ct);
            if (row is null)
            {
                return null;
            }

            db.GroupCompanies.Remove(row);
            var name = await db.Companies.AsNoTracking().Where(c => c.Id == companyId).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? $"cliente {companyId}";
            Flash = $"{name} tolto dall'elenco.";
            return "cliente tolto: " + name;
        }, ct);

    public Task<IActionResult> OnPostRemoveAllCompaniesAsync(int id, CancellationToken ct) =>
        ChangeAsync(id, "customers", async group =>
        {
            var rows = await db.GroupCompanies.Where(g => g.GroupId == id).ToListAsync(ct);
            db.GroupCompanies.RemoveRange(rows);
            Flash = "Elenco svuotato.";
            return $"elenco svuotato ({rows.Count} clienti)";
        }, ct);

    public Task<IActionResult> OnPostLayoutModeAsync(int id, string? mode, CancellationToken ct) =>
        ChangeAsync(id, "layouts", group =>
        {
            var allow = mode == "allow";
            if (!allow && mode != "deny")
            {
                return Task.FromResult<string?>(null);
            }

            group.LayoutMode = allow ? GroupListMode.Allow : GroupListMode.Deny;
            Flash = allow
                ? "Elenco dei layout consentiti: il gruppo vede solo gli asset dei layout dell'elenco."
                : "Elenco dei layout negati: il gruppo vede gli asset di tutti i layout tranne quelli dell'elenco.";
            return Task.FromResult<string?>(allow ? "layout: elenco dei consentiti" : "layout: elenco dei negati");
        }, ct);

    public Task<IActionResult> OnPostAddLayoutsAsync(int id, int[] layoutIds, CancellationToken ct) =>
        ChangeAsync(id, "layouts", async group =>
        {
            var existing = await db.GroupLayouts.Where(g => g.GroupId == id).Select(g => g.LayoutId).ToListAsync(ct);
            var wanted = layoutIds.Distinct().Where(l => !existing.Contains(l)).ToList();
            var added = await db.Layouts.AsNoTracking().Where(l => wanted.Contains(l.Id)).OrderBy(l => l.Name).ToListAsync(ct);
            if (added.Count == 0)
            {
                FlashError = "Scegli almeno un layout da aggiungere.";
                return null;
            }

            db.GroupLayouts.AddRange(added.Select(l => new GroupLayout { GroupId = id, LayoutId = l.Id }));
            Flash = added.Count == 1 ? $"{added[0].Name} aggiunto all'elenco." : $"{added.Count} layout aggiunti all'elenco.";
            return "layout aggiunti: " + string.Join(", ", added.Select(l => l.Name));
        }, ct);

    public Task<IActionResult> OnPostRemoveLayoutAsync(int id, int layoutId, CancellationToken ct) =>
        ChangeAsync(id, "layouts", async group =>
        {
            var row = await db.GroupLayouts.FindAsync([id, layoutId], ct);
            if (row is null)
            {
                return null;
            }

            db.GroupLayouts.Remove(row);
            var name = (await LayoutNamesAsync(ct)).GetValueOrDefault(layoutId) ?? $"layout {layoutId}";
            Flash = $"{name} tolto dall'elenco.";
            return "layout tolto: " + name;
        }, ct);

    public Task<IActionResult> OnPostRemoveAllLayoutsAsync(int id, CancellationToken ct) =>
        ChangeAsync(id, "layouts", async group =>
        {
            var rows = await db.GroupLayouts.Where(g => g.GroupId == id).ToListAsync(ct);
            db.GroupLayouts.RemoveRange(rows);
            Flash = "Elenco dei layout svuotato.";
            return $"elenco dei layout svuotato ({rows.Count} layout)";
        }, ct);

    /// <summary>Nomi dei layout di Hudu (dalla cache, altrimenti dalle impostazioni dei layout).</summary>
    private async Task<Dictionary<int, string>> LayoutNamesAsync(CancellationToken ct)
    {
        var names = await db.LayoutConfigs.AsNoTracking().ToDictionaryAsync(l => l.LayoutId, l => l.LayoutName, ct);
        foreach (var layout in await db.Layouts.AsNoTracking().ToListAsync(ct))
        {
            names[layout.Id] = layout.Name;
        }

        return names;
    }

    public Task<IActionResult> OnPostPermissionsAsync(int id, bool canEditConnections, bool canOpenInHudu, CancellationToken ct) =>
        ChangeAsync(id, "access", group =>
        {
            group.CanEditConnections = canEditConnections;
            group.CanOpenInHudu = canOpenInHudu;
            Flash = "Permessi salvati: valgono dalla prossima richiesta dei tecnici del gruppo.";
            return Task.FromResult<string?>(
                $"modifica connessioni: {(canEditConnections ? "sì" : "no")}; apri in Hudu: {(canOpenInHudu ? "sì" : "no")}");
        }, ct);

    public Task<IActionResult> OnPostAddMembersAsync(int id, int[] userIds, CancellationToken ct) =>
        ChangeAsync(id, "members", async group =>
        {
            var ids = userIds.Distinct().ToList();
            var users = await db.PortalUsers.Where(u => ids.Contains(u.Id) && u.Status == PortalUserStatus.Approved && !u.IsAdmin).ToListAsync(ct);
            if (users.Count == 0)
            {
                FlashError = "Scegli almeno un tecnico da aggiungere.";
                return null;
            }

            foreach (var user in users)
            {
                user.GroupId = id;
            }

            Flash = users.Count == 1 ? $"{users[0].Email} è ora nel gruppo." : $"{users.Count} tecnici spostati nel gruppo.";
            return "tecnici aggiunti: " + string.Join(", ", users.Select(u => u.Email));
        }, ct);

    public Task<IActionResult> OnPostRemoveMemberAsync(int id, int userId, CancellationToken ct) =>
        ChangeAsync(id, "members", async group =>
        {
            var fallback = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.IsDefault, ct);
            if (group.IsDefault || fallback is null)
            {
                FlashError = "Dal gruppo predefinito non si toglie nessuno: sposta il tecnico in un altro gruppo.";
                return null;
            }

            var user = await db.PortalUsers.FirstOrDefaultAsync(u => u.Id == userId && u.GroupId == id, ct);
            if (user is null)
            {
                return null;
            }

            user.GroupId = fallback.Id;
            Flash = $"{user.Email} è tornato nel gruppo predefinito ({fallback.Name}).";
            return $"tecnico tolto: {user.Email} (ora in {fallback.Name})";
        }, ct);

    public async Task<IActionResult> OnPostDuplicateAsync(int id, CancellationToken ct)
    {
        if (await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) is not { } source)
        {
            return NotFound();
        }

        var name = "Copia di " + source.Name;
        for (var n = 2; (await GroupRules.ValidateNameAsync(db, name, null, ct)).Error is not null && n < 100; n++)
        {
            name = $"Copia di {source.Name} ({n})";
        }

        if (name.Length > GroupRules.MaxNameLength)
        {
            name = name[..GroupRules.MaxNameLength];
        }

        var now = DateTimeOffset.UtcNow;
        var copy = new UserGroup
        {
            Name = name, Mode = source.Mode, LayoutMode = source.LayoutMode, CanEditConnections = source.CanEditConnections, CanOpenInHudu = source.CanOpenInHudu,
            CreatedAt = now, UpdatedAt = now, UpdatedBy = Email,
        };
        db.UserGroups.Add(copy);
        await db.SaveChangesAsync(ct);
        var companies = await db.GroupCompanies.AsNoTracking().Where(g => g.GroupId == id).Select(g => g.CompanyId).ToListAsync(ct);
        db.GroupCompanies.AddRange(companies.Select(c => new GroupCompany { GroupId = copy.Id, CompanyId = c }));
        var layouts = await db.GroupLayouts.AsNoTracking().Where(g => g.GroupId == id).Select(g => g.LayoutId).ToListAsync(ct);
        db.GroupLayouts.AddRange(layouts.Select(l => new GroupLayout { GroupId = copy.Id, LayoutId = l }));
        // La copia di un gruppo gestito resta nella stessa delega, con le stesse scelte: altrimenti vedrebbe di più dell'originale.
        if (await db.DelegationGroups.AsNoTracking().FirstOrDefaultAsync(g => g.GroupId == id, ct) is { } managed)
        {
            db.DelegationGroups.Add(new DelegationGroup { GroupId = copy.Id, DelegationId = managed.DelegationId });
            var rules = await db.GroupAssetRules.AsNoTracking().Where(r => r.GroupId == id).ToListAsync(ct);
            db.GroupAssetRules.AddRange(rules.Select(r => new GroupAssetRule { GroupId = copy.Id, AssetId = r.AssetId, Visible = r.Visible, UpdatedAt = now, UpdatedBy = Email }));
        }

        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("group.create", Email, Target: copy.Name, Details: $"copia di \"{source.Name}\" (senza tecnici)"), HttpContext, ct);
        Flash = $"Creato \"{copy.Name}\" con gli stessi clienti, layout e permessi, senza tecnici.";
        return RedirectToPage(new { id = copy.Id });
    }

    public Task<IActionResult> OnPostMakeDefaultAsync(int id, CancellationToken ct) =>
        ChangeAsync(id, "members", async group =>
        {
            var current = await db.UserGroups.Where(g => g.IsDefault && g.Id != id).ToListAsync(ct);
            if (group.IsDefault)
            {
                return null;
            }

            if (await db.Delegations.AnyAsync(d => d.ManagerGroupId == id, ct))
            {
                FlashError = "Il gruppo è responsabile di una delega di visibilità: nel predefinito finiscono anche i nuovi utenti, che la erediterebbero.";
                return null;
            }

            // I tecnici senza gruppo esplicito restano nel vecchio predefinito: lo si scrive prima di cambiarlo.
            foreach (var old in current)
            {
                old.IsDefault = false;
                await db.PortalUsers.Where(u => u.GroupId == null && !u.IsAdmin && u.Status == PortalUserStatus.Approved)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, old.Id), ct);
            }

            group.IsDefault = true;
            Flash = $"\"{group.Name}\" è ora il gruppo predefinito: viene proposto all'approvazione dei nuovi utenti.";
            return "reso predefinito";
        }, ct);

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        var group = await db.UserGroups.FirstOrDefaultAsync(g => g.Id == id, ct);
        var fallback = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.IsDefault, ct);
        if (group is null)
        {
            return NotFound();
        }

        if (group.IsDefault || fallback is null)
        {
            FlashError = "Il gruppo predefinito non si può eliminare: prima rendi predefinito un altro gruppo.";
            return RedirectToPage(new { id });
        }

        var moved = await db.PortalUsers.Where(u => u.GroupId == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, fallback.Id), ct);
        await db.GroupCompanies.Where(g => g.GroupId == id).ExecuteDeleteAsync(ct);
        await db.GroupLayouts.Where(g => g.GroupId == id).ExecuteDeleteAsync(ct);
        await db.DelegationGroups.Where(g => g.GroupId == id).ExecuteDeleteAsync(ct);
        await db.GroupAssetRules.Where(r => r.GroupId == id).ExecuteDeleteAsync(ct);
        // Senza responsabile la delega resta (nessuno vede di più): decidono gli amministratori.
        await db.Delegations.Where(d => d.ManagerGroupId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ManagerGroupId, (int?)null), ct);
        db.UserGroups.Remove(group);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("group.delete", Email, Target: group.Name,
            Details: $"{moved} tecnici spostati in {fallback.Name}"), HttpContext, ct);
        Flash = moved == 0 ? $"Gruppo \"{group.Name}\" eliminato."
            : $"Gruppo \"{group.Name}\" eliminato: {moved} tecnici sono passati al gruppo predefinito ({fallback.Name}).";
        return RedirectToPage("/Admin/Groups");
    }

    /// <summary>
    /// Modifica del gruppo: <paramref name="change"/> restituisce la descrizione per il registro, o null se
    /// non c'è nulla da salvare. Poi si torna alla scheda indicata.
    /// </summary>
    private async Task<IActionResult> ChangeAsync(int id, string tab, Func<UserGroup, Task<string?>> change, CancellationToken ct)
    {
        var group = await db.UserGroups.FirstOrDefaultAsync(g => g.Id == id, ct);
        if (group is null)
        {
            return NotFound();
        }

        var detail = await change(group);
        if (detail is not null)
        {
            group.UpdatedAt = DateTimeOffset.UtcNow;
            group.UpdatedBy = Email;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("group.update", Email, Target: group.Name, Details: detail), HttpContext, ct);
        }

        return RedirectToPage(new { id, tab });
    }
}
