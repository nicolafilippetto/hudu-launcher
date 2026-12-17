using System.Globalization;
using System.Text;

namespace Launcher.Connector.Core.Files;

/// <summary>
/// Comandi per i server Unix, eseguiti in un canale SSH a parte (SCP e sudo). La shell dell'utente può essere
/// bash, zsh, fish o csh, che trattano le virgolette in modo diverso: per questo lo script va sempre a
/// <c>sh</c> tra apici singoli senza apici al suo interno, e i percorsi (che possono contenere qualunque
/// carattere) viaggiano in base64 e si decodificano lì. Nessun percorso finisce mai nel comando così com'è.
/// </summary>
public static class PosixShell
{
    /// <summary>Uscita dello script quando un percorso non si decodifica (base64 assente sul server).</summary>
    public const int DecodeFailed = 97;

    /// <summary>
    /// Elenco di una cartella: tipo, tipo della destinazione dei link, dimensione, data, permessi, proprietario
    /// e nome, separati da "/" (che non può stare in un nome) e chiusi da un byte nullo.
    /// </summary>
    public const string ListScript = "find \"$p1\" -mindepth 1 -maxdepth 1 -printf \"%y/%Y/%s/%T@/%m/%u/%f\\0\"";

    /// <summary>Come <see cref="ListScript"/>, per il solo percorso indicato.</summary>
    public const string StatScript = "find \"$p1\" -maxdepth 0 -printf \"%y/%Y/%s/%T@/%m/%u/%p\\0\"";

    /// <summary>
    /// Il comando completo: <c>sh -c '…'</c> con i percorsi in base64 decodificati in $p1, $p2…; con
    /// <paramref name="sudo"/> lo esegue sudo, che legge la password dall'input (-S) e la chiede sempre (-k).
    /// </summary>
    public static string Command(string script, IReadOnlyList<string> paths, bool sudo = false)
    {
        CheckScript(script);
        var decode = new StringBuilder();
        for (var i = 0; i < paths.Count; i++)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(paths[i]));
            decode.Append(CultureInfo.InvariantCulture, $"p{i + 1}=$(printf %s {encoded} | base64 -d) || exit {DecodeFailed}; ");
        }

        return (sudo ? "sudo -S -k -p '' " : "") + "sh -c '" + decode + script + "'";
    }

    /// <summary>
    /// Lo script sta tra apici singoli in qualunque shell: niente apici, niente a capo, e la barra rovesciata
    /// solo davanti a 0 (fish la tratterebbe come escape davanti ad apici e barre).
    /// </summary>
    private static void CheckScript(string script)
    {
        if (script.Contains('\'', StringComparison.Ordinal) || script.Contains('\n', StringComparison.Ordinal)
            || script.Contains('\r', StringComparison.Ordinal))
        {
            throw new ArgumentException("Script non valido: apici o a capo.", nameof(script));
        }

        for (var i = script.IndexOf('\\', StringComparison.Ordinal); i >= 0; i = script.IndexOf('\\', i + 1))
        {
            if (i + 1 >= script.Length || script[i + 1] != '0')
            {
                throw new ArgumentException("Script non valido: barra rovesciata.", nameof(script));
            }
        }
    }

    /// <summary>Righe di <see cref="ListScript"/> (o <see cref="StatScript"/>) per la cartella indicata.</summary>
    public static IReadOnlyList<RemoteEntry> ParseList(string? output, string directory)
    {
        var entries = new List<RemoteEntry>();
        foreach (var record in (output ?? "").Split('\0'))
        {
            var parts = record.TrimStart('\n').Split('/', 7);
            if (parts.Length < 7 || parts[0].Length != 1)
            {
                continue;
            }

            var isLink = parts[0] == "l";
            var isDirectory = parts[0] == "d" || (isLink && parts[1] == "d");
            long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            DateTime? modified = double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? DateTime.UnixEpoch.AddSeconds(seconds).ToLocalTime()
                : null;
            int? mode = FilePermissions.ParseOctal(parts[4]);
            // Elenco: solo il nome; stato di un percorso: il percorso completo.
            var name = parts[6].Contains('/', StringComparison.Ordinal) ? RemotePath.Name(parts[6]) : parts[6];
            var path = parts[6].StartsWith('/') ? parts[6] : RemotePath.Combine(directory, name);
            entries.Add(new RemoteEntry(name, path, isDirectory, isDirectory ? 0 : size, modified, mode, parts[5], isLink));
        }

        return entries;
    }

    /// <summary>Messaggio per il tecnico quando sudo o il comando non riescono.</summary>
    public static string Describe(int? exitStatus, string? error, bool sudo)
    {
        var text = (error ?? "").Trim();
        if (sudo)
        {
            if (text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Sorry, try again", StringComparison.OrdinalIgnoreCase)
                || text.Contains("no password was provided", StringComparison.OrdinalIgnoreCase))
            {
                return "sudo ha rifiutato la password dell'accesso.";
            }

            if (text.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase)
                || text.Contains("is not allowed to", StringComparison.OrdinalIgnoreCase))
            {
                return "Questo utente non può usare sudo su questo server.";
            }

            if (text.Contains("must have a tty", StringComparison.OrdinalIgnoreCase))
            {
                return "Su questo server sudo funziona solo da terminale (opzione requiretty): spostare i file dalla shell.";
            }
        }

        if (exitStatus == DecodeFailed)
        {
            return "Sul server manca il comando base64, che il Launcher usa per i nomi dei file.";
        }

        if (text.Contains("-printf", StringComparison.Ordinal) || text.Contains("unrecognized: -", StringComparison.Ordinal))
        {
            return "Il comando find di questo server non sa elencare i file per il Launcher (serve GNU find).";
        }

        if (text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return sudo ? "Permesso negato anche con sudo." : "Permesso negato: per le cartelle di sistema attiva Amministratore (sudo).";
        }

        if (text.Contains("No such file", StringComparison.OrdinalIgnoreCase))
        {
            return "Il file o la cartella non esiste.";
        }

        return string.IsNullOrEmpty(text) ? $"Il server ha risposto con errore {exitStatus}." : FirstLine(text);
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }
}
