using System.Text;

namespace Launcher.Connector.Core;

/// <summary>
/// Messaggi che il server SSH manda durante l'accesso (banner, avvisi come la password in scadenza), mostrati
/// nel terminale con un colore prima della sessione.
/// </summary>
public static class ServerNotice
{
    private const string Color = "\u001b[36m";
    private const string Reset = "\u001b[0m";

    /// <summary>
    /// Il testo pronto per il terminale: a capo come nei terminali, colorato, senza caratteri di controllo
    /// (il testo arriva prima dell'accesso e non deve poter muovere il cursore o cambiare il terminale).
    /// Null se non c'è niente da mostrare.
    /// </summary>
    public static string? Format(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Select(line => Clean(line).TrimEnd())
            .SkipWhile(line => line.Length == 0)
            .Reverse().SkipWhile(line => line.Length == 0).Reverse()
            .ToList();
        return lines.Count == 0 ? null : Color + string.Join("\r\n", lines) + Reset + "\r\n";
    }

    /// <summary>
    /// Le righe di una domanda dell'accesso interattivo prima della domanda vera (l'ultima riga): OpenSSH ci
    /// mette i messaggi di PAM, per esempio "la password scade tra 5 giorni". Null se c'è solo la domanda.
    /// </summary>
    public static string? BeforePrompt(string? request)
    {
        var text = request?.TrimEnd();
        var end = text?.LastIndexOf('\n') ?? -1;
        return end <= 0 ? null : text![..end];
    }

    private static string Clean(string line)
    {
        var clean = new StringBuilder(line.Length);
        foreach (var c in line)
        {
            if (c == '\t' || !char.IsControl(c))
            {
                clean.Append(c);
            }
        }

        return clean.ToString();
    }
}
