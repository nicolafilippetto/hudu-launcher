using System.Text.RegularExpressions;

namespace Launcher.Connector.Core;

/// <summary>Programma che tiene vive le sessioni sul server anche se il collegamento cade.</summary>
public enum MultiplexerKind
{
    Tmux,
    Screen,
}

/// <summary>
/// Sessione tmux o screen sul server. <see cref="Id"/> è quello da passare al programma (per screen
/// "pid.nome"); <see cref="Name"/> quello da mostrare.
/// </summary>
public sealed record RemoteSession(MultiplexerKind Kind, string Id, string Name, bool Attached, string? Detail = null)
{
    /// <summary>
    /// Chiave della scheda collegata: la stessa sessione si apre in una sola scheda. Per screen conta il nome
    /// senza il pid, che una sessione appena creata dal Launcher non ha ancora.
    /// </summary>
    public string Key => $"{Kind}:{Name}";

    /// <summary>
    /// Il Launcher apre e termina solo le sessioni con un nome semplice: il comando si scrive nella shell del
    /// server, che può essere bash, zsh, fish o csh, e così non servono virgolette.
    /// </summary>
    public bool CanManage => RemoteSessions.IsSafeId(Id);
}

/// <summary>Comandi e lettura degli elenchi di tmux e screen, eseguiti dal Launcher sul server.</summary>
public static partial class RemoteSessions
{
    /// <summary>Elenco delle sessioni tmux: collegamenti attivi, finestre e nome (ultimo, può avere spazi).</summary>
    public const string ListTmux = "tmux list-sessions -F \"#{session_attached} #{session_windows} #{session_name}\"";

    public const string ListScreen = "screen -ls";

    public const int MaxNameLength = 40;

    /// <summary>Nome valido per una sessione nuova: lettere, cifre, punto, trattino e trattino basso.</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= MaxNameLength && SafeName().IsMatch(name);

    internal static bool IsSafeId(string id) => id.Length <= 120 && SafeName().IsMatch(id);

    /// <summary>
    /// tmux c'è: l'elenco è riuscito, oppure tmux stesso dice che non ha sessioni. Serve una risposta di tmux,
    /// non solo l'assenza di errori: su switch e firewall il comando arriva alla loro riga di comando.
    /// </summary>
    public static bool HasTmux(int? exitStatus, string? output, string? error) =>
        !IsMissing(exitStatus, error)
        && ((exitStatus == 0 && (string.IsNullOrWhiteSpace(output) || ParseTmux(output).Count > 0))
            || (error?.Contains("no server running", StringComparison.OrdinalIgnoreCase) ?? false)
            || (error?.Contains("error connecting to", StringComparison.OrdinalIgnoreCase) ?? false));

    /// <summary>screen c'è: la sua risposta parla sempre dei socket ("No Sockets found", "1 Socket in …").</summary>
    public static bool HasScreen(int? exitStatus, string? output, string? error) =>
        !IsMissing(exitStatus, error)
        && ($"{output}\n{error}".Contains("Socket", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Il programma non c'è sul server: la shell risponde 127 (bash, zsh, sh, fish) o scrive "not found" (csh).
    /// </summary>
    public static bool IsMissing(int? exitStatus, string? error) =>
        exitStatus == 127
        || (error?.Contains("not found", StringComparison.OrdinalIgnoreCase) ?? false)
        || (error?.Contains("non trovato", StringComparison.OrdinalIgnoreCase) ?? false);

    public static IReadOnlyList<RemoteSession> ParseTmux(string? output)
    {
        var sessions = new List<RemoteSession>();
        foreach (var line in Lines(output))
        {
            var match = TmuxLine().Match(line);
            if (match.Success && int.TryParse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture, out var windows))
            {
                var name = match.Groups[3].Value;
                sessions.Add(new RemoteSession(MultiplexerKind.Tmux, name, name, match.Groups[1].Value != "0",
                    windows == 1 ? "1 finestra" : $"{windows} finestre"));
            }
        }

        return sessions;
    }

    /// <summary>Righe di "screen -ls": tabulazione, "pid.nome", eventuale data e lo stato tra parentesi.</summary>
    public static IReadOnlyList<RemoteSession> ParseScreen(string? output)
    {
        var sessions = new List<RemoteSession>();
        foreach (var line in Lines(output))
        {
            var match = ScreenLine().Match(line);
            if (match.Success)
            {
                var id = match.Groups[1].Value;
                var name = id[(id.IndexOf('.', StringComparison.Ordinal) + 1)..];
                sessions.Add(new RemoteSession(MultiplexerKind.Screen, id, name,
                    match.Groups[2].Value.EndsWith("attached", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return sessions;
    }

    /// <summary>
    /// Comando che la scheda collegata scrive nella shell: la sostituisce con la sessione (exec), così
    /// staccandosi o chiudendo la scheda il canale si chiude e la sessione resta sul server.
    /// </summary>
    public static string Attach(RemoteSession session) => session.Kind switch
    {
        // -A: si aggancia se c'è, altrimenti la crea (anche dopo un riavvio del server).
        MultiplexerKind.Tmux => $"exec tmux new-session -A -s {Checked(session.Id)}",
        // -x: si aggiunge senza staccare chi la sta già usando.
        _ => $"exec screen -x {Checked(session.Id)}",
    };

    /// <summary>Comando per creare una sessione nuova: con tmux se c'è, altrimenti con screen.</summary>
    public static string Create(MultiplexerKind kind, string name) => kind switch
    {
        MultiplexerKind.Tmux => $"exec tmux new-session -A -s {CheckedName(name)}",
        _ => $"exec screen -S {CheckedName(name)}",
    };

    /// <summary>Comando per terminare la sessione sul server (i programmi che ci girano si chiudono).</summary>
    public static string Kill(RemoteSession session) => session.Kind switch
    {
        // "=": solo il nome esatto, non il primo che inizia così.
        MultiplexerKind.Tmux => $"tmux kill-session -t ={Checked(session.Id)}",
        _ => $"screen -S {Checked(session.Id)} -X quit",
    };

    private static string Checked(string id) =>
        IsSafeId(id) ? id : throw new ArgumentException("Nome di sessione non gestito dal Launcher.", nameof(id));

    private static string CheckedName(string name) =>
        IsValidName(name) ? name : throw new ArgumentException("Nome di sessione non valido.", nameof(name));

    private static IEnumerable<string> Lines(string? output) =>
        (output ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]*$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"^(\d+) (\d+) (.+)$")]
    private static partial Regex TmuxLine();

    [GeneratedRegex(@"^\s+(\d+\.\S+)\s.*\((Attached|Detached|Multi, attached|Multi, detached)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ScreenLine();
}

/// <summary>Riconosce la riga in cui il server chiede la password (sudo, su, enable…).</summary>
public static partial class PasswordLine
{
    /// <summary>
    /// La riga del cursore chiede una password: contiene la parola (in alcune lingue) e finisce con i due
    /// punti. Così il pulsante non preme Invio su una riga di comando che contiene "password".
    /// </summary>
    public static bool IsPrompt(string? line)
    {
        var text = line?.TrimEnd();
        return !string.IsNullOrEmpty(text) && text.EndsWith(':') && Words().IsMatch(text);
    }

    [GeneratedRegex(@"password|passwort|contrase(ñ|n)a|mot de passe|senha|wachtwoord", RegexOptions.IgnoreCase)]
    private static partial Regex Words();
}
