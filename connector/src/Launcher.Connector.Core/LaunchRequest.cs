using System.Text.RegularExpressions;

namespace Launcher.Connector.Core;

/// <summary>Cosa chiede il link del portale.</summary>
public enum LaunchAction
{
    /// <summary>Apre una connessione.</summary>
    Connect,
    /// <summary>Prepara la cache d'emergenza.</summary>
    Offline,
    /// <summary>Salva o cambia una credenziale personale nella cassaforte.</summary>
    Credential,
    /// <summary>Sincronizza subito le credenziali personali con il portale (senza biglietto).</summary>
    Sync,
}

/// <summary>
/// Richiesta arrivata dal browser tramite il link
/// <c>hudulauncher://connect?ticket=…&amp;portal=https://…&amp;auth=entra|local</c>
/// (oppure <c>hudulauncher://offline?…</c> per preparare la cache d'emergenza,
/// <c>hudulauncher://credential?…</c> per salvare una credenziale personale e
/// <c>hudulauncher://sync?portal=…</c> per sincronizzarle, l'unico senza biglietto).
/// Il link non deve contenere altro: host, porte e credenziali arrivano solo dal portale.
/// <see cref="Portal"/> serve solo a proporre l'indirizzo al primo avvio o a riconoscere un link
/// di un altro portale; <see cref="LocalAuth"/> indica un biglietto di admin locale (senza 365).
/// </summary>
public sealed partial record LaunchRequest(string Ticket, Uri? Portal = null, bool LocalAuth = false, LaunchAction Action = LaunchAction.Connect)
{
    public const string Scheme = "hudulauncher";

    public bool Offline => Action == LaunchAction.Offline;

    public static LaunchRequest? FromArgs(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            var request = Parse(arg);
            if (request is not null)
            {
                return request;
            }
        }

        return null;
    }

    public static LaunchRequest? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 600
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || ActionOf(uri.Host) is not { } action
            || uri.AbsolutePath.Trim('/').Length > 0)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
            {
                return null;
            }

            // Parametri sconosciuti o ripetuti: il link è stato manipolato.
            var key = Uri.UnescapeDataString(parts[0]);
            if (key is not ("ticket" or "portal" or "auth") || !values.TryAdd(key, Uri.UnescapeDataString(parts[1])))
            {
                return null;
            }
        }

        // La sincronizzazione non ha biglietto (non apre nulla e non dà accesso a nulla); tutto il resto sì.
        string? ticket;
        if (action == LaunchAction.Sync)
        {
            if (values.ContainsKey("ticket") || values.ContainsKey("auth"))
            {
                return null;
            }

            ticket = "";
        }
        else if (!values.TryGetValue("ticket", out ticket) || !TicketPattern().IsMatch(ticket))
        {
            return null;
        }

        Uri? portal = null;
        if (values.TryGetValue("portal", out var portalText))
        {
            portal = PortalClient.TryNormalizePortalUrl(portalText);
            if (portal is null)
            {
                return null;
            }
        }

        var auth = values.GetValueOrDefault("auth", "entra");
        // Credenziali personali: solo con Microsoft 365, mai con i biglietti degli admin locali.
        if (auth is not ("entra" or "local") || (auth == "local" && action is LaunchAction.Credential))
        {
            return null;
        }

        return new LaunchRequest(ticket, portal, auth == "local", action);
    }

    /// <summary>Ricostruisce il link (per passarlo all'istanza già aperta).</summary>
    public string ToLink()
    {
        var query = new List<string>();
        if (Action != LaunchAction.Sync)
        {
            query.Add("ticket=" + Ticket);
        }

        if (Portal is not null)
        {
            query.Add("portal=" + Uri.EscapeDataString(Portal.GetLeftPart(UriPartial.Authority)));
        }

        if (LocalAuth)
        {
            query.Add("auth=local");
        }

        return $"{Scheme}://{Action.ToString().ToLowerInvariant()}?{string.Join('&', query)}";
    }

    private static LaunchAction? ActionOf(string host) => host.ToLowerInvariant() switch
    {
        "connect" => LaunchAction.Connect,
        "offline" => LaunchAction.Offline,
        "credential" => LaunchAction.Credential,
        "sync" => LaunchAction.Sync,
        _ => null,
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{20,100}$")]
    private static partial Regex TicketPattern();
}
