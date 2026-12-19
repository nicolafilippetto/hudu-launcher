using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Connector.Core.Serial;
using Launcher.Connector.Core.Ssh;

namespace Launcher.Connector.Core.Local;

/// <summary>
/// Cifra e decifra le password salvate delle connessioni locali (nel Launcher: DPAPI di Windows, legata
/// all'utente). <paramref name="context"/> lega il testo cifrato alla sua connessione: copiato su un'altra
/// non si apre.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Prefisso dei testi cifrati: una password senza prefisso (in chiaro) non viene mai accettata.</summary>
    string Prefix { get; }

    string Protect(string secret, string context);

    /// <summary>La password, o null se non si può decifrare (altro utente, altro PC, testo alterato).</summary>
    string? Unprotect(string protectedText, string context);
}

/// <summary>
/// Password salvata di una connessione locale: una o più copie cifrate della stessa password, separate da
/// uno spazio. Con Windows (DPAPI) ogni copia si apre solo sul PC e con l'utente che l'ha scritta: se il file
/// è sincronizzato (OneDrive) e la password si scrive anche su un altro PC, si aggiunge la copia di quel PC,
/// così la connessione funziona su entrambi. Cambiare la password su un PC dove si legge toglie le copie
/// degli altri (contengono quella vecchia).
/// </summary>
public static class LocalPasswordCopies
{
    public const int MaxCopies = 8;
    public const int MaxLength = 64 * 1024;

    public static IReadOnlyList<string> Split(string? stored) =>
        string.IsNullOrEmpty(stored) ? [] : stored.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Ogni copia ha un prefisso accettato, non troppe e non troppo lunghe: altrimenti la password si scarta.</summary>
    public static bool IsValid(string stored, IReadOnlyCollection<string> prefixes)
    {
        var copies = Split(stored);
        return copies.Count is > 0 and <= MaxCopies
            && stored.Length <= MaxLength
            && copies.All(c => prefixes.Any(p => p.Length > 0 && c.StartsWith(p, StringComparison.Ordinal) && c.Length > p.Length));
    }

    /// <summary>
    /// Aggiunge <paramref name="copy"/> alle copie che ci sono (senza doppioni); oltre il massimo si tolgono le
    /// più vecchie (le prime).
    /// </summary>
    public static string Add(string? stored, string copy)
    {
        if (copy.Length == 0 || copy.Contains(' ', StringComparison.Ordinal))
        {
            throw new ArgumentException("Copia cifrata non valida.", nameof(copy));
        }

        var copies = Split(stored).Where(c => c != copy).Append(copy).ToList();
        return string.Join(' ', copies.Skip(Math.Max(0, copies.Count - MaxCopies)));
    }
}

/// <summary>Cartella dell'albero delle connessioni locali.</summary>
public sealed record LocalFolder(Guid Id, string Name, Guid? ParentId = null, bool Expanded = true);

