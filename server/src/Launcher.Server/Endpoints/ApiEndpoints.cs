using System.Security.Claims;
using System.Text.Json.Serialization;
using Launcher.Server.Audit;
using Launcher.Server.Connections;
using Launcher.Server.Data;
using Launcher.Server.Integrations;
using Launcher.Server.Inventory;
using Launcher.Server.Pages;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Endpoints;

/// <summary>Richiesta di connessione; Mode "direct" = senza jump host RustDesk.</summary>
/// <param name="ConfirmedFlags">Flag di Hudu sul cliente che il tecnico ha confermato di aver letto.</param>
public sealed record ConnectRequest(int AssetId, string Key, string? Mode = null, int[]? ConfirmedFlags = null);

public sealed record ConnectResponse(string Url);

public sealed record RedeemRequest(string Ticket);

/// <summary>Asset da preparare per l'uso senza rete (cache d'emergenza nel Launcher).</summary>
public sealed record OfflineRequest(int[]? AssetIds, int[]? ConfirmedFlags = null);

/// <summary>Pacchetto offline: connessioni dirette con le credenziali, valide per pochi minuti.</summary>
public sealed record OfflineBundleResponse(int ValidSeconds, IReadOnlyList<RedeemResponse> Connections);

public sealed record ConnectorConfigResponse(string? TenantId, string? ClientId, string? Scope, string PortalName);

/// <summary>
/// Jump host RustDesk; ClientPath = client personalizzato indicato dall'admin (facoltativo);
/// Name = nome del dispositivo nella rubrica RustDesk, per i messaggi al tecnico.
/// </summary>
public sealed record RedeemGateway(string Id, string? Password, string? ClientPath = null, string? Name = null);

public sealed record RedeemTarget(string Host, int Port);

/// <param name="SshKeys">Chiavi private SSH allegate alla credenziale in Hudu (solo SSH, SFTP e SCP), lette al collegamento.</param>
public sealed record RedeemCredential(string? Username, string? Password, IReadOnlyList<RedeemSshKey>? SshKeys = null)
{
    public override string ToString() => $"RedeemCredential {{ Username = {Username} }}";
}

/// <summary>Chiave privata SSH allegata a una credenziale di Hudu (nome del file e contenuto).</summary>
public sealed record RedeemSshKey(string Name, string PrivateKey)
{
    public override string ToString() => $"RedeemSshKey {{ Name = {Name} }}";
}

/// <summary>Credenziale personale della connessione: il Launcher la prende dalla sua cassaforte.</summary>
public sealed record RedeemPersonal(int Id, string Name);

/// <summary>Chiave della cassaforte del Launcher (AES-256, Base64) e identificativo del file.</summary>
public sealed record PersonalKeyResponse(string VaultId, string Key);

/// <summary>Asset del portale nel pannello del Launcher: niente indirizzi né credenziali.</summary>
public sealed record LauncherAssetItem(int AssetId, int CompanyId, string Name, string Company, string? Protocol);

public sealed record LauncherConnectionsResponse(IReadOnlyList<LauncherAssetItem> Favorites, IReadOnlyList<LauncherAssetItem> Recent);

public sealed record PersonalSyncRequest(IReadOnlyList<PersonalSyncItem>? Items);

/// <summary>Credenziale da salvare o cambiare nel Launcher (biglietto creato dal portale).</summary>
public sealed record PersonalRedeemResponse(int Id, string Name, IReadOnlyList<string> Companies, string? Username, bool HasOtp, bool Saved);

/// <summary>
/// Database Oracle: nome (service name o SID) per la voce del tnsnames.ora, più utente e nome della
/// credenziale di Hudu da mostrare al tecnico. La password non si invia: il tecnico la scrive nel suo strumento.
/// </summary>
public sealed record RedeemDatabase(string Name, string Kind, string? Username, string? CredentialName);

public sealed record RedeemResponse(
    [property: JsonConverter(typeof(JsonStringEnumConverter<ConnectionProtocol>))] ConnectionProtocol Protocol,
    string Name,
    string Company,
    string Label,
    RedeemGateway? Gateway,
    RedeemTarget Target,
    RedeemCredential? Credential,
    string HostKeyAlias,
    string? Warning,
    RdpOptions? Rdp,
    TerminalOptions? Terminal,
    string? HuduUrl,
    WebOptions? Web = null,
    WebLoginInfo? WebLogin = null,
    RedeemDatabase? Database = null,
    RedeemPersonal? PersonalCredential = null);

/// <summary>Richiesta del Launcher per compilare l'accesso di una pagina web con la credenziale scelta.</summary>
public sealed record WebLoginRequest(string? Grant, int CredentialId);

/// <param name="Otp">Codice OTP del momento, se in Hudu la credenziale ha un segreto OTP (mai il segreto).</param>
public sealed record WebLoginResponse(string? Username, string? Password, string? Otp = null, int? OtpSecondsLeft = null);

public static class RateLimitPolicies
{
    public const string Connect = "connect";
    public const string Redeem = "redeem";
    public const string WebLogin = "web-login";
    public const string Claim = "claim";
    public const string Login = "login";
    public const string Personal = "personal";
}

/// <summary>Tipo di biglietto: ognuno vale solo sul suo endpoint.</summary>
public enum TicketKind
{
    Connection,
    Offline,
    Personal,
}

public static class ApiEndpoints
{
    public const string ProtocolScheme = "hudulauncher";

