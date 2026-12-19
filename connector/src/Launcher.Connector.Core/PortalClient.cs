using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Connector.Core;

public sealed record ConnectorConfig(string? TenantId, string? ClientId, string? Scope, string PortalName);

/// <summary>
/// Jump host RustDesk; ClientPath = client indicato dall'admin del portale (facoltativo);
/// Name = nome nella rubrica RustDesk (per i messaggi), se il portale lo conosce.
/// </summary>
public sealed record GatewayInfo(string Id, string? Password, string? ClientPath = null, string? Name = null);

public sealed record TargetInfo(string Host, int Port);

/// <param name="Otp">Codice OTP del momento (calcolato dal portale dal segreto in Hudu), solo per l'accesso web.</param>
/// <param name="SshKeys">Chiavi private allegate alla credenziale in Hudu (SSH, SFTP, SCP), solo in memoria.</param>
public sealed record CredentialInfo(string? Username, string? Password, string? Otp = null, int? OtpSecondsLeft = null, IReadOnlyList<PortalSshKey>? SshKeys = null)
{
    /// <summary>Chiave scelta per l'accesso SSH (salvata nella connessione locale, dell'agent o del portale): mai in JSON.</summary>
    [JsonIgnore]
    public Ssh.SshKeyCredential? SshKey { get; init; }

    public override string ToString() => $"CredentialInfo {{ Username = {Username} }}";
}

/// <summary>File di chiave privata allegato alla credenziale in Hudu.</summary>
public sealed record PortalSshKey(string Name, string PrivateKey)
{
    public override string ToString() => $"PortalSshKey {{ Name = {Name} }}";
}

/// <summary>
/// Opzioni di Desktop remoto decise nel portale (predefiniti dell'admin + eventuali override dell'asset).
/// I valori predefiniti valgono se il portale non le invia: solo appunti, tasti al computer remoto.
/// </summary>
public sealed record RdpOptions(
    bool AdminSession = false,
    bool Clipboard = true,
    bool Drives = false,
    bool Printers = false,
    bool SmartCards = false,
    bool Ports = false,
    bool Devices = false,
    bool WebAuthn = false,
    bool Microphone = false,
    string Audio = "none",
    string Keyboard = "remote",
    int ColorDepth = 32,
    string Display = "resize",
    bool Nla = true)
{
    public static RdpOptions Default { get; } = new();

    /// <summary>AudioRedirectionMode del controllo: 0 = su questo PC, 1 = sul remoto, 2 = nessun audio.</summary>
    public int AudioMode => Audio switch { "local" => 0, "remote" => 1, _ => 2 };

    /// <summary>KeyboardHookMode del controllo: 0 = questo PC, 1 = remoto, 2 = remoto solo a schermo intero.</summary>
    public int KeyboardMode => Keyboard switch { "local" => 0, "fullscreen" => 2, _ => 1 };

    public int SafeColorDepth => ColorDepth is 15 or 16 or 24 or 32 ? ColorDepth : 32;
}

public sealed record HighlightRule(string Pattern, string Color);

/// <summary>Opzioni del terminale: regole di colore scritte dagli admin nel portale.</summary>
public sealed record TerminalOptions(bool Highlight = false, IReadOnlyList<HighlightRule>? Rules = null);

