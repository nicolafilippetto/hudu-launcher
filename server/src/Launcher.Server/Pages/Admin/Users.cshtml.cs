using System.Security.Claims;
using Launcher.Server.Audit;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages.Admin;

/// <summary>
/// Utenti Microsoft 365: chi entra per la prima volta resta in attesa finché un amministratore non
/// lo approva. Bloccare o rimuovere toglie l'accesso entro un minuto, anche alle sessioni aperte.
/// Dare accesso (approvare, cambiare ruolo) chiede la conferma d'identità; toglierlo no, così resta immediato.
/// </summary>
[RequiresConfirmation(Only = ["Approve", "SetAdmin"])]
public sealed class UsersModel(AppDbContext db, AuditService audit, PersonalCredentialService personal) : LauncherPageModel
{
    /// <summary>Valore del filtro per gruppo che mostra solo gli amministratori.</summary>
    public const string AdminFilter = "admin";

    public IReadOnlyList<PortalUser> Pending { get; private set; } = [];
    public IReadOnlyList<PortalUser> Approved { get; private set; } = [];
    public IReadOnlyList<PortalUser> Blocked { get; private set; } = [];
    public int ApprovedTotal { get; private set; }
    public IReadOnlyList<UserGroup> Groups { get; private set; } = [];
    public IReadOnlyDictionary<string, LauncherClient> Launchers { get; private set; } = new Dictionary<string, LauncherClient>();

    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Query { get; set; }

    /// <summary>"" = tutti, <see cref="AdminFilter"/> = amministratori, altrimenti l'ID del gruppo.</summary>
    [BindProperty(SupportsGet = true, Name = "group")]
    public string? GroupFilter { get; set; }

