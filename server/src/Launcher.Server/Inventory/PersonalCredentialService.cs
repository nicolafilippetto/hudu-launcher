using System.Security.Cryptography;
using Launcher.Server.Data;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Inventory;

/// <summary>Credenziale personale sceglibile per una connessione, con la copia dell'utente (se l'ha salvata).</summary>
public sealed record PersonalOption(int Id, string Name, string Label, IReadOnlySet<int> CompanyIds, string? Username, bool Saved, bool HasOtp);

public sealed record PersonalCompany(int Id, string Name);

/// <summary>
/// Riepilogo di una credenziale personale per le pagine del portale. <see cref="Companies"/> contiene solo i
/// clienti che l'utente vede; degli altri si dà solo il numero (<see cref="HiddenCompanies"/>), mai il nome.
/// </summary>
public sealed record PersonalCredentialView(
    int Id,
    string Label,
    string Name,
    IReadOnlyList<PersonalCompany> Companies,
    int Holders,
    int Uses,
    PersonalCredentialEntry? Mine,
    DateTimeOffset CreatedAt,
    string? CreatedBy,
    int HiddenCompanies = 0);

/// <summary>Credenziale dichiarata dal Launcher in sincronizzazione: mai la password.</summary>
public sealed record PersonalSyncItem(int Id, string? Username, bool HasOtp, DateTimeOffset? SavedAt);

public sealed record PersonalSyncName(int Id, string Name);

/// <summary>Esito: ID da cancellare dalla cassaforte e nomi aggiornati di quelle che restano.</summary>
public sealed record PersonalSyncResult(IReadOnlyList<int> Remove, IReadOnlyList<PersonalSyncName> Names, DateTimeOffset SyncedAt);

