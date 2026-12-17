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
    public static string SaveLabel => UsePortal
        ? "Ricorda la password (cifrata con la chiave del portale: vale su tutti i tuoi PC)"
        : "Ricorda la password su questo PC (cifrata con Windows)";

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

    public async Task<string> ProtectAsync(Guid connection, string secret, CancellationToken ct) =>
        (await ProtectAsync(new Dictionary<Guid, string> { [connection] = secret }, ct))[connection];

    /// <summary>Decifra le password salvate; quelle che non si leggono finiscono in <see cref="LocalPasswords.Unreadable"/>.</summary>
    public async Task<LocalPasswords> UnprotectAsync(IEnumerable<LocalConnection> connections, CancellationToken ct)
    {
        var passwords = new Dictionary<Guid, string>();
        var unreadable = new List<Guid>();
        var portal = new List<LocalConnection>();
        foreach (var connection in connections)
        {
            if (connection.Password is not { Length: > 0 } stored)
            {
                continue;
            }

            if (IsPortal(stored))
            {
                portal.Add(connection);
                continue;
            }

            if (windows.Unprotect(stored, connection.Id.ToString()) is { } password)
            {
                passwords[connection.Id] = password;
            }
            else
            {
                unreadable.Add(connection.Id);
            }
        }

        string? problem = unreadable.Count > 0
            ? "Una password salvata non si può leggere con questo utente di Windows (per esempio il file viene da un altro PC)."
            : null;
        if (portal.Count > 0)
        {
            try
            {
                var opened = await workflow.WithLocalKeyAsync(window(), (vaultId, key) =>
                    portal.Select(c => (c.Id, Password: PortalSecretCipher.Unprotect(key, vaultId, c.Password!, c.Id.ToString()))).ToList(), ct);
                foreach (var (id, password) in opened)
                {
                    if (password is not null)
                    {
                        passwords[id] = password;
                    }
                    else
                    {
                        unreadable.Add(id);
                        problem ??= "Una password salvata con la chiave del portale non si apre (salvata con un altro utente o un altro portale).";
                    }
                }
            }
            catch (Exception ex) when (ex is PortalException or FormatException)
            {
                Log.Warn("Chiave del portale per le connessioni locali non disponibile: " + ex.Message);
                unreadable.AddRange(portal.Select(c => c.Id));
                problem = "La chiave del portale non è disponibile: " + ex.Message;
            }
        }

        return new LocalPasswords(passwords, unreadable, problem);
    }
}
