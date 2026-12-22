namespace Launcher.Server.Data;

/// <summary>Protocolli supportati dal connettore.</summary>
public enum ConnectionProtocol
{
    Rdp = 1,
    Ssh = 2,
    Telnet = 3,
    Http = 4,
    Https = 5,
    /// <summary>MikroTik WinBox: il Launcher apre winbox.exe verso il dispositivo (o il tunnel).</summary>
    Winbox = 6,
    /// <summary>Database Oracle: il Launcher apre il tunnel e scrive la voce nel tnsnames.ora del tecnico.</summary>
    Oracle = 7,
    /// <summary>Altro servizio TCP: il Launcher apre il tunnel e indica indirizzo e porta da usare.</summary>
    Tcp = 8,
    /// <summary>File via SFTP: il Launcher apre la scheda dei file (PC e server affiancati).</summary>
    Sftp = 9,
    /// <summary>File via SCP, per i dispositivi senza SFTP: stessa scheda dei file.</summary>
    Scp = 10,
    /// <summary>
    /// File via FTP: solo connessione diretta. Ogni trasferimento apre una seconda connessione su una porta
    /// scelta dal dispositivo, che il tunnel RustDesk (una porta per regola) non può seguire.
    /// </summary>
    Ftp = 11,
}

/// <summary>Come si indica il database Oracle nella voce del tnsnames.ora.</summary>
public static class DatabaseKinds
{
    public const string ServiceName = "service";
    public const string Sid = "sid";

    public static bool IsValid(string? kind) => kind is null or ServiceName or Sid;
}

