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
                "Il server presenta questa chiave. Se la accetti viene ricordata e alle prossime connessioni " +
                "il Launcher avvisa se dovesse cambiare.",
                "Accetta e ricorda", "Annulla", DialogKind.Question, "SHA256:" + fingerprint)
            : Dialogs.Confirm(null, $"La chiave SSH di {info.Name} è cambiata",
                "Può essere una reinstallazione del server, ma anche un tentativo di intercettazione. " +
                "Continua solo se il cambio è noto (chiedi a chi gestisce il server).",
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
                $"Il certificato del dispositivo {problem}. Sugli apparati è normale: se lo accetti viene ricordato " +
                "e alle prossime connessioni il Launcher avvisa se dovesse cambiare.",
                "Accetta e ricorda", "Annulla", DialogKind.Question, "SHA256:" + fingerprint)
            : Dialogs.Confirm(null, $"Il certificato FTPS di {info.Name} è cambiato",
                "Può essere un certificato rinnovato, ma anche un tentativo di intercettazione. " +
                "Continua solo se il cambio è noto.",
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
            problem + " Collegandosi così, utente, password e file viaggiano in chiaro: chiunque sia sulla stessa " +
            "rete può leggerli. Va bene su una rete fidata, per un apparato che non ha alternative; se il dispositivo " +
            "ha SSH, meglio SFTP o SCP.",
            "Collegati in chiaro", "Annulla", DialogKind.Security, confirmIsDefault: false));
}
