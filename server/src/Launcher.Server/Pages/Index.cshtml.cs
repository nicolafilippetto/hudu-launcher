using Launcher.Server.Audit;
using Launcher.Server.Connections;
using Launcher.Server.Data;
using Launcher.Server.Inventory;
using Launcher.Server.Security;
using Launcher.Server.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Pages;

/// <summary>Scheda di una connessione aggiuntiva (o della console) nell'editor.</summary>
public sealed class ExtraForm
{
    public int? Id { get; set; }
    public string? Label { get; set; }
    public string? Protocol { get; set; }
    public string? Host { get; set; }
    public string? Port { get; set; }
    public string? PasswordId { get; set; }
    public string? Gateway { get; set; }
    public bool NoGateway { get; set; }
    public bool Remove { get; set; }
    /// <summary>Nome per il browser (FQDN o indirizzo completo), solo per le pagine web: il tunnel resta sull'IP.</summary>
    public string? Address { get; set; }
    public Dictionary<string, string?> Rdp { get; set; } = [];
    public Dictionary<string, string?> Web { get; set; } = [];
    public string? DatabaseName { get; set; }
    public string? DatabaseKind { get; set; }
}

public sealed class AssetForm
{
    public int AssetId { get; set; }
    public string? Protocol { get; set; }
    public string? Host { get; set; }
    public string? Port { get; set; }
    public string? PasswordId { get; set; }
    public string? Gateway { get; set; }
    public bool NoGateway { get; set; }
    public bool Hidden { get; set; }
    public string? Note { get; set; }
    public List<ExtraForm> Extras { get; set; } = [];
    /// <summary>Opzioni RDP: chiave → valore; vuoto = predefinito.</summary>
    public Dictionary<string, string?> Rdp { get; set; } = [];
    /// <summary>"" = FQDN dell'IPAM (predefinito), "ip" = IP.</summary>
    public string? WebAddress { get; set; }
    public Dictionary<string, string?> Web { get; set; } = [];
    public string? DatabaseName { get; set; }
    public string? DatabaseKind { get; set; }
    /// <summary>Scheda della console (null se l'asset non ne ha): i campi vuoti seguono Hudu.</summary>
    public ExtraForm? Console { get; set; }
    public bool ConsoleHidden { get; set; }
}

/// <summary>Modifica in blocco: campo vuoto = invariato.</summary>
public sealed class BulkForm
{
    public string? AssetIds { get; set; }
    /// <summary>"" invariato, "auto" toglie il gateway impostato a mano, "set" usa <see cref="Gateway"/>.</summary>
    public string? GatewayMode { get; set; }
    public string? Gateway { get; set; }
    /// <summary>"" invariata, "auto" credenziale da Hudu, oppure l'ID della credenziale.</summary>
    public string? PasswordId { get; set; }
    /// <summary>"" invariato, "auto" dedotto, oppure il protocollo.</summary>
    public string? Protocol { get; set; }
    /// <summary>"" invariata, "hide" o "show".</summary>
    public string? Visibility { get; set; }
}

public sealed record BulkEditorViewModel(
    IReadOnlyList<ResolvedAsset> Assets,
    IReadOnlyList<CachedPassword>? Passwords,
    BulkForm Form,
    IReadOnlyList<string> Errors,
    IReadOnlyList<PersonalOption>? Personal = null);

public sealed record EditorViewModel(
    ResolvedAsset Asset,
    IReadOnlyList<CachedPassword> Passwords,
    IReadOnlyList<ExtraConnection> Extras,
    ConnectionProtocol GuessedProtocol,
    IReadOnlyList<string> Errors,
    IReadOnlyDictionary<string, string> RdpDefaults,
    IReadOnlyDictionary<string, string> WebDefaults,
    ExtraConnection? ConsoleRow,
    (ConnectionProtocol Protocol, string Host, int Port, string? Url)? HuduConsole,
    IReadOnlyList<PersonalOption>? Personal = null)
{
    public bool HasConsole => HuduConsole is not null || ConsoleRow is not null;
}

/// <summary>
/// Impostazioni avanzate di una scheda dell'editor. <see cref="Prefix"/> è il prefisso dei nomi dei
/// campi: "" per la principale, "Extras[0]." per un'aggiuntiva, "Console." per la console.
/// </summary>
public sealed record ConnectionAdvancedModel(
    string Prefix,
    string? Rdp,
    string? Web,
    string? DatabaseName,
    string? DatabaseKind,
    IReadOnlyDictionary<string, string> RdpDefaults,
    IReadOnlyDictionary<string, string> WebDefaults);

/// <summary>Pulsante di connessione nell'elenco asset.</summary>
public sealed record ConnectButtonModel(int AssetId, ResolvedConnection Connection, string CssClass);

/// <summary>Connessione aggiuntiva (o console) validata, pronta da salvare.</summary>
internal sealed record ParsedExtra(
    ExtraForm Form, string Label, ConnectionProtocol? Protocol, string? Host, int? Port, string? Url, int? PasswordId, string? Gateway,
    string? Rdp, string? Web, string? DatabaseName, string? DatabaseKind, bool NoGateway = false)
{
    public bool IsEmptyConsole => Label == "Console" && Protocol is null && Host is null && Port is null && Url is null && PasswordId is null
        && Gateway is null && !NoGateway && Rdp is null && Web is null && DatabaseName is null;
}

public sealed record HomeViewModel(IReadOnlyList<ResolvedAsset> Favorites, IReadOnlyList<ResolvedAsset> Recent, SyncState? Sync, int CompanyCount,
    LauncherStatus? Launcher = null);