    public static void MapLauncherApi(this IEndpointRouteBuilder app)
    {
        var portal = app.MapGroup("/api")
            .RequireAuthorization(Policies.Technician)
            .AddEndpointFilter(ValidateAntiforgeryAsync);

        portal.MapPost("/connect", ConnectAsync).RequireRateLimiting(RateLimitPolicies.Connect);
        portal.MapPost("/offline", PrepareOfflineAsync).RequireRateLimiting(RateLimitPolicies.Connect);
        portal.MapPost("/favorites/{assetId:int}", ToggleFavoriteAsync);

        // Launcher incluso nell'immagine: installer, MSI e feed firmato degli aggiornamenti, in sola lettura.
        // Anonimo come le Release pubbliche su GitHub: il Launcher aggiorna prima di avere un token.
        app.MapGet("/launcher/{file}", (string file, LauncherReleases releases, HttpContext http) =>
        {
            if (releases.Resolve(file) is not { } path)
            {
                return Results.NotFound();
            }

            var download = Path.GetExtension(file) is ".exe" or ".msi";
            http.Response.Headers.CacheControl = file.EndsWith(".nupkg", StringComparison.Ordinal) ? "public, max-age=86400, immutable" : "no-cache";
            return Results.File(path, LauncherReleases.ContentType(file), download ? file : null, enableRangeProcessing: true);
        }).AllowAnonymous().DisableRateLimiting();

        var connector = app.MapGroup("/api/connector");
        connector.MapGet("/config", (SettingsService settings) =>
        {
            var entra = settings.Entra;
            return Results.Ok(new ConnectorConfigResponse(
                entra.TenantId,
                entra.ClientId,
                entra.IsConfigured ? entra.ConnectorScope : null,
                settings.Portal.Name));
        }).AllowAnonymous();
        // Anonimo: il token 365 si verifica dentro, perché i biglietti degli admin locali non lo richiedono.
        connector.MapPost("/redeem", RedeemAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Redeem)
            .DisableAntiforgery();
        connector.MapPost("/redeem-offline", RedeemOfflineAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Redeem)
            .DisableAntiforgery();
        // Prenotazione del biglietto appena il Launcher riceve il link (prima dell'accesso 365, che può
        // essere lento): risponde sempre allo stesso modo, senza dire se il biglietto esiste.
        connector.MapPost("/claim", async (RedeemRequest request, TicketService tickets, CancellationToken ct) =>
            {
                await tickets.ClaimAsync(request.Ticket, ct);
                return Results.NoContent();
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Claim)
            .DisableAntiforgery();
        // Anonimo come il riscatto: dentro si verificano autorizzazione della scheda e token 365 (o admin locale).
        connector.MapPost("/web-login", WebLoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.WebLogin)
            .DisableAntiforgery();

        // Preferiti e recenti per il pannello del Launcher: solo nomi, niente indirizzi né credenziali. Il
        // Launcher li apre nel portale, da dove si connette come sempre (link più token 365).
        connector.MapPost("/connections", LauncherConnectionsAsync)
            .RequireAuthorization(Policies.Connector)
            .RequireRateLimiting(RateLimitPolicies.Personal)
            .DisableAntiforgery();

        // Credenziali personali: solo con il token 365 di un utente approvato (niente admin locali).
        var personal = connector.MapGroup("/personal")
            .RequireAuthorization(Policies.Connector)
            .RequireRateLimiting(RateLimitPolicies.Personal)
            .DisableAntiforgery();
        personal.MapPost("/key", PersonalKeyAsync);
        personal.MapPost("/sync", PersonalSyncAsync);
        personal.MapPost("/redeem", PersonalRedeemAsync);
    }

    private static async ValueTask<object?> ValidateAntiforgeryAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var antiforgery = context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
        if (!await antiforgery.IsRequestValidAsync(context.HttpContext))
        {
            return Results.Problem("Richiesta non valida, ricaricare la pagina.", statusCode: StatusCodes.Status400BadRequest);
        }

        return await next(context);
    }

