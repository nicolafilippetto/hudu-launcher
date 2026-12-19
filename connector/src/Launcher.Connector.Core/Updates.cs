using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Launcher.Connector.Core;

/// <summary>
/// Versioni del Launcher: X.Y.Z con suffisso facoltativo delle build di prova (1.3.2-ci.40).
/// Una versione con suffisso viene prima della stessa senza (1.3.2-ci.40 &lt; 1.3.2).
/// </summary>
public static class AppVersion
{
    public static bool TryParse(string? text, out (int Major, int Minor, int Patch, string? Suffix) version)
    {
        version = default;
        var value = text?.Trim().Split('+')[0];
        if (string.IsNullOrEmpty(value) || value.Length > 50)
        {
            return false;
        }

        var dash = value.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? value : value[..dash];
        var suffix = dash < 0 ? null : value[(dash + 1)..];
        var parts = core.Split('.');
        if (parts.Length != 3
            || !int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var patch)
            || suffix?.Length == 0)
        {
            return false;
        }

        version = (major, minor, patch, suffix);
        return true;
    }

    /// <summary>Negativo se a &lt; b, zero se uguali, positivo se a &gt; b. Le versioni non valide valgono meno di tutte.</summary>
    public static int Compare(string? a, string? b)
    {
        var okA = TryParse(a, out var va);
        var okB = TryParse(b, out var vb);
        if (!okA || !okB)
        {
            return okA.CompareTo(okB);
        }

        var result = (va.Major, va.Minor, va.Patch).CompareTo((vb.Major, vb.Minor, vb.Patch));
        if (result != 0)
        {
            return result;
        }

        if (va.Suffix is null || vb.Suffix is null)
        {
            return (va.Suffix is null).CompareTo(vb.Suffix is null);
        }

        // Suffissi "ci.N": si confronta il numero; altrimenti in ordine alfabetico.
        return int.TryParse(va.Suffix.Split('.')[^1], out var na) && int.TryParse(vb.Suffix.Split('.')[^1], out var nb)
            ? na.CompareTo(nb)
            : string.CompareOrdinal(va.Suffix, vb.Suffix);
    }
}

/// <summary>Da dove si aggiorna un Launcher senza portale.</summary>
public static partial class UpdateFeeds
{
    /// <summary>
    /// Feed firmato dell'ultima Release del repository GitHub ("proprietario/nome"): GitHub rimanda
    /// <c>releases/latest/download/&lt;file&gt;</c> al file dell'ultima Release pubblicata. Null se il nome
    /// non è valido.
    /// </summary>
    public static Uri? GitHubReleases(string? repository) =>
        repository is not null && RepositoryName().IsMatch(repository)
            ? new Uri($"https://github.com/{repository}/releases/latest/download/")
            : null;

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/(?!\.{1,2}$)[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryName();
}

/// <summary>Pacchetti di Velopack nella cartella dell'installazione: <c>&lt;id&gt;-&lt;versione&gt;-full|delta.nupkg</c>.</summary>
public static class PackageFiles
{
    /// <summary>Versione dal nome del file ("HuduLauncher-1.4.10-ci.3-full.nupkg" → "1.4.10-ci.3"), o null.</summary>
    public static string? VersionOf(string fileName)
    {
        if (!fileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = fileName[..^".nupkg".Length];
        var first = name.IndexOf('-', StringComparison.Ordinal);
        var last = name.LastIndexOf('-');
        if (first <= 0 || last <= first || name[(last + 1)..] is not ("full" or "delta"))
        {
            return null;
        }

        var version = name[(first + 1)..last];
        return AppVersion.TryParse(version, out _) ? version : null;
    }

    /// <summary>Pacchetto di una versione precedente a quella in uso (si può togliere).</summary>
    public static bool IsOlder(string fileName, string currentVersion) =>
        VersionOf(fileName) is { } version && AppVersion.Compare(version, currentVersion) < 0;
}

/// <summary>Esito del controllo delle firme del feed.</summary>
public enum FeedSignatureCheck
{
    /// <summary>Firma mancante o non valida: feed rifiutato.</summary>
    Invalid,

    /// <summary>Firma ECDSA valida; ML-DSA non richiesta (nessuna chiave) o non verificabile su questo Windows.</summary>
    ValidEcdsaOnly,

    /// <summary>Firme ECDSA e ML-DSA entrambe valide.</summary>
    Valid,
}

/// <summary>
/// Firma del feed degli aggiornamenti. La pipeline firma il feed (releases.win.json) con una chiave
/// ECDSA P-256 e con una chiave ML-DSA-65 (post-quantistica) che stanno solo nei segreti di GitHub;
/// il Launcher contiene le chiavi pubbliche e accetta solo feed firmati. Il feed contiene gli hash dei
/// pacchetti, che Velopack verifica a ogni download: il portale può distribuire gli aggiornamenti ma
/// non crearne o modificarne.
/// </summary>
public static class UpdateSignature
{
    /// <summary>Firma ML-DSA accanto al feed: <c>releases.win.json.mldsa.sig</c> (quella ECDSA è <c>.sig</c>).</summary>
    public const string MlDsaSuffix = ".mldsa.sig";

    /// <summary>ML-DSA disponibile su questo sistema (Windows 11 24H2/25H2 aggiornato, Windows Server 2025).</summary>
    public static bool MlDsaSupported => MLDsa.IsSupported;

    /// <summary>
    /// Decide sul feed. La firma ECDSA serve sempre. Se il Launcher ha la chiave ML-DSA e il sistema
    /// sa verificarla, serve anche la firma ML-DSA: se manca il feed è rifiutato (togliere il file non
    /// basta a tornare alla sola ECDSA). Su un Windows senza ML-DSA vale la sola ECDSA, come prima.
    /// </summary>
    public static FeedSignatureCheck Check(byte[] feed, byte[] signature, string? publicKeyBase64,
        byte[]? mlDsaSignature, string? mlDsaPublicKeyBase64, bool mlDsaSupported)
    {
        if (!Verify(feed, signature, publicKeyBase64))
        {
            return FeedSignatureCheck.Invalid;
        }

        if (string.IsNullOrWhiteSpace(mlDsaPublicKeyBase64) || !mlDsaSupported)
        {
            return FeedSignatureCheck.ValidEcdsaOnly;
        }

        return mlDsaSignature is { Length: > 0 } && VerifyMlDsa(feed, mlDsaSignature, mlDsaPublicKeyBase64)
            ? FeedSignatureCheck.Valid
            : FeedSignatureCheck.Invalid;
    }

    /// <summary>Firma ML-DSA-65 (FIPS 204, senza contesto) del feed, con la chiave pubblica SubjectPublicKeyInfo in base64.</summary>
    public static bool VerifyMlDsa(byte[] feed, byte[] signature, string? publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64) || signature.Length == 0 || !MLDsa.IsSupported)
        {
            return false;
        }

        try
        {
            using var key = MLDsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64.Trim()));
            return key.Algorithm == MLDsaAlgorithm.MLDsa65 && key.VerifyData(feed, signature);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public static bool Verify(byte[] feed, byte[] signature, string? publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64) || signature.Length == 0)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64.Trim()), out _);
            return key.KeySize == 256 && key.VerifyData(feed, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
