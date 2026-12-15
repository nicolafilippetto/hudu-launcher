using System.Security.Cryptography;
using Launcher.Connector.Core;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>Esito di una sincronizzazione delle credenziali personali.</summary>
public sealed record PersonalSyncOutcome(int Count, int Removed, DateTimeOffset SyncedAt, int RestoredSettings);

/// <summary>
/// Credenziali personali: cassaforte cifrata nei Documenti, chiave chiesta al portale con il token 365 solo
/// quando serve e cancellata dalla memoria subito dopo. Al portale si dichiarano solo nome utente e data.
/// </summary>
public sealed partial class ConnectionWorkflow
{
    private readonly SemaphoreSlim _vaultGate = new(1, 1);

    public static string VaultPath => PersonalVaultFile.DefaultPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

    /// <summary>La cassaforte è cambiata (salvataggio o sincronizzazione): per la barra in basso.</summary>
    public event Action? PersonalChanged;

    /// <summary>Il tecnico usa le credenziali personali su questo PC.</summary>
    public static bool UsesPersonal => File.Exists(VaultPath) || ConnectorSettings.PersonalStatus.LastSync is not null;

    /// <summary>
    /// Sincronizzazione. Con <paramref name="request"/> (link "Sincronizza ora" del portale) può chiedere
    /// l'accesso 365 e crea la cassaforte se manca; senza (avvio, rinnovo periodico) usa solo il token
    /// silenzioso e solo se la cassaforte esiste già. Null se non c'era nulla da fare.
    /// </summary>
    public async Task<PersonalSyncOutcome?> SyncPersonalAsync(LaunchRequest? request, IntPtr window, Func<Uri, bool> confirmPortal, CancellationToken ct)
    {
        PortalClient portal;
        string? token;
        if (request is not null)
        {
            portal = new PortalClient(Http, ResolvePortal(request, confirmPortal));
            token = await PersonalTokenAsync(portal, window, interactive: true, ct);
        }
        else
        {
            if (!File.Exists(VaultPath) || PortalClient.TryNormalizePortalUrl(ConnectorSettings.PortalUrl) is not { Scheme: "https" } url)
            {
                return null;
            }

            portal = new PortalClient(Http, url);
            token = await PersonalTokenAsync(portal, window, interactive: false, ct);
            if (token is null)
            {
                Log.Info("Credenziali personali non sincronizzate: serve l'accesso 365 interattivo");
                return null;
            }
        }

        return await WithVaultAsync(portal, token!, setAsideUnreadable: false, ct, async (content, save) =>
        {
            var items = content.Credentials.Select(c => new PersonalSyncItem(c.Id, c.Username, c.HasOtp, c.SavedAt)).ToList();
            var result = await portal.SyncPersonalAsync(items, token!, ct);
            content = content.Without(result.Remove).Renamed(result.Names) with { LastSyncAt = result.SyncedAt };
            var restored = RestoreBackup(content.Backup);
            content = content with { Backup = new VaultBackup(ConnectorSettings.UserValues(), ReadKnownHosts(), DateTimeOffset.UtcNow) };
            save(content);
            ConnectorSettings.SavePersonalStatus(content.Credentials.Count, result.SyncedAt);
            Log.Info($"Credenziali personali sincronizzate: {content.Credentials.Count} nella cassaforte, {result.Remove.Count} cancellate su richiesta del portale"
                     + (restored > 0 ? $", {restored} preferenze ripristinate dalla copia" : ""));
            return new PersonalSyncOutcome(content.Credentials.Count, result.Remove.Count, result.SyncedAt, restored);
        });
    }

