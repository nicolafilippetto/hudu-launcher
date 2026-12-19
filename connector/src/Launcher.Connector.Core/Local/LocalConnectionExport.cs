using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Connector.Core.Local;

/// <summary>Errore da mostrare al tecnico durante esportazione o importazione.</summary>
public sealed class LocalExportException(string message, bool wrongPassphrase = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Frase sbagliata o file alterato: si può riprovare, o importare senza password.</summary>
    public bool WrongPassphrase { get; } = wrongPassphrase;
}

/// <summary>
/// Contenuto di un file esportato, già controllato. Password e chiavi SSH (testo di
/// <see cref="Ssh.SshKeyMaterial.Serialize"/>) sono in chiaro: solo in memoria, per cifrarle di nuovo.
/// </summary>
public sealed record LocalExportContent(LocalConnectionBook Book, IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyDictionary<Guid, string>? Keys = null)
{
    public IReadOnlyDictionary<Guid, string> Keys { get; init; } = Keys ?? new Dictionary<Guid, string>();
}

/// <summary>Esito dell'importazione: le connessioni nuove (senza segreti) e password e chiavi da cifrare per le connessioni nuove.</summary>
public sealed record LocalImportResult(LocalConnectionBook Book, Guid ContainerId, int Folders, int Connections, IReadOnlyDictionary<Guid, string> Passwords, IReadOnlyDictionary<Guid, string>? Keys = null)
{
    public IReadOnlyDictionary<Guid, string> Keys { get; init; } = Keys ?? new Dictionary<Guid, string>();
}

/// <summary>
/// Esportazione delle connessioni locali, per portarle su un altro PC o darle a un collega. Senza password il
/// file è JSON leggibile. Con le password, TUTTO il contenuto (cartelle, indirizzi e password) è cifrato con
/// AES-256-GCM, con una chiave derivata dalla frase scelta all'esportazione (PBKDF2-SHA256, 600.000 passaggi,
/// sale casuale): senza la frase il file non rivela niente, e chi lo modifica (ad esempio per mandare una
/// password a un altro indirizzo) lo rende illeggibile. All'importazione ogni elemento riceve un Id nuovo e
/// le password si cifrano di nuovo come quelle del PC (Windows o portale). Le chiavi SSH importate nelle
/// connessioni viaggiano come le password: solo nel file cifrato.
/// </summary>
public static class LocalConnectionExport
{
    public const string FormatName = "hudu-launcher-connections-export";
    public const int Version = 1;
    public const string Extension = ".hlconn";
    public const int MinPassphrase = 12;
    public const int Iterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 5_000_000;
    public const int MaxPassword = 1024;
    public const long MaxBytes = LocalConnectionFile.MaxBytes;

