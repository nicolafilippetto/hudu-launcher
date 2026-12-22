using System.Security.Claims;
using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Security;

/// <summary>
/// Cosa vede e cosa può fare un utente: tutto per gli amministratori (anche gli accessi di
/// emergenza), altrimenti quello che stabilisce il suo gruppo. Chi non è (più) approvato non vede nulla.
/// Un asset si vede se si vedono il suo cliente e il suo layout: i due elenchi del gruppo si sommano.
/// Una delega di visibilità può poi restringere i singoli asset (<see cref="AssetLimits"/>), mai allargare.
/// </summary>
public sealed class UserAccess
{
    private UserAccess(bool isAdmin, UserGroup? group, IReadOnlySet<int> companies, IReadOnlySet<int> layouts, bool canEdit, bool canOpenInHudu)
    {
        IsAdmin = isAdmin;
        GroupId = group?.Id;
        GroupName = group?.Name;
        Mode = group?.Mode ?? GroupListMode.Deny;
        Companies = companies;
        LayoutMode = group?.LayoutMode ?? GroupListMode.Deny;
        Layouts = layouts;
        CanEditConnections = canEdit;
        CanOpenInHudu = canOpenInHudu;
    }

    private UserAccess(UserAccess source)
    {
        IsAdmin = source.IsAdmin;
        GroupId = source.GroupId;
        GroupName = source.GroupName;
        Mode = source.Mode;
        Companies = source.Companies;
        LayoutMode = source.LayoutMode;
        Layouts = source.Layouts;
        CanEditConnections = source.CanEditConnections;
        CanOpenInHudu = source.CanOpenInHudu;
        NoAccess = source.NoAccess;
    }

    /// <summary>Amministratore: tutti i clienti e tutti i permessi.</summary>
    public static UserAccess Full { get; } = new(true, null, new HashSet<int>(), new HashSet<int>(), true, true);

    /// <summary>Nessun accesso: utente sconosciuto, in attesa o bloccato.</summary>
    public static UserAccess None { get; } = new(false, null, new HashSet<int>(), new HashSet<int>(), false, false) { NoAccess = true };

    public static UserAccess ForGroup(UserGroup group, IEnumerable<int> companies, IEnumerable<int>? layouts = null) =>
        new(false, group, companies.ToHashSet(), (layouts ?? []).ToHashSet(), group.CanEditConnections, group.CanOpenInHudu);

    public bool IsAdmin { get; }
    public int? GroupId { get; }
    public string? GroupName { get; }
    public GroupListMode Mode { get; }
    public IReadOnlySet<int> Companies { get; }
    public GroupListMode LayoutMode { get; }
    public IReadOnlySet<int> Layouts { get; }

    /// <summary>true se il gruppo vede gli asset di tutti i layout (nessun filtro sui layout).</summary>
    public bool AllLayouts => IsAdmin || (LayoutMode == GroupListMode.Deny && Layouts.Count == 0);
    /// <summary>Scelte sui singoli asset (delega di visibilità); vuoto se il gruppo non è gestito.</summary>
    public AssetLimits Limits { get; private init; } = AssetLimits.None;
    /// <summary>Clienti nascosti per intero dalla delega: nessun asset scelto, quindi non compare nemmeno il nome.</summary>
    private IReadOnlySet<int> ClosedCompanies { get; init; } = new HashSet<int>();

    /// <summary>Stesso gruppo, con le scelte sui singoli asset.</summary>
    public UserAccess WithLimits(AssetLimits limits, IReadOnlySet<int>? closedCompanies = null) =>
        new(this) { Limits = limits, ClosedCompanies = closedCompanies ?? new HashSet<int>() };

    /// <summary>true se per il cliente decide una delega: il gruppo può non vederne tutti gli asset.</summary>
    public bool IsDelegated(int companyId) => Limits.Shown.Contains(companyId) || Limits.Hidden.Contains(companyId);

    public bool CanEditConnections { get; }
    public bool CanOpenInHudu { get; }
    private bool NoAccess { get; init; }

    /// <summary>true se l'utente vede il cliente.</summary>
    public bool CanSee(int companyId) =>
        IsAdmin || (!NoAccess && !ClosedCompanies.Contains(companyId) && InCompanyList(companyId));

    /// <summary>true se l'elenco dei clienti del gruppo comprende il cliente, a prescindere dalla delega.</summary>
    public bool InCompanyList(int companyId) => Mode == GroupListMode.Deny ? !Companies.Contains(companyId) : Companies.Contains(companyId);

    /// <summary>true se l'utente vede gli asset del layout.</summary>
    public bool CanSeeLayout(int layoutId) =>
        IsAdmin || (!NoAccess && (LayoutMode == GroupListMode.Deny ? !Layouts.Contains(layoutId) : Layouts.Contains(layoutId)));