    /// <summary>
    /// Link "Salva" del portale: riscatta il biglietto, chiede utente, password e OTP e li salva nella
    /// cassaforte. Restituisce il nome salvato, o null se il tecnico ha annullato.
    /// </summary>
    public async Task<string?> SavePersonalAsync(LaunchRequest request, System.Windows.Window owner, IntPtr window, Func<Uri, bool> confirmPortal,
        CancellationToken ct)
    {
        var (portal, token) = await SignInAsync(request, window, confirmPortal, _ => { }, ct);
        var info = await portal.RedeemPersonalAsync(request.Ticket, token!, ct);
        // "Già salvata" vale per questo PC, non per il portale (che la vede salvata anche se è su un altro PC):
        // senza una password nella cassaforte locale la si deve scrivere, altrimenti la connessione partirebbe senza.
        var local = await LocalCopyAsync(portal, token!, info.Id, ct);
        info = info with
        {
            Saved = local.HasPassword,
            Username = local.Username ?? info.Username,
            HasOtp = local.HasPassword ? local.HasOtp : false,
        };

        // Prima si chiedono i dati, poi si apre la cassaforte: la chiave resta in memoria solo per la scrittura.
        if (PersonalCredentialDialog.Show(owner, info) is not { } input)
        {
            return null;
        }

        await WithVaultAsync(portal, token!, setAsideUnreadable: true, ct, (content, save) =>
        {
            var existing = content.Find(info.Id);
            save(content.With(new PersonalSecret(info.Id, info.Name, input.Username,
                input.Password ?? existing?.Password,
                input.RemoveOtp ? null : input.OtpSecret ?? existing?.OtpSecret,
                DateTimeOffset.UtcNow)));
            return Task.FromResult(true);
        });

        Log.Info($"Credenziale personale salvata: {info.Name}");
        // Il portale aggiorna subito l'elenco (utente e data, mai la password).
        await SyncPersonalAsync(request with { Action = LaunchAction.Sync, Ticket = "" }, window, confirmPortal, ct);
        return info.Name;
    }

