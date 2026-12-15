using System.Security.Claims;
using Launcher.Server.Audit;
using Launcher.Server.Connections;
using Launcher.Server.Data;
using Launcher.Server.Endpoints;
using Launcher.Server.Inventory;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages;

/// <summary>
/// Credenziali personali del tecnico: le sue copie (nome e utente; la password resta nel Launcher), quelle
/// ancora da salvare, la creazione di nuove e l'ultima sincronizzazione del Launcher.
/// </summary>
public sealed class CredentialsModel(
    PersonalCredentialService personal, AccessService access, AppDbContext db, TicketService tickets, SettingsService settings,
    AuditService audit) : LauncherPageModel
{
    public bool Enabled => personal.Enabled;

    /// <summary>Salvare nel Launcher richiede l'accesso con Microsoft 365 (non gli accessi di emergenza).</summary>
    public bool CanUseLauncher => User.FindFirstValue(LauncherClaims.AuthMethod) == LauncherClaims.MethodEntra;

    public PersonalVault? Vault { get; private set; }

    public IReadOnlyList<PersonalCredentialView> Mine { get; private set; } = [];

    public IReadOnlyList<PersonalCredentialView> ToSave { get; private set; } = [];

    public IReadOnlyList<CachedCompany> Companies { get; private set; } = [];

    public IReadOnlyList<string> Suggestions => settings.PersonalCredentialNames;

    private UserAccess? _access;

    /// <summary>Clienti visibili all'utente (per decidere se può rinominare una credenziale).</summary>
    public bool CanSee(int companyId) => _access?.CanSee(companyId) == true;

    public string TimeZone => settings.Portal.TimeZone;

    /// <summary>Link del Launcher da aprire appena caricata la pagina (biglietto appena creato).</summary>
    [TempData]
    public string? LaunchUrl { get; set; }

    public string SyncUrl => $"{ApiEndpoints.ProtocolScheme}://sync?portal={Uri.EscapeDataString(Origin)}";

    private string Origin => $"{Request.Scheme}://{Request.Host}";

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            return;
        }

        await personal.CleanupAsync(ct);
        var userAccess = await access.ForUserAsync(User, ct);
        _access = userAccess;
        var all = await personal.ListAsync(Email, userAccess.CanSee, ct);
        Mine = all.Where(v => v.Mine is not null).ToList();
        // Prima quelle già scelte sulle connessioni: sono quelle che servono davvero.
        ToSave = all.Where(v => v.Mine is null).OrderByDescending(v => v.Uses > 0).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Vault = await personal.GetVaultAsync(Email, ct);
        Companies = await userAccess.Visible(db.Companies.AsNoTracking()).OrderBy(c => c.Name).ToListAsync(ct);
    }

    public async Task<IActionResult> OnPostCreateAsync(string? label, int[]? companyIds, CancellationToken ct)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var errors = new List<string>();
        var clean = PersonalCredentialService.ValidateLabel(label, errors);
        var userAccess = await access.ForUserAsync(User, ct);
        var ids = (companyIds ?? []).Distinct().ToList();
        if (ids.Any(id => !userAccess.CanSee(id)))
        {
            errors.Add("Cliente non trovato.");
        }

        if (errors.Count > 0)
        {
            FlashError = string.Join(" ", errors);
            return RedirectToPage();
        }

        var (credential, error) = await personal.CreateAsync(clean!, ids, Email, ct);
        if (credential is null)
        {
            FlashError = error;
            return RedirectToPage();
        }

        var view = (await personal.ListAsync(Email, userAccess.CanSee, ct)).First(v => v.Id == credential.Id);
        await audit.WriteAsync(new AuditEntry("personal.create", Email, Target: view.Name,
            Details: $"clienti: {string.Join(", ", view.Companies.Select(c => c.Name))}"), HttpContext, ct);
        return await LaunchSaveAsync(view, created: true, ct);
    }

    public async Task<IActionResult> OnPostSaveAsync(int id, CancellationToken ct)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var userAccess = await access.ForUserAsync(User, ct);
        var view = (await personal.ListAsync(Email, userAccess.CanSee, ct)).FirstOrDefault(v => v.Id == id);
        if (view is null)
        {
            FlashError = "Credenziale non trovata.";
            return RedirectToPage();
        }

        return await LaunchSaveAsync(view, created: false, ct);
    }

    /// <summary>
    /// Rinomina: chi vede tutti i clienti della credenziale (un nome sbagliato si corregge senza chiedere
    /// all'amministratore). Il nome cambia per tutti; i Launcher lo aggiornano alla sincronizzazione.
    /// </summary>
    public async Task<IActionResult> OnPostRenameAsync(int id, string? label, CancellationToken ct)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var errors = new List<string>();
        var clean = PersonalCredentialService.ValidateLabel(label, errors);
        var userAccess = await access.ForUserAsync(User, ct);
        var view = (await personal.ListAsync(Email, userAccess.CanSee, ct)).FirstOrDefault(v => v.Id == id);
        if (view is null)
        {
            FlashError = "Credenziale non trovata.";
            return RedirectToPage();
        }

        if (!view.Companies.All(c => userAccess.CanSee(c.Id)))
        {
            FlashError = "Questa credenziale vale anche per clienti che non vedi: può rinominarla un amministratore.";
            return RedirectToPage();
        }

        if (errors.Count > 0)
        {
            FlashError = string.Join(" ", errors);
            return RedirectToPage();
        }

        if (clean != view.Name)
        {
            await personal.RenameAsync(id, clean!, Email, ct);
            await audit.WriteAsync(new AuditEntry("personal.rename", Email, Target: clean, Details: $"prima: {view.Name}"), HttpContext, ct);
            Flash = $"Rinominata in \"{clean}\": i Launcher aggiornano il nome alla prossima sincronizzazione.";
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        if (Disabled() is { } disabled)
        {
            return disabled;
        }

        var name = (await personal.ListAsync(Email, _ => true, ct)).FirstOrDefault(v => v.Id == id)?.Name;
        if (name is null || !await personal.RequestDeleteAsync(id, Email, ct))
        {
            FlashError = "Credenziale non trovata.";
            return RedirectToPage();
        }

        await audit.WriteAsync(new AuditEntry("personal.delete", Email, Target: name, Details: "copia del tecnico, cancellata dal Launcher alla prossima sincronizzazione"),
            HttpContext, ct);
        Flash = $"\"{name}\" eliminata: il Launcher la cancella alla prossima sincronizzazione (puoi forzarla con \"Sincronizza ora\").";
        return RedirectToPage();
    }

    /// <summary>Biglietto per il Launcher, che chiede utente, password e OTP e li salva nella sua cassaforte.</summary>
    private async Task<IActionResult> LaunchSaveAsync(PersonalCredentialView view, bool created, CancellationToken ct)
    {
        if (!CanUseLauncher)
        {
            FlashError = created
                ? $"\"{view.Name}\" creata. Per salvarla nel Launcher serve l'accesso con Microsoft 365."
                : "Per salvare le credenziali nel Launcher serve l'accesso con Microsoft 365.";
            return RedirectToPage();
        }

        var token = await tickets.CreateAsync(Email, 0, ApiEndpoints.PersonalTicketPrefix + view.Id,
            HttpContext.Connection.RemoteIpAddress?.ToString(), LauncherClaims.MethodEntra, direct: false, ct);
        LaunchUrl = ApiEndpoints.BuildLaunchUrl(token, Origin, LauncherClaims.MethodEntra, "credential");
        Flash = (created ? $"\"{view.Name}\" creata. " : "")
                + $"Inserisci utente e password di \"{view.Name}\" nel Launcher che si sta aprendo: restano solo sul tuo PC, cifrati.";
        return RedirectToPage();
    }

    private RedirectToPageResult? Disabled()
    {
        if (Enabled)
        {
            return null;
        }

        FlashError = "Le credenziali personali sono disattivate dall'amministratore.";
        return RedirectToPage();
    }
}