/// <summary>
/// Pagina web dal portale: indirizzo vero dell'apparato e opzioni scelte dagli admin.
/// Certificate: "ask" (chiedi e ricorda), "ignore" o "block". Language: tag BCP 47 ("en-US") o
/// "system" per la lingua di Windows.
/// </summary>
public sealed record WebOptions(
    string Url,
    bool External = false,
    string Certificate = "ask",
    bool Popups = true,
    bool Downloads = true,
    bool KeepCookies = false,
    int Zoom = 100,
    string Login = "button",
    string Language = "system")
{
    /// <summary>
    /// Lingua da dare al browser integrato (interfaccia, Accept-Language, navigator.language), solo se
    /// è un tag di lingua valido; null lascia quella di Windows.
    /// </summary>
    public string? BrowserLanguage => IsLanguageTag(Language) ? Language : null;

    private static bool IsLanguageTag(string? tag) =>
        tag is { Length: >= 2 and <= 35 } &&
        tag.Split('-') is [var primary, .. var rest] &&
        primary.Length is 2 or 3 && primary.All(char.IsAsciiLetter) &&
        rest.All(part => part.Length is >= 2 and <= 8 && part.All(char.IsAsciiLetterOrDigit));

    public static WebOptions For(string scheme, TargetInfo target)
    {
        var host = target.Host.Contains(':', StringComparison.Ordinal) ? $"[{target.Host}]" : target.Host;
        return new WebOptions($"{scheme}://{host}:{target.Port}/");
    }

    public double ZoomFactor => Math.Clamp(Zoom, 25, 500) / 100.0;
}

/// <summary>
/// Credenziale proponibile per l'accesso a una pagina web: nome e utente, senza password. Un ID negativo è
/// una credenziale personale: la password si prende dalla cassaforte del Launcher, non dal portale.
/// </summary>
public sealed record WebLoginCandidate(int Id, string Name, string? Username)
{
    public string Label => string.IsNullOrWhiteSpace(Username) ? Name : $"{Name} — {Username}";

    public int? PersonalId => Id < 0 ? -Id : null;
}

/// <summary>Credenziale personale della connessione: si prende dalla cassaforte del Launcher.</summary>
public sealed record PersonalCredentialRef(int Id, string Name);

/// <summary>Chiave della cassaforte (AES-256 in Base64) e identificativo del file, dal portale.</summary>
public sealed record PersonalKey(string VaultId, string Key);

/// <summary>Asset del portale nell'albero del Launcher: solo nomi, mai indirizzi o credenziali.</summary>
public sealed record PortalAssetItem(int AssetId, int CompanyId, string Name, string Company, string? Protocol);

/// <summary>Preferiti e recenti dell'utente sul portale, già filtrati dai suoi gruppi.</summary>
public sealed record PortalConnections(IReadOnlyList<PortalAssetItem> Favorites, IReadOnlyList<PortalAssetItem> Recent);

/// <summary>Quello che il Launcher dichiara al portale per ogni credenziale: mai la password né il segreto OTP.</summary>
public sealed record PersonalSyncItem(int Id, string? Username, bool HasOtp, DateTimeOffset SavedAt);

public sealed record PersonalSyncName(int Id, string Name);

/// <summary>Da cancellare dalla cassaforte e nomi aggiornati delle altre.</summary>
public sealed record PersonalSyncResult(IReadOnlyList<int> Remove, IReadOnlyList<PersonalSyncName> Names, DateTimeOffset SyncedAt);

/// <summary>Credenziale da salvare o cambiare, dal biglietto creato nel portale.</summary>
/// <param name="Saved">Il tecnico l'ha già salvata (allora la password vuota lascia quella attuale).</param>
public sealed record PersonalTicketInfo(int Id, string Name, IReadOnlyList<string> Companies, string? Username, bool HasOtp, bool Saved = false);

/// <summary>
/// Credenziali proponibili per la pagina e autorizzazione della scheda con cui chiedere al portale
/// la password di quella scelta, solo al momento di compilare l'accesso.
/// </summary>
public sealed record WebLoginInfo(string Grant, IReadOnlyList<WebLoginCandidate> Candidates);

public enum ConnectionProtocol
{
    Rdp,
    Ssh,
    Telnet,
    Http,
    Https,
    /// <summary>MikroTik WinBox, aperto da riga di comando verso il dispositivo (o il tunnel).</summary>
    Winbox,
    /// <summary>Database Oracle: tunnel più voce nel tnsnames.ora del tecnico.</summary>
    Oracle,
    /// <summary>Altro servizio TCP: tunnel e indicazioni per collegare il programma del tecnico.</summary>
    Tcp,
    /// <summary>File via SFTP: scheda a due pannelli (PC e server).</summary>
    Sftp,
    /// <summary>File via SCP, per i server e gli apparati senza SFTP.</summary>
    Scp,
    /// <summary>File via FTP (FTPS se il dispositivo lo offre): solo connessione diretta.</summary>
    Ftp,
    /// <summary>Console su porta seriale (COM) del PC: solo connessione rapida, il portale non la usa.</summary>
    Serial,
}

