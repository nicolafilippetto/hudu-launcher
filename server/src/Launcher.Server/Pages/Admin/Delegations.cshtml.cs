using Launcher.Server.Audit;
using Launcher.Server.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Riga dell'elenco delle deleghe.</summary>
public sealed record DelegationSummary(VisibilityDelegation Delegation, string? Manager, IReadOnlyList<string> Groups, int Companies, int HiddenCompanies);

/// <summary>
/// Deleghe di visibilità: un gruppo responsabile decide quali asset di certi clienti vedono altri gruppi.
/// </summary>
public sealed class DelegationsModel(AppDbContext db, AuditService audit) : LauncherPageModel
{
    public IReadOnlyList<DelegationSummary> Delegations { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var names = await db.UserGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, ct);
        var groups = (await db.DelegationGroups.AsNoTracking().ToListAsync(ct)).ToLookup(g => g.DelegationId, g => names.GetValueOrDefault(g.GroupId));
        var companies = (await db.DelegationCompanies.AsNoTracking().Where(c => db.Companies.Any(x => x.Id == c.CompanyId)).ToListAsync(ct)).ToLookup(c => c.DelegationId);
        Delegations = (await db.Delegations.AsNoTracking().ToListAsync(ct))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new DelegationSummary(
                d,
                d.ManagerGroupId is { } m ? names.GetValueOrDefault(m) : null,
                groups[d.Id].OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).ToList(),
                companies[d.Id].Count(),
                companies[d.Id].Count(c => c.HiddenByDefault)))
            .ToList();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, CancellationToken ct)
    {
        var (clean, error) = await DelegationRules.ValidateNameAsync(db, name, null, ct);
        if (error is not null)
        {
            FlashError = error;
            return RedirectToPage();
        }

        var now = DateTimeOffset.UtcNow;
        var delegation = new VisibilityDelegation { Name = clean!, CreatedAt = now, UpdatedAt = now, UpdatedBy = Email };
        db.Delegations.Add(delegation);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("delegation.create", Email, Target: delegation.Name), HttpContext, ct);
        Flash = $"Delega \"{delegation.Name}\" creata: scegli il gruppo responsabile, i gruppi gestiti e i clienti.";
        return RedirectToPage("/Admin/Delegation", new { id = delegation.Id });
    }
}

/// <summary>Regole comuni alle pagine delle deleghe.</summary>
public static class DelegationRules
{
    /// <summary>Nome ripulito, oppure il messaggio d'errore.</summary>
    public static async Task<(string? Name, string? Error)> ValidateNameAsync(AppDbContext db, string? name, int? exceptId, CancellationToken ct)
    {
        var clean = name?.Trim();
        if (string.IsNullOrEmpty(clean))
        {
            return (null, "Indicare il nome della delega.");
        }

        if (clean.Length > GroupRules.MaxNameLength || clean.Any(char.IsControl))
        {
            return (null, $"Il nome della delega può avere al massimo {GroupRules.MaxNameLength} caratteri, senza a capo.");
        }

        var names = await db.Delegations.AsNoTracking().Where(d => d.Id != exceptId).Select(d => d.Name).ToListAsync(ct);
        return names.Contains(clean, StringComparer.CurrentCultureIgnoreCase)
            ? (null, $"Esiste già una delega che si chiama \"{clean}\".")
            : (clean, null);
    }
}