/// <summary>
/// Credenziali personali dei tecnici. Il portale conosce solo nomi, clienti e, per ogni tecnico, utente
/// e data: utente, password e OTP restano nella cassaforte cifrata del Launcher, nei Documenti del
/// tecnico. La chiave della cassaforte è per utente, sta qui protetta con la chiave master e si dà solo al
/// Launcher con un token 365 valido di un utente approvato: il file da solo non si apre, e bloccare
/// l'utente nel portale basta a renderlo inutilizzabile.
/// </summary>
public sealed class PersonalCredentialService(AppDbContext db, SettingsService settings, IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const int MaxLabelLength = 100;
    public const int MaxUsernameLength = 256;
    public const int MaxCompanies = 50;
    public const int MaxPerUser = 500;

    /// <summary>Una credenziale creata e mai salvata da nessuno sparisce dopo questo tempo.</summary>
    public static readonly TimeSpan OrphanGrace = TimeSpan.FromDays(1);

    public bool Enabled => settings.PersonalCredentialsEnabled;

    private IDataProtector Protector => dataProtection.CreateProtector("Launcher.PersonalVault.v1");

    /// <summary>Nome valido: non vuoto, al massimo 100 caratteri, senza caratteri di controllo.</summary>
    public static string? ValidateLabel(string? label, List<string> errors)
    {
        var clean = label?.Trim();
        if (string.IsNullOrEmpty(clean))
        {
            errors.Add("Indica il nome della credenziale.");
            return null;
        }

        if (clean.Length > MaxLabelLength || clean.Any(char.IsControl))
        {
            errors.Add($"Il nome deve avere al massimo {MaxLabelLength} caratteri, senza caratteri speciali.");
            return null;
        }

        return clean;
    }

    /// <summary>Clienti per le pagine: i nomi di quelli visibili, degli altri solo quanti sono.</summary>
    public static string CompanyList(PersonalCredentialView view)
    {
        var names = string.Join(", ", view.Companies.Select(c => c.Name));
        return view.HiddenCompanies switch
        {
            0 => names,
            1 => names + " + 1 cliente che non vedi",
            var n => names + $" + {n} clienti che non vedi",
        };
    }

    /// <summary>Credenziali personali utilizzabili sui clienti indicati, con la copia dell'utente.</summary>
    public async Task<IReadOnlyList<PersonalOption>> ForCompaniesAsync(IReadOnlyCollection<int> companyIds, string userEmail, CancellationToken ct)
    {
        if (!Enabled || companyIds.Count == 0)
        {
            return [];
        }

        var ids = companyIds.ToList();
        var credentialIds = await db.PersonalCredentialCompanies.AsNoTracking()
            .Where(c => ids.Contains(c.CompanyId)).Select(c => c.CredentialId).Distinct().ToListAsync(ct);
        return await OptionsAsync(credentialIds, userEmail, ct);
    }

    private async Task<IReadOnlyList<PersonalOption>> OptionsAsync(List<int> credentialIds, string userEmail, CancellationToken ct)
    {
        if (credentialIds.Count == 0)
        {
            return [];
        }

        var email = userEmail.ToLowerInvariant();
        var credentials = await db.PersonalCredentials.AsNoTracking().Where(c => credentialIds.Contains(c.Id)).ToListAsync(ct);
        var links = await db.PersonalCredentialCompanies.AsNoTracking().Where(c => credentialIds.Contains(c.CredentialId)).ToListAsync(ct);
        var mine = await db.PersonalCredentialEntries.AsNoTracking()
            .Where(e => e.UserEmail == email && credentialIds.Contains(e.CredentialId) && !e.DeleteRequested)
            .ToDictionaryAsync(e => e.CredentialId, ct);
        var byCredential = links.ToLookup(l => l.CredentialId, l => l.CompanyId);
        return credentials
            .Select(c =>
            {
                var companies = byCredential[c.Id].ToHashSet();
                mine.TryGetValue(c.Id, out var entry);
                return new PersonalOption(c.Id, c.Label, c.Label, companies, entry?.Username, entry is not null, entry?.HasOtp == true);
            })
            .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Credenziali per le pagine: tutte (admin) o quelle dei clienti visibili all'utente, con quanti tecnici
    /// le hanno salvate e su quante connessioni sono scelte.
    /// </summary>
    public async Task<IReadOnlyList<PersonalCredentialView>> ListAsync(string userEmail, Func<int, bool> canSeeCompany, CancellationToken ct)
    {
        var email = userEmail.ToLowerInvariant();
        var credentials = await db.PersonalCredentials.AsNoTracking().ToListAsync(ct);
        var links = await db.PersonalCredentialCompanies.AsNoTracking().ToListAsync(ct);
        var companyIds = links.Select(l => l.CompanyId).Distinct().ToList();
        var names = await db.Companies.AsNoTracking().Where(c => companyIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var entries = await db.PersonalCredentialEntries.AsNoTracking().ToListAsync(ct);
        var uses = (await db.AssetSettings.AsNoTracking().Where(s => s.PasswordId < 0).Select(s => s.PasswordId!.Value).ToListAsync(ct))
            .Concat(await db.ExtraConnections.AsNoTracking().Where(e => e.PasswordId < 0).Select(e => e.PasswordId!.Value).ToListAsync(ct))
            .GroupBy(id => -id)
            .ToDictionary(g => g.Key, g => g.Count());
        var byCredential = links.ToLookup(l => l.CredentialId, l => l.CompanyId);
        var entriesBy = entries.ToLookup(e => e.CredentialId);
        return credentials
            .Select(c =>
            {
                var companies = byCredential[c.Id].Select(id => new PersonalCompany(id, names.GetValueOrDefault(id, $"Cliente {id} (non più in Hudu)")))
                    .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                return (Credential: c, Companies: companies);
            })
            .Where(x => x.Companies.Any(company => canSeeCompany(company.Id)))
            .Select(x => new PersonalCredentialView(
                x.Credential.Id,
                x.Credential.Label,
                x.Credential.Label,
                x.Companies,
                entriesBy[x.Credential.Id].Count(e => !e.DeleteRequested),
                uses.GetValueOrDefault(x.Credential.Id),
                entriesBy[x.Credential.Id].FirstOrDefault(e => e.UserEmail == email),
                x.Credential.CreatedAt,
                x.Credential.CreatedBy)
            {
                // Dei clienti che l'utente non vede restano fuori anche i nomi.
                Companies = [.. x.Companies.Where(company => canSeeCompany(company.Id))],
                HiddenCompanies = x.Companies.Count(company => !canSeeCompany(company.Id)),
            })
            .OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Crea una credenziale per uno o più clienti; null con l'errore se non valida o se esiste già.</summary>
    public async Task<(PersonalCredential? Credential, string? Error)> CreateAsync(string label, IReadOnlyCollection<int> companyIds, string userEmail, CancellationToken ct)
    {
        var ids = companyIds.Distinct().ToList();
        if (ids.Count == 0 || ids.Count > MaxCompanies)
        {
            return (null, $"Scegli da 1 a {MaxCompanies} clienti.");
        }

        if (await db.Companies.CountAsync(c => ids.Contains(c.Id), ct) != ids.Count)
        {
            return (null, "Cliente non trovato.");
        }

        // Stesso nome sugli stessi clienti: è la stessa credenziale, si usa quella.
        var lower = label.ToLower(System.Globalization.CultureInfo.InvariantCulture);
        var sameName = await db.PersonalCredentials.AsNoTracking().Where(c => c.Label.ToLower() == lower).Select(c => c.Id).ToListAsync(ct);
        foreach (var id in sameName)
        {
            var existing = await db.PersonalCredentialCompanies.AsNoTracking().Where(c => c.CredentialId == id).Select(c => c.CompanyId).ToListAsync(ct);
            if (existing.Count == ids.Count && existing.All(ids.Contains))
            {
                return (null, "Esiste già una credenziale con questo nome per questi clienti: salvala dall'elenco delle credenziali già create.");
            }
        }

        var now = time.GetUtcNow();
        var credential = new PersonalCredential { Label = label, CreatedAt = now, CreatedBy = userEmail, UpdatedAt = now, UpdatedBy = userEmail };
        db.PersonalCredentials.Add(credential);
        await db.SaveChangesAsync(ct);
        db.PersonalCredentialCompanies.AddRange(ids.Select(id => new PersonalCredentialCompany { CredentialId = credential.Id, CompanyId = id }));
        await db.SaveChangesAsync(ct);
        return (credential, null);
    }

    public async Task<bool> RenameAsync(int id, string label, string user, CancellationToken ct)
    {
        var credential = await db.PersonalCredentials.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (credential is null)
        {
            return false;
        }

        credential.Label = label;
        credential.UpdatedAt = time.GetUtcNow();
        credential.UpdatedBy = user;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Clienti di una credenziale (admin): almeno uno; le connessioni dei clienti tolti la perdono.</summary>
    public async Task<string?> SetCompaniesAsync(int id, IReadOnlyCollection<int> companyIds, string user, CancellationToken ct)
    {
        var ids = companyIds.Distinct().ToList();
        if (ids.Count == 0 || ids.Count > MaxCompanies)
        {
            return $"Scegli da 1 a {MaxCompanies} clienti.";
        }

        var credential = await db.PersonalCredentials.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (credential is null)
        {
            return "Credenziale non trovata.";
        }

        var current = await db.PersonalCredentialCompanies.Where(c => c.CredentialId == id).ToListAsync(ct);
        var known = await db.Companies.Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        // Un cliente già collegato ma non più in Hudu si può tenere; i nuovi devono esistere.
        var valid = ids.Where(i => known.Contains(i) || current.Any(c => c.CompanyId == i)).ToList();
        if (valid.Count == 0)
        {
            return "Cliente non trovato.";
        }

        db.PersonalCredentialCompanies.RemoveRange(current.Where(c => !valid.Contains(c.CompanyId)));
        db.PersonalCredentialCompanies.AddRange(valid.Where(i => current.All(c => c.CompanyId != i))
            .Select(i => new PersonalCredentialCompany { CredentialId = id, CompanyId = i }));
        credential.UpdatedAt = time.GetUtcNow();
        credential.UpdatedBy = user;
        await db.SaveChangesAsync(ct);

        var removed = current.Select(c => c.CompanyId).Where(c => !valid.Contains(c)).ToList();
        if (removed.Count > 0)
        {
            await ClearReferencesAsync(id, removed, ct);
        }

        return null;
    }

    /// <summary>Elimina la credenziale per tutti (admin): i Launcher cancellano le copie alla prossima sincronizzazione.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var credential = await db.PersonalCredentials.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (credential is null)
        {
            return false;
        }

        await RemoveAsync([id], ct);
        return true;
    }

    /// <summary>
    /// Il tecnico elimina la propria copia: resta segnata finché il Launcher non la cancella. Se nessun altro
    /// la ha, la credenziale sparisce anche dalle connessioni.
    /// </summary>
    public async Task<bool> RequestDeleteAsync(int id, string userEmail, CancellationToken ct)
    {
        var email = userEmail.ToLowerInvariant();
        var entry = await db.PersonalCredentialEntries.FirstOrDefaultAsync(e => e.CredentialId == id && e.UserEmail == email, ct);
        if (entry is null)
        {
            return false;
        }

        entry.DeleteRequested = true;
        await db.SaveChangesAsync(ct);
        await CleanupAsync(ct);
        return true;
    }

    /// <summary>Chiave della cassaforte dell'utente (creata al primo uso) e identificativo del file.</summary>
    public async Task<(string VaultId, byte[] Key)> GetVaultKeyAsync(string userEmail, CancellationToken ct)
    {
        var email = userEmail.ToLowerInvariant();
        var vault = await db.PersonalVaults.FirstOrDefaultAsync(v => v.UserEmail == email, ct);
        if (vault is null)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            vault = new PersonalVault
            {
                UserEmail = email,
                VaultId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                ProtectedKey = Convert.ToBase64String(Protector.Protect(key)),
                CreatedAt = time.GetUtcNow(),
            };
            db.PersonalVaults.Add(vault);
            try
            {
                await db.SaveChangesAsync(ct);
                return (vault.VaultId, key);
            }
            catch (DbUpdateException)
            {
                // Due richieste contemporanee: vale quella salvata per prima.
                db.ChangeTracker.Clear();
                vault = await db.PersonalVaults.FirstAsync(v => v.UserEmail == email, ct);
            }
        }

        return (vault.VaultId, Protector.Unprotect(Convert.FromBase64String(vault.ProtectedKey)));
    }

    public async Task<PersonalVault?> GetVaultAsync(string userEmail, CancellationToken ct) =>
        await db.PersonalVaults.AsNoTracking().FirstOrDefaultAsync(v => v.UserEmail == userEmail.ToLowerInvariant(), ct);

    /// <summary>
    /// Sincronizzazione dal Launcher: l'elenco dichiarato diventa quello del portale (utente, OTP, data),
    /// le copie eliminate dal portale, di credenziali che non esistono più o di clienti che l'utente non
    /// vede più (cambio di gruppo) vanno cancellate. Di una credenziale non visibile non si rivela il nome.
    /// </summary>
    public async Task<PersonalSyncResult> SyncAsync(string userEmail, IReadOnlyList<PersonalSyncItem> items, string? machine,
        Func<int, bool> canSeeCompany, CancellationToken ct)
    {
        var email = userEmail.ToLowerInvariant();
        var now = time.GetUtcNow();
        var reported = items.Where(i => i.Id > 0).GroupBy(i => i.Id).Select(g => g.First()).Take(MaxPerUser).ToList();
        var reportedIds = reported.Select(i => i.Id).ToList();
        var existing = (await db.PersonalCredentialCompanies.AsNoTracking()
                .Where(c => reportedIds.Contains(c.CredentialId))
                .Select(c => new { c.CredentialId, c.CompanyId })
                .ToListAsync(ct))
            .Where(c => canSeeCompany(c.CompanyId))
            .Select(c => c.CredentialId)
            .ToHashSet();
        var entries = await db.PersonalCredentialEntries.Where(e => e.UserEmail == email).ToListAsync(ct);
        var remove = new List<int>();
        foreach (var item in reported)
        {
            var entry = entries.FirstOrDefault(e => e.CredentialId == item.Id);
            if (!existing.Contains(item.Id) || entry?.DeleteRequested == true)
            {
                remove.Add(item.Id);
                continue;
            }

            if (entry is null)
            {
                entry = new PersonalCredentialEntry { CredentialId = item.Id, UserEmail = email };
                db.PersonalCredentialEntries.Add(entry);
            }

            entry.Username = Clean(item.Username);
            entry.HasOtp = item.HasOtp;
            entry.SavedAt = item.SavedAt is { } saved && saved <= now.AddMinutes(5) ? saved : entry.SavedAt == default ? now : entry.SavedAt;
            entry.ReportedAt = now;
        }

        // Quelle che il Launcher non ha più (o ha appena cancellato) escono dall'elenco del portale.
        db.PersonalCredentialEntries.RemoveRange(entries.Where(e => !reportedIds.Contains(e.CredentialId) || remove.Contains(e.CredentialId)));

        var vault = await db.PersonalVaults.FirstOrDefaultAsync(v => v.UserEmail == email, ct);
        if (vault is not null)
        {
            vault.LastSyncAt = now;
            vault.LastSyncMachine = machine is { Length: > 0 } ? machine[..Math.Min(machine.Length, 64)] : null;
        }

        await db.SaveChangesAsync(ct);
        await CleanupAsync(ct);

        var kept = reportedIds.Where(id => !remove.Contains(id)).ToList();
        var names = (await OptionsAsync(kept, email, ct)).Select(o => new PersonalSyncName(o.Id, o.Name)).ToList();
        return new PersonalSyncResult(remove, names, now);
    }

    private static string? Clean(string? username)
    {
        var value = username?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        value = new string(value.Where(c => !char.IsControl(c)).ToArray());
        return value.Length > MaxUsernameLength ? value[..MaxUsernameLength] : value;
    }

    /// <summary>
    /// Utente rimosso dal portale: si dimenticano la chiave della sua cassaforte e le sue copie. Se rientra
    /// riparte da una cassaforte nuova; il vecchio file non si apre più.
    /// </summary>
    public async Task ForgetUserAsync(string userEmail, CancellationToken ct)
    {
        var email = userEmail.ToLowerInvariant();
        await db.PersonalCredentialEntries.Where(e => e.UserEmail == email).ExecuteDeleteAsync(ct);
        await db.PersonalVaults.Where(v => v.UserEmail == email).ExecuteDeleteAsync(ct);
        await CleanupAsync(ct);
    }

    /// <summary>
    /// L'email dell'utente è cambiata in Microsoft 365 (stesso object ID): cassaforte e copie passano al
    /// nuovo indirizzo, così il file nei Documenti resta leggibile. Se il nuovo indirizzo ne ha già una, si
    /// lascia com'è.
    /// </summary>
    public static async Task MoveUserAsync(AppDbContext db, string fromEmail, string toEmail, CancellationToken ct)
    {
        var from = fromEmail.ToLowerInvariant();
        var to = toEmail.ToLowerInvariant();
        if (from == to || await db.PersonalVaults.AnyAsync(v => v.UserEmail == to, ct))
        {
            return;
        }

        var vault = await db.PersonalVaults.AsNoTracking().FirstOrDefaultAsync(v => v.UserEmail == from, ct);
        var entries = await db.PersonalCredentialEntries.AsNoTracking().Where(e => e.UserEmail == from).ToListAsync(ct);
        if (vault is null && entries.Count == 0)
        {
            return;
        }

        await db.PersonalCredentialEntries.Where(e => e.UserEmail == from).ExecuteDeleteAsync(ct);
        await db.PersonalVaults.Where(v => v.UserEmail == from).ExecuteDeleteAsync(ct);
        var taken = (await db.PersonalCredentialEntries.AsNoTracking().Where(e => e.UserEmail == to).Select(e => e.CredentialId).ToListAsync(ct)).ToHashSet();
        foreach (var entry in entries.Where(e => !taken.Contains(e.CredentialId)))
        {
            entry.UserEmail = to;
            db.PersonalCredentialEntries.Add(entry);
        }

        if (vault is not null)
        {
            vault.UserEmail = to;
            db.PersonalVaults.Add(vault);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Credenziali che nessuno ha più (tutte le copie eliminate, o mai salvata dopo un giorno): si eliminano
    /// e si tolgono dalle connessioni, dove si torna alla scelta automatica.
    /// </summary>
    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        var limit = time.GetUtcNow() - OrphanGrace;
        var held = db.PersonalCredentialEntries.Where(e => !e.DeleteRequested).Select(e => e.CredentialId);
        var orphans = await db.PersonalCredentials.Where(c => !held.Contains(c.Id) && c.CreatedAt < limit).Select(c => c.Id).ToListAsync(ct);
        if (orphans.Count > 0)
        {
            await RemoveAsync(orphans, ct);
        }

        return orphans.Count;
    }

    private async Task RemoveAsync(List<int> ids, CancellationToken ct)
    {
        await db.PersonalCredentialCompanies.Where(c => ids.Contains(c.CredentialId)).ExecuteDeleteAsync(ct);
        // Le copie nei Launcher si cancellano alla prossima sincronizzazione: la credenziale non esiste più.
        await db.PersonalCredentialEntries.Where(e => ids.Contains(e.CredentialId)).ExecuteDeleteAsync(ct);
        await db.PersonalCredentials.Where(c => ids.Contains(c.Id)).ExecuteDeleteAsync(ct);
        foreach (var id in ids)
        {
            await ClearReferencesAsync(id, null, ct);
        }
    }

    /// <summary>Toglie la credenziale dalle connessioni (di tutti i clienti o solo di quelli indicati).</summary>
    private async Task ClearReferencesAsync(int credentialId, List<int>? companyIds, CancellationToken ct)
    {
        var reference = PersonalCredentialRef.ToPasswordId(credentialId);
        var assets = companyIds is null
            ? null
            : db.Assets.Where(a => companyIds.Contains(a.CompanyId)).Select(a => a.Id);
        var settingsRows = db.AssetSettings.Where(s => s.PasswordId == reference);
        var extraRows = db.ExtraConnections.Where(e => e.PasswordId == reference);
        if (assets is not null)
        {
            settingsRows = settingsRows.Where(s => assets.Contains(s.AssetId));
            extraRows = extraRows.Where(e => assets.Contains(e.AssetId));
        }

        await settingsRows.ExecuteUpdateAsync(s => s.SetProperty(x => x.PasswordId, (int?)null), ct);
        await extraRows.ExecuteUpdateAsync(s => s.SetProperty(x => x.PasswordId, (int?)null), ct);
    }
}