/// <summary>
/// Database Oracle: service name o SID (<see cref="Kind"/> "service" o "sid"), più utente e nome
/// della credenziale di Hudu da mostrare. La password non arriva: il tecnico la scrive nel suo programma.
/// </summary>
public sealed record DatabaseInfo(string Name, string Kind, string? Username = null, string? CredentialName = null)
{
    public bool IsSid => string.Equals(Kind, "sid", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Risposta del portale al riscatto del biglietto: tutto ciò che serve per collegarsi.
/// <see cref="Gateway"/> è null per le connessioni dirette (tecnico dal cliente o in VPN).
/// </summary>
public sealed record ConnectionInfo(
    ConnectionProtocol Protocol,
    string Name,
    string Company,
    string Label,
    GatewayInfo? Gateway,
    TargetInfo Target,
    CredentialInfo? Credential,
    string HostKeyAlias,
    string? Warning,
    RdpOptions? Rdp = null,
    TerminalOptions? Terminal = null,
    string? HuduUrl = null,
    WebOptions? Web = null,
    WebLoginInfo? WebLogin = null,
    DatabaseInfo? Database = null,
    PersonalCredentialRef? PersonalCredential = null,
    Serial.SerialOptions? Serial = null)
{
    public bool IsDirect => Gateway is null;

    /// <summary>Opzioni della pagina web; dai portali precedenti arriva null e si usano i predefiniti.</summary>
    public WebOptions WebOrDefault => Web ?? WebOptions.For(Protocol == ConnectionProtocol.Https ? "https" : "http", Target);

    /// <summary>
    /// Host della pagina nel browser: l'FQDN quando il portale lo indica (il tunnel va comunque all'IP di
    /// <see cref="Target"/>), altrimenti l'host della destinazione.
    /// </summary>
    public string PageHost => Uri.TryCreate(WebOrDefault.Url, UriKind.Absolute, out var url) ? url.Host.Trim('[', ']') : Target.Host;

    /// <summary>Descrizione del percorso, per i testi della scheda.</summary>
    public string Route => Serial is not null ? "porta seriale" : Gateway is null ? "connessione diretta" : $"tramite RustDesk {Gateway.Id}";

    /// <summary>Indirizzo e porta, o la porta COM con velocità e formato.</summary>
    public string Address => Serial is { } serial ? $"{serial.Port} {serial.Summary}" : $"{Target.Host}:{Target.Port}";
}

/// <summary>Pacchetto della cache offline: connessioni dirette valide per <see cref="ValidSeconds"/>.</summary>
public sealed record OfflineBundle(int ValidSeconds, IReadOnlyList<ConnectionInfo> Connections);

/// <summary>Dove si collega la sessione: la porta locale del tunnel RustDesk oppure direttamente il dispositivo.</summary>
public sealed record SessionEndpoint(string Host, int Port, bool Direct)
{
    public static SessionEndpoint ForTunnel(int localPort) => new("127.0.0.1", localPort, false);

    public static SessionEndpoint ForTarget(TargetInfo target) => new(target.Host, target.Port, true);

    /// <summary>Host per un URL (gli IPv6 vanno tra parentesi quadre).</summary>
    public string UrlHost => Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;
}

public sealed class PortalException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Il portale accetta solo Launcher dalla versione minima impostata dagli admin in su.</summary>
    public bool UpdateRequired { get; init; }

    /// <summary>Codice HTTP della risposta del portale, se c'è stata (404: portale più vecchio, 403: funzione spenta).</summary>
    public int? StatusCode { get; init; }
}

/// <summary>Chiamate al portale. L'indirizzo è quello delle impostazioni, confermato dall'utente.</summary>
public sealed class PortalClient(HttpClient http, Uri portal)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public Uri Portal { get; } = portal;

