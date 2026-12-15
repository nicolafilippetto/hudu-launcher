using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Connector.Core;

/// <summary>Copia del tecnico di una credenziale personale: l'unico posto dove stanno password e segreto OTP.</summary>
public sealed record PersonalSecret(int Id, string Name, string? Username, string? Password, string? OtpSecret, DateTimeOffset SavedAt)
{
    public bool HasOtp => !string.IsNullOrWhiteSpace(OtpSecret);

    /// <summary>Utente e password per la sessione; per le pagine web anche il codice OTP del momento.</summary>
    public CredentialInfo ToCredential(DateTimeOffset now)
    {
        var otp = Totp.Compute(OtpSecret, now);
        return new CredentialInfo(Username, Password, otp?.Code, otp?.SecondsLeft);
    }
}

/// <summary>Copia delle preferenze del Launcher (registro dell'utente e host SSH conosciuti), per un PC nuovo.</summary>
public sealed record VaultBackup(IReadOnlyDictionary<string, string> Settings, string? KnownHosts, DateTimeOffset SavedAt);

/// <summary>Contenuto della cassaforte, cifrato per intero.</summary>
public sealed record VaultContent(IReadOnlyList<PersonalSecret> Credentials, VaultBackup? Backup = null, DateTimeOffset? LastSyncAt = null)
{
    public static VaultContent Empty { get; } = new([]);

    public PersonalSecret? Find(int id) => Credentials.FirstOrDefault(c => c.Id == id);

    /// <summary>Aggiunge o sostituisce una credenziale.</summary>
    public VaultContent With(PersonalSecret secret) =>
        this with { Credentials = [.. Credentials.Where(c => c.Id != secret.Id), secret] };

    public VaultContent Without(IEnumerable<int> ids)
    {
        var remove = ids.ToHashSet();
        return this with { Credentials = [.. Credentials.Where(c => !remove.Contains(c.Id))] };
    }

    /// <summary>Nomi aggiornati dal portale (rinominate da un amministratore).</summary>
    public VaultContent Renamed(IEnumerable<PersonalSyncName> names)
    {
        var map = names.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First().Name);
        return this with { Credentials = [.. Credentials.Select(c => map.TryGetValue(c.Id, out var name) && name.Length > 0 ? c with { Name = name } : c)] };
    }
}

public sealed class VaultException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Cassaforte delle credenziali personali: un file nei Documenti del tecnico, cifrato con AES-256-GCM.
/// La chiave non è sul PC: la dà il portale solo al Launcher con un token Microsoft 365 valido dell'utente,
/// e resta in memoria solo durante l'uso. Un infostealer che copia il file non può aprirlo; DPAPI non
/// basterebbe, perché qualunque programma dell'utente può chiedere a Windows di decifrare.
/// L'identificativo della cassaforte entra nei dati autenticati: il file di un altro utente non si apre.
/// </summary>
public static class PersonalVaultFile
{
    public const string FormatName = "hudu-launcher-vault";
    public const int FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Documenti\Hudu Launcher\credenziali-personali.hlvault (segue il tecnico se i Documenti sono in OneDrive).</summary>
    public static string DefaultPath(string documents) => Path.Combine(documents, "Hudu Launcher", "credenziali-personali.hlvault");

    private sealed record Envelope(
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("vaultId")] string VaultId,
        [property: JsonPropertyName("nonce")] string Nonce,
        [property: JsonPropertyName("tag")] string Tag,
        [property: JsonPropertyName("data")] string Data);

    private static byte[] AssociatedData(string vaultId) => Encoding.UTF8.GetBytes($"{FormatName}/{FormatVersion}/{vaultId}");

    public static byte[] Encrypt(VaultContent content, string vaultId, byte[] key)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, 32);
        var plain = JsonSerializer.SerializeToUtf8Bytes(content, Json);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Encrypt(nonce, plain, cipher, tag, AssociatedData(vaultId));
            }

            return JsonSerializer.SerializeToUtf8Bytes(new Envelope(FormatName, FormatVersion, vaultId,
                Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(cipher)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static VaultContent Decrypt(byte[] file, string vaultId, byte[] key)
    {
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(file);
        }
        catch (JsonException ex)
        {
            throw new VaultException("Il file delle credenziali personali è danneggiato.", ex);
        }

        if (envelope is not { Format: FormatName, Version: FormatVersion })
        {
            throw new VaultException("Il file delle credenziali personali non è leggibile da questa versione del Launcher.");
        }

        if (!string.Equals(envelope.VaultId, vaultId, StringComparison.Ordinal))
        {
            throw new VaultException("Il file delle credenziali personali appartiene a un altro utente.");
        }

        byte[] plain = [];
        try
        {
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var cipher = Convert.FromBase64String(envelope.Data);
            plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain, AssociatedData(vaultId));
            }

            return JsonSerializer.Deserialize<VaultContent>(plain, Json) ?? VaultContent.Empty;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            throw new VaultException("Il file delle credenziali personali è danneggiato o cifrato con un'altra chiave.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Contenuto del file; vuoto se non esiste ancora.</summary>
    public static VaultContent Load(string path, string vaultId, byte[] key) =>
        File.Exists(path) ? Decrypt(File.ReadAllBytes(path), vaultId, key) : VaultContent.Empty;

    /// <summary>Scrittura atomica: un file temporaneo accanto, poi la sostituzione (mai un file a metà).</summary>
    public static void Save(string path, VaultContent content, string vaultId, byte[] key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, Encrypt(content, vaultId, key));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// File non leggibile (danneggiato, di un altro utente o di una chiave non più valida): si mette da parte
    /// con la data, non si cancella mai. Restituisce il nuovo nome.
    /// </summary>
    public static string SetAside(string path, DateTimeOffset now)
    {
        var aside = Path.Combine(Path.GetDirectoryName(path)!,
            $"{Path.GetFileNameWithoutExtension(path)}.non-leggibile-{now:yyyyMMdd-HHmmss}{Path.GetExtension(path)}");
        File.Move(path, aside, overwrite: false);
        return aside;
    }
}
