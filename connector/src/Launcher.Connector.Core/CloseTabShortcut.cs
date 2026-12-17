namespace Launcher.Connector.Core;

/// <summary>Combinazione con il tasto W che chiude la scheda mentre si scrive nella sessione.</summary>
public enum CloseTabKeys
{
    /// <summary>Nessuna: tutti i tasti vanno al computer remoto (desktop remoto).</summary>
    None,

    /// <summary>Ctrl+W, come nei browser.</summary>
    CtrlW,

    /// <summary>Ctrl+Maiusc+W, come nei terminali: lì Ctrl+W cancella la parola prima del cursore.</summary>
    CtrlShiftW,
}

public static class CloseTabShortcut
{
    /// <summary>
    /// Se W, premuto con questi modificatori, chiude la scheda. Ctrl+W vale ovunque tranne dentro una sessione
    /// che lo manda al computer remoto (terminale, desktop remoto); la combinazione propria della sessione vale
    /// in tutta la scheda. <paramref name="otherModifiers"/>: Alt o il tasto Windows, che non chiudono mai.
    /// </summary>
    public static bool Closes(bool ctrl, bool shift, bool otherModifiers, bool fromSession, CloseTabKeys sessionKeys)
    {
        if (!ctrl || otherModifiers)
        {
            return false;
        }

        var pressed = shift ? CloseTabKeys.CtrlShiftW : CloseTabKeys.CtrlW;
        return pressed == sessionKeys || (pressed == CloseTabKeys.CtrlW && !fromSession);
    }
}
