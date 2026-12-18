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

        // Senza password Windows la chiederebbe con la sua finestra: meglio dirlo. Il nome utente invece può
        // mancare (credenziali di sola password, o utente scritto al momento): la password si passa lo stesso.
        if (string.IsNullOrEmpty(secret.Password))
        {
            return Warn(info, $"Nella tua credenziale personale \"{personal.Name}\" manca la password: salvala di nuovo dal portale (Credenziali > Cambia).");
        }

        return info with { Credential = new CredentialInfo(secret.Username, secret.Password) };
    }

    private static ConnectionInfo Warn(ConnectionInfo info, string warning) =>
        info with { Warning = info.Warning is null ? warning : info.Warning + " " + warning };

    /// <summary>Pagina web con credenziale personale: utente, password e codice OTP calcolato qui, dalla cassaforte.</summary>
    private async Task<CredentialInfo> PersonalWebLoginAsync(PortalClient portal, int personalId, IntPtr window, CancellationToken ct)
    {
        var content = await ReadVaultAsync(portal, window, ct);
        return content.Find(personalId)?.ToCredential(DateTimeOffset.UtcNow)
            ?? throw new PortalException("Non hai ancora salvato questa credenziale personale: salvala dal portale (Credenziali).");
    }

    /// <summary>Contenuto della cassaforte, con un token 365 fresco (può chiedere l'accesso).</summary>
    private async Task<VaultContent> ReadVaultAsync(PortalClient portal, IntPtr window, CancellationToken ct)
    {
        var token = await PersonalTokenAsync(portal, window, interactive: true, ct)
            ?? throw new PortalException("Serve l'accesso con Microsoft 365.");
        return await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (c, _) => Task.FromResult(c));
    }

    /// <summary>
    /// Credenziali rifiutate dal server RDP: cosa può offrire la scheda oltre all'inserimento a mano. Serve
    /// l'accesso 365 (la chiave della cassaforte), quindi niente per gli admin locali e per la cache offline.
    /// </summary>
    private RdpCredentialHelp? RdpHelp(ConnectionInfo info, PortalClient portal, bool localAuth, IntPtr window)
    {
        if (info.Protocol != ConnectionProtocol.Rdp || localAuth)
        {
            return null;
        }

        return new RdpCredentialHelp(
            async ct => [.. (await ReadVaultAsync(portal, window, ct)).Credentials
                .Where(c => !string.IsNullOrEmpty(c.Password))
                .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new PersonalChoice(c.Id, c.Name, c.Username))],
            async (id, ct) => (await ReadVaultAsync(portal, window, ct)).Find(id) is { Password: { Length: > 0 } password } secret
                ? new CredentialInfo(secret.Username, password)
                : null,
            (personal, owner, ct) => UpdatePersonalAsync(portal, personal, owner, window, ct));
    }

    /// <summary>
    /// Password rifiutata: il tecnico la riscrive qui (utente e OTP restano se non li cambia), si salva nella
    /// cassaforte e si riprova subito. Il portale si aggiorna dopo, senza far aspettare la sessione.
    /// </summary>
    private async Task<CredentialInfo?> UpdatePersonalAsync(PortalClient portal, PersonalCredentialRef personal, System.Windows.Window owner, IntPtr window,
        CancellationToken ct)
    {
        var token = await PersonalTokenAsync(portal, window, interactive: true, ct)
            ?? throw new PortalException("Serve l'accesso con Microsoft 365.");
        var current = await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (c, _) => Task.FromResult(c.Find(personal.Id)));
        // Saved = false: la password va scritta (è proprio quella da correggere).
        var ticket = new PersonalTicketInfo(personal.Id, current?.Name ?? personal.Name, [], current?.Username, current?.HasOtp == true);
        if (PersonalCredentialDialog.Show(owner, ticket) is not { Password: { } password } input)
        {
            return null;
        }

        await WithVaultAsync(portal, token, setAsideUnreadable: false, ct, (content, save) =>
        {
            var existing = content.Find(personal.Id);
            save(content.With(new PersonalSecret(personal.Id, existing?.Name ?? personal.Name, input.Username, password,
                input.RemoveOtp ? null : input.OtpSecret ?? existing?.OtpSecret, DateTimeOffset.UtcNow)));
            return Task.FromResult(true);
        });

        Log.Info($"Credenziale personale aggiornata dopo un rifiuto RDP: {ticket.Name}");
        _ = SyncQuietlyAsync(window);
        return new CredentialInfo(input.Username, password);
    }

    private async Task SyncQuietlyAsync(IntPtr window)
    {
        try
        {
            await SyncPersonalAsync(null, window, _ => false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("Sincronizzazione delle credenziali personali non riuscita: " + ex.Message);
        }
    }

    /// <summary>Portale delle impostazioni, solo in https (le connessioni locali non lo chiedono mai da un link).</summary>
    public static Uri? ConfiguredPortal => PortalClient.TryNormalizePortalUrl(ConnectorSettings.PortalUrl) is { Scheme: "https" } url ? url : null;

    /// <summary>
    /// Chiave del portale per le password delle connessioni locali (la stessa della cassaforte personale, da
    /// cui il Core ne deriva una diversa). Resta in memoria solo per <paramref name="work"/>, poi si azzera.
    /// </summary>
    public async Task<T> WithLocalKeyAsync<T>(IntPtr window, Func<string, byte[], T> work, CancellationToken ct)
    {
        var url = ConfiguredPortal ?? throw new PortalException("Indica il portale (https) nelle Impostazioni per usare la sua chiave.");
        var portal = new PortalClient(Http, url);
        PersonalKey vault;
        byte[] key;
        try
        {
            var token = await PersonalTokenAsync(portal, window, interactive: true, ct)
                ?? throw new PortalException("Accesso a Microsoft 365 non riuscito.");
            vault = await portal.GetPersonalKeyAsync(token, ct);
            key = Convert.FromBase64String(vault.Key);
        }
        catch (Exception ex) when (ex is not (PortalException or OperationCanceledException or OutOfMemoryException))
        {
            // Risposta inattesa (JSON, chiave non in Base64…): per chi chiama è sempre "chiave non disponibile".
            throw new PortalException("Risposta del portale non valida: " + ex.Message, ex);
        }

        try
        {
            if (key.Length != 32 || string.IsNullOrEmpty(vault.VaultId))
            {
                throw new PortalException("Il portale ha dato una chiave non valida.");
            }

            return work(vault.VaultId, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Preferiti e recenti del portale per l'albero (solo nomi). Senza <paramref name="interactive"/> usa solo
    /// l'accesso 365 già fatto: null se serve chiederlo, o se il portale non è configurato.
    /// </summary>
    public async Task<(Uri Portal, PortalConnections Items)?> PortalConnectionsAsync(IntPtr window, bool interactive, CancellationToken ct)
    {
        if (ConfiguredPortal is not { } url)
        {
            return null;
        }

        var portal = new PortalClient(Http, url);
        var token = await PersonalTokenAsync(portal, window, interactive, ct);
        return token is null ? null : (url, await portal.GetLauncherConnectionsAsync(token, ct));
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
