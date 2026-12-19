using System.Windows;
using Launcher.Connector.Core;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Domande di fiducia prima di collegarsi: chiave SSH del server, certificato FTPS non valido, FTP in chiaro.
/// Si possono chiamare da qualunque thread: la finestra si apre su quello dell'interfaccia.
/// </summary>
public static class TrustPrompts
{
    /// <summary>Chiave SSH: accettata se già nota, altrimenti si chiede (prima fiducia) e si ricorda.</summary>
    public static bool HostKey(ConnectionInfo info, KnownHosts knownHosts, string fingerprint)
    {
        var alias = info.HostKeyAlias;
        var status = knownHosts.Check(alias, fingerprint);
        if (status == HostKeyStatus.Trusted)
        {
            return true;
        }

        var accepted = Application.Current.Dispatcher.Invoke(() => status == HostKeyStatus.Unknown
            ? Dialogs.Confirm(null, $"Prima connessione SSH a {info.Name}",
                "Se accetti la chiave, il Launcher la ricorda e ti avvisa se cambia.",
                "Accetta e ricorda", "Annulla", DialogKind.Question, "SHA256:" + fingerprint)
            : Dialogs.Confirm(null, $"La chiave SSH di {info.Name} è cambiata",
                "Può essere un server reinstallato o un tentativo di intercettazione: continua solo se il cambio è noto.",
                "Accetta la nuova chiave", "Annulla", DialogKind.Security, "Nuova impronta: SHA256:" + fingerprint, confirmIsDefault: false));
        if (accepted)
        {
            knownHosts.Trust(alias, fingerprint);
            Log.Info($"Chiave SSH accettata per {alias}");
        }

        return accepted;
    }

    /// <summary>
    /// Certificato FTPS non valido (sugli apparati di solito è autofirmato): come le chiavi SSH, si accetta una
    /// volta e poi si avvisa se cambia.
    /// </summary>
    public static bool Certificate(ConnectionInfo info, KnownHosts knownHosts, string fingerprint, string problem)
    {
        var alias = "ftps:" + info.HostKeyAlias;
        var status = knownHosts.Check(alias, fingerprint);
        if (status == HostKeyStatus.Trusted)
        {
            return true;
        }

        var accepted = Application.Current.Dispatcher.Invoke(() => status == HostKeyStatus.Unknown
            ? Dialogs.Confirm(null, $"Certificato FTPS di {info.Name}",
                $"Il certificato del dispositivo {problem}: se lo accetti, il Launcher lo ricorda e ti avvisa se cambia.",
                "Accetta e ricorda", "Annulla", DialogKind.Question, "SHA256:" + fingerprint)
            : Dialogs.Confirm(null, $"Il certificato FTPS di {info.Name} è cambiato",
                "Può essere un certificato rinnovato o un tentativo di intercettazione: continua solo se il cambio è noto.",
                "Accetta il nuovo certificato", "Annulla", DialogKind.Security, "Nuova impronta: SHA256:" + fingerprint, confirmIsDefault: false));
        if (accepted)
        {
            knownHosts.Trust(alias, fingerprint);
            Log.Info($"Certificato FTPS accettato per {alias}");
        }

        return accepted;
    }

    /// <summary>FTP senza cifratura: si chiede prima di mandare utente e password.</summary>
    public static bool PlainFtp(ConnectionInfo info, string problem) =>
        Application.Current.Dispatcher.Invoke(() => Dialogs.Confirm(null, $"FTP in chiaro verso {info.Name}",
            problem + " Utente, password e file viaggerebbero in chiaro: fallo solo su una rete fidata.",
            "Collegati in chiaro", "Annulla", DialogKind.Security, confirmIsDefault: false));
}
