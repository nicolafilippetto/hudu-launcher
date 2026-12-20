using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Sessions;

namespace Launcher.Connector.Services;

/// <summary>Password decifrate per un gruppo di connessioni; <see cref="Problem"/> spiega quelle che non si leggono.</summary>
public sealed record LocalPasswords(IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyList<Guid> Unreadable, string? Problem);

/// <summary>Password e chiavi SSH decifrate per l'esportazione, per Id della connessione; <see cref="Unreadable"/> quante non si leggono.</summary>
public sealed record LocalSecretsOpened(IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyDictionary<Guid, string> Keys, int Unreadable, string? Problem);

/// <summary>
/// Password delle connessioni locali: cifrate con Windows (DPAPI, solo questo PC) o con la chiave del portale
/// (tutti i PC del tecnico, con il suo accesso 365). Il modo vale per i salvataggi nuovi; ogni password si
/// decifra con il modo con cui è stata salvata (lo dice il prefisso). La chiave del portale si chiede una
/// volta per gruppo di password e resta in memoria solo il tempo di usarla.
/// </summary>
public sealed class LocalSecrets(ISecretProtector windows, ConnectionWorkflow workflow, Func<IntPtr> window)
{
    public IReadOnlyCollection<string> Prefixes { get; } = [windows.Prefix, PortalSecretCipher.Prefix];

    /// <summary>Il tecnico ha scelto la chiave del portale e il portale è configurato.</summary>
    public static bool UsePortal => ConnectorSettings.LocalPasswordsPortal && ConnectionWorkflow.ConfiguredPortal is not null;

    /// <summary>
    /// L'amministratore impone la chiave del portale (criterio LocalPasswordsPortal = 1) ma il portale non è
    /// configurato: non si salva niente, invece di ripiegare in silenzio su Windows (copie che togliere l'accesso
    /// 365 non revocherebbe).
    /// </summary>
    public static bool PortalRequiredButMissing =>
        ConnectorSettings.LocalPasswordsPortalFromPolicy && ConnectorSettings.LocalPasswordsPortal && ConnectionWorkflow.ConfiguredPortal is null;

    private const string PortalMissingText =
        "L'amministratore richiede la cifratura con la chiave del portale, ma il portale non è configurato su questo PC.";

    /// <summary>Testo per la casella "Ricorda la password".</summary>
    public static string SaveLabel => "Ricorda la password";

    /// <summary>Una frase sotto la casella: dove vale la password salvata.</summary>
    public static string SaveHint => PortalRequiredButMissing
        ? "Non si può salvare. " + PortalMissingText
        : UsePortal
        ? "Cifrata con il tuo accesso al portale: vale su tutti i tuoi PC."
        : "Cifrata con Windows: vale solo per te, su questo PC.";

    public static bool IsPortal(string? stored) => stored?.StartsWith(PortalSecretCipher.Prefix, StringComparison.Ordinal) == true;

