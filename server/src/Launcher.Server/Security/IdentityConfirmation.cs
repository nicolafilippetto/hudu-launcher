using System.Globalization;
using System.Security.Claims;

namespace Launcher.Server.Security;

/// <summary>
/// Conferma d'identità per le operazioni delicate dell'amministrazione (chiavi, accessi di emergenza, nuovi
/// utenti): la sessione da sola non basta, serve un'autenticazione di pochi minuti fa. Così una sessione
/// rubata, o un PC lasciato aperto, non permette di portarsi via le chiavi o di crearsi un altro accesso.
/// L'orario è nel cookie della sessione, cifrato e firmato dal portale.
/// </summary>
public static class IdentityConfirmation
{
    /// <summary>Quanto vale una conferma.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>Le pagine la considerano scaduta un po' prima, per lasciare il tempo di compilare e salvare.</summary>
    public static readonly TimeSpan PageMargin = TimeSpan.FromMinutes(5);

    /// <summary>Tolleranza tra l'orologio di Microsoft e quello del server.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>Nelle proprietà del login 365: richiesta di conferma, con l'email da proporre.</summary>
    public const string RequestKey = "launcher.confirm";

    /// <summary>true se l'identità è stata confermata da poco (con <paramref name="margin"/> ancora disponibile).</summary>
    public static bool IsValid(ClaimsPrincipal user, DateTimeOffset now, TimeSpan margin = default)
    {
        if (!long.TryParse(user.FindFirstValue(LauncherClaims.ConfirmedAt), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age >= -ClockSkew && age + margin < Lifetime;
    }

    public static void Set(ClaimsPrincipal user, DateTimeOffset at)
    {
        var identity = (ClaimsIdentity)user.Identity!;
        foreach (var old in identity.FindAll(LauncherClaims.ConfirmedAt).ToList())
        {
            identity.RemoveClaim(old);
        }

        identity.AddClaim(new Claim(LauncherClaims.ConfirmedAt, at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Dopo un login 365. Se il token dice quando l'utente si è autenticato (<c>auth_time</c>), vale solo quello:
    /// è firmato da Microsoft, quindi togliere dall'indirizzo la richiesta di credenziali non serve a nulla. Entra
    /// lo invia solo se l'app lo chiede (attestazione facoltativa): senza, ci si fida della richiesta di conferma e
    /// l'amministrazione suggerisce di aggiungerlo.
    /// </summary>
    public static void SetFromEntra(ClaimsPrincipal portal, string? authTime, bool requested, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(authTime))
        {
            ((ClaimsIdentity)portal.Identity!).AddClaim(new Claim(LauncherClaims.AuthTimeMissing, "1"));
            if (requested)
            {
                Set(portal, now);
            }

            return;
        }

        if (long.TryParse(authTime, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds <= now.Add(ClockSkew).ToUnixTimeSeconds())
        {
            Set(portal, DateTimeOffset.FromUnixTimeSeconds(seconds));
        }
    }

    /// <summary>Il ricontrollo della sessione ricrea l'identità: la conferma resta quella di prima, con la sua scadenza.</summary>
    public static void Copy(ClaimsPrincipal from, ClaimsPrincipal to)
    {
        foreach (var claim in from.FindAll(c => c.Type is LauncherClaims.ConfirmedAt or LauncherClaims.AuthTimeMissing))
        {
            ((ClaimsIdentity)to.Identity!).AddClaim(new Claim(claim.Type, claim.Value));
        }
    }
}