    private const string Kdf = "pbkdf2-sha256";
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 16,
    };

    private sealed record Envelope(
        string Format,
        int Version,
        bool Encrypted,
        IReadOnlyList<LocalFolder>? Folders = null,
        IReadOnlyList<LocalConnection>? Connections = null,
        string? Kdf = null,
        int? Iterations = null,
        string? Salt = null,
        string? Nonce = null,
        string? Data = null);

    private sealed record Payload(
        IReadOnlyList<LocalFolder>? Folders,
        IReadOnlyList<LocalConnection>? Connections,
        IReadOnlyDictionary<Guid, string>? Passwords,
        IReadOnlyDictionary<Guid, string>? Keys = null);

    /// <summary>La cartella con tutto il suo contenuto, che diventa la radice; null = tutto l'albero.</summary>
    public static LocalConnectionBook Select(LocalConnectionBook book, Guid? folder)
    {
        if (folder is not { } root)
        {
            return book;
        }

        if (book.Folder(root) is not { } top)
        {
            throw new LocalExportException("La cartella non esiste più.");
        }

        var inside = new HashSet<Guid> { root };
        var queue = new Queue<Guid>([root]);
        while (queue.TryDequeue(out var current))
        {
            foreach (var child in book.Folders.Where(f => f.ParentId == current && inside.Add(f.Id)))
            {
                queue.Enqueue(child.Id);
            }
        }

        return new LocalConnectionBook(
            [.. book.Folders.Where(f => inside.Contains(f.Id)).Select(f => f.Id == root ? top with { ParentId = null } : f)],
            [.. book.Connections.Where(c => c.FolderId is { } f && inside.Contains(f))]);
    }

    /// <summary>
    /// Testo del file. Senza <paramref name="passwords"/> password e chiavi non escono; con le password serve
    /// <paramref name="passphrase"/> (almeno <see cref="MinPassphrase"/> caratteri) e tutto viene cifrato,
    /// comprese le chiavi SSH in <paramref name="keys"/> (testo di <see cref="Ssh.SshKeyMaterial.Serialize"/>).
    /// </summary>
    public static string Create(LocalConnectionBook book, IReadOnlyDictionary<Guid, string>? passwords = null, string? passphrase = null,
        int iterations = Iterations, IReadOnlyDictionary<Guid, string>? keys = null)
    {
        // Mai i segreti cifrati del PC (inutili altrove) né quando si è usata una connessione.
        var folders = book.Folders;
        var connections = book.Connections.Select(c => c with { Password = null, PrivateKey = null, LastUsedAt = null }).ToList();
        if (passwords is null)
        {
            return JsonSerializer.Serialize(new Envelope(FormatName, Version, false, folders, connections), Json);
        }

        if (CheckPassphrase(passphrase) is { } error)
        {
            throw new LocalExportException(error);
        }

        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations));
        }

        var ids = connections.Select(c => c.Id).ToHashSet();
        var included = passwords.Where(p => ids.Contains(p.Key) && !string.IsNullOrEmpty(p.Value) && p.Value.Length <= MaxPassword).ToDictionary();
        var storedKeys = connections.Where(c => c.KeySource == Ssh.SshKeySource.Stored).Select(c => c.Id).ToHashSet();
        var includedKeys = (keys ?? new Dictionary<Guid, string>()).Where(k => storedKeys.Contains(k.Key) && Ssh.SshKeyMaterial.Parse(k.Value) is not null).ToDictionary();
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Payload(folders, connections, included, includedKeys.Count > 0 ? includedKeys : null), Json);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var data = new byte[plain.Length + TagSize];
        var key = DeriveKey(passphrase!, salt, iterations);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), Associated(iterations));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        return JsonSerializer.Serialize(
            new Envelope(FormatName, Version, true, Kdf: Kdf, Iterations: iterations, Salt: Convert.ToBase64String(salt), Nonce: Convert.ToBase64String(nonce), Data: Convert.ToBase64String(data)),
            Json);
    }

    /// <summary>Errore della frase, o null se va bene.</summary>
    public static string? CheckPassphrase(string? passphrase) =>
        passphrase is null || passphrase.Length < MinPassphrase ? $"La frase deve avere almeno {MinPassphrase} caratteri."
        : passphrase.Length > 1024 ? "La frase è troppo lunga."
        : null;

    /// <summary>True se il file contiene password (e serve la frase per aprirlo).</summary>
    public static bool IsEncrypted(string text) => ReadEnvelope(text).Encrypted;

    /// <summary>
    /// Apre il file. Un file con password è cifrato per intero: senza la frase giusta non si legge niente
    /// (eccezione con <see cref="LocalExportException.WrongPassphrase"/>).
    /// </summary>
    public static LocalExportContent Open(string text, string? passphrase, ICollection<string> warnings)
    {
        var envelope = ReadEnvelope(text);
        if (!envelope.Encrypted)
        {
            var book = LocalConnectionBook.Normalize(new LocalConnectionBook(envelope.Folders ?? [], envelope.Connections ?? []), [], warnings);
            return new LocalExportContent(book, new Dictionary<Guid, string>());
        }

        if (envelope.Kdf != Kdf || envelope.Iterations is not ({ } iterations and >= MinIterations and <= MaxIterations))
        {
            throw new LocalExportException("Il file usa una cifratura che questo Launcher non conosce.");
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            throw new LocalExportException("Il file è protetto: scrivi la frase scelta all'esportazione.", wrongPassphrase: true);
        }

        byte[] salt, nonce, data;
        try
        {
            salt = Convert.FromBase64String(envelope.Salt ?? "");
            nonce = Convert.FromBase64String(envelope.Nonce ?? "");
            data = Convert.FromBase64String(envelope.Data ?? "");
        }
        catch (FormatException ex)
        {
            throw new LocalExportException("Il file è rovinato.", inner: ex);
        }

        if (salt.Length != SaltSize || nonce.Length != NonceSize || data.Length < TagSize)
        {
            throw new LocalExportException("Il file è rovinato.");
        }

        var plain = new byte[data.Length - TagSize];
        var key = DeriveKey(passphrase, salt, iterations);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain, Associated(iterations));
            var payload = JsonSerializer.Deserialize<Payload>(plain, Json) ?? throw new LocalExportException("Il file è vuoto.");
            var book = LocalConnectionBook.Normalize(new LocalConnectionBook(payload.Folders ?? [], payload.Connections ?? []), [], warnings);
            var ids = book.Connections.Select(c => c.Id).ToHashSet();
            var passwords = (payload.Passwords ?? new Dictionary<Guid, string>())
                .Where(p => ids.Contains(p.Key) && !string.IsNullOrEmpty(p.Value) && p.Value.Length <= MaxPassword)
                .ToDictionary();
            var storedKeys = book.Connections.Where(c => c.KeySource == Ssh.SshKeySource.Stored).Select(c => c.Id).ToHashSet();
            var keys = (payload.Keys ?? new Dictionary<Guid, string>())
                .Where(k => storedKeys.Contains(k.Key) && Ssh.SshKeyMaterial.Parse(k.Value) is not null)
                .ToDictionary();
            return new LocalExportContent(book, passwords, keys);
        }
        catch (CryptographicException ex)
        {
            throw new LocalExportException("Frase sbagliata, oppure il file è stato modificato.", wrongPassphrase: true, inner: ex);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            throw new LocalExportException("Il contenuto del file non è valido.", inner: ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// Aggiunge il contenuto in una cartella nuova nella radice, con Id nuovi per tutto: niente sovrascrive
    /// le connessioni che ci sono già. Le password tornano a parte, per le connessioni nuove: le cifra chi
    /// importa, con la protezione del PC.
    /// </summary>
    public static LocalImportResult Import(LocalConnectionBook target, LocalExportContent content, string containerName)
    {
        var imported = content.Book;
        if (target.Folders.Count + target.Connections.Count + imported.Folders.Count + imported.Connections.Count + 1 > LocalConnectionBook.MaxItems)
        {
            throw new LocalExportException("Troppe connessioni: l'importazione supererebbe il limite.");
        }

        // La cartella contenitore aggiunge un livello: ciò che andrebbe troppo in fondo resta al suo primo livello.
        var name = containerName.Trim();
        var container = new LocalFolder(Guid.NewGuid(), name.Length > LocalConnectionBook.MaxName ? name[..LocalConnectionBook.MaxName] : name);
        var map = imported.Folders.ToDictionary(f => f.Id, _ => Guid.NewGuid());
        var depthOf = new Dictionary<Guid, int>();
        int Depth(LocalFolder folder)
        {
            if (depthOf.TryGetValue(folder.Id, out var known))
            {
                return known;
            }

            var depth = 1;
            for (var parent = imported.Folder(folder.ParentId); parent is not null && depth <= LocalConnectionBook.MaxDepth; parent = imported.Folder(parent.ParentId))
            {
                depth++;
            }

            return depthOf[folder.Id] = depth;
        }

        var folders = imported.Folders.Select(f => f with
        {
            Id = map[f.Id],
            ParentId = f.ParentId is { } p && map.TryGetValue(p, out var mapped) && Depth(f) < LocalConnectionBook.MaxDepth ? mapped : container.Id,
        }).ToList();
        var passwords = new Dictionary<Guid, string>();
        var keys = new Dictionary<Guid, string>();
        var connections = new List<LocalConnection>();
        foreach (var connection in imported.Connections)
        {
            var id = Guid.NewGuid();
            if (content.Passwords.TryGetValue(connection.Id, out var password))
            {
                passwords[id] = password;
            }

            if (content.Keys.TryGetValue(connection.Id, out var key))
            {
                keys[id] = key;
            }

            connections.Add(connection with
            {
                Id = id,
                FolderId = connection.FolderId is { } f && map.TryGetValue(f, out var mapped) ? mapped : container.Id,
                Password = null,
                PrivateKey = null,
                LastUsedAt = null,
            });
        }

        var book = target with { Folders = [.. target.Folders, container, .. folders], Connections = [.. target.Connections, .. connections] };
        return new LocalImportResult(book, container.Id, folders.Count, connections.Count, passwords, keys);
    }

    /// <summary>
    /// Aggiunge all'albero gli elementi importati (calcolati su un albero vuoto, con Id nuovi), rispettando il
    /// limite: si usa sull'albero com'è al momento del salvataggio, anche se nel frattempo è cambiato.
    /// </summary>
    public static LocalConnectionBook AddTo(LocalConnectionBook target, LocalConnectionBook imported)
    {
        if (target.Folders.Count + target.Connections.Count + imported.Folders.Count + imported.Connections.Count > LocalConnectionBook.MaxItems)
        {
            throw new LocalExportException("Troppe connessioni: l'importazione supererebbe il limite.");
        }

        var ids = target.Folders.Select(f => f.Id).Concat(target.Connections.Select(c => c.Id)).ToHashSet();
        if (imported.Folders.Any(f => ids.Contains(f.Id)) || imported.Connections.Any(c => ids.Contains(c.Id)))
        {
            throw new LocalExportException("Elementi già presenti: importazione annullata.");
        }

        return target with { Folders = [.. target.Folders, .. imported.Folders], Connections = [.. target.Connections, .. imported.Connections] };
    }

    /// <summary>Nome della cartella in cui finisce un'importazione.</summary>
    public static string ContainerName(DateTime now) => "Importate " + now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);

    private static Envelope ReadEnvelope(string text)
    {
        if (text.Length > MaxBytes)
        {
            throw new LocalExportException("Il file è troppo grande.");
        }

        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(text, Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            throw new LocalExportException("Non è un file di connessioni esportate dal Launcher.", inner: ex);
        }

        if (envelope is null || envelope.Format != FormatName)
        {
            throw new LocalExportException("Non è un file di connessioni esportate dal Launcher.");
        }

        return envelope.Version > Version
            ? throw new LocalExportException("Il file è di una versione più recente del Launcher: aggiornalo per importarlo.")
            : envelope;
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations)
    {
        var secret = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static byte[] Associated(int iterations) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{FormatName}|{Version}|{Kdf}|{iterations}"));
}