    /// <summary>Cosa c'è di questa credenziale nella cassaforte di questo PC (mai la password stessa).</summary>
    private async Task<(bool HasPassword, string? Username, bool HasOtp)> LocalCopyAsync(PortalClient portal, string token, int id, CancellationToken ct)
    {
        try
        {
            return await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (content, _) =>
            {
                var secret = content.Find(id);
                return Task.FromResult((!string.IsNullOrEmpty(secret?.Password), secret?.Username, secret?.HasOtp == true));
            });
        }
        catch (VaultException)
        {
            // File illeggibile: al salvataggio si mette da parte e si riparte da uno nuovo.
            return (false, null, false);
        }
    }

    /// <summary>
    /// Connessione con credenziale personale: utente e password dalla cassaforte. Se il tecnico non l'ha
    /// ancora salvata, la sessione parte lo stesso con un avviso (la credenziale si inserisce a mano).
    /// </summary>
    private async Task<IReadOnlyList<ConnectionInfo>> ResolvePersonalAsync(IReadOnlyList<ConnectionInfo> connections, PortalClient portal, string? token,
        CancellationToken ct)
    {
        if (connections.All(c => c.PersonalCredential is null || c.Credential is not null))
        {
            return connections;
        }

        if (token is null)
        {
            return [.. connections.Select(c => c.PersonalCredential is { } p ? Warn(c, $"La credenziale personale \"{p.Name}\" richiede l'accesso con Microsoft 365: inseriscila a mano.") : c)];
        }

        VaultContent content;
        try
        {
            content = await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (c, _) => Task.FromResult(c));
        }
        catch (VaultException ex)
        {
            Log.Warn("Cassaforte delle credenziali personali non leggibile: " + ex.Message);
            return [.. connections.Select(c => c.PersonalCredential is not null ? Warn(c, ex.Message + " Inserisci la credenziale a mano.") : c)];
        }

        return [.. connections.Select(c => c.PersonalCredential is not { } personal || c.Credential is not null ? c : FromVault(c, personal, content.Find(personal.Id)))];
    }

    private static ConnectionInfo FromVault(ConnectionInfo info, PersonalCredentialRef personal, PersonalSecret? secret)
    {
        // Nel registro solo cosa c'è, mai i valori.
        Log.Info($"Credenziale personale \"{personal.Name}\" per {info.Name}: "
                 + (secret is null ? "non salvata su questo PC" : $"utente {(string.IsNullOrEmpty(secret.Username) ? "assente" : "presente")}, password {(string.IsNullOrEmpty(secret.Password) ? "assente" : "presente")}"));
        if (secret is null)
        {
            return Warn(info, $"Non hai ancora salvato la tua credenziale personale \"{personal.Name}\" su questo PC: salvala dal portale (Credenziali), poi riapri la connessione. Intanto inseriscila a mano.");
        }

        if (string.IsNullOrEmpty(secret.Password) || string.IsNullOrEmpty(secret.Username))
        {
            return Warn(info, $"Nella tua credenziale personale \"{personal.Name}\" mancano {(string.IsNullOrEmpty(secret.Username) ? "il nome utente" : "la password")}: salvala di nuovo dal portale (Credenziali > Cambia).");
        }

        return info with { Credential = new CredentialInfo(secret.Username, secret.Password) };
    }

    private static ConnectionInfo Warn(ConnectionInfo info, string warning) =>
        info with { Warning = info.Warning is null ? warning : info.Warning + " " + warning };

    /// <summary>Pagina web con credenziale personale: utente, password e codice OTP calcolato qui, dalla cassaforte.</summary>
    private async Task<CredentialInfo> PersonalWebLoginAsync(PortalClient portal, int personalId, IntPtr window, CancellationToken ct)
    {
        var token = await PersonalTokenAsync(portal, window, interactive: true, ct)
            ?? throw new PortalException("Serve l'accesso con Microsoft 365.");
        var content = await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (c, _) => Task.FromResult(c));
        return content.Find(personalId)?.ToCredential(DateTimeOffset.UtcNow)
            ?? throw new PortalException("Non hai ancora salvato questa credenziale personale: salvala dal portale (Credenziali).");
    }

    private async Task<string?> PersonalTokenAsync(PortalClient portal, IntPtr window, bool interactive, CancellationToken ct)
    {
        var config = await ConfigForAsync(portal, ct);
        try
        {
            return interactive ? await auth.GetTokenAsync(config, window, ct) : await auth.GetTokenSilentAsync(config, window, ct);
        }
        catch (Microsoft.Identity.Client.MsalException ex)
        {
            _config = null;
            throw new PortalException("Accesso a Microsoft 365 non riuscito: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Apre la cassaforte con la chiave del portale, una operazione alla volta. La chiave resta in memoria
    /// solo per la durata di <paramref name="work"/>, che riceve il contenuto e una funzione per salvarlo.
    /// </summary>
    private async Task<T> WithVaultAsync<T>(PortalClient portal, string token, bool setAsideUnreadable, CancellationToken ct,
        Func<VaultContent, Action<VaultContent>, Task<T>> work)
    {
        await _vaultGate.WaitAsync(ct);
        byte[] key = [];
        try
        {
            var vault = await portal.GetPersonalKeyAsync(token, ct);
            key = Convert.FromBase64String(vault.Key);
            VaultContent content;
            try
            {
                content = PersonalVaultFile.Load(VaultPath, vault.VaultId, key);
            }
            catch (VaultException ex) when (setAsideUnreadable)
            {
                // Salvataggio esplicito: il file illeggibile si mette da parte (mai cancellato) e se ne crea uno nuovo.
                var aside = PersonalVaultFile.SetAside(VaultPath, DateTimeOffset.Now);
                Log.Warn($"Cassaforte non leggibile ({ex.Message}): spostata in {aside}");
                content = VaultContent.Empty;
            }

            var changed = false;
            var vaultId = vault.VaultId;
            var keyCopy = key;
            var result = await work(content, updated =>
            {
                PersonalVaultFile.Save(VaultPath, updated, vaultId, keyCopy);
                changed = true;
            });
            if (changed)
            {
                PersonalChanged?.Invoke();
            }

            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            _vaultGate.Release();
        }
    }

    /// <summary>PC nuovo (o reinstallato): le preferenze che mancano tornano dalla copia nella cassaforte.</summary>
    private static int RestoreBackup(VaultBackup? backup)
    {
        if (backup is null)
        {
            return 0;
        }

        var restored = ConnectorSettings.RestoreMissingUserValues(backup.Settings);
        if (!string.IsNullOrEmpty(backup.KnownHosts) && !File.Exists(ConnectorSettings.KnownHostsFile))
        {
            Directory.CreateDirectory(ConnectorSettings.DataDirectory);
            File.WriteAllText(ConnectorSettings.KnownHostsFile, backup.KnownHosts);
            restored++;
        }

        return restored;
    }

    private static string? ReadKnownHosts()
    {
        try
        {
            return File.Exists(ConnectorSettings.KnownHostsFile) ? File.ReadAllText(ConnectorSettings.KnownHostsFile) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