    /// <summary>true se il portale è in https (http è ammesso solo per prove su indirizzi interni).</summary>
    public bool IsSecure => Portal.Scheme == Uri.UriSchemeHttps;

    public static Uri ValidatePortalUrl(string? value) =>
        TryNormalizePortalUrl(value)
        ?? throw new PortalException("Indirizzo del portale mancante o non valido: deve iniziare con https://.");

    /// <summary>
    /// Riduce l'indirizzo a schema://host:porta/. Ammessi https, oppure http verso localhost o un
    /// indirizzo IP privato (portale di prova non ancora pubblicato); mai credenziali nell'indirizzo.
    /// </summary>
    public static Uri? TryNormalizePortalUrl(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsInternalHost(uri))))
        {
            return null;
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    public static bool SameOrigin(Uri a, Uri b) =>
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static bool IsInternalHost(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }

        if (!System.Net.IPAddress.TryParse(uri.DnsSafeHost, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public async Task<ConnectorConfig> GetConfigAsync(CancellationToken ct)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(Portal, "api/connector/config")), ct);
        var config = await response.Content.ReadFromJsonAsync<ConnectorConfig>(Json, ct)
            ?? throw new PortalException("Risposta del portale non valida.");
        if (string.IsNullOrEmpty(config.TenantId) || string.IsNullOrEmpty(config.ClientId) || string.IsNullOrEmpty(config.Scope))
        {
            throw new PortalException("Il portale non ha ancora Microsoft 365 configurato.");
        }

        return config;
    }

    /// <summary>Riscatta il biglietto della cache offline: connessioni dirette con le credenziali.</summary>
    public async Task<OfflineBundle> RedeemOfflineAsync(string ticket, string? accessToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Portal, "api/connector/redeem-offline"))
        {
            Content = JsonContent.Create(new { ticket }),
        };
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        using var response = await SendAsync(request, ct);
        var bundle = await response.Content.ReadFromJsonAsync<OfflineBundle>(Json, ct)
            ?? throw new PortalException("Risposta del portale non valida.");
        foreach (var connection in bundle.Connections)
        {
            FromPortal(connection);
        }

        return bundle;
    }

    /// <summary>
    /// Password della credenziale scelta per compilare l'accesso di una pagina web. Il portale la legge
    /// da Hudu in quel momento e registra la richiesta; senza token solo per gli admin locali.
    /// </summary>
    public async Task<CredentialInfo> GetWebLoginAsync(string grant, int credentialId, string? accessToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Portal, "api/connector/web-login"))
        {
            Content = JsonContent.Create(new { grant, credentialId }),
        };
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        using var response = await SendAsync(request, ct);
        return await response.Content.ReadFromJsonAsync<CredentialInfo>(Json, ct)
            ?? throw new PortalException("Risposta del portale non valida.");
    }

    /// <summary>Chiave della cassaforte delle credenziali personali (solo con il token 365 dell'utente).</summary>
    public async Task<PersonalKey> GetPersonalKeyAsync(string accessToken, CancellationToken ct) =>
        await PostAsync<PersonalKey>("api/connector/personal/key", new { }, accessToken, ct);

    /// <summary>Preferiti e recenti per l'albero del Launcher (solo con il token 365 dell'utente).</summary>
    public async Task<PortalConnections> GetLauncherConnectionsAsync(string accessToken, CancellationToken ct)
    {
        var result = await PostAsync<PortalConnections>("api/connector/connections", new { }, accessToken, ct);
        static IReadOnlyList<PortalAssetItem> Clean(IReadOnlyList<PortalAssetItem>? items) =>
            [.. (items ?? [])
                .Where(i => i is not null && i.AssetId > 0 && i.CompanyId > 0 && !string.IsNullOrWhiteSpace(i.Name))
                .Take(200)
                .Select(i => i with { Name = Short(i.Name), Company = Short(i.Company ?? "") })];
        static string Short(string text) => text.Length > 200 ? text[..200] : text;
        return new PortalConnections(Clean(result.Favorites), Clean(result.Recent));
    }

    /// <summary>
    /// Pagina del portale sull'asset: il cliente e la ricerca del nome. Il tecnico si collega da lì come sempre
    /// (il Launcher non riceve credenziali per questa via).
    /// </summary>
    public static Uri AssetLink(Uri portal, int companyId, string name) =>
        new(portal, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"?c={companyId}&q={Uri.EscapeDataString(name.Trim())}"));

    /// <summary>Dichiara le credenziali della cassaforte (utente e OTP sì/no, mai le password).</summary>
    public async Task<PersonalSyncResult> SyncPersonalAsync(IReadOnlyList<PersonalSyncItem> items, string accessToken, CancellationToken ct) =>
        await PostAsync<PersonalSyncResult>("api/connector/personal/sync", new { items }, accessToken, ct);

    /// <summary>Riscatta il biglietto per salvare o cambiare una credenziale personale.</summary>
    public async Task<PersonalTicketInfo> RedeemPersonalAsync(string ticket, string accessToken, CancellationToken ct) =>
        await PostAsync<PersonalTicketInfo>("api/connector/personal/redeem", new { ticket }, accessToken, ct);

    private async Task<T> PostAsync<T>(string path, object body, string accessToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Portal, path)) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await SendAsync(request, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new PortalException("Risposta del portale non valida.");
    }

    /// <summary>Riscatta il biglietto; senza token solo per i biglietti degli admin locali.</summary>
    public async Task<ConnectionInfo> RedeemAsync(string ticket, string? accessToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Portal, "api/connector/redeem"))
        {
            Content = JsonContent.Create(new { ticket }),
        };
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        using var response = await SendAsync(request, ct);
        return FromPortal(await response.Content.ReadFromJsonAsync<ConnectionInfo>(Json, ct)
            ?? throw new PortalException("Risposta del portale non valida."));
    }

    /// <summary>
    /// La porta seriale è solo della connessione rapida: una risposta del portale che la chiede (portale
    /// manomesso o versione sconosciuta) non apre niente sul PC del tecnico.
    /// </summary>
    public static ConnectionInfo FromPortal(ConnectionInfo info) =>
        info.Protocol == ConnectionProtocol.Serial || info.Serial is not null
            ? throw new PortalException("Il portale ha chiesto una connessione seriale: si aprono solo dalla connessione rapida.")
            : info;

    /// <summary>
    /// Segnala al portale che il biglietto è arrivato al Launcher, così resta valido per il tempo
    /// dell'accesso 365 anche quando il broker di Windows è lento. Non serve autenticazione e gli
    /// errori si ignorano: se non riesce, il biglietto vale per il tempo normale.
    /// </summary>
    public async Task ClaimAsync(string ticket, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await http.PostAsJsonAsync(new Uri(Portal, "api/connector/claim"), new { ticket }, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Portale più vecchio o non raggiungibile: si prosegue con il riscatto normale.
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using (request)
            {
                response = await http.SendAsync(request, ct);
            }
        }
        catch (HttpRequestException ex)
        {
            throw new PortalException($"Portale non raggiungibile ({Portal.Host}): {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PortalException($"Il portale ({Portal.Host}) non risponde.", ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var detail = await ReadProblemAsync(response, ct);
            throw new PortalException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Il portale non ha accettato l'accesso Microsoft 365. " + detail,
                HttpStatusCode.TooManyRequests => "Troppe richieste: attendi qualche minuto.",
                HttpStatusCode.UpgradeRequired => detail ?? "Il portale richiede una versione più recente del Launcher.",
                _ => detail ?? $"Errore del portale ({(int)response.StatusCode}).",
            })
            {
                UpdateRequired = response.StatusCode == HttpStatusCode.UpgradeRequired,
                StatusCode = (int)response.StatusCode,
            };
        }
    }

    private static async Task<string?> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (var name in new[] { "detail", "title" })
            {
                if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // corpo non JSON
        }

        return null;
    }
}
