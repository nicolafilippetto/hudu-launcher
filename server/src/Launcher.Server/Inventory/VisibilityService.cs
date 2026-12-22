using Launcher.Server.Data;
using Launcher.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Inventory;

/// <summary>Quanti asset del cliente vede un gruppo gestito, tra quelli che vede anche chi guarda.</summary>
/// <param name="InLists">false = il cliente è fuori dagli elenchi del gruppo: la delega non può aggiungerlo.</param>
/// <param name="Undecided">Asset nascosti solo per impostazione predefinita, su cui nessuno ha ancora scelto.</param>
public sealed record VisibilityCount(bool InLists, int Visible, int Total, int Undecided);

/// <summary>Cliente della delega nel riepilogo, con un conteggio per ogni gruppo gestito (stesso ordine).</summary>
/// <param name="Assets">Asset collegabili del cliente che vede chi guarda.</param>
public sealed record VisibilityCompanyRow(CachedCompany Company, bool HiddenByDefault, int Assets, IReadOnlyList<VisibilityCount> Counts)
{
    public bool AnyVisible => Counts.Any(c => c.Visible > 0);
    public int Undecided => Counts.Count == 0 ? 0 : Counts.Max(c => c.Undecided);
}

/// <summary>Una delega con i suoi gruppi e clienti, come la vede il responsabile.</summary>
public sealed record VisibilityOverview(VisibilityDelegation Delegation, string? ManagerGroup, IReadOnlyList<UserGroup> Groups, IReadOnlyList<VisibilityCompanyRow> Companies);

/// <summary>Stato di un asset per un gruppo gestito.</summary>
public sealed record VisibilityCell(bool InLists, bool Visible, bool Chosen);

/// <summary>Asset del cliente con lo stato per ogni gruppo gestito (stesso ordine dei gruppi).</summary>
public sealed record VisibilityAssetRow(CachedAsset Asset, bool HiddenInPortal, IReadOnlyList<VisibilityCell> Cells);

/// <summary>Gli asset di un cliente della delega.</summary>
public sealed record VisibilityCompanyView(VisibilityDelegation Delegation, CachedCompany Company, bool HiddenByDefault, IReadOnlyList<UserGroup> Groups, IReadOnlyList<VisibilityAssetRow> Assets);

/// <summary>Scelta su un asset: mostrarlo, nasconderlo o tornare al predefinito del cliente.</summary>
public enum VisibilityChoice
{
    Default,
    Show,
    Hide,
}

/// <summary>
/// Deleghe di visibilità: il responsabile vede e sceglie solo tra i clienti e gli asset che vede lui, e
/// può soltanto restringere ciò che gli elenchi del gruppo gestito già permettono.
/// </summary>
public sealed class VisibilityService(AppDbContext db, AccessService access)
{
    /// <summary>true se l'utente ha almeno una delega da gestire (gli amministratori: tutte).</summary>
    public async Task<bool> ManagesAnyAsync(string email, CancellationToken ct = default) => await Managed(await access.ForEmailAsync(email, ct)).AnyAsync(ct);