    private static async Task<IResult> ConnectAsync(
        ConnectRequest request, HttpContext http, InventoryService inventory, TicketService tickets, SettingsService settings,
        AuditService audit, CancellationToken ct)
    {
        var email = http.User.GetEmail()!;
        if (!TicketService.IsValidConnectionKey(request.Key ?? ""))
        {
            return Results.BadRequest();
        }

        var asset = await inventory.GetAssetAsync(request.AssetId, email, ct);
        var connection = asset?.Connections.FirstOrDefault(c => c.Key == request.Key);
        if (asset is null || connection is null)
        {
            return Results.NotFound();
        }

        // Con RustDesk spento esiste solo la connessione diretta.
        var direct = !settings.RustDesk.Enabled || connection.DirectOnly || string.Equals(request.Mode, "direct", StringComparison.Ordinal);
        if (direct ? !connection.CanConnectDirect : !connection.CanConnect)
        {
            return Results.Problem(
                direct ? "Per la connessione diretta serve l'indirizzo IP." : "Connessione incompleta: " + string.Join(", ", connection.Issues),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (LauncherAccess(http, settings) is not { } method)
        {
            return LocalAccessDenied();
        }

        // Avvisi del cliente da confermare (flag di Hudu scelti dagli admin): senza conferma niente biglietto.
        if (!CompanyAlerts.Confirmed(asset.Alerts, request.ConfirmedFlags))
        {
            return AlertsToConfirm([asset]);
        }

        var token = await tickets.CreateAsync(email, asset.Asset.Id, connection.Key, http.Connection.RemoteIpAddress?.ToString(), method, direct, ct);
        var notes = new[] { direct ? DirectNote : null, method == LauncherClaims.MethodLocal ? LocalTicketNote : null, ConfirmedNote([asset]) }
            .OfType<string>().ToList();
        await audit.WriteAsync(new AuditEntry("ticket.create", email, CompanyName: asset.CompanyName, AssetId: asset.Asset.Id,
            AssetName: asset.Asset.Name, Target: Describe(connection, direct),
            Details: notes.Count == 0 ? null : string.Join("; ", notes)), http, ct);
        return Results.Ok(new ConnectResponse(BuildLaunchUrl(token, $"{http.Request.Scheme}://{http.Request.Host}", method)));
    }

    private const string LocalTicketNote = "senza 365 (admin locale)";

    /// <summary>"entra" o "local" se l'utente può usare il Launcher, altrimenti null.</summary>
    private static string? LauncherAccess(HttpContext http, SettingsService settings)
    {
        if (http.User.FindFirstValue(LauncherClaims.AuthMethod) == LauncherClaims.MethodEntra)
        {
            return LauncherClaims.MethodEntra;
        }

        return http.User.IsAdmin() && settings.Portal.AllowLocalAdminConnections ? LauncherClaims.MethodLocal : null;
    }

    private static IResult LocalAccessDenied() => Results.Problem(
        "Il Launcher richiede l'accesso con Microsoft 365 (oppure un admin può abilitare le connessioni senza 365 in Impostazioni → Portale).",
        statusCode: StatusCodes.Status403Forbidden);

    /// <summary>
    /// Prepara la cache d'emergenza: un biglietto che il Launcher scambia con le connessioni dirette
    /// (credenziali comprese) degli asset scelti, da usare senza rete per pochi minuti.
    /// </summary>
    private static async Task<IResult> PrepareOfflineAsync(
        OfflineRequest request, HttpContext http, InventoryService inventory, TicketService tickets, SettingsService settings,
        AuditService audit, CancellationToken ct)
    {
        var email = http.User.GetEmail()!;
        var max = settings.Portal.OfflineMaxAssets;
        if (max == 0)
        {
            return Results.Problem("La cache offline è disattivata dall'amministratore.", statusCode: StatusCodes.Status403Forbidden);
        }

        var ids = (request.AssetIds ?? []).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0 || ids.Count > max)
        {
            return Results.Problem($"Scegliere da 1 a {max} asset.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (LauncherAccess(http, settings) is not { } method)
        {
            return LocalAccessDenied();
        }

        var names = new List<string>();
        var resolved = new List<ResolvedAsset>();
        foreach (var id in ids)
        {
            var asset = await inventory.GetAssetAsync(id, email, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }

            resolved.Add(asset);

            if (!asset.Connections.Any(c => c.CanConnectDirect))
            {
                return Results.Problem($"{asset.Asset.Name}: manca l'indirizzo IP, non si può usare offline.", statusCode: StatusCodes.Status409Conflict);
            }

            names.Add($"{asset.Asset.Name} ({asset.CompanyName})");
        }

        // Le connessioni offline si aprono poi senza il portale: gli avvisi si confermano adesso.
        if (resolved.Any(a => !CompanyAlerts.Confirmed(a.Alerts, request.ConfirmedFlags)))
        {
            return AlertsToConfirm(resolved);
        }

        var token = await tickets.CreateAsync(email, 0, "offline", http.Connection.RemoteIpAddress?.ToString(), method, direct: true, ct, ids);
        await audit.WriteAsync(new AuditEntry("offline.prepare", email,
            Details: $"{ids.Count} asset per {settings.Portal.OfflineMinutes} min: {string.Join(", ", names)}"
                     + (method == LauncherClaims.MethodLocal ? "; " + LocalTicketNote : "")
                     + (ConfirmedNote(resolved) is { } confirmed ? "; " + confirmed : "")), http, ct);
        return Results.Ok(new ConnectResponse(BuildLaunchUrl(token, $"{http.Request.Scheme}://{http.Request.Host}", method, "offline")));
    }
    private const string DirectNote = "connessione diretta";

    /// <summary>
    /// Risposta 409 con gli avvisi da confermare: il portale li mostra e ripete la richiesta con i flag
    /// confermati. Solo clienti che l'utente vede già (gli asset sono stati letti con il suo accesso).
    /// </summary>
    private static IResult AlertsToConfirm(IEnumerable<ResolvedAsset> assets)
    {
        var companies = assets
            .Where(a => CompanyAlerts.ToConfirm(a.Alerts).Count > 0)
            .DistinctBy(a => a.Asset.CompanyId)
            .Select(a => new
            {
                company = a.CompanyName,
                alerts = CompanyAlerts.ToConfirm(a.Alerts).Select(f => new
                {
                    id = f.FlagId,
                    type = f.TypeName,
                    description = f.Description,
                    createdAt = f.CreatedAt,
                }),
            })
            .ToList();
        return Results.Problem(
            "Il cliente ha un avviso da leggere e confermare prima di collegarsi.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["confirm"] = companies });
    }

    /// <summary>Nota per il registro: quali avvisi sono stati confermati.</summary>
    private static string? ConfirmedNote(IEnumerable<ResolvedAsset> assets)
    {
        var confirmed = assets.SelectMany(a => CompanyAlerts.ToConfirm(a.Alerts).Select(f => (a.CompanyName, f)))
            .DistinctBy(x => x.f.FlagId)
            .Select(x => $"{x.f.TypeName} ({x.CompanyName})" + (x.f.Description is { } d ? ": " + (d.Length > 120 ? d[..120] + "…" : d) : ""))
            .ToList();
        return confirmed.Count == 0 ? null : "avviso confermato: " + string.Join("; ", confirmed);
    }

    /// <summary>
    /// Link per il Launcher: il biglietto, l'indirizzo del portale (il Launcher lo propone al primo avvio)
    /// e il tipo di accesso (local = senza token 365).
    /// </summary>
    public static string BuildLaunchUrl(string token, string portalOrigin, string authMethod, string action = "connect") =>
        $"{ProtocolScheme}://{action}?ticket={Uri.EscapeDataString(token)}&portal={Uri.EscapeDataString(portalOrigin)}&auth={authMethod}";

    private static async Task<IResult> ToggleFavoriteAsync(int assetId, HttpContext http, AppDbContext db, AccessService access, CancellationToken ct)
    {
        var email = http.User.GetEmail()!;
        var existing = await db.Favorites.FindAsync([email, assetId], ct);
        if (existing is not null)
        {
            db.Favorites.Remove(existing);
        }
        else if (await (await access.ForEmailAsync(email, ct)).Visible(db.Assets).AnyAsync(a => a.Id == assetId, ct))
        {
            db.Favorites.Add(new Favorite { UserEmail = email, AssetId = assetId, CreatedAt = DateTimeOffset.UtcNow });
        }
        else
        {
            return Results.NotFound();
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(new { favorite = existing is null });
    }

    /// <summary>
    /// Versione minima del Launcher impostata dagli admin: i Launcher più vecchi (o che non la dichiarano,
    /// cioè precedenti a questa funzione) ricevono 426 e propongono l'aggiornamento dal portale.
    /// Il controllo viene prima del biglietto, che così non si consuma.
    /// </summary>
    private static async Task<IResult?> RequireLauncherVersionAsync(HttpContext http, SettingsService settings, AuditService audit, CancellationToken ct)
    {
        var minimum = settings.LauncherMinVersion;
        var version = LauncherClients.VersionOf(http);
        if (minimum is null || LauncherVersion.Compare(version, minimum) >= 0)
        {
            return null;
        }

        await RejectAnonymousAsync(http, audit, "launcher.outdated", $"Launcher {version ?? "senza versione (precedente)"}, minimo {minimum}", ct);
        return Results.Problem(
            $"Questo Launcher ({version ?? "versione vecchia"}) va aggiornato: il portale richiede almeno la versione {minimum}. " +
            "Accetta l'aggiornamento proposto dal Launcher oppure scaricalo dal portale (menu Launcher).",
            statusCode: StatusCodes.Status426UpgradeRequired);
    }

    /// <summary>
    /// Richiesta respinta di chi non si è autenticato: una riga nel registro per indirizzo ogni 5 minuti, con il
    /// conteggio delle altre, così da fuori non si può gonfiare il registro.
    /// </summary>
    private static async Task RejectAnonymousAsync(HttpContext http, AuditService audit, string action, string details, CancellationToken ct)
    {
        var throttle = http.RequestServices.GetRequiredService<AuditThrottle>();
        if (throttle.ShouldWrite($"{action}|{http.Connection.RemoteIpAddress}", out var suppressed))
        {
            await audit.WriteAsync(new AuditEntry(action, "anonimo", Success: false,
                Details: suppressed == 0 ? details : $"{details} (altre {suppressed} nei minuti precedenti)"), http, ct);
        }
    }

    private static async Task<IResult> RedeemAsync(
        RedeemRequest request, HttpContext http, TicketService tickets, InventoryService inventory, HuduClient hudu,
        SettingsService settings, PortalPrincipalFactory principals, AuditService audit, WebLoginService webLogins,
        LauncherClients clients, AccessService access, ILogger<TicketService> logger, CancellationToken ct)
    {
        if (await RequireLauncherVersionAsync(http, settings, audit, ct) is { } outdated)
        {
            return outdated;
        }

        var (ticket, error) = await AuthorizeRedeemAsync(request, http, tickets, settings, principals, audit, TicketKind.Connection, ct);
        if (ticket is null)
        {
            return error!;
        }

        await clients.RecordAsync(ticket.UserEmail, http, ct);

        var email = ticket.UserEmail;
        var asset = await inventory.GetAssetAsync(ticket.AssetId, email, ct);
        var connection = asset?.Connections.FirstOrDefault(c => c.Key == ticket.ConnectionKey);
        if (asset is null || connection is null || (ticket.Direct ? !connection.CanConnectDirect : !connection.CanConnect))
        {
            return Results.Problem("La connessione non è più disponibile.", statusCode: StatusCodes.Status409Conflict);
        }

        if (!LauncherSupports(LauncherClients.VersionOf(http), connection.Protocol))
        {
            await audit.WriteAsync(new AuditEntry("launcher.outdated", email, Success: false, AssetId: asset.Asset.Id,
                Details: $"Launcher {LauncherClients.VersionOf(http) ?? "precedente"} senza supporto per {Format.ProtocolName(connection.Protocol)}"), http, ct);
            return Results.Problem(
                $"Le connessioni {Format.ProtocolName(connection.Protocol)} richiedono il Launcher {MinimumLauncher(connection.Protocol)} o successivo: " +
                "accetta l'aggiornamento proposto dal Launcher, poi rilancia la connessione dal portale.",
                statusCode: StatusCodes.Status426UpgradeRequired);
        }

        var canOpenInHudu = (await access.ForEmailAsync(email, ct)).CanOpenInHudu;
        // Le chiavi SSH di Hudu vanno solo ai Launcher che le sanno usare, e mai nella cache offline.
        var (response, credentialNote) = await BuildConnectionAsync(asset, connection, ticket.Direct, settings, hudu, inventory, logger, ct,
            legacyWebTarget: !SplitsWebAddress(LauncherClients.VersionOf(http)), canOpenInHudu: canOpenInHudu,
            personalSupported: SupportsPersonal(LauncherClients.VersionOf(http)), sshKeysSupported: SupportsSshKeys(LauncherClients.VersionOf(http)));
        if (response.Web is { Login: not "off" } && connection.HostFromHudu && connection.IsPersonal)
        {
            // Credenziale personale per la pagina: il Launcher la prende dalla sua cassaforte (ID negativo,
            // mai chiesto al portale). L'autorizzazione non vale per nessuna password di Hudu.
            if (SupportsPersonal(LauncherClients.VersionOf(http)))
            {
                var grant = new WebLoginGrant(email, ticket.AuthMethod, http.Connection.RemoteIpAddress?.ToString(), asset.Asset.Id, connection.Key, []);
                response = response with
                {
                    WebLogin = new WebLoginInfo(webLogins.Protect(grant),
                        [new WebLoginCandidate(PersonalCredentialRef.ToPasswordId(connection.PersonalCredentialId!.Value), connection.PasswordName ?? "", connection.Username)]),
                };
            }
        }
        else if (response.Web is { Login: not "off" } && connection.HostFromHudu)
        {
            // Pagina web: solo nome e utente delle credenziali candidate, più l'autorizzazione per chiedere
            // la password di quella che il tecnico sceglierà. Nessuna password in questa risposta.
            var candidates = WebLoginService.Candidates(asset, connection, await inventory.GetCompanyPasswordsAsync(asset.Asset.CompanyId, ct));
            if (candidates.Count > 0)
            {
                var grant = new WebLoginGrant(email, ticket.AuthMethod, http.Connection.RemoteIpAddress?.ToString(), asset.Asset.Id,
                    connection.Key, [.. candidates.Select(c => c.Id)]);
                response = response with
                {
                    WebLogin = new WebLoginInfo(webLogins.Protect(grant), [.. candidates.Select(c => new WebLoginCandidate(c.Id, c.Name, c.Username))]),
                };
                credentialNote = $"{candidates.Count} credenziali proponibili per l'accesso web";
            }
        }

        await audit.WriteAsync(new AuditEntry("ticket.redeem", email, CompanyName: asset.CompanyName, AssetId: asset.Asset.Id,
            AssetName: asset.Asset.Name, Target: Describe(connection, ticket.Direct),
            Details: credentialNote + (ticket.Direct ? "; " + DirectNote : "") + (ticket.AuthMethod == LauncherClaims.MethodLocal ? "; " + LocalTicketNote : "")
                     + "; " + RedeemDelay(ticket)),
            http, ct);
        return Results.Ok(response);
    }

    /// <summary>
    /// Password della credenziale scelta per una pagina web aperta nel Launcher. Stessi controlli del
    /// riscatto (token 365 dello stesso utente, ancora approvato, o admin locale dallo stesso indirizzo),
    /// più l'autorizzazione firmata della scheda; opzione e candidate si ricontrollano adesso.
    /// </summary>
    private static async Task<IResult> WebLoginAsync(
        WebLoginRequest request, HttpContext http, WebLoginService webLogins, InventoryService inventory, HuduClient hudu,
        SettingsService settings, PortalPrincipalFactory principals, AuditService audit, LauncherClients clients,
        ILogger<WebLoginService> logger, CancellationToken ct)
    {
        if (await RequireLauncherVersionAsync(http, settings, audit, ct) is { } outdated)
        {
            return outdated;
        }

        var grant = webLogins.Unprotect(request.Grant);
        if (grant is null)
        {
            await RejectAnonymousAsync(http, audit, "web.login.reject", "Autorizzazione non valida o scaduta", ct);
            return Results.Problem("Autorizzazione scaduta: riapri la connessione dal portale.", statusCode: StatusCodes.Status403Forbidden);
        }

        async Task<IResult> RejectAsync(string reason, IResult result)
        {
            await audit.WriteAsync(new AuditEntry("web.login.reject", grant.Email, Success: false, AssetId: grant.AssetId, Details: reason), http, ct);
            return result;
        }

        if (grant.AuthMethod == LauncherClaims.MethodLocal)
        {
            // Come per la sessione del portale: anche la rete deve essere ancora tra quelle dell'accesso locale.
            if (!settings.Portal.AllowLocalAdminConnections || !await principals.IsBreakGlassAsync(grant.Email, ct)
                || !string.Equals(grant.ClientIp, http.Connection.RemoteIpAddress?.ToString(), StringComparison.Ordinal)
                || !NetworkAllowList.IsAllowed(settings.Portal.LocalLoginNetworks, http))
            {
                return await RejectAsync("Admin locale non più abilitato, da un altro indirizzo o da una rete non più ammessa",
                    Results.Problem("Accesso non consentito.", statusCode: StatusCodes.Status403Forbidden));
            }
        }
        else
        {
            var auth = http.Request.Headers.Authorization.Count > 0 ? await http.AuthenticateAsync(AuthSchemes.Connector) : null;
            if (auth is not { Succeeded: true } || !string.Equals(auth.Principal.GetEmail(), grant.Email, StringComparison.OrdinalIgnoreCase))
            {
                return await RejectAsync("Token 365 mancante, non valido o di un altro utente", Results.Unauthorized());
            }
        }

        if (!grant.CredentialIds.Contains(request.CredentialId))
        {
            return await RejectAsync("Credenziale non proposta per questa pagina",
                Results.Problem("Credenziale non disponibile per questa pagina.", statusCode: StatusCodes.Status403Forbidden));
        }

        var asset = await inventory.GetAssetAsync(grant.AssetId, grant.Email, ct);
        var connection = asset?.Connections.FirstOrDefault(c => c.Key == grant.ConnectionKey);
        if (connection is { HostFromHudu: false })
        {
            return await RejectAsync("Indirizzo della connessione non presente in Hudu",
                Results.Problem("Accesso con le credenziali di Hudu non disponibile per questo indirizzo.", statusCode: StatusCodes.Status409Conflict));
        }

        if (asset is null || connection?.WebUrl is not { } webUrl)
        {
            return await RejectAsync("Asset o connessione non più disponibili",
                Results.Problem("La connessione non è più disponibile.", statusCode: StatusCodes.Status409Conflict));
        }

        var options = WebOptionCatalog.Resolve(webUrl, settings.WebDefaults, WebOptionCatalog.Catalog.Parse(connection.Settings.Web));
        var chosen = WebLoginService.Candidates(asset, connection, await inventory.GetCompanyPasswordsAsync(asset.Asset.CompanyId, ct))
            .FirstOrDefault(p => p.Id == request.CredentialId);
        if (options.Login == "off" || chosen is null)
        {
            return await RejectAsync(options.Login == "off" ? "Accesso web disattivato per l'asset" : "Credenziale non più collegata",
                Results.Problem("Accesso con le credenziali di Hudu non disponibile per questa pagina.", statusCode: StatusCodes.Status409Conflict));
        }

        HuduCredential secret;
        try
        {
            secret = await hudu.GetCredentialAsync(chosen.Id, ct);
        }
        catch (HuduException ex)
        {
            logger.LogWarning(ex, "Credenziale {CredentialId} non letta da Hudu", chosen.Id);
            return Results.Problem("Hudu non risponde: riprova tra poco.", statusCode: StatusCodes.Status502BadGateway);
        }

        if (secret.CompanyId != 0 && secret.CompanyId != asset.Asset.CompanyId)
        {
            return await RejectAsync("Credenziale di un altro cliente",
                Results.Problem("Credenziale non disponibile per questa pagina.", statusCode: StatusCodes.Status409Conflict));
        }

        await clients.RecordAsync(grant.Email, http, ct);
        var otp = Totp.Compute(secret.OtpSecret, DateTimeOffset.UtcNow);
        await audit.WriteAsync(new AuditEntry("web.login", grant.Email, CompanyName: asset.CompanyName, AssetId: asset.Asset.Id,
            AssetName: asset.Asset.Name, Target: webUrl, Details: $"credenziale: {chosen.Name}" + (otp is null ? "" : " + codice OTP")), http, ct);
        return Results.Ok(new WebLoginResponse(secret.Username, secret.Password, otp?.Code, otp?.SecondsLeft));
    }

    private static string? PersonalDisabled(SettingsService settings) =>
        settings.PersonalCredentialsEnabled ? null : "Le credenziali personali sono disattivate dall'amministratore.";

    /// <summary>
    /// Chiave della cassaforte del Launcher (creata al primo uso). Solo con un token 365 valido di un utente
    /// approvato: bloccare l'utente nel portale basta a rendere inutilizzabile il file nei suoi Documenti.
    /// </summary>
    private static async Task<IResult> PersonalKeyAsync(
        HttpContext http, PersonalCredentialService personal, SettingsService settings, AuditService audit, AuditThrottle throttle,
        LauncherClients clients, CancellationToken ct)
    {
        if (PersonalDisabled(settings) is { } disabled)
        {
            return Results.Problem(disabled, statusCode: StatusCodes.Status403Forbidden);
        }

        var email = http.User.GetEmail()!.ToLowerInvariant();
        await clients.RecordAsync(email, http, ct);
        var (vaultId, key) = await personal.GetVaultKeyAsync(email, ct);
        // Nel registro al massimo una riga ogni pochi minuti per utente (il Launcher la chiede a ogni uso).
        if (throttle.ShouldWrite("personal.key:" + email, out var more))
        {
            await audit.WriteAsync(new AuditEntry("personal.key", email,
                Details: "chiave della cassaforte al Launcher" + (more > 0 ? $" (+{more} richieste prima)" : "")), http, ct);
        }

        return Results.Ok(new PersonalKeyResponse(vaultId, Convert.ToBase64String(key)));
    }

    /// <summary>
    /// Preferiti e recenti dell'utente per il pannello del Launcher, con le stesse regole di visibilità del
    /// portale (gruppi). Solo nome, cliente e tipo di connessione: mai indirizzi o credenziali.
    /// </summary>
    private static async Task<IResult> LauncherConnectionsAsync(HttpContext http, InventoryService inventory, LauncherClients clients, CancellationToken ct)
    {
        // Stessa email del portale (quella dell'utente approvato), come per preferiti e registro.
        var email = http.User.GetEmail()!;
        await clients.RecordAsync(email.ToLowerInvariant(), http, ct);
        static LauncherAssetItem Item(ResolvedAsset a) => new(a.Asset.Id, a.Asset.CompanyId, a.Asset.Name, a.CompanyName,
            a.Primary is { } primary ? primary.Protocol.ToString() : null);
        var favorites = await inventory.GetFavoritesAsync(email, ct);
        var recent = await inventory.GetRecentAsync(email, 15, ct);
        return Results.Ok(new LauncherConnectionsResponse([.. favorites.Select(Item)], [.. recent.Select(Item)]));
    }

    /// <summary>Il Launcher dichiara le credenziali che ha (mai le password) e riceve quelle da cancellare.</summary>
    private static async Task<IResult> PersonalSyncAsync(
        PersonalSyncRequest request, HttpContext http, PersonalCredentialService personal, SettingsService settings, AuditService audit,
        LauncherClients clients, AccessService access, CancellationToken ct)
    {
        if (PersonalDisabled(settings) is { } disabled)
        {
            return Results.Problem(disabled, statusCode: StatusCodes.Status403Forbidden);
        }

        var items = request.Items ?? [];
        if (items.Count > PersonalCredentialService.MaxPerUser)
        {
            return Results.Problem("Troppe credenziali.", statusCode: StatusCodes.Status400BadRequest);
        }

        var email = http.User.GetEmail()!.ToLowerInvariant();
        await clients.RecordAsync(email, http, ct);
        var userAccess = await access.ForEmailAsync(email, ct);
        var result = await personal.SyncAsync(email, items, http.Request.Headers[LauncherClients.MachineHeader].ToString(), userAccess.CanSee, ct);
        await audit.WriteAsync(new AuditEntry("personal.sync", email,
            Details: $"{items.Count - result.Remove.Count} credenziali personali nel Launcher"
                     + (result.Remove.Count > 0 ? $", {result.Remove.Count} da cancellare" : "")), http, ct);
        return Results.Ok(result);
    }

    /// <summary>Biglietto creato dal portale per salvare o cambiare una credenziale personale nel Launcher.</summary>
    private static async Task<IResult> PersonalRedeemAsync(
        RedeemRequest request, HttpContext http, TicketService tickets, PersonalCredentialService personal, SettingsService settings,
        PortalPrincipalFactory principals, AuditService audit, AccessService access, CancellationToken ct)
    {
        if (PersonalDisabled(settings) is { } disabled)
        {
            return Results.Problem(disabled, statusCode: StatusCodes.Status403Forbidden);
        }

        var (ticket, error) = await AuthorizeRedeemAsync(request, http, tickets, settings, principals, audit, TicketKind.Personal, ct);
        if (ticket is null)
        {
            return error!;
        }

        var id = int.TryParse(ticket.ConnectionKey.AsSpan(PersonalTicketPrefix.Length), out var parsed) ? parsed : 0;
        var userAccess = await access.ForEmailAsync(ticket.UserEmail, ct);
        var view = (await personal.ListAsync(ticket.UserEmail, userAccess.CanSee, ct)).FirstOrDefault(v => v.Id == id);
        if (view is null)
        {
            return Results.Problem("La credenziale non esiste più o non è disponibile per te.", statusCode: StatusCodes.Status409Conflict);
        }

        await audit.WriteAsync(new AuditEntry("personal.save", ticket.UserEmail, Target: view.Name,
            Details: view.Mine is null ? "salvataggio nel Launcher" : "cambio nel Launcher"), http, ct);
        return Results.Ok(new PersonalRedeemResponse(view.Id, view.Name, [.. view.Companies.Select(c => c.Name)],
            view.Mine is { DeleteRequested: false } mine ? mine.Username : null, view.Mine?.HasOtp == true, view.Mine is { DeleteRequested: false }));
    }

    /// <summary>Il Launcher scambia il biglietto offline con le connessioni dirette degli asset scelti.</summary>
    private static async Task<IResult> RedeemOfflineAsync(
        RedeemRequest request, HttpContext http, TicketService tickets, InventoryService inventory, HuduClient hudu,
        SettingsService settings, PortalPrincipalFactory principals, AuditService audit, LauncherClients clients,
        AccessService access, ILogger<TicketService> logger, CancellationToken ct)
    {
        if (await RequireLauncherVersionAsync(http, settings, audit, ct) is { } outdated)
        {
            return outdated;
        }

        var (ticket, error) = await AuthorizeRedeemAsync(request, http, tickets, settings, principals, audit, TicketKind.Offline, ct);
        if (ticket is null)
        {
            return error!;
        }

        await clients.RecordAsync(ticket.UserEmail, http, ct);

        if (settings.Portal.OfflineMaxAssets == 0)
        {
            return Results.Problem("La cache offline è disattivata dall'amministratore.", statusCode: StatusCodes.Status403Forbidden);
        }

        var connections = new List<RedeemResponse>();
        var canOpenInHudu = (await access.ForEmailAsync(ticket.UserEmail, ct)).CanOpenInHudu;
        foreach (var assetId in TicketService.OfflineAssetIds(ticket).Take(settings.Portal.OfflineMaxAssets))
        {
            var asset = await inventory.GetAssetAsync(assetId, ticket.UserEmail, ct);
            if (asset is null)
            {
                continue;
            }

            var notes = new List<string>();
            foreach (var connection in asset.Connections.Where(c => c.CanConnectDirect && LauncherSupports(LauncherClients.VersionOf(http), c.Protocol)))
            {
                var (response, credentialNote) = await BuildConnectionAsync(asset, connection, direct: true, settings, hudu, inventory, logger, ct,
                    legacyWebTarget: !SplitsWebAddress(LauncherClients.VersionOf(http)), canOpenInHudu: canOpenInHudu,
                    personalSupported: SupportsPersonal(LauncherClients.VersionOf(http)));
                connections.Add(response);
                notes.Add($"{connection.Label}: {credentialNote}");
            }

            await audit.WriteAsync(new AuditEntry("offline.redeem", ticket.UserEmail, CompanyName: asset.CompanyName, AssetId: asset.Asset.Id,
                AssetName: asset.Asset.Name, Details: string.Join("; ", notes)), http, ct);
        }

        return Results.Ok(new OfflineBundleResponse(settings.Portal.OfflineMinutes * 60, connections));
    }

    /// <summary>
    /// Quanto è passato dalla creazione del biglietto nel browser al riscatto da parte del Launcher:
    /// conferma del browser, avvio del Launcher, accesso 365. Serve a regolare la validità del biglietto.
    /// </summary>
    private static string RedeemDelay(Ticket ticket) =>
        $"riscatto dopo {Math.Max(0, (DateTimeOffset.UtcNow - ticket.CreatedAt).TotalSeconds):0} s";

    /// <summary>
    /// Verifica comune ai riscatti: biglietto valido e non usato, token 365 dello stesso utente (o admin
    /// locale dallo stesso IP, se ammesso), tipo di biglietto giusto per l'endpoint.
    /// </summary>
    private static async Task<(Ticket? Ticket, IResult? Error)> AuthorizeRedeemAsync(
        RedeemRequest request, HttpContext http, TicketService tickets, SettingsService settings, PortalPrincipalFactory principals,
        AuditService audit, TicketKind kind, CancellationToken ct)
    {
        // Token 365 del connettore, se presente. Un token presente ma non valido è sempre un errore.
        string? tokenEmail = null;
        if (http.Request.Headers.Authorization.Count > 0)
        {
            var auth = await http.AuthenticateAsync(AuthSchemes.Connector);
            tokenEmail = auth.Succeeded ? auth.Principal.GetEmail() : null;
            if (tokenEmail is null)
            {
                return (null, Results.Unauthorized());
            }
        }

        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var redeemed = await tickets.RedeemAsync(request.Ticket ?? "", tokenEmail, clientIp, ct);
        var actor = tokenEmail ?? (redeemed?.Ticket.UserEmail is { Length: > 0 } owner ? owner : "anonimo");
        if (redeemed is null || redeemed.Error != RedeemError.None)
        {
            var reason = redeemed?.Error switch
            {
                RedeemError.Expired => "scaduto (" + RedeemDelay(redeemed.Ticket) + ")",
                RedeemError.AlreadyUsed => "già usato",
                RedeemError.WrongUser when tokenEmail is null => "senza token 365",
                RedeemError.WrongUser => $"emesso per {redeemed.Ticket.UserEmail}",
                RedeemError.WrongClient => $"admin locale da un altro indirizzo (emesso per {redeemed.Ticket.ClientIp})",
                _ => "inesistente",
            };
            if (tokenEmail is null && redeemed is null or { Error: RedeemError.NotFound })
            {
                await RejectAnonymousAsync(http, audit, "ticket.reject", "Biglietto " + reason, ct);
            }
            else
            {
                await audit.WriteAsync(new AuditEntry("ticket.reject", actor, Success: false, AssetId: redeemed?.Ticket.AssetId is > 0 ? redeemed.Ticket.AssetId : null,
                    Details: "Biglietto " + reason), http, ct);
            }

            return (null, redeemed?.Error == RedeemError.WrongUser && tokenEmail is null
                ? Results.Unauthorized()
                : Results.Problem("Biglietto non valido o scaduto: rilanciare la connessione dal portale.", statusCode: StatusCodes.Status403Forbidden));
        }

        var ticket = redeemed.Ticket;
        if (KindOf(ticket) != kind)
        {
            await audit.WriteAsync(new AuditEntry("ticket.reject", ticket.UserEmail, Success: false, Details: "Biglietto usato sull'endpoint sbagliato"), http, ct);
            return (null, Results.Problem("Biglietto non valido per questa richiesta.", statusCode: StatusCodes.Status400BadRequest));
        }

        if (ticket.AuthMethod == LauncherClaims.MethodLocal
            && (!settings.Portal.AllowLocalAdminConnections || !await principals.IsBreakGlassAsync(ticket.UserEmail, ct)))
        {
            await audit.WriteAsync(new AuditEntry("ticket.reject", ticket.UserEmail, Success: false, AssetId: ticket.AssetId > 0 ? ticket.AssetId : null,
                Details: "Connessioni senza 365 disattivate o utente non più admin"), http, ct);
            return (null, Results.Problem("Le connessioni senza Microsoft 365 non sono abilitate.", statusCode: StatusCodes.Status403Forbidden));
        }

        return (ticket, null);
    }

    public static TicketKind KindOf(Ticket ticket) =>
        ticket.OfflineAssets is not null ? TicketKind.Offline
        : ticket.ConnectionKey.StartsWith(PersonalTicketPrefix, StringComparison.Ordinal) ? TicketKind.Personal
        : TicketKind.Connection;

    /// <summary>Chiave dei biglietti per salvare una credenziale personale nel Launcher: "personal:ID".</summary>
    public const string PersonalTicketPrefix = "personal:";

    /// <summary>Dati di una connessione per il Launcher, con la credenziale letta da Hudu in quel momento.</summary>
    private static async Task<(RedeemResponse Response, string CredentialNote)> BuildConnectionAsync(
        ResolvedAsset asset, ResolvedConnection connection, bool direct, SettingsService settings, HuduClient hudu, InventoryService inventory,
        ILogger logger, CancellationToken ct, bool legacyWebTarget = false, bool canOpenInHudu = true, bool personalSupported = true,
        bool sshKeysSupported = false)
    {
        var gatewayName = direct ? null : await inventory.GetPeerNameAsync(connection.GatewayPeerId!, ct);
        RedeemCredential? credential = null;
        string? warning = null;
        // Le interfacce web si aprono nel browser: utente e password si prendono da Hudu, non dal Launcher.
        // Database e servizi TCP generici: la password la scrive il tecnico nel suo programma, non si invia.
        var sendsPassword = connection.HostFromHudu
            && connection.Protocol is not (ConnectionProtocol.Http or ConnectionProtocol.Https or ConnectionProtocol.Oracle or ConnectionProtocol.Tcp);
        if (sendsPassword && connection.PasswordId is { } credentialId)
        {
            try
            {
                var secret = await hudu.GetCredentialAsync(credentialId, ct);
                if (secret.CompanyId == 0 || secret.CompanyId == asset.Asset.CompanyId)
                {
                    credential = new RedeemCredential(secret.Username, secret.Password);
                    if (sshKeysSupported && connection.Protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp)
                    {
                        // Chiavi allegate alla credenziale: un problema qui non blocca l'accesso con la password.
                        try
                        {
                            var keys = await hudu.GetCredentialKeysAsync(credentialId, ct);
                            credential = credential with { SshKeys = keys.Count == 0 ? null : [.. keys.Select(k => new RedeemSshKey(k.Name, k.PrivateKey))] };
                        }
                        catch (HuduException ex)
                        {
                            logger.LogWarning(ex, "Allegati della credenziale {CredentialId} non letti da Hudu", credentialId);
                            warning = "Chiavi SSH della credenziale non disponibili (Hudu non risponde): si usa la password.";
                        }
                    }
                }
            }
            catch (HuduException ex)
            {
                logger.LogWarning(ex, "Credenziale {CredentialId} non letta da Hudu", credentialId);
                warning = "Credenziale non disponibile (Hudu non risponde): inserirla a mano.";
            }
        }

        // Credenziale personale: nessun segreto dal portale, solo quale copia usare dalla cassaforte del Launcher
        // (stesse regole delle password di Hudu: mai verso indirizzi che non vengono da Hudu).
        RedeemPersonal? personal = null;
        if (connection.HostFromHudu && connection.PersonalCredentialId is { } personalId
            && connection.Protocol is not (ConnectionProtocol.Oracle or ConnectionProtocol.Tcp))
        {
            if (personalSupported)
            {
                personal = new RedeemPersonal(personalId, connection.PasswordName ?? "");
            }
            else
            {
                warning = $"La credenziale personale \"{connection.PasswordName}\" richiede il Launcher {PersonalCredentialsVersion} o successivo: aggiornalo, oppure inseriscila a mano.";
            }
        }

        var response = new RedeemResponse(
            connection.Protocol,
            asset.Asset.Name,
            asset.CompanyName,
            connection.Label,
            // Connessione diretta: niente jump host e niente password di RustDesk.
            direct ? null : new RedeemGateway(connection.GatewayPeerId!, settings.RustDesk.ConnectionPassword, settings.RustDesk.ClientPath, gatewayName),
            new RedeemTarget(TargetHost(connection, legacyWebTarget), connection.Port),
            credential,
            $"launcher-{asset.Asset.Id}-{connection.Key.Replace(':', '-')}",
            warning,
            connection.Protocol == ConnectionProtocol.Rdp
                ? RdpOptionCatalog.Resolve(settings.RdpDefaults, RdpOptionCatalog.Parse(connection.Settings.Rdp))
                : null,
            connection.Protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Telnet ? settings.Terminal : null,
            // "Apri in Hudu" nel Launcher solo se il gruppo lo consente.
            canOpenInHudu ? asset.Asset.HuduUrl : null,
            connection.WebUrl is { } webUrl
                ? WebOptionCatalog.Resolve(webUrl, settings.WebDefaults, WebOptionCatalog.Catalog.Parse(connection.Settings.Web))
                : null,
            Database: connection.Protocol == ConnectionProtocol.Oracle
                ? new RedeemDatabase(connection.Settings.DatabaseName ?? "", connection.Settings.DatabaseKind ?? DatabaseKinds.ServiceName,
                    connection.Username, connection.PasswordName)
                : null,
            PersonalCredential: personal is not null && sendsPassword ? personal : null);
        var note = personal is not null ? $"credenziale personale: {connection.PasswordName}"
            : credential is { SshKeys.Count: > 0 } ? $"credenziale: {connection.PasswordName} + {credential.SshKeys.Count} chiavi SSH"
            : credential is not null ? $"credenziale: {connection.PasswordName}"
            : !sendsPassword && connection.PasswordName is not null ? $"credenziale indicata senza password: {connection.PasswordName}"
            : "senza credenziale";
        return (response, note);
    }

    /// <summary>Prima versione del Launcher con la cassaforte delle credenziali personali.</summary>
    public const string PersonalCredentialsVersion = "1.6.0";

    public static bool SupportsPersonal(string? version) => LauncherVersion.Compare(version, PersonalCredentialsVersion + "-ci.0") >= 0;

    /// <summary>Prima versione del Launcher che accede con le chiavi SSH (anche quelle allegate in Hudu).</summary>
    public const string SshKeysVersion = "1.7.4";

    public static bool SupportsSshKeys(string? version) => LauncherVersion.Compare(version, SshKeysVersion + "-ci.0") >= 0;

    /// <summary>Dalla 1.5.7 il tunnel va all'IP e il nome della pagina viaggia solo nell'indirizzo del browser.</summary>
    public const string SplitWebAddressVersion = "1.5.7";

    public static bool SplitsWebAddress(string? version) => LauncherVersion.Compare(version, SplitWebAddressVersion + "-ci.0") >= 0;

    /// <summary>
    /// Destinazione del tunnel: l'IP. I Launcher precedenti instradano nel tunnel solo l'host della
    /// destinazione, quindi per loro resta il nome della pagina (come prima).
    /// </summary>
    public static string TargetHost(ResolvedConnection connection, bool legacyWebTarget) =>
        legacyWebTarget && connection.WebUrl is { } page && Uri.TryCreate(page, UriKind.Absolute, out var url)
            ? url.Host.Trim('[', ']')
            : connection.Host!;

    /// <summary>Prima versione del Launcher che apre WinBox, Oracle e i tunnel TCP generici.</summary>
    public const string NewProtocolsVersion = "1.5.2";

    /// <summary>Prima versione del Launcher con la scheda dei file (SFTP, SCP, FTP).</summary>
    public const string FileProtocolsVersion = "1.6.6";

    /// <summary>
    /// I Launcher precedenti non conoscono i nuovi protocolli (non saprebbero leggere la risposta):
    /// per loro la connessione si rifiuta con 426, così il Launcher propone l'aggiornamento.
    /// </summary>
    public static bool LauncherSupports(string? version, ConnectionProtocol protocol) =>
        MinimumLauncher(protocol) is not { } minimum
        // Anche le build di prova della stessa versione (1.5.2-ci.N) li conoscono già.
        || LauncherVersion.Compare(version, minimum + "-ci.0") >= 0;

    /// <summary>Prima versione del Launcher che conosce il protocollo (null: tutte).</summary>
    public static string? MinimumLauncher(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Winbox or ConnectionProtocol.Oracle or ConnectionProtocol.Tcp => NewProtocolsVersion,
        ConnectionProtocol.Sftp or ConnectionProtocol.Scp or ConnectionProtocol.Ftp => FileProtocolsVersion,
        _ => null,
    };

    private static string Describe(ResolvedConnection c, bool direct = false) =>
        $"{c.Protocol.ToString().ToLowerInvariant()}://{c.Host}:{c.Port} " + (direct ? "diretta" : $"via {c.GatewayPeerId}");
}