    /// <summary>Solo gli asset dei clienti e dei layout visibili (filtro tradotto in SQL).</summary>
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
        assets = Mode == GroupListMode.Deny ? assets.Where(a => !ids.Contains(a.CompanyId)) : assets.Where(a => ids.Contains(a.CompanyId));
        if (Limits.Hidden.Count > 0)
        {
            var hidden = Limits.Hidden.ToList();
            var chosen = Limits.VisibleAssets.ToList();
            assets = assets.Where(a => !hidden.Contains(a.CompanyId) || chosen.Contains(a.Id));
        }

        if (Limits.Shown.Count > 0 && Limits.HiddenAssets.Count > 0)
        {
            var shown = Limits.Shown.ToList();
            var excluded = Limits.HiddenAssets.ToList();
            assets = assets.Where(a => !shown.Contains(a.CompanyId) || !excluded.Contains(a.Id));
        }

        if (AllLayouts)
        {
            return assets;
        }

        var layouts = Layouts.ToList();
        return LayoutMode == GroupListMode.Deny ? assets.Where(a => !layouts.Contains(a.LayoutId)) : assets.Where(a => layouts.Contains(a.LayoutId));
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

        if (ClosedCompanies.Count > 0)
        {
            var closed = ClosedCompanies.ToList();
            companies = companies.Where(c => !closed.Contains(c.Id));
        }

        var ids = Companies.ToList();
        return Mode == GroupListMode.Deny ? companies.Where(c => !ids.Contains(c.Id)) : companies.Where(c => ids.Contains(c.Id));
    }
}

/// <summary>
/// Scelte di una delega per un gruppo: clienti con gli asset visibili o nascosti per impostazione
/// predefinita ed eccezioni sui singoli asset. I clienti fuori dalla delega non hanno limiti.
/// </summary>
public sealed record AssetLimits(IReadOnlySet<int> Shown, IReadOnlySet<int> Hidden, IReadOnlySet<int> VisibleAssets, IReadOnlySet<int> HiddenAssets)
{
    public static AssetLimits None { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>());

    /// <summary>true se la delega lascia vedere l'asset.</summary>
    public bool Allows(int companyId, int assetId) =>
        Hidden.Contains(companyId) ? VisibleAssets.Contains(assetId) : !Shown.Contains(companyId) || !HiddenAssets.Contains(assetId);

    /// <summary>true se qualcuno ha scelto per l'asset, invece di lasciare il predefinito.</summary>
    public bool IsChosen(int assetId) => VisibleAssets.Contains(assetId) || HiddenAssets.Contains(assetId);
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
        return group is null ? UserAccess.None : await ForGroupAsync(group, ct);
    }

    /// <summary>Accesso dei tecnici di un gruppo: elenchi di clienti e layout, più l'eventuale delega.</summary>
    public async Task<UserAccess> ForGroupAsync(UserGroup group, CancellationToken ct = default)
    {
        var companies = await db.GroupCompanies.AsNoTracking().Where(g => g.GroupId == group.Id).Select(g => g.CompanyId).ToListAsync(ct);
        var layouts = await db.GroupLayouts.AsNoTracking().Where(g => g.GroupId == group.Id).Select(g => g.LayoutId).ToListAsync(ct);
        var lists = UserAccess.ForGroup(group, companies, layouts);
        var delegationId = await db.DelegationGroups.AsNoTracking().Where(d => d.GroupId == group.Id).Select(d => (int?)d.DelegationId).FirstOrDefaultAsync(ct);
        if (delegationId is null)
        {
            return lists;
        }

        var delegated = await db.DelegationCompanies.AsNoTracking().Where(c => c.DelegationId == delegationId).ToListAsync(ct);
        var rules = await db.GroupAssetRules.AsNoTracking().Where(r => r.GroupId == group.Id).Select(r => new { r.AssetId, r.Visible }).ToListAsync(ct);
        var limits = new AssetLimits(
            delegated.Where(c => !c.HiddenByDefault).Select(c => c.CompanyId).ToHashSet(),
            delegated.Where(c => c.HiddenByDefault).Select(c => c.CompanyId).ToHashSet(),
            rules.Where(r => r.Visible).Select(r => r.AssetId).ToHashSet(),
            rules.Where(r => !r.Visible).Select(r => r.AssetId).ToHashSet());
        var access = lists.WithLimits(limits);
        if (limits.Hidden.Count == 0)
        {
            return access;
        }

        // Clienti nascosti senza alcun asset scelto: per il gruppo non esistono.
        var hidden = limits.Hidden.ToList();
        var open = await access.Visible(db.Assets.AsNoTracking()).Where(a => a.IsConnectable && hidden.Contains(a.CompanyId))
            .Select(a => a.CompanyId).Distinct().ToListAsync(ct);
        return lists.WithLimits(limits, hidden.Except(open).ToHashSet());
    }

    /// <summary>Il gruppo indicato o, se manca (eliminato, mai assegnato), quello predefinito.</summary>
    private async Task<UserGroup?> GroupOrDefaultAsync(int? groupId, CancellationToken ct) =>
        (groupId is { } id ? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) : null)
        ?? await db.UserGroups.AsNoTracking().FirstOrDefaultAsync(g => g.IsDefault, ct);
}