/// <summary>
/// Connessione salvata sul PC del tecnico, senza portale. <paramref name="Address"/> è come lo si scrive nella
/// connessione rapida (nome, IP, host:porta o indirizzo web; per la seriale il nome della porta).
/// <paramref name="Password"/> è sempre cifrata (vedi <see cref="ISecretProtector"/>), mai in chiaro.
/// Per SSH, SFTP e SCP <paramref name="KeySource"/> sceglie l'accesso con chiave: quella importata
/// (<paramref name="PrivateKey"/>, cifrata come la password, con la sua passphrase) o una dell'agent SSH
/// (<paramref name="KeyFingerprint"/>, o tutte se manca). <paramref name="KeyLabel"/> la descrive (tipo,
/// impronta, commento): è pubblica.
/// </summary>
public sealed record LocalConnection(
    Guid Id,
    string Name,
    ConnectionProtocol Protocol,
    string Address,
    int? Port = null,
    Guid? FolderId = null,
    string? Username = null,
    string? Password = null,
    SerialOptions? Serial = null,
    string? Notes = null,
    DateTimeOffset? LastUsedAt = null,
    SshKeySource? KeySource = null,
    string? PrivateKey = null,
    string? KeyFingerprint = null,
    string? KeyLabel = null)
{
    public const int MaxKeyLabel = 300;

    public bool HasPassword => !string.IsNullOrEmpty(Password);

    public bool HasPrivateKey => !string.IsNullOrEmpty(PrivateKey);

    /// <summary>Protocolli che possono accedere con una chiave SSH.</summary>
    public static bool SupportsKeys(ConnectionProtocol protocol) => protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp;

    /// <summary>
    /// Identificativo con cui si cifra la chiave della connessione: diverso da quello della password, così una
    /// password cifrata copiata al posto della chiave (o viceversa) non si apre.
    /// </summary>
    public static Guid KeySecretId(Guid connection)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("hudu-launcher-ssh-key|" + connection.ToString("D")));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>Indirizzo da mostrare: "server.example.com:2222", "COM5 9600 8N1".</summary>
    public string Display => Protocol == ConnectionProtocol.Serial && Serial is { } serial
        ? $"{serial.Port} {serial.Summary}"
        : Port is { } port && QuickConnect.DefaultPort(Protocol) != port ? string.Create(CultureInfo.InvariantCulture, $"{Address}:{port}") : Address;

    /// <summary>Errore da mostrare se la connessione non si può aprire così com'è, altrimenti null.</summary>
    public string? Validate()
    {
        if (LocalConnectionBook.CheckName(Name) is { } nameError)
        {
            return nameError;
        }

        if (!QuickConnect.Protocols.Contains(Protocol))
        {
            return "Protocollo non disponibile per le connessioni locali.";
        }

        if (Notes is { Length: > LocalConnectionBook.MaxNotes })
        {
            return "Le note sono troppo lunghe.";
        }

        if (KeySource is not null && !SupportsKeys(Protocol))
        {
            return "La chiave SSH vale solo per SSH, SFTP e SCP.";
        }

        if (KeySource is { } source && (!Enum.IsDefined(source) || source == SshKeySource.File))
        {
            return "Tipo di chiave SSH non valido: nelle connessioni salvate la chiave si importa o si usa l'agent.";
        }

        if (KeyLabel is { Length: > MaxKeyLabel } || KeyFingerprint is { Length: > MaxKeyLabel }
            || (KeyLabel?.Any(char.IsControl) ?? false) || (KeyFingerprint?.Any(char.IsControl) ?? false))
        {
            return "Descrizione della chiave SSH non valida.";
        }

        if (Protocol == ConnectionProtocol.Serial)
        {
            return Serial is { IsValid: true } serial && string.Equals(serial.Port, Address, StringComparison.OrdinalIgnoreCase)
                ? null
                : "Impostazioni della porta seriale non valide.";
        }

        return QuickConnect.ParseAddress(Protocol, Address, Port?.ToString(CultureInfo.InvariantCulture)).Error;
    }

    /// <summary>
    /// La connessione per le schede, con la password già decifrata (o null: si chiede al collegamento) e, per
    /// l'accesso con chiave, la chiave salvata decifrata (<paramref name="key"/>) o l'agent.
    /// </summary>
    public ConnectionInfo ToConnectionInfo(string? password, string company, SshKeyMaterial? key = null)
    {
        var info = ToConnectionInfoCore(password, company);
        if (KeySource is not { } source || !SupportsKeys(Protocol))
        {
            return info;
        }

        var credential = (info.Credential ?? new CredentialInfo(string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(), null))
            with { SshKey = new SshKeyCredential(source, source == SshKeySource.Stored ? key : null, source == SshKeySource.Agent ? KeyFingerprint : null) };
        return info with { Credential = credential };
    }

    private ConnectionInfo ToConnectionInfoCore(string? password, string company)
    {
        if (Protocol == ConnectionProtocol.Serial)
        {
            var serialInfo = QuickConnect.CreateSerial(Serial ?? throw new InvalidOperationException("Impostazioni della porta seriale mancanti."), Username, password);
            return serialInfo with { Name = Name, Company = company };
        }

        var (target, url, error) = QuickConnect.ParseAddress(Protocol, Address, Port?.ToString(CultureInfo.InvariantCulture));
        if (target is null)
        {
            throw new InvalidOperationException(error ?? "Indirizzo non valido.");
        }

        return QuickConnect.Create(Protocol, target, url, Username, password) with { Name = Name, Company = company };
    }
}