    /// <summary>Deleghe dell'utente che comprendono il cliente.</summary>
    public async Task<IReadOnlyList<VisibilityDelegation>> ForCompanyAsync(string email, int companyId, CancellationToken ct = default) =>
        await Managed(await access.ForEmailAsync(email, ct))
            .Where(d => db.DelegationCompanies.Any(c => c.DelegationId == d.Id && c.CompanyId == companyId))
            .OrderBy(d => d.Name)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<VisibilityOverview>> GetOverviewAsync(string email, CancellationToken ct)
    {
        var scope = await access.ForEmailAsync(email, ct);
        var delegations = await Managed(scope).OrderBy(d => d.Name).ToListAsync(ct);
        var names = await db.UserGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, ct);
        var result = new List<VisibilityOverview>();
        foreach (var delegation in delegations)
        {
            var groups = await GroupsAsync(delegation.Id, ct);
            var accesses = await AccessesAsync(groups, ct);
            var delegated = await db.DelegationCompanies.AsNoTracking().Where(c => c.DelegationId == delegation.Id).ToDictionaryAsync(c => c.CompanyId, ct);
            var ids = delegated.Keys.ToList();
            var companies = await scope.Visible(db.Companies.AsNoTracking()).Where(c => ids.Contains(c.Id)).ToListAsync(ct);
            var assets = (await scope.Visible(db.Assets.AsNoTracking()).Where(a => a.IsConnectable && ids.Contains(a.CompanyId))
                .Select(a => new { a.Id, a.CompanyId, a.LayoutId }).ToListAsync(ct)).ToLookup(a => a.CompanyId);
            var rows = companies.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).Select(company =>
            {
                var counts = accesses.Select(a =>
                {
                    var reachable = a.InCompanyList(company.Id) ? assets[company.Id].Where(x => a.CanSeeLayout(x.LayoutId)).ToList() : [];
                    return new VisibilityCount(
                        a.InCompanyList(company.Id),
                        reachable.Count(x => a.Limits.Allows(company.Id, x.Id)),
                        reachable.Count,
                        delegated[company.Id].HiddenByDefault ? reachable.Count(x => !a.Limits.IsChosen(x.Id)) : 0);
                }).ToList();
                return new VisibilityCompanyRow(company, delegated[company.Id].HiddenByDefault, assets[company.Id].Count(), counts);
            }).ToList();
            result.Add(new VisibilityOverview(delegation, delegation.ManagerGroupId is { } m ? names.GetValueOrDefault(m) : null, groups, rows));
        }

        return result;
    }

    /// <summary>Asset di un cliente della delega; null se la delega non è dell'utente o non vede il cliente.</summary>
    public async Task<VisibilityCompanyView?> GetCompanyAsync(string email, int delegationId, int companyId, CancellationToken ct)
    {
        var scope = await access.ForEmailAsync(email, ct);
        var delegation = await Managed(scope).FirstOrDefaultAsync(d => d.Id == delegationId, ct);
        var delegated = await db.DelegationCompanies.AsNoTracking().FirstOrDefaultAsync(c => c.DelegationId == delegationId && c.CompanyId == companyId, ct);
        var company = await scope.Visible(db.Companies.AsNoTracking()).FirstOrDefaultAsync(c => c.Id == companyId, ct);
        if (delegation is null || delegated is null || company is null)
        {
            return null;
        }

        var groups = await GroupsAsync(delegationId, ct);
        var accesses = await AccessesAsync(groups, ct);
        var assets = await scope.Visible(db.Assets.AsNoTracking()).Where(a => a.CompanyId == companyId && a.IsConnectable).ToListAsync(ct);
        var hidden = (await db.AssetSettings.AsNoTracking().Where(s => s.Hidden).Select(s => s.AssetId).ToListAsync(ct)).ToHashSet();
        var rows = assets
            .OrderBy(a => a.LayoutName, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(asset => new VisibilityAssetRow(asset, hidden.Contains(asset.Id), accesses.Select(a =>
            {
                var inLists = a.InCompanyList(companyId) && a.CanSeeLayout(asset.LayoutId);
                return new VisibilityCell(inLists, inLists && a.Limits.Allows(companyId, asset.Id), a.Limits.IsChosen(asset.Id));
            }).ToList()))
            .ToList();
        return new VisibilityCompanyView(delegation, company, delegated.HiddenByDefault, groups, rows);
    }

    /// <summary>
    /// Applica la scelta agli asset e ai gruppi indicati, ignorando quelli che non compaiono in
    /// <paramref name="view"/>: è già limitata a ciò che il responsabile vede e gestisce.
    /// Con <paramref name="onlyUndecided"/> si toccano solo gli asset su cui nessuno ha ancora scelto.
    /// Restituisce, per ogni gruppo toccato, i nomi degli asset cambiati.
    /// </summary>
    public async Task<IReadOnlyList<(UserGroup Group, IReadOnlyList<string> Assets)>> ApplyAsync(
        VisibilityCompanyView view, IReadOnlySet<int> groupIds, IReadOnlySet<int> assetIds, VisibilityChoice choice, bool onlyUndecided, string email, CancellationToken ct)
    {
        var changed = new List<(UserGroup, IReadOnlyList<string>)>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < view.Groups.Count; i++)
        {
            var group = view.Groups[i];
            if (!groupIds.Contains(group.Id))
            {
                continue;
            }

            var column = i;
            var targets = view.Assets.Where(a => assetIds.Contains(a.Asset.Id) && a.Cells[column].InLists && !(onlyUndecided && a.Cells[column].Chosen)).Select(a => a.Asset).ToList();
            var ids = targets.Select(a => a.Id).ToList();
            var rules = await db.GroupAssetRules.Where(r => r.GroupId == group.Id && ids.Contains(r.AssetId)).ToDictionaryAsync(r => r.AssetId, ct);
            var names = new List<string>();
            foreach (var asset in targets)
            {
                var rule = rules.GetValueOrDefault(asset.Id);
                if (choice == VisibilityChoice.Default)
                {
                    if (rule is null)
                    {
                        continue;
                    }

                    db.GroupAssetRules.Remove(rule);
                }
                else
                {
                    var visible = choice == VisibilityChoice.Show;
                    if (rule?.Visible == visible)
                    {
                        continue;
                    }

                    if (rule is null)
                    {
                        rule = new GroupAssetRule { GroupId = group.Id, AssetId = asset.Id };
                        db.GroupAssetRules.Add(rule);
                    }

                    rule.Visible = visible;
                    rule.UpdatedAt = now;
                    rule.UpdatedBy = email;
                }

                names.Add(asset.Name);
            }

            if (names.Count > 0)
            {
                changed.Add((group, names));
            }
        }

        await db.SaveChangesAsync(ct);
        return changed;
    }

    /// <summary>Deleghe che l'utente può gestire: tutte per gli amministratori, altrimenti quelle del suo gruppo.</summary>
    private IQueryable<VisibilityDelegation> Managed(UserAccess scope)
    {
        var groupId = scope.GroupId;
        return scope.IsAdmin
            ? db.Delegations.AsNoTracking()
            : db.Delegations.AsNoTracking().Where(d => groupId != null && d.ManagerGroupId == groupId);
    }

    private async Task<List<UserGroup>> GroupsAsync(int delegationId, CancellationToken ct) =>
        (await db.UserGroups.AsNoTracking().Where(g => db.DelegationGroups.Any(d => d.DelegationId == delegationId && d.GroupId == g.Id)).ToListAsync(ct))
        .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private async Task<List<UserAccess>> AccessesAsync(List<UserGroup> groups, CancellationToken ct)
    {
        var result = new List<UserAccess>();
        foreach (var group in groups)
        {
            result.Add(await access.ForGroupAsync(group, ct));
        }

        return result;
    }
}
