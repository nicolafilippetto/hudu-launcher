using System.Globalization;

namespace Launcher.Connector.Core.Files;

/// <summary>File o cartella sul server (o sul PC, per il pannello locale).</summary>
public sealed record RemoteEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long Size,
    DateTime? Modified,
    int? Mode = null,
    string? Owner = null,
    bool IsLink = false)
{
    /// <summary>Permessi come in "ls -l" (rwxr-xr-x), se il server li fornisce.</summary>
    public string? Permissions => Mode is { } mode ? FilePermissions.ToText(mode) : null;
}

/// <summary>Permessi Unix: testo (rwxr-xr-x) e ottale (755).</summary>
public static class FilePermissions
{
    public static string ToText(int mode)
    {
        Span<char> text = stackalloc char[9];
        const string Letters = "rwxrwxrwx";
        for (var i = 0; i < 9; i++)
        {
            text[i] = (mode & (1 << (8 - i))) != 0 ? Letters[i] : '-';
        }

        return new string(text);
    }

    public static string ToOctal(int mode) => Convert.ToString(mode & 0xFFF, 8).PadLeft(3, '0');

    /// <summary>Permessi scritti in ottale (644, 0755): null se non validi.</summary>
    public static int? ParseOctal(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 4 || value.Any(c => c is < '0' or > '7'))
        {
            return null;
        }

        return Convert.ToInt32(value, 8);
    }
}

/// <summary>Percorsi sul server: sempre con "/", qualunque sia il sistema del PC.</summary>
public static class RemotePath
{
    public static string Combine(string directory, string name) =>
        directory.EndsWith('/') ? directory + name : directory + "/" + name;

    /// <summary>Cartella superiore; null se si è già alla radice.</summary>
    public static string? Parent(string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        if (trimmed is "/" or "" || !trimmed.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        var index = trimmed.LastIndexOf('/');
        return index == 0 ? "/" : trimmed[..index];
    }

    public static string Name(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    /// <summary>Nome valido per un file o una cartella: niente "/", niente caratteri di controllo, non "." o "..".</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..")
        && !name.Contains('/', StringComparison.Ordinal) && !name.Any(char.IsControl);

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / 1024.0 / 1024).ToString("0.#", CultureInfo.CurrentCulture) + " MB",
        _ => (bytes / 1024.0 / 1024 / 1024).ToString("0.##", CultureInfo.CurrentCulture) + " GB",
    };
}