/// <summary>
/// Albero delle connessioni locali: cartelle e connessioni, immutabile (ogni modifica restituisce un nuovo
/// albero, che poi si salva). Le regole sono qui, così valgono sia per il file letto sia per le modifiche.
/// </summary>
public sealed record LocalConnectionBook(IReadOnlyList<LocalFolder> Folders, IReadOnlyList<LocalConnection> Connections)
{
    public const int MaxName = 120;
    public const int MaxNotes = 4000;
    public const int MaxItems = 20_000;
    public const int MaxDepth = 16;
    public const string RootName = "Connessioni locali";

    public static LocalConnectionBook Empty { get; } = new([], []);

    public static string? CheckName(string? name)
    {
        var text = name?.Trim() ?? "";
        if (text.Length == 0)
        {
            return "Scrivi un nome.";
        }

        if (text.Length > MaxName)
        {
            return $"Il nome è troppo lungo (al massimo {MaxName} caratteri).";
        }

        return text.Any(char.IsControl) ? "Il nome contiene caratteri non validi." : null;
    }

    public LocalFolder? Folder(Guid? id) => id is { } value ? Folders.FirstOrDefault(f => f.Id == value) : null;

    public LocalConnection? Connection(Guid id) => Connections.FirstOrDefault(c => c.Id == id);

