using System.Security.Claims;
using Launcher.Server.Audit;
using Launcher.Server.Endpoints;
using Launcher.Server.Pages.Account;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Launcher.Server.Pages.Admin;

/// <summary>
/// Conferma d'identità prima delle operazioni delicate: con Microsoft 365 si reinseriscono le credenziali da
/// Microsoft, con l'accesso di emergenza serve il codice dell'app di autenticazione.
/// </summary>
[EnableRateLimiting(RateLimitPolicies.Login)]
public sealed class ConfirmModel(UserManager<IdentityUser> users, SettingsService settings, AuditService audit) : LauncherPageModel
{
    public string ReturnUrl { get; private set; } = DefaultReturnUrl;

    public string? Error { get; private set; }

    public bool IsLocal => User.FindFirstValue(LauncherClaims.AuthMethod) == LauncherClaims.MethodLocal;

    private const string DefaultReturnUrl = "/Admin";

    /// <param name="done">true al ritorno da Microsoft.</param>
    public IActionResult OnGet(string? returnUrl, bool done)
    {
        ReturnUrl = SafeReturnUrl(returnUrl);
        if (IdentityConfirmed)
        {
            if (done)
            {
                Flash = ConfirmedMessage;
            }

            return LocalRedirect(ReturnUrl);
        }

        if (done)
        {
            Error = "Conferma non riuscita: riprova e completa l'accesso con le credenziali Microsoft 365.";
        }

        return Page();
    }

    public IActionResult OnPostEntra(string? returnUrl)
    {
        ReturnUrl = SafeReturnUrl(returnUrl);
        if (IsLocal || !settings.Entra.IsConfigured)
        {
            Error = "La conferma con Microsoft 365 non è disponibile per questo accesso.";
            return Page();
        }

        var properties = new AuthenticationProperties { RedirectUri = Url.Page("/Admin/Confirm", new { returnUrl = ReturnUrl, done = true }) };
        properties.Items[IdentityConfirmation.RequestKey] = Email;
        return Challenge(properties, AuthSchemes.Entra);
    }

    public async Task<IActionResult> OnPostCodeAsync(string? returnUrl, string? code)
    {
        ReturnUrl = SafeReturnUrl(returnUrl);
        var user = IsLocal ? await users.FindByEmailAsync(Email) : null;
        if (user is null || !user.TwoFactorEnabled)
        {
            Error = "La conferma con il codice vale solo per gli accessi di emergenza.";
            return Page();
        }

        // Come al login: i codici sbagliati contano per il blocco dell'account.
        var normalized = LocalSignIn.NormalizeCode(code);
        var locked = await users.IsLockedOutAsync(user);
        if (locked || normalized.Length != 6 || !await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, normalized))
        {
            if (!locked)
            {
                await users.AccessFailedAsync(user);
            }

            await audit.WriteAsync(new AuditEntry("identity.confirm", Email, Success: false, Details: locked ? "account bloccato" : "codice MFA errato"), HttpContext);
            Error = "Codice non valido, oppure account bloccato temporaneamente.";
            return Page();
        }

        await users.ResetAccessFailedCountAsync(user);
        // Stessa sessione, con la conferma: la scadenza resta quella del login.
        var session = await HttpContext.AuthenticateAsync(AuthSchemes.Portal);
        if (session.Principal is not { } principal)
        {
            return RedirectToPage("/Account/LocalLogin");
        }

        IdentityConfirmation.Set(principal, DateTimeOffset.UtcNow);
        await HttpContext.SignInAsync(AuthSchemes.Portal, principal, session.Properties);
        await audit.WriteAsync(new AuditEntry("identity.confirm", Email, Details: "codice MFA"), HttpContext);
        Flash = ConfirmedMessage;
        return LocalRedirect(ReturnUrl);
    }

    private static string ConfirmedMessage =>
        $"Identità confermata: per {IdentityConfirmation.Lifetime.TotalMinutes:0} minuti puoi cambiare chiavi, accessi e utenti.";

    /// <summary>Solo pagine dell'amministrazione: mai un altro sito, né questa stessa pagina.</summary>
    private string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)
        && returnUrl.StartsWith("/Admin", StringComparison.OrdinalIgnoreCase)
        && !returnUrl.StartsWith("/Admin/Confirm", StringComparison.OrdinalIgnoreCase)
            ? returnUrl
            : DefaultReturnUrl;
}
