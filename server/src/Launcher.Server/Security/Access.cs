using System.Security.Claims;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Security;

/// <summary>
/// Cosa vede e cosa può fare un utente: tutto per gli amministratori (anche gli accessi di
/// emergenza), altrimenti quello che stabilisce il suo gruppo. Chi non è (più) approvato non vede nulla.
/// </summary>
public sealed class UserAccess
{
    private UserAccess(bool isAdmin, UserGroup? group, IReadOnlySet<int> companies, bool canEdit, bool canOpenInHudu)
    {
        IsAdmin = isAdmin;
        GroupId = group?.Id;
        GroupName = group?.Name;
        Mode = group?.Mode ?? GroupListMode.Deny;
        Companies = companies;
        CanEditConnections = canEdit;
        CanOpenInHudu = canOpenInHudu;
    }

    /// <summary>Amministratore: tutti i clienti e tutti i permessi.</summary>
    public static UserAccess Full { get; } = new(true, null, new HashSet<int>(), true, true);

    /// <summary>Nessun accesso: utente sconosciuto, in attesa o bloccato.</summary>
    public static UserAccess None { get; } = new(false, null, new HashSet<int>(), false, false) { NoAccess = true };

    public static UserAccess ForGroup(UserGroup group, IEnumerable<int> companies) =>
        new(false, group, companies.ToHashSet(), group.CanEditConnections, group.CanOpenInHudu);

    public bool IsAdmin { get; }
    public int? GroupId { get; }
    public string? GroupName { get; }
    public GroupListMode Mode { get; }
    public IReadOnlySet<int> Companies { get; }
    public bool CanEditConnections { get; }
    public bool CanOpenInHudu { get; }
    private bool NoAccess { get; init; }

    /// <summary>true se l'utente vede il cliente.</summary>
    public bool CanSee(int companyId) =>
        IsAdmin || (!NoAccess && (Mode == GroupListMode.Deny ? !Companies.Contains(companyId) : Companies.Contains(companyId)));

    /// <summary>Solo gli asset dei clienti visibili (filtro tradotto in SQL).</summary>
    public IQueryable<CachedAsset> Visible(IQueryable<CachedAsset> assets)
    {
        if (IsAdmin)
        {
            return assets;
        }

        if (NoAccess)
        {
            return assets.Where(a => false);
        }

        var ids = Companies.ToList();
        return Mode == GroupListMode.Deny ? assets.Where(a => !ids.Contains(a.CompanyId)) : assets.Where(a => ids.Contains(a.CompanyId));
    }

    /// <summary>Solo i clienti visibili (filtro tradotto in SQL).</summary>
    public IQueryable<CachedCompany> Visible(IQueryable<CachedCompany> companies)
    {
        if (IsAdmin)
        {
            return companies;
        }

        if (NoAccess)
        {
            return companies.Where(c => false);
        }

        var ids = Companies.ToList();
        return Mode == GroupListMode.Deny ? companies.Where(c => !ids.Contains(c.Id)) : companies.Where(c => ids.Contains(c.Id));
    }
}

/// <summary>
/// Calcola l'accesso dall'email (come biglietti e preferiti), così vale allo stesso modo per il
/// portale, per il Launcher e per le autorizzazioni delle pagine web. Si rilegge a ogni richiesta:
/// un cambio di gruppo vale subito. Il risultato resta in memoria per la sola richiesta.
/// </summary>
public sealed class AccessService(AppDbContext db)
{
    private readonly Dictionary<string, UserAccess> _cache = new(StringComparer.OrdinalIgnoreCase);

    public Task<UserAccess> ForUserAsync(ClaimsPrincipal user, CancellationToken ct = default) =>
        user.GetEmail() is { Length: > 0 } email ? ForEmailAsync(email, ct) : Task.FromResult(UserAccess.None);

    public async Task<UserAccess> ForEmailAsync(string email, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        if (_cache.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var access = await LoadAsync(normalized, ct);
        _cache[normalized] = access;
        return access;
    }

    private async Task<UserAccess> LoadAsync(string email, CancellationToken ct)
    {
        // Accesso di emergenza locale: sempre amministratore.
        if (await db.Admins.AsNoTracking().AnyAsync(a => a.Email == email, ct))
        {
            return UserAccess.Full;
        }

        var user = await db.PortalUsers.AsNoTracking()
            .Where(u => u.Email == email && u.Status == PortalUserStatus.Approved)
            .Select(u => new { u.IsAdmin, u.GroupId })
            .FirstOrDefaultAsync(ct);
        if (user is null)
        {
            return UserAccess.None;
        }

        if (user.IsAdmin)
        {
            return UserAccess.Full;
        }

        var group = await GroupOrDefaultAsync(user.GroupId, ct);
        if (group is null)
        {
            return UserAccess.None;
        }

        var companies = await db.GroupCompanies.AsNoTracking().Where(g => g.GroupId == group.Id).Select(g => g.CompanyId).ToListAsync(ct);
        return UserAccess.ForGroup(group, companies);
    }

    /// <summary>Il gruppo indicato o, se manca (eliminato, mai assegnato), quello predefinito.</summary>
    private async Task<UserGroup?> GroupOrDefaultAsync(int? groupId, CancellationToken ct) =>
        (groupId is { } id ? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) : null)
        ?? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.IsDefault, ct);
}
