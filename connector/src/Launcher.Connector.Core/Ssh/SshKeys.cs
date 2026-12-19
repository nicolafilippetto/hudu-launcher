using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Launcher.Connector.Core.Ssh;

/// <summary>Da dove viene la chiave dell'accesso SSH.</summary>
public enum SshKeySource
{
    /// <summary>Chiave importata nella connessione, salvata cifrata come le password.</summary>
    Stored,

    /// <summary>Agent SSH di Windows (OpenSSH, 1Password, Bitwarden, KeePassXC…): la chiave resta lì.</summary>
    Agent,

    /// <summary>File di chiave sul disco, letto a ogni collegamento senza farne copie (connessione rapida).</summary>
    File,
}

/// <summary>
/// Chiave privata in chiaro, solo in memoria per il tempo della connessione o dell'esportazione cifrata.
/// <see cref="ToString"/> non mostra niente: non finisce nei registri per sbaglio.
/// </summary>
public sealed record SshKeyMaterial(string PrivateKey, string? Passphrase)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Testo da cifrare (chiave e passphrase insieme).</summary>
    public string Serialize() => JsonSerializer.Serialize(new Stored(PrivateKey, string.IsNullOrEmpty(Passphrase) ? null : Passphrase), Json);

    /// <summary>La chiave da un testo di <see cref="Serialize"/>, o null se non è valido.</summary>
    public static SshKeyMaterial? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > SshKeys.MaxKeyText * 2)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Stored>(text, Json) is { Key: { Length: > 0 and <= SshKeys.MaxKeyText } key } stored
                ? new SshKeyMaterial(key, string.IsNullOrEmpty(stored.Passphrase) ? null : stored.Passphrase)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public override string ToString() => "SshKeyMaterial { (nascosta) }";

    private sealed record Stored(string Key, string? Passphrase);
}

/// <summary>
/// Chiave per l'accesso di una connessione: quella salvata o del portale (<paramref name="Material"/>,
/// decifrata solo al collegamento), l'agent con l'impronta della chiave da usare (null: tutte quelle
/// dell'agent, in ordine), oppure un file sul disco (<paramref name="FilePath"/>, con la sua passphrase).
/// </summary>
public sealed record SshKeyCredential(
    SshKeySource Source,
    SshKeyMaterial? Material = null,
    string? AgentFingerprint = null,
    string? FilePath = null,
    string? FilePassphrase = null)
{
    public override string ToString() => $"SshKeyCredential {{ Source = {Source}, AgentFingerprint = {AgentFingerprint}, FilePath = {FilePath} }}";
}

/// <summary>Descrizione pubblica di una chiave: tipo, impronta SHA256 (come OpenSSH) ed eventuale commento.</summary>
public sealed record SshKeyInfo(string Type, string Fingerprint, string? Comment)
{
    /// <summary>"ED25519 SHA256:… (commento)".</summary>
    public string Display => string.IsNullOrWhiteSpace(Comment) ? $"{Type} {Fingerprint}" : $"{Type} {Fingerprint} ({Comment.Trim()})";
}

/// <summary>Chiave non valida o non apribile, con un messaggio per il tecnico.</summary>
public sealed class SshKeyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Lettura delle chiavi private (OpenSSH, PEM, PuTTY .ppk) e impronte.</summary>
public static class SshKeys
{
    /// <summary>Lunghezza massima del testo di una chiave (una RSA 8192 in PEM sta sotto i 7 KB).</summary>
    public const int MaxKeyText = 32 * 1024;

    /// <summary>Lunghezza massima della passphrase.</summary>
    public const int MaxPassphrase = 1024;

