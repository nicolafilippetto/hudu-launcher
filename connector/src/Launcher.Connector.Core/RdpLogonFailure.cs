namespace Launcher.Connector.Core;

/// <summary>
/// Credenziali rifiutate dal server RDP con l'autenticazione a livello di rete (NLA/CredSSP): motivi di
/// disconnessione SSL_ERR_* di IMsTscAxEvents::OnDisconnected. Senza NLA l'errore compare invece nella
/// schermata di accesso dentro la sessione.
/// </summary>
public static class RdpLogonFailure
{
    public const int LogonFailure = 2055;
    public const int NoSuchUser = 2567;
    public const int AccountDisabled = 2823;
    public const int AccountRestriction = 3079;
    public const int AccountLockedOut = 3335;
    public const int AccountExpired = 3591;
    public const int PasswordExpired = 3847;
    public const int PasswordMustChange = 4615;
    public const int FreshCredentialsRequired = 8455;

    /// <summary>Spiegazione per il tecnico, o null se la disconnessione non riguarda le credenziali.</summary>
    public static string? Describe(int reason) => reason switch
    {
        LogonFailure => "Nome utente o password non corretti.",
        NoSuchUser => "Sul server non esiste un utente con questo nome.",
        AccountDisabled => "L'account è disattivato.",
        AccountRestriction => "L'account ha restrizioni (orari, PC consentiti o password vuota).",
        AccountLockedOut => "L'account è bloccato, di solito per troppi tentativi con una password sbagliata.",
        AccountExpired => "L'account è scaduto.",
        PasswordExpired => "La password è scaduta: va cambiata sul server o nel dominio.",
        PasswordMustChange => "La password va cambiata prima del primo accesso.",
        FreshCredentialsRequired => "Il server accetta solo credenziali scritte al momento: inseriscile a mano.",
        _ => null,
    };

    public static bool IsCredentialFailure(int reason) => Describe(reason) is not null;

    /// <summary>Problema dell'account, non della password salvata: va risolto sul server o nel dominio.</summary>
    public static bool NeedsAdministrator(int reason) => reason is AccountDisabled or AccountRestriction or AccountLockedOut or AccountExpired;
}
