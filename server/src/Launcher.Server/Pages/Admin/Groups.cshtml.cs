using Launcher.Server.Audit;
using Launcher.Server.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Riga dell'elenco dei gruppi.</summary>
public sealed record GroupSummary(UserGroup Group, int Members, int Companies, int Layouts);

/// <summary>
/// Gruppi di tecnici: quali clienti vedono (elenco dei consentiti o dei negati) e cosa possono fare.
/// Ogni tecnico è in un solo gruppo; gli amministratori non hanno gruppo.
/// </summary>
public sealed class GroupsModel(AppDbContext db, AuditService audit) : LauncherPageModel
{
    public IReadOnlyList<GroupSummary> Groups { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var groups = await db.UserGroups.AsNoTracking().ToListAsync(ct);
        var defaultId = groups.FirstOrDefault(g => g.IsDefault)?.Id;
        var members = (await db.PortalUsers.AsNoTracking()
                .Where(u => u.Status == PortalUserStatus.Approved && !u.IsAdmin)
                .Select(u => u.GroupId)
                .ToListAsync(ct))
            .Select(id => id is { } g && groups.Any(x => x.Id == g) ? g : defaultId)
            .GroupBy(id => id ?? 0)
            .ToDictionary(g => g.Key, g => g.Count());
        var companies = await GroupRules.ExistingCompanyCountsAsync(db, ct);
        var layouts = await db.GroupLayouts.AsNoTracking()
            .GroupBy(g => g.GroupId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        Groups = groups
            .OrderByDescending(g => g.IsDefault).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new GroupSummary(g, members.GetValueOrDefault(g.Id), companies.GetValueOrDefault(g.Id), layouts.GetValueOrDefault(g.Id)))
            .ToList();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, CancellationToken ct)
    {
        var (clean, error) = await GroupRules.ValidateNameAsync(db, name, null, ct);
        if (error is not null)
        {
            FlashError = error;
            return RedirectToPage();
        }

        var now = DateTimeOffset.UtcNow;
        // Nuovo gruppo: elenco dei consentiti vuoto (nessun cliente) finché non se ne aggiungono, così
        // chi ci finisce per errore non vede nulla invece di vedere tutto.
        var group = new UserGroup
        {
            Name = clean!, Mode = GroupListMode.Allow, CanEditConnections = true, CanOpenInHudu = true,
            CreatedAt = now, UpdatedAt = now, UpdatedBy = Email,
        };
        db.UserGroups.Add(group);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("group.create", Email, Target: group.Name, Details: "elenco dei consentiti vuoto"), HttpContext, ct);
        Flash = $"Gruppo \"{group.Name}\" creato: aggiungi i clienti che deve vedere e i tecnici.";
        return RedirectToPage("/Admin/Group", new { id = group.Id, tab = "customers" });
    }
}

/// <summary>Regole comuni alle pagine dei gruppi.</summary>
public static class GroupRules
{
    public const int MaxNameLength = 100;

    /// <summary>Nome ripulito, oppure il messaggio d'errore.</summary>
    public static async Task<(string? Name, string? Error)> ValidateNameAsync(AppDbContext db, string? name, int? exceptId, CancellationToken ct)
    {
        var clean = name?.Trim();
        if (string.IsNullOrEmpty(clean))
        {
            return (null, "Indicare il nome del gruppo.");
        }

        if (clean.Length > MaxNameLength || clean.Any(char.IsControl))
        {
            return (null, $"Il nome del gruppo può avere al massimo {MaxNameLength} caratteri, senza a capo.");
        }

        var names = await db.UserGroups.AsNoTracking().Where(g => g.Id != exceptId).Select(g => g.Name).ToListAsync(ct);
        return names.Contains(clean, StringComparer.CurrentCultureIgnoreCase)
            ? (null, $"Esiste già un gruppo che si chiama \"{clean}\".")
            : (clean, null);
    }

    /// <summary>Clienti (ancora presenti in Hudu) nell'elenco di ogni gruppo.</summary>
    public static async Task<Dictionary<int, int>> ExistingCompanyCountsAsync(AppDbContext db, CancellationToken ct) =>
        await db.GroupCompanies.AsNoTracking()
            .Where(g => db.Companies.Any(c => c.Id == g.CompanyId))
            .GroupBy(g => g.GroupId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

    /// <summary>Descrizione breve di cosa vede il gruppo.</summary>
    public static string Describe(UserGroup group, int companies) => (group.Mode, companies) switch
    {
        (GroupListMode.Deny, 0) => "Tutti i clienti",
        (GroupListMode.Deny, 1) => "Tutti i clienti tranne 1",
        (GroupListMode.Deny, var n) => $"Tutti i clienti tranne {n}",
        (GroupListMode.Allow, 0) => "Nessun cliente",
        (GroupListMode.Allow, 1) => "Solo 1 cliente",
        (GroupListMode.Allow, var n) => $"Solo {n} clienti",
        _ => "",
    };

    /// <summary>Descrizione breve del filtro sui layout; null se il gruppo vede tutti i layout.</summary>
    public static string? DescribeLayouts(UserGroup group, int layouts) => (group.LayoutMode, layouts) switch
    {
        (GroupListMode.Deny, 0) => null,
        (GroupListMode.Deny, 1) => "tutti i layout tranne 1",
        (GroupListMode.Deny, var n) => $"tutti i layout tranne {n}",
        (GroupListMode.Allow, 0) => "nessun layout",
        (GroupListMode.Allow, 1) => "solo 1 layout",
        (GroupListMode.Allow, var n) => $"solo {n} layout",
        _ => null,
    };
}