    /// <summary>Cifra le password (Id della connessione → password); eccezione <see cref="PortalException"/> se la chiave del portale non arriva.</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> ProtectAsync(IReadOnlyDictionary<Guid, string> secrets, CancellationToken ct)
    {
        if (secrets.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        if (PortalRequiredButMissing)
        {
            throw new PortalException(PortalMissingText);
        }

        if (!UsePortal)
        {
            return secrets.ToDictionary(p => p.Key, p => windows.Protect(p.Value, p.Key.ToString()));
        }

        return await workflow.WithLocalKeyAsync(window(), (vaultId, key) =>
            secrets.ToDictionary(p => p.Key, p => PortalSecretCipher.Protect(key, vaultId, p.Value, p.Key.ToString())), ct);
    }

    /// <summary>
    /// Testo da salvare per la password scritta dal tecnico, partendo da quello che c'è (<paramref name="existing"/>).
    /// Con Windows: se la password salvata non si legge su questo PC (viene da un altro PC, con OneDrive) la
    /// copia di questo PC si aggiunge alle altre, così vale su tutti; se si legge ed è la stessa non cambia
    /// niente; se è diversa (password cambiata) restano solo la nuova copia, perché le altre sono vecchie.
    /// Con la chiave del portale una sola copia vale già su tutti i PC.
    /// </summary>
    public async Task<string> SaveAsync(Guid connection, string password, string? existing, CancellationToken ct)
    {
        if (UsePortal || PortalRequiredButMissing)
        {
            return (await ProtectAsync(new Dictionary<Guid, string> { [connection] = password }, ct))[connection];
        }

        var context = connection.ToString();
        string? here = null;
        foreach (var copy in LocalPasswordCopies.Split(existing).Where(c => !IsPortal(c)))
        {
            if (windows.Unprotect(copy, context) is { } readable)
            {
                here = readable;
                break;
            }
        }

        if (here is not null)
        {
            return here == password ? existing! : windows.Protect(password, context);
        }

        var mine = windows.Protect(password, context);
        return existing is { Length: > 0 } && LocalPasswordCopies.IsValid(existing, Prefixes) ? LocalPasswordCopies.Add(existing, mine) : mine;
    }

    /// <summary>
    /// La password salvata si apre su questo PC con Windows? null se è salvata solo con la chiave del portale
    /// (per saperlo servirebbe il portale) o se non c'è.
    /// </summary>
    public bool? ReadableHere(LocalConnection connection)
    {
        var copies = LocalPasswordCopies.Split(connection.Password);
        if (copies.Count == 0 || copies.All(IsPortal))
        {
            return null;
        }

        return copies.Where(c => !IsPortal(c)).Any(c => windows.Unprotect(c, connection.Id.ToString()) is not null);
    }

    /// <summary>Decifra le password salvate; quelle che non si leggono finiscono in <see cref="LocalPasswords.Unreadable"/>.</summary>
    public Task<LocalPasswords> UnprotectAsync(IEnumerable<LocalConnection> connections, CancellationToken ct) =>
        UnprotectSecretsAsync(connections.Select(c => (c.Id, c.Password, "password")), ct);

    /// <summary>
    /// Password e chiavi SSH importate insieme (per l'esportazione): la chiave del portale si chiede una volta.
    /// <see cref="LocalSecretsOpened.Keys"/> è per Id della connessione.
    /// </summary>
    public async Task<LocalSecretsOpened> UnprotectAllAsync(IReadOnlyCollection<LocalConnection> connections, CancellationToken ct)
    {
        var withKey = connections.Where(c => c.KeySource == Core.Ssh.SshKeySource.Stored && c.HasPrivateKey).ToList();
        var byKey = withKey.ToDictionary(c => LocalConnection.KeySecretId(c.Id), c => c.Id);
        var opened = await UnprotectSecretsAsync(
            connections.Select(c => (c.Id, c.Password, "password")).Concat(withKey.Select(c => (LocalConnection.KeySecretId(c.Id), c.PrivateKey, "chiave SSH"))), ct);
        return new LocalSecretsOpened(
            opened.Passwords.Where(p => !byKey.ContainsKey(p.Key)).ToDictionary(),
            opened.Passwords.Where(p => byKey.ContainsKey(p.Key)).ToDictionary(p => byKey[p.Key], p => p.Value),
            opened.Unreadable.Count,
            opened.Problem);
    }

    /// <summary>
    /// Cifra password e chiavi SSH di connessioni nuove (importazione) in una volta sola; chiavi e password
    /// restano per Id della connessione. Eccezione <see cref="PortalException"/> se la chiave del portale non arriva.
    /// </summary>
    public async Task<(IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyDictionary<Guid, string> Keys)> ProtectAllAsync(
        IReadOnlyDictionary<Guid, string> passwords, IReadOnlyDictionary<Guid, string> keys, CancellationToken ct)
    {
        var byKey = keys.Keys.ToDictionary(LocalConnection.KeySecretId, id => id);
        var all = passwords.Concat(keys.Select(k => KeyValuePair.Create(LocalConnection.KeySecretId(k.Key), k.Value))).ToDictionary();
        var done = await ProtectAsync(all, ct);
        return (done.Where(p => !byKey.ContainsKey(p.Key)).ToDictionary(),
            done.Where(p => byKey.ContainsKey(p.Key)).ToDictionary(p => byKey[p.Key], p => p.Value));
    }

    /// <summary>
    /// Decifra le chiavi SSH importate nelle connessioni: il risultato è per Id della connessione (testo di
    /// <see cref="Core.Ssh.SshKeyMaterial.Serialize"/>).
    /// </summary>
    public async Task<LocalPasswords> UnprotectKeysAsync(IEnumerable<LocalConnection> connections, CancellationToken ct)
    {
        var withKey = connections.Where(c => c.HasPrivateKey).ToList();
        var byKey = withKey.ToDictionary(c => LocalConnection.KeySecretId(c.Id), c => c.Id);
        var opened = await UnprotectSecretsAsync(withKey.Select(c => (LocalConnection.KeySecretId(c.Id), c.PrivateKey, "chiave SSH")), ct);
        return new LocalPasswords(opened.Passwords.ToDictionary(p => byKey[p.Key], p => p.Value), [.. opened.Unreadable.Select(id => byKey[id])], opened.Problem);
    }

    /// <summary>
    /// Decifra segreti salvati (Id con cui sono cifrati, testo salvato, nome per i messaggi: "password",
    /// "chiave SSH"). Tutti insieme: la chiave del portale, se serve, si chiede una volta sola.
    /// </summary>
    public async Task<LocalPasswords> UnprotectSecretsAsync(IEnumerable<(Guid Id, string? Stored, string Noun)> items, CancellationToken ct)
    {
        var passwords = new Dictionary<Guid, string>();
        var unreadable = new List<Guid>();
        var portal = new List<(Guid Id, IReadOnlyList<string> Copies)>();
        var nouns = new Dictionary<Guid, string>();
        foreach (var (id, stored, noun) in items)
        {
            var copies = LocalPasswordCopies.Split(stored);
            if (copies.Count == 0)
            {
                continue;
            }

            // Prima le copie di Windows (senza rete); il portale solo se nessuna si apre qui.
            nouns[id] = noun;
            var context = id.ToString();
            if (copies.Where(c => !IsPortal(c)).Select(c => windows.Unprotect(c, context)).FirstOrDefault(p => p is not null) is { } password)
            {
                passwords[id] = password;
            }
            else if (copies.Any(IsPortal))
            {
                portal.Add((id, [.. copies.Where(IsPortal)]));
            }
            else
            {
                unreadable.Add(id);
            }
        }

        string? problem = unreadable.Count > 0
            ? $"La {nouns[unreadable[0]]} salvata è di un altro PC: riscrivila in Modifica per usarla anche qui."
            : null;
        if (portal.Count > 0)
        {
            try
            {
                var opened = await workflow.WithLocalKeyAsync(window(), (vaultId, key) =>
                    portal.Select(c => (c.Id, Password: c.Copies.Select(copy => PortalSecretCipher.Unprotect(key, vaultId, copy, c.Id.ToString())).FirstOrDefault(p => p is not null))).ToList(), ct);
                foreach (var (id, password) in opened)
                {
                    if (password is not null)
                    {
                        passwords[id] = password;
                    }
                    else
                    {
                        unreadable.Add(id);
                        problem ??= $"Una {nouns[id]} salvata con il portale non si apre: è di un altro utente o di un altro portale.";
                    }
                }
            }
            catch (PortalException ex)
            {
                Log.Warn("Chiave del portale per le connessioni locali non disponibile: " + ex.Message);
                unreadable.AddRange(portal.Select(c => c.Id));
                problem = "La chiave del portale non è disponibile: " + ex.Message;
            }
        }

        return new LocalPasswords(passwords, unreadable, problem);
    }
}
