using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Sessions;

namespace Launcher.Connector.Services;

/// <summary>Password decifrate per un gruppo di connessioni; <see cref="Problem"/> spiega quelle che non si leggono.</summary>
public sealed record LocalPasswords(IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyList<Guid> Unreadable, string? Problem);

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

    /// <summary>Testo per la casella "Ricorda la password".</summary>
    public static string SaveLabel => "Ricorda la password";

    /// <summary>Una frase sotto la casella: dove vale la password salvata.</summary>
    public static string SaveHint => UsePortal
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
        if (UsePortal)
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
    public async Task<LocalPasswords> UnprotectAsync(IEnumerable<LocalConnection> connections, CancellationToken ct)
    {
        var passwords = new Dictionary<Guid, string>();
        var unreadable = new List<Guid>();
        var portal = new List<(Guid Id, IReadOnlyList<string> Copies)>();
        foreach (var connection in connections)
        {
            var copies = LocalPasswordCopies.Split(connection.Password);
            if (copies.Count == 0)
            {
                continue;
            }

            // Prima le copie di Windows (senza rete); il portale solo se nessuna si apre qui.
            var context = connection.Id.ToString();
            if (copies.Where(c => !IsPortal(c)).Select(c => windows.Unprotect(c, context)).FirstOrDefault(p => p is not null) is { } password)
            {
                passwords[connection.Id] = password;
            }
            else if (copies.Any(IsPortal))
            {
                portal.Add((connection.Id, [.. copies.Where(IsPortal)]));
            }
            else
            {
                unreadable.Add(connection.Id);
            }
        }

        string? problem = unreadable.Count > 0
            ? "La password salvata è di un altro PC: riscrivila in Modifica per usarla anche qui."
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
                        problem ??= "Una password salvata con il portale non si apre: è di un altro utente o di un altro portale.";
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