/// <summary>Accesso di emergenza (break-glass): utente locale con password e MFA, sempre amministratore.</summary>
public sealed class AdminEntry
{
    public int Id { get; set; }
    public required string Email { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

public enum PortalUserStatus
{
    /// <summary>Primo accesso con Microsoft 365: nessun accesso finché un amministratore non approva.</summary>
    Pending = 0,
    Approved = 1,
    /// <summary>Bloccato: resta tale anche ai prossimi accessi.</summary>
    Blocked = 2,
}

/// <summary>
/// Utente Microsoft 365 riconosciuto dal suo identificativo immutabile (tenant + object ID), non
/// dall'email. Al primo accesso finisce in attesa; può entrare solo dopo l'approvazione di un
/// amministratore. Email e nome si aggiornano a ogni accesso e servono solo per la visualizzazione.
/// </summary>
public sealed class PortalUser
{
    public int Id { get; set; }
    public required string TenantId { get; set; }
    public required string ObjectId { get; set; }
    public required string Email { get; set; }
    public string? DisplayName { get; set; }
    public PortalUserStatus Status { get; set; }
    public bool IsAdmin { get; set; }
    /// <summary>
    /// Gruppo del tecnico (uno solo). Gli amministratori non hanno gruppo: vedono e fanno tutto.
    /// null per un tecnico = gruppo predefinito.
    /// </summary>
    public int? GroupId { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public string? LastIp { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
}

/// <summary>Come si usa l'elenco dei clienti di un gruppo.</summary>
public enum GroupListMode
{
    /// <summary>Elenco dei negati: il gruppo vede tutti i clienti tranne quelli dell'elenco (anche i nuovi).</summary>
    Deny = 0,
    /// <summary>Elenco dei consentiti: il gruppo vede solo i clienti dell'elenco (i nuovi no).</summary>
    Allow = 1,
}

/// <summary>
/// Gruppo di tecnici: quali clienti vedono e cosa possono fare. Ogni tecnico è in un solo gruppo;
/// gli amministratori sono fuori dai gruppi. Esiste sempre un gruppo predefinito, proposto
/// all'approvazione e usato per i tecnici dei gruppi eliminati.
/// </summary>
public sealed class UserGroup
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public GroupListMode Mode { get; set; }
    /// <summary>
    /// Come si usa l'elenco dei layout: con l'elenco dei negati vuoto (predefinito) il gruppo vede gli
    /// asset di tutti i layout. Vale per tutti i clienti che il gruppo vede.
    /// </summary>
    public GroupListMode LayoutMode { get; set; }
    public bool IsDefault { get; set; }
    /// <summary>Può modificare le connessioni (matita, modifiche in blocco, nascondi, gateway del cliente).</summary>
    public bool CanEditConnections { get; set; } = true;
    /// <summary>Vede i collegamenti "Apri in Hudu" (portale e Launcher).</summary>
    public bool CanOpenInHudu { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Cliente nell'elenco di un gruppo (consentito o negato secondo <see cref="UserGroup.Mode"/>).</summary>
public sealed class GroupCompany
{
    public int GroupId { get; set; }
    public int CompanyId { get; set; }
}

/// <summary>Layout di Hudu nell'elenco di un gruppo (consentito o negato secondo <see cref="UserGroup.LayoutMode"/>).</summary>
public sealed class GroupLayout
{
    public int GroupId { get; set; }
    public int LayoutId { get; set; }
}

/// <summary>
/// Delega di visibilità: i membri del gruppo responsabile scelgono, per i clienti della delega, quali
/// singoli asset vedono i gruppi gestiti. Restringe soltanto: clienti e layout dei gruppi restano validi.
/// </summary>
public sealed class VisibilityDelegation
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>Gruppo responsabile; null = decidono solo gli amministratori (es. gruppo eliminato).</summary>
    public int? ManagerGroupId { get; set; }
    /// <summary>
    /// Aggiunta automatica dei clienti nuovi (con gli asset nascosti): quelli con ID di Hudu maggiore di
    /// questo. null = spenta. Si aggiorna a ogni sincronizzazione.
    /// </summary>
    public int? NewCompaniesAfterId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Gruppo gestito da una delega. La chiave è il gruppo: sta in una sola delega, così non c'è nulla da sommare.</summary>
public sealed class DelegationGroup
{
    public int GroupId { get; set; }
    public int DelegationId { get; set; }
}

/// <summary>Cliente di una delega, con quello che vedono i gruppi gestiti finché il responsabile non sceglie.</summary>
public sealed class DelegationCompany
{
    public int DelegationId { get; set; }
    public int CompanyId { get; set; }
    /// <summary>true = gli asset (anche i nuovi) sono nascosti finché non si scelgono; false = visibili finché non si nascondono.</summary>
    public bool HiddenByDefault { get; set; }
}

/// <summary>Scelta esplicita su un asset per un gruppo gestito. Senza riga vale il predefinito del cliente.</summary>
public sealed class GroupAssetRule
{
    public int GroupId { get; set; }
    public int AssetId { get; set; }
    public bool Visible { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Impostazione del portale. I valori segreti sono cifrati.</summary>
public sealed class Setting
{
    public required string Key { get; set; }
    public string? Value { get; set; }
    public bool IsSecret { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Logo e favicon caricati dagli admin.</summary>
public sealed class BrandingAsset
{
    public required string Kind { get; set; }
    public required string ContentType { get; set; }
    public required byte[] Data { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Configurazione di un layout Hudu: se è collegabile e dove trovare i dati.</summary>
public sealed class LayoutConfig
{
    public int LayoutId { get; set; }
    public required string LayoutName { get; set; }
    public bool Enabled { get; set; }
    public string? IpFieldLabel { get; set; }
    public string? OsFieldLabel { get; set; }
    public string? HostnameFieldLabel { get; set; }
    public string? ConsoleFieldLabel { get; set; }
    public string? RustDeskIdFieldLabel { get; set; }
    /// <summary>null = automatico in base al sistema operativo.</summary>
    public ConnectionProtocol? DefaultProtocol { get; set; }
}

// ---------------------------------------------------------------------------
// Cache dell'inventario (ricostruita a ogni sincronizzazione, nessuna password)
// ---------------------------------------------------------------------------

public sealed class CachedCompany
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Nickname { get; set; }
    public string? HuduUrl { get; set; }
}

/// <summary>Tipo di flag di Hudu, copiato a ogni sincronizzazione.</summary>
public sealed class CachedFlagType
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>Colore scelto in Hudu (nome o #rrggbb), solo per mostrarlo.</summary>
    public string? Color { get; set; }
}

/// <summary>Flag messo su un cliente in Hudu (es. "Critical" con una descrizione).</summary>
public sealed class CachedCompanyFlag
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int FlagTypeId { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class CachedLayout
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Icon { get; set; }
    /// <summary>Etichette dei campi, separate da a capo.</summary>
    public string FieldLabels { get; set; } = "";
}

public sealed class CachedAsset
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int LayoutId { get; set; }
    public required string LayoutName { get; set; }
    public required string Name { get; set; }
    public string? HuduUrl { get; set; }
    public string? Hostname { get; set; }
    /// <summary>IP dal campo del layout (usato solo se l'asset non ha IP nell'IPAM).</summary>
    public string? PrimaryIp { get; set; }
    /// <summary>IP dell'IPAM di Hudu collegati all'asset, uno per riga, dal preferito.</summary>
    public string? IpamAddresses { get; set; }
    /// <summary>FQDN dell'IPAM per gli IP che lo hanno: una riga per IP, "ip fqdn".</summary>
    public string? IpamFqdns { get; set; }
    public string? OperatingSystem { get; set; }
    public string? ConsoleAddress { get; set; }
    public string? RustDeskId { get; set; }
    /// <summary>
    /// false per gli asset letti solo per trovare il gateway del cliente
    /// (es. "VPN &amp; Remote Access" con il campo ID RustDesk).
    /// </summary>
    public bool IsConnectable { get; set; } = true;
    /// <summary>Testo normalizzato per la ricerca (nome, IP, hostname, cliente).</summary>
    public string SearchText { get; set; } = "";

    public IReadOnlyList<string> IpamList() =>
        string.IsNullOrEmpty(IpamAddresses) ? [] : IpamAddresses.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// IP dell'IPAM dello stesso cliente correlati all'asset in Hudu ("related"), uno per riga, senza
    /// quelli già assegnati all'asset. Si possono scegliere ma non sono mai l'indirizzo automatico.
    /// </summary>
    public string? RelatedAddresses { get; set; }

    public IReadOnlyList<string> RelatedList() =>
        string.IsNullOrEmpty(RelatedAddresses) ? [] : RelatedAddresses.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Tutti gli IP di Hudu che si possono scegliere: assegnati all'asset, poi correlati.</summary>
    public IReadOnlyList<string> AddressList() => [.. IpamList().Concat(RelatedList()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>FQDN che l'IPAM di Hudu associa a questo IP, se c'è.</summary>
    public string? FqdnFor(string? ip) =>
        ip is null || string.IsNullOrEmpty(IpamFqdns)
            ? null
            : IpamFqdns.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', 2))
                .Where(parts => parts.Length == 2 && string.Equals(parts[0], ip, StringComparison.OrdinalIgnoreCase))
                .Select(parts => parts[1])
                .FirstOrDefault();
}

/// <summary>Metadati di una password Hudu. Il valore non viene mai salvato.</summary>
public sealed class CachedPassword
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public required string Name { get; set; }
    public string? Username { get; set; }
    public string? Url { get; set; }
    /// <summary>Asset a cui la password è assegnata in Hudu (creata dentro l'asset).</summary>
    public int? AssetId { get; set; }
    /// <summary>Asset collegati come "related" in Hudu, separati da virgola.</summary>
    public string? RelatedAssets { get; set; }

    public IReadOnlyList<int> RelatedAssetIds() =>
        string.IsNullOrEmpty(RelatedAssets)
            ? []
            : [.. RelatedAssets.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)];

    /// <summary>
    /// Password collegata all'asset in Hudu: assegnata o "related", e dello stesso cliente (una
    /// relazione verso la password di un altro cliente non vale).
    /// </summary>
    public bool IsLinkedTo(CachedAsset asset) =>
        CompanyId == asset.CompanyId && (AssetId == asset.Id || RelatedAssetIds().Contains(asset.Id));
}

/// <summary>Dispositivo della rubrica condivisa di RustDesk.</summary>
public sealed class CachedPeer
{
    public required string Id { get; set; }
    public string? Alias { get; set; }
    public string? Hostname { get; set; }
    public string? Platform { get; set; }
    public string? Tags { get; set; }
    public string? AddressBook { get; set; }
}

public sealed class SyncState
{
    public int Id { get; set; } = 1;
    public DateTimeOffset? LastStartedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int Companies { get; set; }
    public int Assets { get; set; }
    public int Passwords { get; set; }
    public int Peers { get; set; }
}

// ---------------------------------------------------------------------------
// Mappature dei tecnici (persistenti)
// ---------------------------------------------------------------------------

/// <summary>Correzioni manuali alla connessione principale di un asset.</summary>
public sealed class AssetSetting
{
    public int AssetId { get; set; }
    public string? Host { get; set; }
    public ConnectionProtocol? Protocol { get; set; }
    public int? Port { get; set; }
    public int? PasswordId { get; set; }
    public string? GatewayPeerId { get; set; }
    /// <summary>Scelta esplicita: nessun jump host, la connessione è solo diretta (niente avviso sul gateway).</summary>
    public bool NoGateway { get; set; }
    /// <summary>Scelta esplicita: nessuna credenziale, si inserisce a mano (niente avviso sulla credenziale).</summary>
    public bool NoPassword { get; set; }
    public bool Hidden { get; set; }
    public string? Note { get; set; }
    /// <summary>Opzioni RDP che sovrascrivono i predefiniti (JSON chiave → valore).</summary>
    public string? RdpOptions { get; set; }
    /// <summary>
    /// URL della pagina web scritto a mano nelle versioni precedenti: non si usa più (l'indirizzo viene
    /// dall'FQDN dell'IPAM di Hudu). Resta solo per segnalarlo nell'editor; si cancella al salvataggio.
    /// </summary>
    public string? WebUrl { get; set; }
    /// <summary>Indirizzo delle pagine web: null = FQDN dell'IPAM (se c'è), "ip" = sempre l'IP.</summary>
    public string? WebAddress { get; set; }
    /// <summary>Opzioni delle pagine web che sovrascrivono i predefiniti (JSON chiave → valore).</summary>
    public string? WebOptions { get; set; }
    /// <summary>Database Oracle: service name o SID (vedi <see cref="DatabaseKind"/>).</summary>
    public string? DatabaseName { get; set; }
    /// <summary><see cref="DatabaseKinds"/>: null = service name.</summary>
    public string? DatabaseKind { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>
/// Connessioni aggiuntive di un asset (es. interfaccia web, porta SSH alternativa). Con
/// <see cref="IsConsole"/> la riga modifica (o nasconde) la console suggerita da Hudu: i campi
/// vuoti continuano a seguire Hudu.
/// </summary>
public sealed class ExtraConnection
{
    public int Id { get; set; }
    public int AssetId { get; set; }
    public required string Label { get; set; }
    /// <summary>null solo per la console: segue lo schema dell'indirizzo in Hudu.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public ConnectionProtocol? Protocol
    {
        get => StoredProtocol == 0 ? null : (ConnectionProtocol)StoredProtocol;
        set => StoredProtocol = value is { } protocol ? (int)protocol : 0;
    }

    /// <summary>Colonna "Protocol": 0 = come in Hudu (la colonna resta non nulla, senza ricostruire la tabella).</summary>
    public int StoredProtocol { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    /// <summary>Indirizzo completo per le connessioni web; host e porta si ricavano da qui.</summary>
    public string? Url { get; set; }
    public int? PasswordId { get; set; }
    public string? GatewayPeerId { get; set; }
    /// <summary>Opzioni RDP di questa connessione (JSON chiave → valore).</summary>
    public string? RdpOptions { get; set; }
    /// <summary>Opzioni delle pagine web di questa connessione (JSON chiave → valore).</summary>
    public string? WebOptions { get; set; }
    public string? DatabaseName { get; set; }
    public string? DatabaseKind { get; set; }
    /// <summary>Scelta esplicita: nessun jump host per questa connessione (solo diretta).</summary>
    public bool NoGateway { get; set; }
    /// <summary>Modifica della console suggerita da Hudu (una sola per asset).</summary>
    public bool IsConsole { get; set; }
    /// <summary>Solo per la console: nascosta dal tecnico (es. iDRAC dismesso ma ancora in Hudu).</summary>
    public bool Hidden { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

// ---------------------------------------------------------------------------
// Credenziali personali: nel portale solo nomi e metadati, i segreti restano nel Launcher
// ---------------------------------------------------------------------------

/// <summary>
/// Credenziale personale di uno o più clienti (es. "Domain Admin"): ogni tecnico ne salva la propria
/// copia (utente, password, OTP) nella cassaforte cifrata del suo Launcher. Il portale conosce solo il
/// nome, i clienti e, per ogni tecnico, l'utente e la data di salvataggio.
/// Sulle connessioni si sceglie come <see cref="AssetSetting.PasswordId"/> negativo: vedi
/// <see cref="PersonalCredentialRef"/>.
/// </summary>
public sealed class PersonalCredential
{
    public int Id { get; set; }
    /// <summary>Nome breve ("Domain Admin"); con un solo cliente si mostra come "Cliente - Domain Admin".</summary>
    public required string Label { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Cliente su cui si può usare una credenziale personale.</summary>
public sealed class PersonalCredentialCompany
{
    public int CredentialId { get; set; }
    public int CompanyId { get; set; }
}

/// <summary>Copia di un tecnico, come la dichiara il suo Launcher: mai la password.</summary>
public sealed class PersonalCredentialEntry
{
    public int CredentialId { get; set; }
    /// <summary>Email del tecnico, in minuscolo.</summary>
    public required string UserEmail { get; set; }
    public string? Username { get; set; }
    public bool HasOtp { get; set; }
    /// <summary>Quando il tecnico l'ha salvata o cambiata nel Launcher.</summary>
    public DateTimeOffset SavedAt { get; set; }
    /// <summary>Ultima sincronizzazione che l'ha confermata.</summary>
    public DateTimeOffset ReportedAt { get; set; }
    /// <summary>Eliminata dal portale: il Launcher la cancella alla prossima sincronizzazione.</summary>
    public bool DeleteRequested { get; set; }
}

/// <summary>
/// Cassaforte del Launcher di un tecnico: la chiave AES (protetta con la chiave master del portale) e lo
/// stato dell'ultima sincronizzazione. Il file cifrato sta nei Documenti del tecnico; senza questa
/// chiave, che il portale dà solo al Launcher con un token 365 valido, non si apre.
/// </summary>
public sealed class PersonalVault
{
    /// <summary>Email del tecnico, in minuscolo.</summary>
    public required string UserEmail { get; set; }
    /// <summary>Identificativo casuale, legato al file (dati autenticati della cifratura).</summary>
    public required string VaultId { get; set; }
    /// <summary>Chiave a 256 bit, protetta con Data Protection.</summary>
    public required string ProtectedKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public string? LastSyncMachine { get; set; }
}

/// <summary>Riferimento a una credenziale personale salvato nel campo PasswordId (valori negativi).</summary>
public static class PersonalCredentialRef
{
    /// <summary>Le password di Hudu hanno ID positivi: le personali si salvano come -ID.</summary>
    public static int ToPasswordId(int credentialId) => -credentialId;

    public static int? FromPasswordId(int? passwordId) => passwordId is < 0 ? -passwordId.Value : null;

    /// <summary>Valore delle opzioni nei menu delle credenziali ("p12").</summary>
    public static string OptionValue(int credentialId) => "p" + credentialId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static int? ParseOption(string? value) =>
        value is { Length: > 1 } && value[0] == 'p'
        && int.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
}

/// <summary>Launcher usato da un utente: versione dichiarata, PC e ultimo uso.</summary>
public sealed class LauncherClient
{
    /// <summary>Email dell'utente, in minuscolo.</summary>
    public required string Email { get; set; }
    public string? Version { get; set; }
    public string? Machine { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>Impostazioni per cliente: il jump host RustDesk predefinito, o nessun RustDesk.</summary>
public sealed class CompanySetting
{
    public int CompanyId { get; set; }
    public string? GatewayPeerId { get; set; }
    /// <summary>Il cliente non usa RustDesk: connessioni solo dirette, salvo un gateway scritto a mano sull'asset.</summary>
    public bool NoRustDesk { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class Favorite
{
    public required string UserEmail { get; set; }
    public int AssetId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

// ---------------------------------------------------------------------------
// Biglietti e registro
// ---------------------------------------------------------------------------

/// <summary>Biglietto monouso per il connettore. Si salva solo l'hash.</summary>
public sealed class Ticket
{
    public required string Id { get; set; }
    public required string UserEmail { get; set; }
    public int AssetId { get; set; }
    public required string ConnectionKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
    /// <summary>Prenotazione del Launcher appena ricevuto il link: la scadenza è stata estesa (una volta sola).</summary>
    public DateTimeOffset? ClaimedAt { get; set; }
    public string? ClientIp { get; set; }

    /// <summary>Accesso con cui è stato emesso: "entra" (serve il token del connettore) o "local" (admin locale).</summary>
    public string AuthMethod { get; set; } = "entra";

    /// <summary>Connessione diretta, senza jump host RustDesk.</summary>
    public bool Direct { get; set; }

    /// <summary>Pacchetto offline: ID degli asset separati da virgola (null per i biglietti normali).</summary>
    public string? OfflineAssets { get; set; }
}

public sealed class AuditEvent
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Action { get; set; }
    public string? UserEmail { get; set; }
    public bool Success { get; set; } = true;
    public string? CompanyName { get; set; }
    public int? AssetId { get; set; }
    public string? AssetName { get; set; }
    public string? Target { get; set; }
    public string? Ip { get; set; }
    public string? Details { get; set; }
}