/// <summary>Risultati di ricerca; ScopeCompany valorizzato se la ricerca è limitata a un cliente.</summary>
public sealed record SearchViewModel(string Query, IReadOnlyList<ResolvedAsset> Results, CachedCompany? ScopeCompany = null);

public sealed class IndexModel(InventoryService inventory, AppDbContext db, AuditService audit, SettingsService settings, SyncService sync,
    LauncherReleases releases, LauncherClients clients, AccessService access) : LauncherPageModel
{
    private UserAccess? _access;

    /// <summary>Accesso dell'utente corrente (gruppo e permessi), letto una volta per richiesta.</summary>
    private async Task<UserAccess> AccessAsync(CancellationToken ct) => _access ??= await access.ForUserAsync(User, ct);

    /// <summary>Il gruppo dell'utente non può modificare le connessioni.</summary>
    private static ObjectResult EditDenied() => new(new ProblemDetails
    {
        Status = StatusCodes.Status403Forbidden,
        Detail = "Il tuo gruppo non può modificare le connessioni: chiedi a un amministratore.",
    })
    { StatusCode = StatusCodes.Status403Forbidden };

    /// <summary>Cliente, se esiste e l'utente lo vede.</summary>
    private async Task<CachedCompany?> VisibleCompanyAsync(int? companyId, CancellationToken ct) =>
        companyId is { } id && (await AccessAsync(ct)).CanSee(id)
            ? await db.Companies.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
            : null;

    /// <summary>Valore dei menu per "nessuna" scelta esplicita (es. nessuna credenziale).</summary>
    public const string NoneValue = "none";

    public IReadOnlyList<CompanySummary> Companies { get; private set; } = [];
    public CompanyView? Company { get; private set; }
    public SearchViewModel? Search { get; private set; }
    public HomeViewModel? Home { get; private set; }
    public int? CompanyId { get; private set; }
    public bool ShowHidden { get; private set; }

    public async Task OnGetAsync(int? c, string? q, bool hidden, CancellationToken ct)
    {
        Companies = await inventory.GetCompaniesAsync(Email, ct);
        ShowHidden = hidden;
        CompanyId = c;
        var scope = await VisibleCompanyAsync(c, ct);
        if (!string.IsNullOrWhiteSpace(q))
        {
            Search = await BuildSearchAsync(q, scope, ct);
        }
        else if (c is { } companyId)
        {
            Company = await inventory.GetCompanyAsync(companyId, Email, hidden, ct);
        }
        else
        {
            Home = await BuildHomeAsync(ct);
        }

        ViewData["Query"] = q;
        if (scope is not null)
        {
            // Dentro un cliente la ricerca in alto resta nel cliente, salvo "Cerca ovunque".
            ViewData["ScopeCompanyId"] = scope.Id;
            ViewData["ScopeCompanyName"] = scope.Name;
        }
    }

    public async Task<IActionResult> OnGetSearchAsync(string? q, int? c, CancellationToken ct)
    {
        var scope = await VisibleCompanyAsync(c, ct);
        if (string.IsNullOrWhiteSpace(q))
        {
            if (scope is not null)
            {
                var company = await inventory.GetCompanyAsync(scope.Id, Email, false, ct);
                return Partial("_Company", company!);
            }

            return Partial("_Home", await BuildHomeAsync(ct));
        }

        return Partial("_Search", await BuildSearchAsync(q, scope, ct));
    }

    private async Task<SearchViewModel> BuildSearchAsync(string q, CachedCompany? scope, CancellationToken ct) =>
        new(q.Trim(), await inventory.SearchAsync(q, Email, scope?.Id, ct), scope);

    public async Task<IActionResult> OnGetEditorAsync(int assetId, CancellationToken ct)
    {
        if (!(await AccessAsync(ct)).CanEditConnections)
        {
            return EditDenied();
        }

        var model = await BuildEditorAsync(assetId, [], ct);
        return model is null ? NotFound() : Partial("_AssetEditor", model);
    }

    /// <summary>
    /// Elenco dei dispositivi RustDesk per il campo "gateway" (caricato una volta per pagina): serve solo a chi
    /// modifica le connessioni, gli altri non vedono la rubrica.
    /// </summary>
    public async Task<IActionResult> OnGetPeersAsync(CancellationToken ct)
    {
        if (!(await AccessAsync(ct)).CanEditConnections)
        {
            return EditDenied();
        }

        var peers = await inventory.GetPeersAsync(ct);
        return new JsonResult(peers.Select(p => new { id = p.Id, label = Format.PeerLabel(p), book = p.AddressBook }));
    }

    public async Task<IActionResult> OnPostSaveAssetAsync([FromForm] AssetForm form, CancellationToken ct)
    {
        var userAccess = await AccessAsync(ct);
        if (!userAccess.CanEditConnections)
        {
            return EditDenied();
        }

        var asset = await userAccess.Visible(db.Assets.AsNoTracking()).FirstOrDefaultAsync(a => a.Id == form.AssetId, ct);
        if (asset is null)
        {
            return NotFound();
        }

        // Solo le password collegate all'asset in Hudu (assegnate o related); una scelta già salvata
        // resta valida al salvataggio degli altri campi, ma la connessione la segnala da correggere.
        var companyPasswords = (await inventory.GetLinkedPasswordsAsync(asset, ct)).Select(p => p.Id)
            .Concat(await db.AssetSettings.AsNoTracking().Where(s => s.AssetId == asset.Id && s.PasswordId != null).Select(s => s.PasswordId!.Value).ToListAsync(ct))
            .Concat(await db.ExtraConnections.AsNoTracking().Where(e => e.AssetId == asset.Id && e.PasswordId != null).Select(e => e.PasswordId!.Value).ToListAsync(ct))
            // Credenziali personali previste per il cliente: salvate come ID negativi.
            .Concat((await inventory.GetPersonalOptionsAsync(asset.CompanyId, Email, ct)).Select(o => PersonalCredentialRef.ToPasswordId(o.Id)))
            .Distinct()
            .ToList();
        var errors = new List<string>();
        var protocol = ParseProtocol(form.Protocol, "Protocollo", errors);
        var host = ParseHost(form.Host, "Indirizzo", errors);
        var previousHost = await db.AssetSettings.AsNoTracking().Where(s => s.AssetId == asset.Id).Select(s => s.Host).FirstOrDefaultAsync(ct);
        if (host is not null && !string.Equals(host, ConnectionResolver.SelfHost, StringComparison.OrdinalIgnoreCase)
            && !asset.AddressList().Contains(host, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(host, previousHost, StringComparison.OrdinalIgnoreCase))
        {
            // Solo IP dell'IPAM (assegnati o correlati all'asset): così gli indirizzi si correggono in Hudu, non nel portale.
            errors.Add($"L'indirizzo {host} non è nell'IPAM di Hudu per questo asset: caricalo in Hudu e premi \"Aggiorna da Hudu\".");
            host = null;
        }
        var port = ParsePort(form.Port, "Porta", errors);
        // "Nessuna" credenziale e "nessun gateway" sono scelte esplicite: niente avvisi su quei campi.
        var noPassword = form.PasswordId == NoneValue;
        var passwordId = noPassword ? null : ParsePassword(form.PasswordId, companyPasswords, errors);
        var gateway = form.NoGateway ? null : ParseGateway(form.Gateway, errors);
        // Host e gateway scritti a mano: solo indirizzi di Hudu per l'asset e dispositivi della rubrica RustDesk.
        // Un valore già salvato resta accettato, per poter salvare gli altri campi.
        var huduHosts = ConnectionResolver.HuduHosts(asset);
        var peerIds = (await inventory.GetPeersAsync(ct)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var savedRows = await db.ExtraConnections.AsNoTracking().Where(e => e.AssetId == asset.Id).ToListAsync(ct);
        var savedGateway = await db.AssetSettings.AsNoTracking().Where(s => s.AssetId == asset.Id).Select(s => s.GatewayPeerId).FirstOrDefaultAsync(ct);
        CheckGateway(gateway, savedGateway, peerIds, "Connessione principale", errors);
        var rules = new ExtraRules(huduHosts, peerIds, savedRows);
        var note = string.IsNullOrWhiteSpace(form.Note) ? null : form.Note.Trim();
        // Si salvano solo le opzioni del protocollo effettivo (quello scelto o, se automatico, quello dedotto
        // come mostra l'editor): le sezioni degli altri protocolli sono nascoste e non devono restare attive.
        var layout = await db.LayoutConfigs.AsNoTracking().FirstOrDefaultAsync(l => l.LayoutId == asset.LayoutId, ct);
        var effective = protocol ?? ConnectionResolver.GuessProtocol(asset.OperatingSystem, layout, await OwnPeerAsync(asset, ct));
        var rdp = effective == ConnectionProtocol.Rdp ? RdpOptionCatalog.Clean(form.Rdp) : new Dictionary<string, string>();
        var web = effective is ConnectionProtocol.Http or ConnectionProtocol.Https ? WebOptionCatalog.Catalog.Clean(form.Web) : new Dictionary<string, string>();
        if (effective == ConnectionProtocol.Tcp)
        {
            // "Altro": la credenziale non si usa e il campo è nascosto.
            passwordId = null;
            noPassword = false;
        }

        if (note?.Length > 500)
        {
            errors.Add("La nota supera i 500 caratteri.");
        }

        string? webAddress = null;
        if (form.WebAddress == ConnectionResolver.WebAddressIp)
        {
            webAddress = ConnectionResolver.WebAddressIp;
        }
        else if (!string.IsNullOrEmpty(form.WebAddress))
        {
            errors.Add("Indirizzo delle pagine web non valido.");
        }

        var (databaseName, databaseKind) = ParseDatabase(protocol, form.DatabaseName, form.DatabaseKind, "Connessione principale", errors);
        if (protocol == ConnectionProtocol.Tcp && port is null)
        {
            errors.Add("Connessione principale: indicare la porta del servizio.");
        }

        var extras = new List<ParsedExtra>();
        foreach (var extra in form.Extras.Where(e => !e.Remove))
        {
            if (ParseExtra(extra, isConsole: false, companyPasswords, errors, rules) is { } parsed)
            {
                extras.Add(parsed);
            }
        }

        ParsedExtra? console = null;
        if (form.Console is { } consoleForm && !form.ConsoleHidden)
        {
            console = ParseExtra(consoleForm, isConsole: true, companyPasswords, errors, rules);
        }

        if (extras.Count > 10)
        {
            errors.Add("Massimo 10 connessioni aggiuntive per asset.");
        }

        if (errors.Count > 0)
        {
            var model = await BuildEditorAsync(form.AssetId, errors, ct);
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return Partial("_AssetEditor", model!);
        }

        var now = DateTimeOffset.UtcNow;
        var setting = await db.AssetSettings.FindAsync([asset.Id], ct);
        var isEmpty = protocol is null && host is null && port is null && passwordId is null && gateway is null && !form.Hidden && note is null
            && rdp.Count == 0 && webAddress is null && web.Count == 0 && databaseName is null && !form.NoGateway && !noPassword;
        if (isEmpty)
        {
            if (setting is not null)
            {
                db.AssetSettings.Remove(setting);
            }
        }
        else
        {
            if (setting is null)
            {
                setting = new AssetSetting { AssetId = asset.Id };
                db.AssetSettings.Add(setting);
            }

            setting.Protocol = protocol;
            setting.Host = host;
            setting.Port = port;
            setting.PasswordId = passwordId;
            setting.GatewayPeerId = gateway;
            setting.NoGateway = form.NoGateway;
            setting.NoPassword = noPassword;
            setting.Hidden = form.Hidden;
            setting.Note = note;
            setting.RdpOptions = RdpOptionCatalog.Serialize(rdp);
            // L'URL scritto a mano delle versioni precedenti non si usa più: si toglie al salvataggio.
            setting.WebUrl = null;
            setting.WebAddress = webAddress;
            setting.WebOptions = OptionCatalog.Serialize(web);
            setting.DatabaseName = databaseName;
            setting.DatabaseKind = databaseKind;
            setting.UpdatedAt = now;
            setting.UpdatedBy = Email;
        }

        var existing = await db.ExtraConnections.Where(e => e.AssetId == asset.Id).ToListAsync(ct);
        var kept = new HashSet<int>();
        foreach (var extra in extras)
        {
            var row = extra.Form.Id is { } id ? existing.FirstOrDefault(e => e.Id == id && !e.IsConsole) : null;
            if (row is null)
            {
                row = new ExtraConnection { AssetId = asset.Id, Label = "" };
                db.ExtraConnections.Add(row);
            }
            else
            {
                kept.Add(row.Id);
            }

            Apply(row, extra, now);
        }

        // Console: nascosta, modificata (i campi vuoti seguono Hudu) o di nuovo come in Hudu (nessuna riga).
        var consoleRow = existing.FirstOrDefault(e => e.IsConsole);
        if (form.Console is not null && (form.ConsoleHidden || console is { IsEmptyConsole: false }))
        {
            if (consoleRow is null)
            {
                consoleRow = new ExtraConnection { AssetId = asset.Id, Label = "Console", IsConsole = true };
                db.ExtraConnections.Add(consoleRow);
            }
            else
            {
                kept.Add(consoleRow.Id);
            }

            consoleRow.Hidden = form.ConsoleHidden;
            if (console is not null)
            {
                Apply(consoleRow, console, now);
            }
            else
            {
                consoleRow.UpdatedAt = now;
                consoleRow.UpdatedBy = Email;
            }
        }
        else if (form.Console is null && consoleRow is not null)
        {
            // Scheda non inviata (console sparita da Hudu): la modifica resta, se Hudu la riproponesse.
            kept.Add(consoleRow.Id);
        }

        db.ExtraConnections.RemoveRange(existing.Where(e => !kept.Contains(e.Id)));
        await db.SaveChangesAsync(ct);

        var company = await db.Companies.AsNoTracking().Where(c => c.Id == asset.CompanyId).Select(c => c.Name).FirstOrDefaultAsync(ct);
        await audit.WriteAsync(new AuditEntry("asset.update", Email, CompanyName: company, AssetId: asset.Id, AssetName: asset.Name,
            Details: Summarize(protocol, host, port, passwordId, gateway, form.Hidden, extras.Count)
                     + (extras.Count > 0 ? "; aggiuntive: " + string.Join(", ", extras.Select(Describe)) : "")
                     + (console is { IsEmptyConsole: false } ? "; console: " + Describe(console) : "")
                     + (form.Console is null ? "" : form.ConsoleHidden ? "; console nascosta" : console is { IsEmptyConsole: false } ? "; console modificata" : "")
                     + (databaseName is null ? "" : $"; database {databaseName}")
                     + (rdp.Count > 0 ? "; RDP: " + RdpOptionCatalog.Describe(rdp) : "")
                     + (webAddress is null ? "" : "; pagine web su IP")
                     + (web.Count > 0 ? "; Web: " + WebOptionCatalog.Catalog.Describe(web) : "")), HttpContext, ct);

        var resolved = await inventory.GetAssetAsync(asset.Id, Email, ct);
        ViewData["ShowCompany"] = Request.Query["context"] == "list";
        return Partial("_AssetRow", resolved!);
    }

    /// <summary>Asset modificabili insieme in una volta.</summary>
    public const int MaxBulkAssets = 200;

    public async Task<IActionResult> OnGetBulkEditorAsync(string? ids, CancellationToken ct)
    {
        if (!(await AccessAsync(ct)).CanEditConnections)
        {
            return EditDenied();
        }

        var model = await BuildBulkEditorAsync(new BulkForm { AssetIds = ids }, [], ct);
        return model is null ? NotFound() : Partial("_BulkEditor", model);
    }

    /// <summary>Stessa modifica su più asset: gateway, credenziale, protocollo, visibilità.</summary>
    public async Task<IActionResult> OnPostBulkAsync([FromForm] BulkForm form, CancellationToken ct)
    {
        var userAccess = await AccessAsync(ct);
        if (!userAccess.CanEditConnections)
        {
            return EditDenied();
        }

        var ids = ParseIds(form.AssetIds);
        var assets = await userAccess.Visible(db.Assets.AsNoTracking()).Where(a => ids.Contains(a.Id)).ToListAsync(ct);
        if (assets.Count == 0)
        {
            return NotFound();
        }

        var errors = new List<string>();
        var changes = new List<string>();
        var gatewayMode = form.GatewayMode ?? "";
        string? gateway = null;
        if (gatewayMode == "set")
        {
            gateway = ParseGateway(form.Gateway, errors);
            CheckGateway(gateway, null, (await inventory.GetPeersAsync(ct)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal), "Gateway", errors);
            if (gateway is null && errors.Count == 0)
            {
                errors.Add("Indicare il gateway RustDesk.");
            }

            changes.Add("gateway " + gateway);
        }
        else if (gatewayMode == "auto")
        {
            changes.Add("gateway automatico");
        }
        else if (gatewayMode == "none")
        {
            changes.Add("nessun gateway (solo diretta)");
        }
        else if (gatewayMode.Length > 0)
        {
            errors.Add("Scelta del gateway non valida.");
        }

        var passwordMode = form.PasswordId ?? "";
        int? passwordId = null;
        if (passwordMode == "auto")
        {
            changes.Add("credenziale automatica");
        }
        else if (passwordMode.Length > 0)
        {
            var companies = assets.Select(a => a.CompanyId).Distinct().ToList();
            if (companies.Count != 1)
            {
                errors.Add("La credenziale si imposta in blocco solo per asset dello stesso cliente.");
            }
            else
            {
                // In blocco solo una password collegata in Hudu a tutti gli asset scelti.
                var companyPasswords = await LinkedToAllAsync(assets, ct);
                var personalIds = (await inventory.GetPersonalOptionsAsync(assets[0].CompanyId, Email, ct)).Select(o => PersonalCredentialRef.ToPasswordId(o.Id));
                passwordId = ParsePassword(passwordMode, companyPasswords.Select(p => p.Id).Concat(personalIds).ToList(), errors);
                changes.Add(CredentialRef(passwordId));
            }
        }

        var protocolMode = form.Protocol ?? "";
        ConnectionProtocol? protocol = null;
        if (protocolMode == "auto")
        {
            changes.Add("protocollo automatico");
        }
        else if (protocolMode.Length > 0)
        {
            protocol = ParseProtocol(protocolMode, "Protocollo", errors);
            changes.Add("protocollo " + protocol);
        }

        var visibility = form.Visibility ?? "";
        if (visibility is "hide" or "show")
        {
            changes.Add(visibility == "hide" ? "nascosti" : "visibili");
        }
        else if (visibility.Length > 0)
        {
            errors.Add("Scelta di visibilità non valida.");
        }

        if (errors.Count == 0 && changes.Count == 0)
        {
            errors.Add("Nessuna modifica scelta.");
        }

        if (errors.Count > 0)
        {
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return Partial("_BulkEditor", (await BuildBulkEditorAsync(form, errors, ct))!);
        }

        var now = DateTimeOffset.UtcNow;
        var existing = await db.AssetSettings.Where(s => ids.Contains(s.AssetId)).ToDictionaryAsync(s => s.AssetId, ct);
        foreach (var asset in assets)
        {
            if (!existing.TryGetValue(asset.Id, out var setting))
            {
                setting = new AssetSetting { AssetId = asset.Id };
                db.AssetSettings.Add(setting);
            }

            if (gatewayMode.Length > 0)
            {
                setting.GatewayPeerId = gateway;
                setting.NoGateway = gatewayMode == "none";
            }

            if (passwordMode.Length > 0)
            {
                // Credenziale scelta o automatica: annulla anche un "Nessuna" impostato prima.
                setting.PasswordId = passwordId;
                setting.NoPassword = false;
            }

            if (protocolMode.Length > 0)
            {
                setting.Protocol = protocol;
            }

            if (visibility.Length > 0)
            {
                setting.Hidden = visibility == "hide";
            }

            setting.UpdatedAt = now;
            setting.UpdatedBy = Email;
            if (setting is { Protocol: null, Host: null, Port: null, PasswordId: null, GatewayPeerId: null, Hidden: false, Note: null, RdpOptions: null, WebUrl: null, WebAddress: null, WebOptions: null, DatabaseName: null, NoGateway: false, NoPassword: false })
            {
                db.AssetSettings.Remove(setting);
            }
        }

        await db.SaveChangesAsync(ct);

        var summary = string.Join(", ", changes);
        var companyNames = await db.Companies.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        foreach (var asset in assets)
        {
            await audit.WriteAsync(new AuditEntry("asset.update", Email, CompanyName: companyNames.GetValueOrDefault(asset.CompanyId),
                AssetId: asset.Id, AssetName: asset.Name, Details: $"Modifica in blocco ({assets.Count} asset): {summary}"), HttpContext, ct);
        }

        return new JsonResult(new { count = assets.Count, message = $"{assets.Count} asset aggiornati: {summary}." });
    }

    private async Task<BulkEditorViewModel?> BuildBulkEditorAsync(BulkForm form, IReadOnlyList<string> errors, CancellationToken ct)
    {
        var assets = await inventory.GetAssetsAsync(ParseIds(form.AssetIds), Email, ct);
        if (assets.Count == 0)
        {
            return null;
        }

        var companies = assets.Select(a => a.Asset.CompanyId).Distinct().ToList();
        var passwords = companies.Count == 1 ? await LinkedToAllAsync(assets.Select(a => a.Asset).ToList(), ct) : null;
        var personal = companies.Count == 1 ? await inventory.GetPersonalOptionsAsync(companies[0], Email, ct) : null;
        return new BulkEditorViewModel(assets, passwords, form, errors, personal);
    }

    /// <summary>Password collegate in Hudu a ognuno degli asset (stesso cliente).</summary>
    private async Task<IReadOnlyList<CachedPassword>> LinkedToAllAsync(List<CachedAsset> assets, CancellationToken ct)
    {
        if (assets.Count == 0 || assets.Select(a => a.CompanyId).Distinct().Count() != 1)
        {
            return [];
        }

        var passwords = await inventory.GetCompanyPasswordsAsync(assets[0].CompanyId, ct);
        return passwords.Where(p => assets.All(p.IsLinkedTo)).ToList();
    }

    private static List<int> ParseIds(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => int.TryParse(v, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .Take(MaxBulkAssets)
            .ToList();

    /// <summary>Rilegge da Hudu solo questo cliente (al massimo una volta al minuto).</summary>
    public async Task<IActionResult> OnPostRefreshCompanyAsync(int companyId, CancellationToken ct)
    {
        if (await VisibleCompanyAsync(companyId, ct) is null)
        {
            return NotFound();
        }

        var result = await sync.RefreshCompanyAsync(companyId, Email, ct);
        if (result.Success)
        {
            Flash = "Aggiornato da Hudu: " + result.Message;
        }
        else
        {
            FlashError = result.Message;
        }

        return RedirectToPage(new { c = companyId });
    }

    public async Task<IActionResult> OnPostCompanyGatewayAsync(int companyId, string? gateway, bool noRustDesk, CancellationToken ct)
    {
        var company = await VisibleCompanyAsync(companyId, ct);
        if (company is null)
        {
            return NotFound();
        }

        if (!(await AccessAsync(ct)).CanEditConnections)
        {
            FlashError = "Il tuo gruppo non può modificare le connessioni.";
            return RedirectToPage(new { c = companyId });
        }

        if ((await AccessAsync(ct)).IsDelegated(companyId))
        {
            // Il gateway vale per tutti gli asset del cliente, anche per quelli che il gruppo non vede.
            FlashError = "Il gateway vale per tutto il cliente e il tuo gruppo può non vederne tutti gli asset: chiedi a un amministratore.";
            return RedirectToPage(new { c = companyId });
        }

        var errors = new List<string>();
        var peerId = noRustDesk ? null : ParseGateway(gateway, errors);
        var companyPeers = (await inventory.GetPeersAsync(ct)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var savedCompanyGateway = await db.CompanySettings.AsNoTracking().Where(s => s.CompanyId == companyId).Select(s => s.GatewayPeerId).FirstOrDefaultAsync(ct);
        CheckGateway(peerId, savedCompanyGateway, companyPeers, "Gateway del cliente", errors);
        if (errors.Count > 0)
        {
            FlashError = errors[0];
            return RedirectToPage(new { c = companyId });
        }

        var setting = await db.CompanySettings.FindAsync([companyId], ct);
        if (peerId is null && !noRustDesk)
        {
            if (setting is not null)
            {
                db.CompanySettings.Remove(setting);
            }
        }
        else
        {
            if (setting is null)
            {
                setting = new CompanySetting { CompanyId = companyId };
                db.CompanySettings.Add(setting);
            }

            setting.GatewayPeerId = peerId;
            setting.NoRustDesk = noRustDesk;
            setting.UpdatedAt = DateTimeOffset.UtcNow;
            setting.UpdatedBy = Email;
        }

        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("company.update", Email, CompanyName: company.Name,
            Details: noRustDesk ? "Senza RustDesk (solo connessioni dirette)" : "Gateway: " + (peerId ?? "nessuno")), HttpContext, ct);
        Flash = noRustDesk ? "Il cliente non usa RustDesk: solo connessioni dirette."
            : peerId is null ? "Gateway del cliente rimosso." : $"Gateway del cliente impostato su {peerId}.";
        return RedirectToPage(new { c = companyId });
    }

    private async Task<HomeViewModel> BuildHomeAsync(CancellationToken ct) => new(
        await inventory.GetFavoritesAsync(Email, ct),
        await inventory.GetRecentAsync(Email, 8, ct),
        await db.SyncStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct),
        await (await AccessAsync(ct)).Visible(db.Companies).CountAsync(ct),
        releases.Bundle is { } bundle ? LauncherStatus.Of(await clients.FindAsync(Email, ct), bundle.Version, settings.LauncherMinVersion) : null);

    private async Task<EditorViewModel?> BuildEditorAsync(int assetId, IReadOnlyList<string> errors, CancellationToken ct)
    {
        var resolved = await inventory.GetAssetAsync(assetId, Email, ct);
        if (resolved is null)
        {
            return null;
        }

        // Nel menu: le password collegate in Hudu, più quelle già scelte ma non più collegate (segnalate),
        // così non spariscono in silenzio al primo salvataggio.
        var rows = await db.ExtraConnections.AsNoTracking().Where(e => e.AssetId == assetId).OrderBy(e => e.Label).ToListAsync(ct);
        var extras = rows.Where(e => !e.IsConsole).ToList();
        var consoleRow = rows.FirstOrDefault(e => e.IsConsole);
        var layout = await db.LayoutConfigs.AsNoTracking().FirstOrDefaultAsync(l => l.LayoutId == resolved.Asset.LayoutId, ct);
        var guessed = ConnectionResolver.GuessProtocol(resolved.Asset.OperatingSystem, layout, await OwnPeerAsync(resolved.Asset, ct));
        var linked = await inventory.GetLinkedPasswordsAsync(resolved.Asset, ct);
        var chosen = new[] { resolved.Setting?.PasswordId }.Concat(rows.Select(e => e.PasswordId)).OfType<int>().ToHashSet();
        var passwords = linked
            .Concat((await inventory.GetCompanyPasswordsAsync(resolved.Asset.CompanyId, ct)).Where(p => chosen.Contains(p.Id) && linked.All(l => l.Id != p.Id)))
            .ToList();
        return new EditorViewModel(resolved, passwords, extras, guessed, errors, settings.RdpDefaults, settings.WebDefaults,
            consoleRow, ConnectionResolver.HuduConsole(resolved.Asset), await inventory.GetPersonalOptionsAsync(resolved.Asset.CompanyId, Email, ct));
    }

    /// <summary>
    /// Dispositivo RustDesk con lo stesso nome dell'asset: serve solo a dedurre il protocollo come fa il
    /// risolutore (l'editor deve mostrare lo stesso "Automatico" che poi si usa).
    /// </summary>
    private async Task<CachedPeer?> OwnPeerAsync(CachedAsset asset, CancellationToken ct) =>
        settings.RustDesk.Enabled
            ? ConnectionResolver.FindOwnPeer(asset, ConnectionResolver.IndexPeersByName(await inventory.GetPeersAsync(ct)))
            : null;

    /// <summary>Valida la scheda di una connessione aggiuntiva o della console; null se va scartata.</summary>
    private static ParsedExtra? ParseExtra(ExtraForm extra, bool isConsole, List<int> companyPasswords, List<string> errors, ExtraRules rules)
    {
        var label = extra.Label?.Trim();
        if (string.IsNullOrEmpty(label))
        {
            if (!isConsole)
            {
                errors.Add("Ogni connessione aggiuntiva deve avere un nome.");
                return null;
            }

            label = "Console";
        }

        if (label.Length > 40)
        {
            errors.Add($"Nome \"{label[..20]}…\" troppo lungo (max 40 caratteri).");
        }

        // Console: protocollo vuoto = quello dell'indirizzo in Hudu.
        var protocol = ParseProtocol(extra.Protocol, label, errors);
        if (protocol is null && !isConsole)
        {
            errors.Add($"Scegliere il protocollo per \"{label}\".");
            return null;
        }

        // IP dall'IPAM: destinazione del tunnel (vuoto = come la principale, o come in Hudu per la console).
        var host = ParseHost(extra.Host, label, errors);
        var port = ParsePort(extra.Port, label, errors);
        // Nome per il browser, solo per le pagine web: FQDN o indirizzo completo. Il traffico va comunque
        // all'IP del tunnel, il nome serve a certificato e indirizzo della pagina (vCenter, iDRAC).
        string? url = null;
        var address = extra.Address?.Trim();
        if (!string.IsNullOrEmpty(address) && protocol is null or ConnectionProtocol.Http or ConnectionProtocol.Https)
        {
            if (address.Contains("://", StringComparison.Ordinal))
            {
                var (parsedUrl, urlError) = WebUrls.Parse(address);
                if (urlError is not null)
                {
                    errors.Add($"{label}: {urlError}.");
                    return null;
                }

                url = parsedUrl!.AbsoluteUri;
                protocol = parsedUrl.Scheme == Uri.UriSchemeHttp ? ConnectionProtocol.Http : ConnectionProtocol.Https;
                port = parsedUrl.Port;
            }
            else if (HostParser.IsValidHost(address))
            {
                var https = protocol != ConnectionProtocol.Http;
                url = WebUrls.Default(https, address, port ?? (https ? 443 : 80));
            }
            else
            {
                errors.Add($"{label}: \"{address}\" non è un nome valido per il browser.");
                return null;
            }
        }

        if (protocol == ConnectionProtocol.Tcp && port is null)
        {
            errors.Add($"{label}: indicare la porta del servizio.");
        }

        // Solo IP che Hudu associa all'asset (o quello già salvato su questa connessione).
        var saved = rules.Saved.FirstOrDefault(r => isConsole ? r.IsConsole : r.Id == extra.Id && !r.IsConsole);
        var chosenHost = host;
        var savedHost = saved?.Host;
        if (chosenHost is not null && !rules.HuduHosts.Contains(chosenHost)
            && !string.Equals(chosenHost, savedHost, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{label}: l'indirizzo {chosenHost} non è tra quelli dell'asset in Hudu. Caricalo nell'IPAM di Hudu (collegato all'asset) e premi \"Aggiorna da Hudu\".");
            return null;
        }

        var gatewayId = extra.NoGateway ? null : ParseGateway(extra.Gateway, errors);
        CheckGateway(gatewayId, saved?.GatewayPeerId, rules.PeerIds, label, errors);
        var (databaseName, databaseKind) = ParseDatabase(protocol, extra.DatabaseName, extra.DatabaseKind, label, errors);
        var effective = protocol ?? ConnectionProtocol.Https;
        // Si salvano solo le opzioni del tipo di connessione scelto: le altre sezioni sono nascoste.
        var rdp = effective == ConnectionProtocol.Rdp ? RdpOptionCatalog.Serialize(RdpOptionCatalog.Clean(extra.Rdp)) : null;
        var web = effective is ConnectionProtocol.Http or ConnectionProtocol.Https ? OptionCatalog.Serialize(WebOptionCatalog.Catalog.Clean(extra.Web)) : null;
        var passwordId = effective == ConnectionProtocol.Tcp ? null : ParsePassword(extra.PasswordId, companyPasswords, errors);
        return new ParsedExtra(extra, label, protocol, host, port, url, passwordId,
            gatewayId, rdp, web, databaseName, databaseKind, extra.NoGateway);
    }

    /// <summary>
    /// Gateway scritto a mano: deve essere un dispositivo della rubrica RustDesk (se la rubrica è letta),
    /// altrimenti un jump host qualsiasi riceverebbe il traffico (e le password) della connessione.
    /// </summary>
    private static void CheckGateway(string? gateway, string? saved, IReadOnlySet<string> peerIds, string field, List<string> errors)
    {
        if (gateway is not null && peerIds.Count > 0 && !peerIds.Contains(gateway) && !string.Equals(gateway, saved, StringComparison.Ordinal))
        {
            errors.Add($"{field}: il gateway {gateway} non è nella rubrica RustDesk.");
        }
    }

    /// <summary>Regole per host e gateway delle connessioni aggiuntive e della console.</summary>
    private sealed record ExtraRules(IReadOnlySet<string> HuduHosts, IReadOnlySet<string> PeerIds, IReadOnlyList<ExtraConnection> Saved);

    /// <summary>Connessione per il registro: nome, protocollo, indirizzo e credenziale.</summary>
    private static string Describe(ParsedExtra extra) =>
        $"{extra.Label} ({extra.Protocol?.ToString() ?? "come in Hudu"} {extra.Url ?? (extra.Host ?? "IP della principale") + (extra.Port is { } p ? ":" + p : "")}"
        + (extra.PasswordId is not null ? ", " + CredentialRef(extra.PasswordId) : "")
        + (extra.NoGateway ? ", senza gateway" : extra.Gateway is { } g ? $", gateway {g}" : "") + ")";

    /// <summary>Service name o SID: obbligatorio per Oracle, ignorato per gli altri protocolli.</summary>
    private static (string? Name, string? Kind) ParseDatabase(ConnectionProtocol? protocol, string? name, string? kind, string field, List<string> errors)
    {
        if (protocol != ConnectionProtocol.Oracle)
        {
            return (null, null);
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            errors.Add($"{field}: indicare il nome del database Oracle (service name o SID).");
            return (null, null);
        }

        if (trimmed.Length > 128 || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '$' or '#' or '-'))
        {
            errors.Add($"{field}: nome del database non valido (lettere, numeri e _ . $ # -).");
            return (null, null);
        }

        var cleanKind = string.IsNullOrEmpty(kind) ? DatabaseKinds.ServiceName : kind;
        if (!DatabaseKinds.IsValid(cleanKind))
        {
            errors.Add($"{field}: scegliere service name o SID.");
            return (null, null);
        }

        return (trimmed, cleanKind);
    }

    private void Apply(ExtraConnection row, ParsedExtra extra, DateTimeOffset now)
    {
        row.Label = extra.Label;
        row.Protocol = extra.Protocol;
        row.Host = extra.Host;
        row.Port = extra.Port;
        row.Url = extra.Url;
        row.PasswordId = extra.PasswordId;
        row.GatewayPeerId = extra.Gateway;
        row.NoGateway = extra.NoGateway;
        row.RdpOptions = extra.Rdp;
        row.WebOptions = extra.Web;
        row.DatabaseName = extra.DatabaseName;
        row.DatabaseKind = extra.DatabaseKind;
        row.UpdatedAt = now;
        row.UpdatedBy = Email;
    }

    private static ConnectionProtocol? ParseProtocol(string? value, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Enum.TryParse<ConnectionProtocol>(value, ignoreCase: true, out var protocol) && Enum.IsDefined(protocol))
        {
            return protocol;
        }

        errors.Add($"{field}: protocollo non valido.");
        return null;
    }

    private static string? ParseHost(string? value, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var host = value.Trim();
        if (!HostParser.IsValidHost(host))
        {
            errors.Add($"{field}: \"{host}\" non è un IP o un nome host valido.");
            return null;
        }

        return host;
    }

    private static int? ParsePort(string? value, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (int.TryParse(value.Trim(), out var port) && port is > 0 and < 65536)
        {
            return port;
        }

        errors.Add($"{field}: porta non valida (1-65535).");
        return null;
    }

    private static int? ParsePassword(string? value, List<int> companyPasswords, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (int.TryParse(value, out var id) && companyPasswords.Contains(id))
        {
            return id;
        }

        errors.Add("Credenziale non valida per questo cliente.");
        return null;
    }

    /// <summary>Accetta "123456789" o "123456789 — alias" (testo scelto dall'elenco).</summary>
    internal static string? ParseGateway(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var id = value.Trim().Split([' ', '—', '-'], 2, StringSplitOptions.RemoveEmptyEntries)[0];
        if (id.Length is < 3 or > 32 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '@' or '.'))
        {
            errors.Add($"ID RustDesk non valido: \"{value.Trim()}\".");
            return null;
        }

        return id;
    }

    /// <summary>Credenziale per il registro: le personali hanno ID negativi.</summary>
    private static string CredentialRef(int? passwordId) =>
        PersonalCredentialRef.FromPasswordId(passwordId) is { } personal ? $"credenziale personale #{personal}" : $"credenziale #{passwordId}";

    private static string Summarize(ConnectionProtocol? protocol, string? host, int? port, int? passwordId, string? gateway, bool hidden, int extras)
    {
        var parts = new List<string>();
        if (protocol is not null)
        {
            parts.Add("protocollo " + protocol);
        }

        if (host is not null)
        {
            parts.Add("host " + host);
        }

        if (port is not null)
        {
            parts.Add("porta " + port);
        }

        if (passwordId is not null)
        {
            parts.Add(CredentialRef(passwordId));
        }

        if (gateway is not null)
        {
            parts.Add("gateway " + gateway);
        }

        if (hidden)
        {
            parts.Add("nascosto");
        }

        parts.Add($"{extras} connessioni aggiuntive");
        return string.Join(", ", parts);
    }
}
