using System.Security.Cryptography;
using System.Text;

namespace Launcher.Connector.Core.Local;

/// <summary>
/// Password delle connessioni locali cifrate con la chiave che il portale dà al Launcher per le credenziali
/// personali (solo con il token 365 dell'utente): seguono il tecnico su ogni PC e il file da solo non le
/// rivela, nemmeno a un programma dell'utente. Dalla chiave della cassaforte si deriva (HKDF) una chiave
/// diversa, solo per questo uso; identificativo della cassaforte e Id della connessione entrano nei dati
/// autenticati, così il testo cifrato non si sposta su un'altra connessione o su un altro utente.
/// </summary>
public static class PortalSecretCipher
{
    public const string Prefix = "portal1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Purpose = "HuduLauncher.LocalConnections.v1"u8.ToArray();

    public static string Protect(ReadOnlySpan<byte> vaultKey, string vaultId, string secret, string context)
    {
        var key = DeriveKey(vaultKey);
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var output = new byte[NonceSize + TagSize + plain.Length];
            var nonce = output.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize), Associated(vaultId, context));
            return Prefix + Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>La password, o null se il testo non è di questa cassaforte e di questa connessione, o è alterato.</summary>
    public static string? Unprotect(ReadOnlySpan<byte> vaultKey, string vaultId, string protectedText, string context)
    {
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(protectedText[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (data.Length < NonceSize + TagSize)
        {
            return null;
        }

        var key = DeriveKey(vaultKey);
        var plain = new byte[data.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain, Associated(vaultId, context));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> vaultKey)
    {
        if (vaultKey.Length != 32)
        {
            throw new ArgumentException("Chiave del portale non valida.", nameof(vaultKey));
        }

        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, key, salt: [], info: Purpose);
        return key;
    }

    private static byte[] Associated(string vaultId, string context) => Encoding.UTF8.GetBytes($"hudu-launcher-local|{vaultId}|{context}");
}