    /// <summary>
    /// Controlla la chiave e ne restituisce tipo e impronta; <see cref="SshKeyException"/> se non si apre
    /// (formato sconosciuto, passphrase mancante o sbagliata).
    /// </summary>
    public static SshKeyInfo Inspect(SshKeyMaterial material)
    {
        using var file = Open(material);
        var algorithm = file.HostKeyAlgorithms.FirstOrDefault() ?? throw new SshKeyException("La chiave non contiene una chiave privata utilizzabile.");
        return Describe(algorithm.Data, file.Key.Comment, file.Key.KeyLength);
    }

    /// <summary>La chiave aperta per SSH.NET (da eliminare con Dispose dopo l'uso).</summary>
    public static PrivateKeyFile Open(SshKeyMaterial material)
    {
        if (material.PrivateKey.Length is 0 or > MaxKeyText)
        {
            throw new SshKeyException("Il file non è una chiave privata SSH.");
        }

        if (material.Passphrase is { Length: > MaxPassphrase })
        {
            throw new SshKeyException("La passphrase è troppo lunga.");
        }

        if (material.PrivateKey.Contains("PUBLIC KEY", StringComparison.Ordinal) || material.PrivateKey.TrimStart().StartsWith("ssh-", StringComparison.Ordinal))
        {
            throw new SshKeyException("Questa è la chiave pubblica: serve il file della chiave privata.");
        }

        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(material.PrivateKey.Replace("\r\n", "\n", StringComparison.Ordinal)));
            return string.IsNullOrEmpty(material.Passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, material.Passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SshKeyException("La chiave è protetta: scrivi la passphrase.", ex);
        }
        catch (Exception ex) when (ex is not (SshKeyException or OutOfMemoryException))
        {
            // Le librerie di crittografia usano eccezioni diverse per lo stesso problema (formato o passphrase):
            // per il tecnico conta solo che la chiave non si apre.
            if (string.IsNullOrEmpty(material.Passphrase) && LooksEncrypted(material.PrivateKey))
            {
                throw new SshKeyException("La chiave è protetta: scrivi la passphrase.", ex);
            }

            throw new SshKeyException(string.IsNullOrEmpty(material.Passphrase)
                ? "Chiave non riconosciuta: servono i formati OpenSSH, PEM o PuTTY (.ppk)."
                : "Passphrase sbagliata, oppure formato della chiave non riconosciuto.", ex);
        }
    }

    /// <summary>
    /// Chiave allegata a una credenziale del portale, pronta per l'accesso: se è protetta, la passphrase è la
    /// password della credenziale. Null se non si apre (formato sconosciuto o passphrase diversa).
    /// </summary>
    public static (SshKeyMaterial Material, SshKeyInfo Info)? FromPortal(string privateKey, string? password)
    {
        var material = new SshKeyMaterial(privateKey, LooksEncrypted(privateKey) && !string.IsNullOrEmpty(password) ? password : null);
        try
        {
            return (material, Inspect(material));
        }
        catch (SshKeyException)
        {
            return null;
        }
    }

    /// <summary>True se il testo è una chiave cifrata (PEM con ENCRYPTED, PuTTY con cifratura, OpenSSH con KDF).</summary>
    public static bool LooksEncrypted(string text)
    {
        if (text.Contains("ENCRYPTED", StringComparison.Ordinal))
        {
            return true;
        }

        if (text.Contains("Encryption:", StringComparison.Ordinal))
        {
            return !text.Contains("Encryption: none", StringComparison.Ordinal);
        }

        // OpenSSH: dopo "openssh-key-v1\0" il nome del cifrario; "none" se la chiave è in chiaro.
        const string Begin = "-----BEGIN OPENSSH PRIVATE KEY-----";
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        var end = text.IndexOf("-----END", start + Begin.Length, StringComparison.Ordinal);
        var body = string.Concat(text[(start + Begin.Length)..(end < 0 ? text.Length : end)].Where(c => !char.IsWhiteSpace(c)));
        try
        {
            var head = Convert.FromBase64String(body.Length > 64 ? body[..64] : body.PadRight((body.Length + 3) / 4 * 4, '='));
            const int CipherAt = 15;
            if (head.Length < CipherAt + 8)
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(CipherAt));
            return length is > 0 and < 40 && head.Length >= CipherAt + 4 + length
                && Encoding.ASCII.GetString(head, CipherAt + 4, (int)length) != "none";
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Testo di un file di chiave, con un limite di dimensione; <see cref="SshKeyException"/> se non si legge.</summary>
    public static string ReadFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                throw new SshKeyException($"File della chiave non trovato: {path}");
            }

            if (file.Length is 0 or > MaxKeyText)
            {
                throw new SshKeyException("Il file non è una chiave privata SSH.");
            }

            return File.ReadAllText(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new SshKeyException("File della chiave non leggibile: " + ex.Message, ex);
        }
    }

    /// <summary>Impronta come la mostra OpenSSH: "SHA256:" e il Base64 senza "=" finali.</summary>
    public static string Fingerprint(byte[] publicKeyBlob) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKeyBlob)).TrimEnd('=');

    /// <summary>Tipo della chiave dal blob pubblico ("ssh-ed25519", "ssh-rsa"…), o null se il blob non è valido.</summary>
    public static string? KeyType(byte[] publicKeyBlob)
    {
        if (publicKeyBlob.Length < 4)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(publicKeyBlob);
        return length is > 0 and <= 128 && publicKeyBlob.Length >= 4 + length ? Encoding.ASCII.GetString(publicKeyBlob, 4, (int)length) : null;
    }

    /// <summary>Descrizione da mostrare per un blob pubblico.</summary>
    public static SshKeyInfo Describe(byte[] publicKeyBlob, string? comment, int bits = 0)
    {
        var type = KeyType(publicKeyBlob) ?? "?";
        var label = type switch
        {
            "ssh-ed25519" => "ED25519",
            "ssh-rsa" => bits > 0 ? $"RSA {bits}" : "RSA",
            _ when type.StartsWith("ecdsa-sha2-", StringComparison.Ordinal) => "ECDSA",
            _ when type.StartsWith("sk-", StringComparison.Ordinal) => "Chiave hardware",
            _ when type.Contains("-cert-", StringComparison.Ordinal) => "Certificato",
            _ => type,
        };
        return new SshKeyInfo(label, Fingerprint(publicKeyBlob), string.IsNullOrWhiteSpace(comment) ? null : comment.Trim());
    }

    /// <summary>
    /// Le chiavi da provare per l'accesso: la chiave salvata, oppure quelle dell'agent (solo quella con
    /// l'impronta indicata, se c'è). <see cref="SshKeyException"/> o <see cref="SshAgentException"/> con un
    /// messaggio se non ce ne sono.
    /// </summary>
    public static IReadOnlyList<IPrivateKeySource> Sources(SshKeyCredential credential)
    {
        if (credential.Source == SshKeySource.Stored)
        {
            return [Open(credential.Material ?? throw new SshKeyException("La chiave salvata manca: importala di nuovo nella connessione."))];
        }

        if (credential.Source == SshKeySource.File)
        {
            return [Open(new SshKeyMaterial(ReadFile(credential.FilePath ?? ""), credential.FilePassphrase))];
        }

        var agent = SshAgentClient.Default;
        var keys = agent.ListKeys().Where(k => SshAgentKeySource.Supports(k)).ToList();
        if (credential.AgentFingerprint is { Length: > 0 } wanted)
        {
            keys = [.. keys.Where(k => k.Info.Fingerprint == wanted)];
            if (keys.Count == 0)
            {
                throw new SshAgentException("La chiave scelta non è nell'agent SSH: sbloccala nel gestore delle chiavi o scegline un'altra.");
            }
        }
        else if (keys.Count == 0)
        {
            throw new SshAgentException("L'agent SSH non ha chiavi: aggiungine una nel gestore delle chiavi.");
        }

        return [.. keys.Select(k => new SshAgentKeySource(agent, k))];
    }
}
