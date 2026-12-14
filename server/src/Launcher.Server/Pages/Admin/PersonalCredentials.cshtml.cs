using Launcher.Server.Audit;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>Tecnico che ha salvato una credenziale personale (mai la password).</summary>
public sealed record PersonalHolder(string Email, string? Name, string? Username, DateTimeOffset SavedAt, bool DeleteRequested);

/// <summary>
/// Panoramica delle credenziali personali: chi le ha salvate, dove sono usate, rinomina, clienti ed
/// eliminazione. Tutto si basa sugli ID interni: rinominare non tocca le copie dei tecnici.
/// </summary>
public sealed class PersonalCredentialsModel(PersonalCredentialService personal, AppDbContext db, SettingsService settings, AuditService audit)
    : LauncherPageModel
{
    public bool Enabled => personal.Enabled;

    public IReadOnlyList<PersonalCredentialView> Credentials { get; private set; } = [];

    public ILookup<int, PersonalHolder> Holders { get; private set; } = Array.Empty<PersonalHolder>().ToLookup(h => 0);

    public IReadOnlyList<CachedCompany> Companies { get; private set; } = [];

    public int Vaults { get; private set; }

    public string TimeZone => settings.Portal.TimeZone;

    public async Task OnGetAsync(CancellationToken ct)
    {
        await personal.CleanupAsync(ct);
        Credentials = await personal.ListAsync(Email, _ => true, ct);
        var names = await db.PortalUsers.AsNoTracking().Select(u => new { u.Email, u.DisplayName }).ToListAsync(ct);
        Holders = (await db.PersonalCredentialEntries.AsNoTracking().ToListAsync(ct))
            .Select(e => (e.CredentialId, Holder: new PersonalHolder(e.UserEmail,
                names.FirstOrDefault(n => string.Equals(n.Email, e.UserEmail, StringComparison.OrdinalIgnoreCase))?.DisplayName,
                e.Username, e.SavedAt, e.DeleteRequested)))
            .OrderBy(x => x.Holder.Name ?? x.Holder.Email, StringComparer.CurrentCultureIgnoreCase)
            .ToLookup(x => x.CredentialId, x => x.Holder);
        Companies = await db.Companies.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
        Vaults = await db.PersonalVaults.CountAsync(ct);
    }

    public async Task<IActionResult> OnPostRenameAsync(int id, string? label, CancellationToken ct)
    {
        var errors = new List<string>();
        var clean = PersonalCredentialService.ValidateLabel(label, errors);
        var before = await NameAsync(id, ct);
        if (clean is null || before is null)
        {
            FlashError = errors.Count > 0 ? string.Join(" ", errors) : "Credenziale non trovata.";
            return RedirectToPage();
        }

        await personal.RenameAsync(id, clean, Email, ct);
        var after = await NameAsync(id, ct);
        await audit.WriteAsync(new AuditEntry("personal.rename", Email, Target: after, Details: $"prima: {before}"), HttpContext, ct);
        Flash = $"Rinominata in \"{after}\": i Launcher mostrano il nuovo nome alla prossima sincronizzazione.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCompaniesAsync(int id, int[]? companyIds, CancellationToken ct)
    {
        var before = await NameAsync(id, ct);
        var error = before is null ? "Credenziale non trovata." : await personal.SetCompaniesAsync(id, companyIds ?? [], Email, ct);
        if (error is not null)
        {
            FlashError = error;
            return RedirectToPage();
        }

        var view = (await personal.ListAsync(Email, _ => true, ct)).First(v => v.Id == id);
        await audit.WriteAsync(new AuditEntry("personal.companies", Email, Target: view.Name,
            Details: "clienti: " + string.Join(", ", view.Companies.Select(c => c.Name))), HttpContext, ct);
        Flash = $"Clienti di \"{view.Name}\" aggiornati.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        var name = await NameAsync(id, ct);
        if (name is null || !await personal.DeleteAsync(id, ct))
        {
            FlashError = "Credenziale non trovata.";
            return RedirectToPage();
        }

        await audit.WriteAsync(new AuditEntry("personal.remove", Email, Target: name,
            Details: "eliminata per tutti: tolta dalle connessioni, i Launcher cancellano le copie alla prossima sincronizzazione"), HttpContext, ct);
        Flash = $"\"{name}\" eliminata per tutti i tecnici e tolta dalle connessioni.";
        return RedirectToPage();
    }

    private async Task<string?> NameAsync(int id, CancellationToken ct) =>
        (await personal.ListAsync(Email, _ => true, ct)).FirstOrDefault(v => v.Id == id)?.Name;
}
