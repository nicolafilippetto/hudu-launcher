using System.Globalization;
using Launcher.Connector.Core.Serial;

namespace Launcher.Connector.Core;

/// <summary>
/// Connessione rapida: protocollo e indirizzo scritti dal tecnico, senza portale (rete locale, VPN, cavo console).
/// Utente e password restano in memoria per la sola sessione: non si salvano da nessuna parte.
/// </summary>
public static class QuickConnect
{
    /// <summary>Protocolli della connessione rapida, nell'ordine dei pulsanti.</summary>
    public static IReadOnlyList<ConnectionProtocol> Protocols { get; } =
    [
        ConnectionProtocol.Rdp, ConnectionProtocol.Ssh, ConnectionProtocol.Telnet, ConnectionProtocol.Serial,
        ConnectionProtocol.Sftp, ConnectionProtocol.Scp, ConnectionProtocol.Ftp, ConnectionProtocol.Https, ConnectionProtocol.Http,
    ];

    public const string Company = "Connessione rapida";

    public static int DefaultPort(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Rdp => 3389,
        ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp => 22,
        ConnectionProtocol.Telnet => 23,
        ConnectionProtocol.Ftp => 21,
        ConnectionProtocol.Http => 80,
        ConnectionProtocol.Https => 443,
        _ => 0,
    };

    public static string Label(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Rdp => "Desktop remoto",
        ConnectionProtocol.Ssh => "SSH",
        ConnectionProtocol.Telnet => "Telnet",
        ConnectionProtocol.Serial => "Seriale",
        ConnectionProtocol.Sftp => "SFTP",
        ConnectionProtocol.Scp => "SCP",
        ConnectionProtocol.Ftp => "FTP",
        ConnectionProtocol.Https => "HTTPS",
        ConnectionProtocol.Http => "HTTP",
        _ => protocol.ToString(),
    };

    /// <summary>
    /// Indirizzo scritto dal tecnico: nome, IPv4, IPv6 (anche tra parentesi quadre), con la porta dopo i due punti
    /// o in <paramref name="portText"/>; per il web anche un indirizzo completo (https://host:porta/percorso).
    /// Restituisce la destinazione, l'indirizzo web se c'è, oppure l'errore da mostrare.
    /// </summary>
    public static (TargetInfo? Target, string? Url, string? Error) ParseAddress(ConnectionProtocol protocol, string? address, string? portText)
    {
        var text = address?.Trim() ?? "";
        if (text.Length == 0)
        {
            return (null, null, "Scrivi l'indirizzo: nome o IP del dispositivo.");
        }

        int? explicitPort = null;
        if (!string.IsNullOrWhiteSpace(portText))
        {
            if (!int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            {
                return (null, null, "La porta è un numero da 1 a 65535.");
            }

            explicitPort = port;
        }

        if (protocol is ConnectionProtocol.Http or ConnectionProtocol.Https && text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo))
            {
                return (null, null, "Indirizzo web non valido: scrivi per esempio https://192.0.2.10/.");
            }

            var web = new UriBuilder(url) { Port = explicitPort ?? url.Port };
            return (new TargetInfo(url.IdnHost.Trim('[', ']'), web.Port), web.Uri.ToString(), null);
        }

        var (host, inlinePort) = SplitHostPort(text);
        if (host is null || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            return (null, null, "Indirizzo non valido: scrivi un nome (server.example.com) o un IP (192.0.2.10).");
        }

        if (inlinePort is 0)
        {
            return (null, null, "La porta dopo i due punti è un numero da 1 a 65535.");
        }

        var target = new TargetInfo(host, explicitPort ?? inlinePort ?? DefaultPort(protocol));
        return (target, null, null);
    }

    /// <summary>"host", "host:22", "[2001:db8::1]:22" o un IPv6 senza porta; porta 0 se scritta male.</summary>
    private static (string? Host, int? Port) SplitHostPort(string text)
    {
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return (null, null);
            }

            var host = text[1..close];
            var rest = text[(close + 1)..];
            return rest.Length == 0 ? (host, null) : rest.StartsWith(':') ? (host, ParsePort(rest[1..])) : (null, null);
        }

        // Più di due punti: IPv6 senza parentesi, la porta va nel suo campo.
        if (text.Count(c => c == ':') == 1)
        {
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            return (text[..colon], ParsePort(text[(colon + 1)..]));
        }

        return (text, null);
    }

    private static int ParsePort(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535 ? port : 0;

    /// <summary>La connessione per le schede, come se arrivasse dal portale ma senza tunnel né registro.</summary>
    public static ConnectionInfo Create(ConnectionProtocol protocol, TargetInfo target, string? url, string? user, string? password)
    {
        var credential = string.IsNullOrWhiteSpace(user) ? null : new CredentialInfo(user.Trim(), string.IsNullOrEmpty(password) ? null : password);
        var name = target.Host;
        return new ConnectionInfo(protocol, name, Company, Label(protocol), Gateway: null, target, credential,
            HostKeyAlias: string.Create(CultureInfo.InvariantCulture, $"local-{target.Host.ToLowerInvariant()}-{target.Port}"), Warning: null,
            Web: url is null && protocol is not (ConnectionProtocol.Http or ConnectionProtocol.Https)
                ? null
                : new WebOptions(url ?? WebOptions.For(protocol == ConnectionProtocol.Https ? "https" : "http", target).Url));
    }

    /// <summary>Connessione alla porta seriale; utente e password servono solo al pulsante Password.</summary>
    public static ConnectionInfo CreateSerial(SerialOptions options, string? user, string? password)
    {
        var credential = string.IsNullOrWhiteSpace(user) && string.IsNullOrEmpty(password)
            ? null
            : new CredentialInfo(string.IsNullOrWhiteSpace(user) ? null : user.Trim(), string.IsNullOrEmpty(password) ? null : password);
        return new ConnectionInfo(ConnectionProtocol.Serial, options.Port, Company, Label(ConnectionProtocol.Serial), Gateway: null,
            new TargetInfo(options.Port, 0), credential, HostKeyAlias: "local-" + options.Port.ToLowerInvariant(), Warning: null, Serial: options);
    }
}
