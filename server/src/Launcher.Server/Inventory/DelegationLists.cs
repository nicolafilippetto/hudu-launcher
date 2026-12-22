using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Inventory;

/// <summary>
/// Elenchi di clienti dei gruppi gestiti da una delega. I clienti fuori dalla delega seguono solo questi
/// elenchi. Se però un gruppo esce dalla delega, o la delega si elimina, ciò che era limitato non si riapre
/// in blocco: esce dall'elenco e torna visibile solo con una scelta esplicita nella pagina del gruppo.
/// Le modifiche restano nel contesto: le salva chi chiama, insieme al resto.
/// </summary>
public static class DelegationLists
{
    /// <summary>Toglie i clienti ai gruppi: fuori dall'elenco dei consentiti, dentro quello dei negati.</summary>
    public static async Task CloseAsync(AppDbContext db, IReadOnlyCollection<int> groupIds, IReadOnlyCollection<int> companyIds, CancellationToken ct)
    {
        var groups = await db.UserGroups.AsNoTracking().Where(g => groupIds.Contains(g.Id)).ToListAsync(ct);
        foreach (var group in groups)
        {
            var listed = await db.GroupCompanies.Where(c => c.GroupId == group.Id && companyIds.Contains(c.CompanyId)).ToListAsync(ct);
            if (group.Mode == GroupListMode.Allow)
            {
                db.GroupCompanies.RemoveRange(listed);
            }
            else
            {
                db.GroupCompanies.AddRange(companyIds.Except(listed.Select(c => c.CompanyId)).Select(c => new GroupCompany { GroupId = group.Id, CompanyId = c }));
            }
        }
    }

    /// <summary>
    /// Clienti da chiudere quando un gruppo esce dalla delega: quelli nascosti di default e quelli con almeno
    /// un asset nascosto a mano, che altrimenti si vedrebbero per intero.
    /// </summary>
    public static async Task<List<int>> RestrictedCompaniesAsync(AppDbContext db, int delegationId, int groupId, CancellationToken ct) =>
        await db.DelegationCompanies.AsNoTracking()
            .Where(c => c.DelegationId == delegationId
                        && (c.HiddenByDefault || db.Assets.Any(a => a.CompanyId == c.CompanyId
                            && db.GroupAssetRules.Any(r => r.GroupId == groupId && r.AssetId == a.Id && !r.Visible))))
            .Select(c => c.CompanyId)
            .ToListAsync(ct);

    /// <summary>Limite da cui un cliente è "nuovo": l'ID più alto già visto. Gli ID di Hudu crescono sempre.</summary>
    public static async Task<int> CurrentLimitAsync(AppDbContext db, CancellationToken ct) =>
        // Anche dagli elenchi: un cliente archiviato in Hudu può mancare dalla cache.
        Math.Max(await db.Companies.MaxAsync(c => (int?)c.Id, ct) ?? 0, Math.Max(
            await db.GroupCompanies.MaxAsync(c => (int?)c.CompanyId, ct) ?? 0,
            await db.DelegationCompanies.MaxAsync(c => (int?)c.CompanyId, ct) ?? 0));

    /// <summary>
    /// Clienti appena arrivati da Hudu: nelle deleghe che lo prevedono entrano con gli asset nascosti, e nei
    /// gruppi gestiti con l'elenco dei consentiti, così il responsabile può sceglierne gli asset. Conta l'ID e
    /// non la presenza in cache: un cliente tolto, o archiviato e poi ripristinato in Hudu, non rientra da solo.
    /// Restituisce le deleghe cambiate con i nomi dei clienti aggiunti.
    /// </summary>
    public static async Task<List<(string Delegation, List<string> Companies)>> AddNewCompaniesAsync(
        AppDbContext db, IReadOnlyCollection<CachedCompany> companies, CancellationToken ct)
    {
        var result = new List<(string, List<string>)>();
        foreach (var delegation in await db.Delegations.Where(d => d.NewCompaniesAfterId != null).ToListAsync(ct))
        {
            var arrived = companies.Where(c => c.Id > delegation.NewCompaniesAfterId).OrderBy(c => c.Id).ToList();
            if (arrived.Count == 0)
            {
                continue;
            }

            delegation.NewCompaniesAfterId = arrived[^1].Id;
            // Se un amministratore l'ha già messo nella delega, la sua scelta resta.
            var present = await db.DelegationCompanies.Where(c => c.DelegationId == delegation.Id).Select(c => c.CompanyId).ToListAsync(ct);
            var added = arrived.Where(c => !present.Contains(c.Id)).ToList();
            var ids = added.Select(c => c.Id).ToList();
            db.DelegationCompanies.AddRange(ids.Select(id => new DelegationCompany { DelegationId = delegation.Id, CompanyId = id, HiddenByDefault = true }));

            var allowGroups = await db.UserGroups.AsNoTracking()
                .Where(g => g.Mode == GroupListMode.Allow && db.DelegationGroups.Any(x => x.GroupId == g.Id && x.DelegationId == delegation.Id))
                .Select(g => g.Id).ToListAsync(ct);
            foreach (var groupId in allowGroups)
            {
                var listed = await db.GroupCompanies.Where(c => c.GroupId == groupId && ids.Contains(c.CompanyId)).Select(c => c.CompanyId).ToListAsync(ct);
                db.GroupCompanies.AddRange(ids.Except(listed).Select(id => new GroupCompany { GroupId = groupId, CompanyId = id }));
            }

            if (added.Count > 0)
            {
                result.Add((delegation.Name, added.Select(c => c.Name).ToList()));
            }
        }

        return result;
    }
}