    public IEnumerable<LocalFolder> SubFolders(Guid? parent) =>
        Folders.Where(f => f.ParentId == parent).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase);

    public IEnumerable<LocalConnection> ConnectionsIn(Guid? folder) =>
        Connections.Where(c => c.FolderId == folder).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Percorso della cartella ("Clienti / Sede"), o il nome della radice.</summary>
    public string PathOf(Guid? folder)
    {
        var names = new List<string>();
        for (var current = Folder(folder); current is not null && names.Count <= MaxDepth; current = Folder(current.ParentId))
        {
            names.Add(current.Name);
        }

        names.Reverse();
        return names.Count == 0 ? RootName : string.Join(" / ", names);
    }

    /// <summary>Tutte le cartelle, con il percorso, nell'ordine dell'albero (per scegliere dove salvare).</summary>
    public IReadOnlyList<(LocalFolder Folder, string Path, int Depth)> FlattenFolders()
    {
        var result = new List<(LocalFolder, string, int)>();
        void Walk(Guid? parent, int depth)
        {
            foreach (var folder in SubFolders(parent))
            {
                result.Add((folder, PathOf(folder.Id), depth));
                if (depth < MaxDepth)
                {
                    Walk(folder.Id, depth + 1);
                }
            }
        }

        Walk(null, 0);
        return result;
    }

    /// <summary>Aggiunge o sostituisce una connessione (stesso Id).</summary>
    public LocalConnectionBook Save(LocalConnection connection)
    {
        if (connection.Validate() is { } error)
        {
            throw new ArgumentException(error, nameof(connection));
        }

        if (connection.FolderId is { } folder && Folder(folder) is null)
        {
            throw new ArgumentException("La cartella non esiste più.", nameof(connection));
        }

        var existing = Connections.Any(c => c.Id == connection.Id);
        if (!existing && Count >= MaxItems)
        {
            throw new ArgumentException("Troppe connessioni salvate.", nameof(connection));
        }

        var saved = connection with { Name = connection.Name.Trim(), Address = connection.Address.Trim() };
        return this with { Connections = existing ? [.. Connections.Select(c => c.Id == saved.Id ? saved : c)] : [.. Connections, saved] };
    }

    public LocalConnectionBook SaveFolder(LocalFolder folder)
    {
        if (CheckName(folder.Name) is { } error)
        {
            throw new ArgumentException(error, nameof(folder));
        }

        if (folder.ParentId is { } parent && (Folder(parent) is null || IsInside(parent, folder.Id)))
        {
            throw new ArgumentException("Una cartella non può stare dentro sé stessa.", nameof(folder));
        }

        if (Depth(folder.ParentId) >= MaxDepth)
        {
            throw new ArgumentException("Troppi livelli di cartelle.", nameof(folder));
        }

        var existing = Folders.Any(f => f.Id == folder.Id);
        if (!existing && Count >= MaxItems)
        {
            throw new ArgumentException("Troppe cartelle.", nameof(folder));
        }

        var saved = folder with { Name = folder.Name.Trim() };
        return this with { Folders = existing ? [.. Folders.Select(f => f.Id == saved.Id ? saved : f)] : [.. Folders, saved] };
    }

    /// <summary>Sposta una connessione o una cartella (null = radice).</summary>
    public LocalConnectionBook Move(Guid item, Guid? target)
    {
        if (target is { } t && Folder(t) is null)
        {
            throw new ArgumentException("La cartella non esiste più.", nameof(target));
        }

        if (Connection(item) is { } connection)
        {
            return this with { Connections = [.. Connections.Select(c => c.Id == item ? connection with { FolderId = target } : c)] };
        }

        if (Folder(item) is { } folder)
        {
            return SaveFolder(folder with { ParentId = target });
        }

        return this;
    }

    /// <summary>Elimina una connessione, o una cartella con tutto il suo contenuto.</summary>
    public LocalConnectionBook Delete(Guid item)
    {
        if (Connection(item) is not null)
        {
            return this with { Connections = [.. Connections.Where(c => c.Id != item)] };
        }

        var removed = Descendants(item).Append(item).ToHashSet();
        return this with
        {
            Folders = [.. Folders.Where(f => !removed.Contains(f.Id))],
            Connections = [.. Connections.Where(c => c.FolderId is not { } f || !removed.Contains(f))],
        };
    }

    /// <summary>Quante cartelle e connessioni sparirebbero eliminando la cartella.</summary>
    public (int Folders, int Connections) CountInside(Guid folder)
    {
        var inside = Descendants(folder).Append(folder).ToHashSet();
        return (inside.Count - 1, Connections.Count(c => c.FolderId is { } f && inside.Contains(f)));
    }

    /// <summary>Copia della connessione nella stessa cartella, senza password né chiave salvata (si cifrano per la loro connessione).</summary>
    public LocalConnectionBook Duplicate(Guid item, out LocalConnection? copy)
    {
        copy = null;
        if (Connection(item) is not { } source)
        {
            return this;
        }

        var name = source.Name + " (copia)";
        copy = source with { Id = Guid.NewGuid(), Name = name.Length > MaxName ? name[..MaxName] : name, Password = null, PrivateKey = null, LastUsedAt = null };
        return Save(copy);
    }

    /// <summary>Connessioni che contengono il testo nel nome, nell'indirizzo, nell'utente, nelle note o nella cartella.</summary>
    public IReadOnlyList<LocalConnection> Search(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return [.. Connections
            .Where(c => words.All(w =>
                Contains(c.Name, w) || Contains(c.Display, w) || Contains(c.Username, w) || Contains(c.Notes, w)
                || Contains(QuickConnect.Label(c.Protocol), w) || Contains(PathOf(c.FolderId), w)))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// Albero da un file: scarta ciò che non rispetta le regole (con un avviso per il registro) invece di non
    /// aprire niente. Le password non cifrate si scartano sempre.
    /// </summary>
    public static LocalConnectionBook Normalize(LocalConnectionBook? book, string protectedPrefix, ICollection<string> warnings) =>
        Normalize(book, [protectedPrefix], warnings);

    /// <param name="protectedPrefixes">Prefissi delle password cifrate accettate (vuoto: nessuna password).</param>
    public static LocalConnectionBook Normalize(LocalConnectionBook? book, IReadOnlyCollection<string> protectedPrefixes, ICollection<string> warnings)
    {
        if (book is null)
        {
            return Empty;
        }

        var folders = new Dictionary<Guid, LocalFolder>();
        foreach (var folder in book.Folders ?? [])
        {
            if (folder is null || folder.Id == Guid.Empty || folders.ContainsKey(folder.Id) || CheckName(folder.Name) is not null)
            {
                warnings.Add("Cartella non valida scartata.");
                continue;
            }

            if (folders.Count >= MaxItems)
            {
                warnings.Add("Troppe cartelle: le ultime sono state scartate.");
                break;
            }

            folders[folder.Id] = folder with { Name = folder.Name.Trim() };
        }

        // Genitori mancanti, cicli o livelli eccessivi: la cartella torna alla radice.
        foreach (var folder in folders.Values.ToList())
        {
            var seen = new HashSet<Guid> { folder.Id };
            var parent = folder.ParentId;
            var depth = 0;
            while (parent is { } p && folders.TryGetValue(p, out var up) && seen.Add(p) && depth++ < MaxDepth)
            {
                parent = up.ParentId;
            }

            if (parent is not null)
            {
                warnings.Add($"Cartella \"{folder.Name}\" spostata nella radice.");
                folders[folder.Id] = folder with { ParentId = null };
            }
        }

        var connections = new List<LocalConnection>();
        var ids = new HashSet<Guid>(folders.Keys);
        foreach (var connection in book.Connections ?? [])
        {
            if (connection is null || connection.Id == Guid.Empty || !ids.Add(connection.Id) || connection.Address is null)
            {
                warnings.Add("Connessione non valida scartata.");
                continue;
            }

            if (connections.Count + folders.Count >= MaxItems)
            {
                warnings.Add("Troppe connessioni: le ultime sono state scartate.");
                break;
            }

            var fixedUp = connection;
            if (fixedUp.FolderId is { } f && !folders.ContainsKey(f))
            {
                fixedUp = fixedUp with { FolderId = null };
            }

            if (fixedUp.Password is { Length: > 0 } password && !LocalPasswordCopies.IsValid(password, protectedPrefixes))
            {
                warnings.Add($"\"{fixedUp.Name}\": password non cifrata scartata.");
                fixedUp = fixedUp with { Password = null };
            }

            if (fixedUp.PrivateKey is { Length: > 0 } key && !LocalPasswordCopies.IsValid(key, protectedPrefixes))
            {
                warnings.Add($"\"{fixedUp.Name}\": chiave SSH non cifrata scartata.");
                fixedUp = fixedUp with { PrivateKey = null };
            }

            if (fixedUp.Validate() is { } error)
            {
                warnings.Add($"\"{fixedUp.Name}\" scartata: {error}");
                continue;
            }

            connections.Add(fixedUp with { Name = fixedUp.Name.Trim(), Address = fixedUp.Address.Trim() });
        }

        return new LocalConnectionBook([.. folders.Values], connections);
    }

    private int Count => Folders.Count + Connections.Count;

    private int Depth(Guid? folder)
    {
        var depth = 0;
        for (var current = Folder(folder); current is not null && depth <= MaxDepth; current = Folder(current.ParentId))
        {
            depth++;
        }

        return depth;
    }

    /// <summary>True se <paramref name="folder"/> è <paramref name="ancestor"/> o sta dentro di essa.</summary>
    private bool IsInside(Guid folder, Guid ancestor)
    {
        var steps = 0;
        for (Guid? current = folder; current is { } c && steps++ <= MaxDepth + 1; current = Folder(c)?.ParentId)
        {
            if (c == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    private IEnumerable<Guid> Descendants(Guid folder)
    {
        var result = new HashSet<Guid>();
        var queue = new Queue<Guid>([folder]);
        while (queue.TryDequeue(out var current))
        {
            foreach (var child in Folders.Where(f => f.ParentId == current))
            {
                if (result.Add(child.Id))
                {
                    queue.Enqueue(child.Id);
                }
            }
        }

        return result;
    }

    private static bool Contains(string? text, string value) => text?.Contains(value, StringComparison.CurrentCultureIgnoreCase) == true;
}

/// <summary>Esito della lettura del file.</summary>
/// <param name="ReadOnly">File di una versione più recente del Launcher: si mostra ma non si sovrascrive.</param>
public sealed record LocalLoadResult(LocalConnectionBook Book, IReadOnlyList<string> Warnings, bool ReadOnly = false, string? Problem = null);

/// <summary>
/// File delle connessioni locali (JSON leggibile): cartelle e connessioni, password solo cifrate. Si scrive
/// su un file temporaneo e poi si sostituisce, tenendo la copia precedente (.bak): un'interruzione a metà
/// non lascia mai un file rotto. Un file illeggibile non si sovrascrive: si mette da parte e si riparte
/// dalla copia.
/// </summary>
public static class LocalConnectionFile
{
    public const string FormatName = "hudu-launcher-connections";

    /// <summary>
    /// Versione più recente che questo Launcher sa leggere e scrivere. La 2 aggiunge l'accesso con chiave SSH:
    /// si scrive solo se qualche connessione lo usa, così i Launcher precedenti (che lo perderebbero
    /// salvando) aprono quel file in sola lettura e gli altri file restano come prima.
    /// </summary>
    public const int Version = 2;
    public const long MaxBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 16,
    };

    private sealed record FileContent(string Format, int Version, IReadOnlyList<LocalFolder>? Folders, IReadOnlyList<LocalConnection>? Connections);

    public static string Serialize(LocalConnectionBook book) =>
        JsonSerializer.Serialize(new FileContent(FormatName, book.Connections.Any(c => c.KeySource is not null) ? Version : 1, book.Folders, book.Connections), Json);

    public static LocalLoadResult Parse(string text, string protectedPrefix) => Parse(text, [protectedPrefix]);

    /// <summary>Legge il testo; eccezione <see cref="JsonException"/> se non è un file delle connessioni.</summary>
    public static LocalLoadResult Parse(string text, IReadOnlyCollection<string> protectedPrefix)
    {
        var content = JsonSerializer.Deserialize<FileContent>(text, Json) ?? throw new JsonException("File vuoto.");
        if (content.Format != FormatName)
        {
            throw new JsonException("Non è un file delle connessioni del Launcher.");
        }

        var warnings = new List<string>();
        var book = LocalConnectionBook.Normalize(new LocalConnectionBook(content.Folders ?? [], content.Connections ?? []), protectedPrefix, warnings);
        return content.Version > Version
            ? new LocalLoadResult(book, warnings, ReadOnly: true, Problem: "Il file delle connessioni è di una versione più recente: aggiorna il Launcher per modificarlo.")
            : new LocalLoadResult(book, warnings);
    }

    public static LocalLoadResult Load(string path, string protectedPrefix) => Load(path, [protectedPrefix]);

    public static LocalLoadResult Load(string path, IReadOnlyCollection<string> protectedPrefix)
    {
        if (!File.Exists(path))
        {
            // Il file principale manca (prima volta, o un salvataggio interrotto prima dello scambio): si
            // prova la copia.
            return File.Exists(path + ".bak") ? LoadBackup(path, protectedPrefix, null) : new LocalLoadResult(LocalConnectionBook.Empty, []);
        }

        try
        {
            return Parse(ReadLimited(path), protectedPrefix);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidDataException)
        {
            // File rovinato: si mette da parte (mai cancellato) e si riparte dalla copia precedente.
            var aside = path + ".illeggibile-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            File.Move(path, aside, overwrite: false);
            return LoadBackup(path, protectedPrefix, $"Il file delle connessioni era illeggibile ({ex.Message}): è stato messo da parte come {Path.GetFileName(aside)}.");
        }
    }

    /// <summary>Salva e restituisce l'impronta di ciò che ha scritto (vedi <see cref="Fingerprint"/>).</summary>
    public static string Save(string path, LocalConnectionBook book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(Serialize(book));
        File.WriteAllBytes(temp, bytes);
        if (File.Exists(path))
        {
            File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }

        return Hash(bytes);
    }

    /// <summary>
    /// Impronta (SHA-256) del file com'è adesso, o null se non c'è: se non è quella dell'ultima lettura o
    /// dell'ultimo salvataggio, il file l'ha cambiato qualcun altro (un altro PC con OneDrive).
    /// </summary>
    public static string? Fingerprint(string path)
    {
        try
        {
            return File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rilettura del file cambiato da fuori, senza effetti: null (e nessun file spostato) se adesso non si
    /// legge o manca, per esempio mentre la sincronizzazione lo sta scrivendo. Si riprova più tardi.
    /// </summary>
    public static LocalLoadResult? TryRead(string path, IReadOnlyCollection<string> protectedPrefix, out string? fingerprint)
    {
        fingerprint = null;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxBytes)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            var result = Parse(Encoding.UTF8.GetString(bytes), protectedPrefix);
            fingerprint = Hash(bytes);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static LocalLoadResult LoadBackup(string path, IReadOnlyCollection<string> protectedPrefix, string? problem)
    {
        var backup = path + ".bak";
        if (!File.Exists(backup))
        {
            return new LocalLoadResult(LocalConnectionBook.Empty, [], Problem: problem);
        }

        try
        {
            var result = Parse(ReadLimited(backup), protectedPrefix);
            return result with { Problem = problem is null ? "Recuperate le connessioni dalla copia di sicurezza." : problem + " Recuperate le connessioni dalla copia di sicurezza." };
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidDataException)
        {
            return new LocalLoadResult(LocalConnectionBook.Empty, [], Problem: (problem ?? "") + " Anche la copia di sicurezza è illeggibile.");
        }
    }

    private static string ReadLimited(string path) =>
        new FileInfo(path).Length > MaxBytes ? throw new InvalidDataException("file troppo grande") : File.ReadAllText(path);
}