    public UserGroup? DefaultGroup => Groups.FirstOrDefault(g => g.IsDefault);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Groups = await db.UserGroups.AsNoTracking().OrderByDescending(g => g.IsDefault).ThenBy(g => g.Name).ToListAsync(ct);
        Launchers = await db.LauncherClients.AsNoTracking().ToDictionaryAsync(c => c.Email, StringComparer.OrdinalIgnoreCase, ct);
        var users = await db.PortalUsers.AsNoTracking().ToListAsync(ct);
        Pending = users.Where(u => u.Status == PortalUserStatus.Pending).OrderBy(u => u.FirstSeenAt).ToList();
        var approved = users.Where(u => u.Status == PortalUserStatus.Approved).ToList();
        ApprovedTotal = approved.Count;
        Approved = approved
            .Where(Matches)
            .OrderByDescending(u => u.IsAdmin).ThenBy(u => u.DisplayName ?? u.Email, StringComparer.OrdinalIgnoreCase).ToList();
        Blocked = users.Where(u => u.Status == PortalUserStatus.Blocked).OrderByDescending(u => u.DecidedAt).ToList();
    }

    /// <summary>Gruppo effettivo di un tecnico (null per gli amministratori).</summary>
    public UserGroup? GroupOf(PortalUser user) =>
        user.IsAdmin ? null : Groups.FirstOrDefault(g => g.Id == user.GroupId) ?? DefaultGroup;

    private bool Matches(PortalUser user)
    {
        var terms = (Query ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var text = $"{user.DisplayName} {user.Email} {GroupOf(user)?.Name} {(user.IsAdmin ? "amministratore admin" : "tecnico")}".ToLowerInvariant();
        if (!terms.All(text.Contains))
        {
            return false;
        }

        return GroupFilter switch
        {
            null or "" => true,
            AdminFilter => user.IsAdmin,
            var id => !user.IsAdmin && GroupOf(user)?.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == id,
        };
    }

    /// <summary>L'utente collegato (solo per gli accessi con Microsoft 365).</summary>
    public bool IsSelf(PortalUser user) =>
        user.ObjectId == User.FindFirstValue(LauncherClaims.ObjectId) && user.TenantId == User.FindFirstValue(LauncherClaims.TenantId);

    public async Task<IActionResult> OnPostApproveAsync(int id, bool admin, int? groupId, CancellationToken ct)
    {
        // Biglietti, preferiti e registro sono per email: due utenti approvati con la stessa email (es. account
        // ricreato in Entra) sarebbero intercambiabili. Prima si blocca o si rimuove quello vecchio.
        var candidate = await db.PortalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        if (candidate is not null && await db.PortalUsers.AnyAsync(u => u.Id != id && u.Status == PortalUserStatus.Approved && u.Email == candidate.Email, ct))
        {
            FlashError = $"Esiste già un utente approvato con l'email {candidate.Email} (probabilmente l'account precedente): bloccalo o rimuovilo prima di approvare questo.";
            return RedirectToPage();
        }

        // Tecnico: il gruppo scelto; senza scelta (es. "Riattiva") quello di prima, se esiste ancora, o il predefinito.
        var group = admin ? null : await ResolveGroupAsync(groupId ?? candidate?.GroupId, ct);
        if (!admin && group is null)
        {
            FlashError = "Gruppo non trovato: ricarica la pagina.";
            return RedirectToPage();
        }

        return await ChangeAsync(id, "user.approve", admin ? "approvato come amministratore" : $"approvato nel gruppo {group!.Name}", user =>
        {
            user.Status = PortalUserStatus.Approved;
            user.IsAdmin = admin;
            user.GroupId = group?.Id;
            return admin ? $"{Label(user)} può accedere come amministratore." : $"{Label(user)} può accedere, nel gruppo {group!.Name}.";
        }, protectSelf: false, ct);
    }

    public async Task<IActionResult> OnPostSetAdminAsync(int id, bool admin, CancellationToken ct)
    {
        // Chi smette di essere amministratore torna tecnico nel gruppo predefinito.
        var fallback = admin ? null : await ResolveGroupAsync(null, ct);
        return await ChangeAsync(id, "user.role", admin ? "reso amministratore" : $"non più amministratore (gruppo {fallback?.Name})", user =>
        {
            user.IsAdmin = admin;
            user.GroupId = fallback?.Id;
            return admin ? $"{Label(user)} è ora amministratore." : $"{Label(user)} non è più amministratore: ora è nel gruppo {fallback?.Name}.";
        }, protectSelf: true, ct);
    }

    public async Task<IActionResult> OnPostSetGroupAsync(int id, int groupId, CancellationToken ct)
    {
        var group = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        var user = await db.PortalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        if (group is null || user is null || user.IsAdmin)
        {
            FlashError = user?.IsAdmin == true ? "Gli amministratori non hanno gruppo." : "Gruppo o utente non trovato.";
            return RedirectToPage();
        }

        return await ChangeAsync(id, "user.group", $"gruppo {group.Name}", u =>
        {
            u.GroupId = group.Id;
            return $"{Label(u)} è ora nel gruppo {group.Name}.";
        }, protectSelf: false, ct);
    }

    /// <summary>Selezione multipla: sposta i tecnici scelti in un gruppo (gli amministratori restano fuori).</summary>
    public async Task<IActionResult> OnPostBulkGroupAsync(int[] ids, int groupId, CancellationToken ct)
    {
        var group = await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (group is null)
        {
            FlashError = "Scegli il gruppo.";
            return RedirectToPage();
        }

        var users = await db.PortalUsers.Where(u => ids.Contains(u.Id) && u.Status == PortalUserStatus.Approved).ToListAsync(ct);
        var technicians = users.Where(u => !u.IsAdmin).ToList();
        foreach (var user in technicians)
        {
            user.GroupId = group.Id;
            user.DecidedAt = DateTimeOffset.UtcNow;
            user.DecidedBy = Email;
        }

        await db.SaveChangesAsync(ct);
        foreach (var user in technicians)
        {
            await audit.WriteAsync(new AuditEntry("user.group", Email, Target: user.Email, Details: $"gruppo {group.Name} (modifica multipla, oid {user.ObjectId})"), HttpContext, ct);
        }

        var skipped = users.Count - technicians.Count;
        Flash = $"{technicians.Count} tecnici spostati nel gruppo {group.Name}." + (skipped > 0 ? $" {skipped} amministratori lasciati fuori: non hanno gruppo." : "");
        return RedirectToPage(new { q = Query, group = GroupFilter });
    }

    /// <summary>Selezione multipla: blocca gli utenti scelti (non sé stessi).</summary>
    public async Task<IActionResult> OnPostBulkBlockAsync(int[] ids, CancellationToken ct)
    {
        var users = (await db.PortalUsers.Where(u => ids.Contains(u.Id) && u.Status == PortalUserStatus.Approved).ToListAsync(ct))
            .Where(u => !IsSelf(u))
            .ToList();
        foreach (var user in users)
        {
            user.Status = PortalUserStatus.Blocked;
            user.IsAdmin = false;
            user.DecidedAt = DateTimeOffset.UtcNow;
            user.DecidedBy = Email;
        }

        await db.SaveChangesAsync(ct);
        foreach (var user in users)
        {
            await audit.WriteAsync(new AuditEntry("user.block", Email, Target: user.Email, Details: $"bloccato (modifica multipla, oid {user.ObjectId})"), HttpContext, ct);
        }

        Flash = $"{users.Count} utenti bloccati: perdono l'accesso entro un minuto.";
        return RedirectToPage(new { q = Query, group = GroupFilter });
    }

    /// <summary>Il gruppo indicato, se esiste, altrimenti quello predefinito.</summary>
    private async Task<UserGroup?> ResolveGroupAsync(int? groupId, CancellationToken ct) =>
        (groupId is { } id ? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) : null)
        ?? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.IsDefault, ct);

    public Task<IActionResult> OnPostBlockAsync(int id, CancellationToken ct) =>
        ChangeAsync(id, "user.block", "bloccato", user =>
        {
            user.Status = PortalUserStatus.Blocked;
            user.IsAdmin = false;
            return $"{Label(user)} è bloccato: perde l'accesso entro un minuto e non potrà più entrare finché non viene riattivato.";
        }, protectSelf: true, ct);

    public async Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct)
    {
        var user = await db.PortalUsers.FindAsync([id], ct);
        if (user is null)
        {
            return RedirectToPage();
        }

        if (IsSelf(user))
        {
            FlashError = "Non puoi rimuovere te stesso.";
            return RedirectToPage();
        }

        db.PortalUsers.Remove(user);
        await db.SaveChangesAsync(ct);
        // Senza utente la sua cassaforte non serve più: chi rientra con la stessa email non la eredita.
        if (!await db.PortalUsers.AnyAsync(u => u.Email == user.Email, ct))
        {
            await personal.ForgetUserAsync(user.Email, ct);
        }

        await audit.WriteAsync(new AuditEntry("user.remove", Email, Target: user.Email, Details: "oid " + user.ObjectId), HttpContext, ct);
        Flash = $"{Label(user)} è stato rimosso: perde l'accesso entro un minuto e, se rientra, dovrà essere approvato di nuovo.";
        return RedirectToPage();
    }

    private async Task<IActionResult> ChangeAsync(int id, string action, string detail, Func<PortalUser, string> change, bool protectSelf, CancellationToken ct)
    {
        var user = await db.PortalUsers.FindAsync([id], ct);
        if (user is null)
        {
            return RedirectToPage();
        }

        if (protectSelf && IsSelf(user))
        {
            FlashError = "Non puoi cambiare il tuo stesso accesso: chiedi a un altro amministratore.";
            return RedirectToPage();
        }

        Flash = change(user);
        user.DecidedAt = DateTimeOffset.UtcNow;
        user.DecidedBy = Email;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry(action, Email, Target: user.Email, Details: $"{detail} (oid {user.ObjectId})"), HttpContext, ct);
        return RedirectToPage();
    }

    private static string Label(PortalUser user) => user.DisplayName is null ? user.Email : $"{user.DisplayName} ({user.Email})";
}
