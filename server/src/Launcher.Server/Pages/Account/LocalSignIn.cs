using System.Security.Claims;
using Launcher.Server.Audit;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace Launcher.Server.Pages.Account;

/// <summary>Passaggi comuni del login locale: utente in attesa di MFA e accesso finale.</summary>
public sealed class LocalSignIn(UserManager<IdentityUser> users, SettingsService settings, AuditService audit)
{
    /// <summary>Accesso di emergenza consentito da questa rete (anche ai passi MFA, non solo alla password).</summary>
    public bool NetworkAllowed(HttpContext http) => NetworkAllowList.IsAllowed(settings.Portal.LocalLoginNetworks, http);

    public async Task<IdentityUser?> GetPendingUserAsync(HttpContext http)
    {
        if (!NetworkAllowed(http))
        {
            return null;
        }

        var result = await http.AuthenticateAsync(AuthSchemes.MfaPending);
        var userId = result.Principal?.FindFirstValue(PendingUserClaim);
        var stamp = result.Principal?.FindFirstValue(LauncherClaims.SecurityStamp);
        if (userId is null || stamp is null)
        {
            return null;
        }

        // La password è stata verificata con il security stamp di allora: se nel frattempo è cambiato
        // (password o MFA azzerate da un admin) il passo a metà non vale più, così chi conosceva la
        // vecchia password non può configurare la propria app di autenticazione.
        var user = await users.FindByIdAsync(userId);
        return user is null || await users.IsLockedOutAsync(user) || await users.GetSecurityStampAsync(user) != stamp ? null : user;
    }

    /// <summary>Password verificata: inizia (o aggiorna, dopo un cambio legittimo dello stamp) il passo MFA.</summary>
    public async Task StartPendingAsync(HttpContext http, IdentityUser user)
    {
        var pending = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(PendingUserClaim, user.Id),
            new Claim(LauncherClaims.SecurityStamp, await users.GetSecurityStampAsync(user)),
        ], AuthSchemes.MfaPending));
        await http.SignInAsync(AuthSchemes.MfaPending, pending);
    }

    public const string PendingUserClaim = "pending_user";

    public async Task CompleteAsync(HttpContext http, IdentityUser user, string detail)
    {
        await http.SignOutAsync(AuthSchemes.MfaPending);
        var principal = PortalPrincipalFactory.Create(user.Email!, user.Email, LauncherClaims.MethodLocal, isAdmin: true);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(LauncherClaims.SecurityStamp, await users.GetSecurityStampAsync(user)));
        // Password e secondo fattore appena verificati: vale anche come conferma d'identità.
        IdentityConfirmation.Set(principal, DateTimeOffset.UtcNow);
        await http.SignInAsync(AuthSchemes.Portal, principal, new AuthenticationProperties
        {
            IsPersistent = false,
            ExpiresUtc = DateTimeOffset.UtcNow.AddHours(Math.Min(settings.Portal.SessionHours, 4)),
        });
        await audit.WriteAsync(new AuditEntry("login.local", user.Email, Details: detail), http);
    }

    public static string NormalizeCode(string? code) =>
        new((code ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
}
