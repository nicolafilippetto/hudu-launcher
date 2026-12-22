using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Launcher.Server.Settings;

namespace Launcher.Server.Integrations;

public sealed record HuduCompany(int Id, string Name, string? Nickname, string? Url);

/// <summary>Tipo di flag di Hudu (es. "Critical"): nome e colore scelti in Hudu.</summary>
public sealed record HuduFlagType(int Id, string Name, string? Color);

/// <summary>Flag messo su un cliente in Hudu, con la sua descrizione.</summary>
public sealed record HuduCompanyFlag(int Id, int CompanyId, int FlagTypeId, string? Description, DateTimeOffset? CreatedAt);

public sealed record HuduLayout(int Id, string Name, string? Icon, IReadOnlyList<string> FieldLabels);

public sealed record HuduAsset(
    int Id,
    int CompanyId,
    int LayoutId,
    string Name,
    string? Url,
    bool Archived,
    IReadOnlyDictionary<string, string?> Fields);

/// <summary>Metadati di una password: il valore non viene letto.</summary>
public sealed record HuduPasswordInfo(int Id, int CompanyId, string Name, string? Username, string? Url, string? PasswordableType, int? PasswordableId);

/// <summary>Indirizzo IP dell'IPAM di Hudu, collegato a un asset.</summary>
public sealed record HuduIpAddress(string Address, string? Status, string? Fqdn, int? AssetId, int CompanyId, int Id = 0);

/// <param name="OtpSecret">Segreto OTP salvato in Hudu: resta nel portale, che ne calcola solo il codice.</param>
public sealed record HuduCredential(int Id, int CompanyId, string Name, string? Username, string? Password, string? Url, string? OtpSecret = null);

/// <summary>Allegato di Hudu: solo i metadati (nome, dimensione, a cosa è allegato).</summary>
public sealed record HuduUpload(int Id, string Name, long? Size, string? UploadableType, int? UploadableId);

/// <summary>Chiave privata SSH allegata a una credenziale di Hudu: letta al collegamento, mai salvata dal portale.</summary>
public sealed record HuduSshKey(string Name, string PrivateKey)
{
    public override string ToString() => $"HuduSshKey {{ Name = {Name} }}";
}

public sealed class HuduException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Client minimo per l'API REST di Hudu (<c>/api/v1</c>, intestazione <c>x-api-key</c>).
/// Rispetta il limite di richieste di Hudu (circa 300 al minuto) e riprova sui 429.
/// </summary>
public sealed class HuduClient(IHttpClientFactory httpFactory, SettingsService settings, IHostEnvironment environment, ILogger<HuduClient> logger)
{
    public const string HttpClientName = "hudu";

    /// <summary>Dimensione massima di un file di chiave (una RSA 8192 in PEM sta sotto i 7 KB).</summary>
    public const int MaxSshKeyBytes = 32 * 1024;

    /// <summary>Chiavi lette al massimo per una credenziale.</summary>
    public const int MaxSshKeys = 5;

    private static readonly TimeSpan UploadsCacheTime = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim UploadsGate = new(1, 1);
    private static (string Source, DateTimeOffset At, IReadOnlyList<HuduUpload> Items)? _uploads;

    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(220);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTimeOffset _lastRequest = DateTimeOffset.MinValue;

    /// <param name="allowHttp">Solo in sviluppo, per i test con un Hudu finto.</param>
    public static Uri BuildApiBase(string baseUrl, bool allowHttp = false)
    {
        if (!Uri.TryCreate(baseUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp)))
        {
            throw new HuduException("L'indirizzo di Hudu deve essere un URL https, es. https://azienda.huducloud.com");
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            path += "/api/v1";
        }

        return new UriBuilder(uri) { Path = path + "/", Query = "" }.Uri;
    }

    public async Task<IReadOnlyList<HuduCompany>> GetCompaniesAsync(CancellationToken ct)
    {
        var result = new List<HuduCompany>();
        await foreach (var item in GetPagedAsync("companies", "companies", null, ct))
        {
            result.Add(new HuduCompany(
                GetInt(item, "id") ?? 0,
                GetString(item, "name") ?? "(senza nome)",
                GetString(item, "nickname"),
                AbsoluteUrl(GetString(item, "full_url") ?? GetString(item, "url"))));
        }

        return result;
    }

    public async Task<IReadOnlyList<HuduLayout>> GetLayoutsAsync(CancellationToken ct)
    {
        var result = new List<HuduLayout>();
        await foreach (var item in GetPagedAsync("asset_layouts", "asset_layouts", null, ct))
        {
            var labels = new List<string>();
            if (item.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fields.EnumerateArray())
                {
                    var label = GetString(field, "label");
                    var type = GetString(field, "field_type");
                    if (!string.IsNullOrWhiteSpace(label) && type is not ("Divider" or "Heading" or "Password"))
                    {
                        labels.Add(label);
                    }
                }
            }

            result.Add(new HuduLayout(GetInt(item, "id") ?? 0, GetString(item, "name") ?? "?", GetString(item, "icon"), labels));
        }

        return result;
    }

    public Task<IReadOnlyList<HuduAsset>> GetAssetsAsync(int layoutId, CancellationToken ct) =>
        GetAssetsCoreAsync($"asset_layout_id={layoutId}&archived=false", layoutId, ct);

    /// <summary>Tutti gli asset di un cliente (per l'aggiornamento del singolo cliente).</summary>
    public Task<IReadOnlyList<HuduAsset>> GetCompanyAssetsAsync(int companyId, CancellationToken ct) =>
        GetAssetsCoreAsync($"company_id={companyId}&archived=false", 0, ct);

    private async Task<IReadOnlyList<HuduAsset>> GetAssetsCoreAsync(string query, int layoutId, CancellationToken ct)
    {
        var result = new List<HuduAsset>();
        await foreach (var item in GetPagedAsync("assets", "assets", query, ct))
        {
            var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("fields", out var fieldArray) && fieldArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldArray.EnumerateArray())
                {
                    var label = GetString(field, "label");
                    if (!string.IsNullOrWhiteSpace(label) && field.TryGetProperty("value", out var value))
                    {
                        fields[label] = ValueToText(value);
                    }
                }
            }

            var archived = item.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.True;
            result.Add(new HuduAsset(
                GetInt(item, "id") ?? 0,
                GetInt(item, "company_id") ?? 0,
                GetInt(item, "asset_layout_id") ?? layoutId,
                GetString(item, "name") ?? "(senza nome)",
                AbsoluteUrl(GetString(item, "url")),
                archived,
                fields));
        }

        return result;
    }

    /// <summary>Elenco delle password senza i valori, che vengono scartati appena letti.</summary>
    public async Task<IReadOnlyList<HuduPasswordInfo>> GetPasswordInfosAsync(CancellationToken ct, int? companyId = null)
    {
        var result = new List<HuduPasswordInfo>();
        await foreach (var item in GetPagedAsync("asset_passwords", "asset_passwords", companyId is null ? null : $"company_id={companyId}", ct))
        {
            if (item.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            result.Add(new HuduPasswordInfo(
                GetInt(item, "id") ?? 0,
                GetInt(item, "company_id") ?? 0,
                GetString(item, "name") ?? "(senza nome)",
                GetString(item, "username"),
                GetString(item, "url"),
                GetString(item, "passwordable_type"),
                GetInt(item, "passwordable_id")));
        }

        return result;
    }

    /// <summary>
    /// Password collegate agli asset come "related" (barra di destra di Hudu): coppie (password, asset).
    /// L'endpoint non filtra per cliente, quindi si leggono le relazioni tra password e asset in
    /// entrambe le direzioni e si controllano i tipi anche qui, nel caso i filtri venissero ignorati.
    /// </summary>
    public async Task<IReadOnlyList<(int PasswordId, int AssetId)>> GetPasswordRelationsAsync(CancellationToken ct)
    {
        var result = new HashSet<(int, int)>();
        foreach (var (from, to) in new[] { ("AssetPassword", "Asset"), ("Asset", "AssetPassword") })
        {
            await foreach (var item in GetPagedAsync("relations", "relations", $"fromable_type={from}&toable_type={to}", ct))
            {
                var fromType = GetString(item, "fromable_type");
                var toType = GetString(item, "toable_type");
                var fromId = GetInt(item, "fromable_id");
                var toId = GetInt(item, "toable_id");
                if (fromId is not > 0 || toId is not > 0)
                {
                    continue;
                }

                if (string.Equals(fromType, "AssetPassword", StringComparison.Ordinal) && string.Equals(toType, "Asset", StringComparison.Ordinal))
                {
                    result.Add((fromId.Value, toId.Value));
                }
                else if (string.Equals(fromType, "Asset", StringComparison.Ordinal) && string.Equals(toType, "AssetPassword", StringComparison.Ordinal))
                {
                    result.Add((toId.Value, fromId.Value));
                }
            }
        }

        return [.. result];
    }

    /// <summary>Tipi di flag definiti in Hudu (API presente da Hudu 2.40).</summary>
    public async Task<IReadOnlyList<HuduFlagType>> GetFlagTypesAsync(CancellationToken ct)
    {
        var result = new List<HuduFlagType>();
        await foreach (var item in GetPagedAsync("flag_types", "flag_types", null, ct))
        {
            if (GetInt(item, "id") is { } id && id > 0)
            {
                result.Add(new HuduFlagType(id, GetString(item, "name") ?? "Flag", GetString(item, "color")));
            }
        }

        return result;
    }

    /// <summary>Flag messi sui clienti (tutti o di un solo cliente).</summary>
    public async Task<IReadOnlyList<HuduCompanyFlag>> GetCompanyFlagsAsync(CancellationToken ct, int? companyId = null)
    {
        var result = new List<HuduCompanyFlag>();
        var query = "flagable_type=Company" + (companyId is null ? "" : $"&flagable_id={companyId}");
        await foreach (var item in GetPagedAsync("flags", "flags", query, ct))
        {
            // Si ricontrolla il tipo: un filtro ignorato da Hudu non deve far finire flag di altri oggetti sul cliente.
            var id = GetInt(item, "id") ?? 0;
            var company = GetInt(item, "flagable_id") ?? 0;
            var type = GetInt(item, "flag_type_id") ?? 0;
            if (!string.Equals(GetString(item, "flagable_type"), "Company", StringComparison.Ordinal)
                || id <= 0 || company <= 0 || type <= 0 || (companyId is not null && company != companyId))
            {
                continue;
            }

            var created = DateTimeOffset.TryParse(GetString(item, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : (DateTimeOffset?)null;
            result.Add(new HuduCompanyFlag(id, company, type, GetString(item, "description"), created));
        }

        return result;
    }

    /// <summary>
    /// IP dell'IPAM collegati a un asset come elementi correlati ("related"), nei due versi: un IP
    /// pubblico può restare assegnato al firewall nell'IPAM ed essere correlato ai server dietro il NAT.
    /// </summary>
    public async Task<IReadOnlyList<(int IpId, int AssetId)>> GetIpRelationsAsync(CancellationToken ct)
    {
        var result = new HashSet<(int, int)>();
        foreach (var (from, to) in new[] { ("IpAddress", "Asset"), ("Asset", "IpAddress") })
        {
            await foreach (var item in GetPagedAsync("relations", "relations", $"fromable_type={from}&toable_type={to}", ct))
            {
                var fromType = GetString(item, "fromable_type");
                var toType = GetString(item, "toable_type");
                var fromId = GetInt(item, "fromable_id");
                var toId = GetInt(item, "toable_id");
                if (fromId is not > 0 || toId is not > 0)
                {
                    continue;
                }

                if (string.Equals(fromType, "IpAddress", StringComparison.Ordinal) && string.Equals(toType, "Asset", StringComparison.Ordinal))
                {
                    result.Add((fromId.Value, toId.Value));
                }
                else if (string.Equals(fromType, "Asset", StringComparison.Ordinal) && string.Equals(toType, "IpAddress", StringComparison.Ordinal))
                {
                    result.Add((toId.Value, fromId.Value));
                }
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Indirizzi dell'IPAM, tutti o di un solo cliente. <see cref="HuduIpAddress.AssetId"/> è null per
    /// quelli senza asset assegnato (possono essere correlati a un asset).
    /// </summary>
    public async Task<IReadOnlyList<HuduIpAddress>> GetIpAddressesAsync(CancellationToken ct, int? companyId = null)
    {
        // Questo endpoint non accetta page/page_size (risponde 400) e restituisce tutto in un array.
        var result = new List<HuduIpAddress>();
        using var doc = await SendAsync("ip_addresses" + (companyId is null ? "" : $"?company_id={companyId}"), ct);
        var items = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement
            : doc.RootElement.TryGetProperty("ip_addresses", out var inner) ? inner : default;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in items.EnumerateArray())
        {
            var address = GetString(item, "address");
            var assetId = GetInt(item, "asset_id");
            var discarded = item.TryGetProperty("discarded_at", out var d) && d.ValueKind == JsonValueKind.String;
            if (string.IsNullOrWhiteSpace(address) || discarded)
            {
                continue;
            }

            result.Add(new HuduIpAddress(address.Trim(), GetString(item, "status"), GetString(item, "fqdn"), assetId is > 0 ? assetId : null,
                GetInt(item, "company_id") ?? 0, GetInt(item, "id") ?? 0));
        }

        return result;
    }

    /// <summary>Legge una singola credenziale, al momento della connessione.</summary>
    public async Task<HuduCredential> GetCredentialAsync(int passwordId, CancellationToken ct)
    {
        using var doc = await SendAsync($"asset_passwords/{passwordId}", ct);
        var item = doc.RootElement.TryGetProperty("asset_password", out var inner) ? inner : doc.RootElement;
        return new HuduCredential(
            GetInt(item, "id") ?? passwordId,
            GetInt(item, "company_id") ?? 0,
            GetString(item, "name") ?? "",
            GetString(item, "username"),
            GetString(item, "password"),
            GetString(item, "url"),
            GetString(item, "otp_secret"));
    }

    /// <summary>
    /// Chiavi SSH allegate alla credenziale (file con nomi da chiave: .pem, .key, .ppk, id_*), lette al momento
    /// della connessione. Hudu non filtra gli allegati per credenziale: l'elenco (solo metadati) si legge tutto e
    /// resta in memoria per due minuti. Un file che non sembra una chiave privata si scarta.
    /// </summary>
    public async Task<IReadOnlyList<HuduSshKey>> GetCredentialKeysAsync(int credentialId, CancellationToken ct)
    {
        var candidates = (await GetUploadsAsync(ct))
            .Where(u => u.UploadableId == credentialId && IsPasswordUpload(u.UploadableType) && LooksLikeKeyFile(u.Name) && u.Size is null or (> 0 and <= MaxSshKeyBytes))
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxSshKeys)
            .ToList();
        var keys = new List<HuduSshKey>();
        foreach (var upload in candidates)
        {
            if (await DownloadKeyAsync(upload.Id, ct) is { } text)
            {
                keys.Add(new HuduSshKey(upload.Name, text));
            }
            else
            {
                logger.LogWarning("Allegato {UploadId} della credenziale {CredentialId} scartato: non è una chiave privata SSH leggibile", upload.Id, credentialId);
            }
        }

        return keys;
    }

    /// <summary>Allegato di una credenziale (il tipo in Hudu è AssetPassword).</summary>
    public static bool IsPasswordUpload(string? type) =>
        string.Equals(type, "AssetPassword", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "Password", StringComparison.OrdinalIgnoreCase);

    /// <summary>Nome da file di chiave privata: .pem, .key, .ppk, .openssh o id_* (non le chiavi pubbliche .pub).</summary>
    public static bool LooksLikeKeyFile(string name)
    {
        var file = Path.GetFileName(name.Trim());
        var extension = Path.GetExtension(file).ToLowerInvariant();
        return extension is ".pem" or ".key" or ".ppk" or ".openssh"
            || (file.StartsWith("id_", StringComparison.OrdinalIgnoreCase) && extension is not (".pub" or ".crt" or ".cer" or ".txt"));
    }

    /// <summary>Testo di una chiave privata (OpenSSH, PEM o PuTTY), non di una pubblica o di un certificato.</summary>
    public static bool LooksLikePrivateKey(string text)
    {
        var trimmed = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return (trimmed.StartsWith("-----BEGIN ", StringComparison.Ordinal) && trimmed.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
            || trimmed.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<HuduUpload>> GetUploadsAsync(CancellationToken ct)
    {
        var source = settings.Hudu.BaseUrl ?? "";
        await UploadsGate.WaitAsync(ct);
        try
        {
            if (_uploads is { } cached && cached.Source == source && DateTimeOffset.UtcNow - cached.At < UploadsCacheTime)
            {
                return cached.Items;
            }

            var items = new List<HuduUpload>();
            await foreach (var item in GetPagedAsync("uploads", "uploads", null, ct, pageSize: 1000))
            {
                var archived = item.TryGetProperty("archived_at", out var a) && a.ValueKind == JsonValueKind.String;
                if (archived || GetInt(item, "id") is not { } id || GetString(item, "name") is not { Length: > 0 } name)
                {
                    continue;
                }

                var size = long.TryParse(GetString(item, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : (long?)null;
                items.Add(new HuduUpload(id, name, size, GetString(item, "uploadable_type"), GetInt(item, "uploadable_id")));
            }

            _uploads = (source, DateTimeOffset.UtcNow, items);
            return items;
        }
        finally
        {
            UploadsGate.Release();
        }
    }

    /// <summary>
    /// Contenuto di un allegato, se è una chiave privata. Hudu può rispondere con il file o con un redirect
    /// verso l'archivio dei file: il redirect si segue a mano e la chiave API va solo all'indirizzo di Hudu.
    /// </summary>
    private async Task<string?> DownloadKeyAsync(int uploadId, CancellationToken ct)
    {
        var hudu = settings.Hudu;
        var apiBase = BuildApiBase(hudu.BaseUrl!, environment.IsDevelopment());
        var uri = new Uri(apiBase, $"uploads/{uploadId}?download=true");
        var client = httpFactory.CreateClient(HttpClientName);
        for (var hop = 0; hop < 4; hop++)
        {
            var toHudu = Uri.Compare(uri, apiBase, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (toHudu)
            {
                await ThrottleAsync(ct);
                request.Headers.Add("x-api-key", hudu.ApiKey);
            }

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (IsNetworkError(ex, ct))
            {
                logger.LogWarning("Allegato {UploadId} non scaricato: {Error}", uploadId, NetworkErrorText(ex));
                return null;
            }

            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (next.Scheme != Uri.UriSchemeHttps && !(environment.IsDevelopment() && next.Scheme == Uri.UriSchemeHttp))
                    {
                        return null;
                    }

                    uri = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxSshKeyBytes)
                {
                    logger.LogWarning("Allegato {UploadId}: Hudu ha risposto {Status}", uploadId, (int)response.StatusCode);
                    return null;
                }

                var bytes = await ReadLimitedAsync(response.Content, MaxSshKeyBytes, ct);
                if (bytes is null)
                {
                    return null;
                }

                var text = System.Text.Encoding.UTF8.GetString(bytes);
                if (LooksLikePrivateKey(text))
                {
                    return text;
                }

                // Alcune versioni rispondono con i metadati e l'indirizzo del file: si segue quello (una volta).
                if (toHudu && response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(bytes);
                        var item = doc.RootElement.TryGetProperty("upload", out var inner) ? inner : doc.RootElement;
                        if (AbsoluteUrl(GetString(item, "url")) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var fileUri) && fileUri != uri)
                        {
                            uri = fileUri;
                            continue;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }

                return null;
            }
        }

        return null;
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[limit + 1];
        var total = 0;
        int read;
        while (total <= limit && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct)) > 0)
        {
            total += read;
        }

        return total > limit ? null : buffer[..total];
    }

    /// <summary>Prova di connessione per la pagina admin: restituisce il numero di layout.</summary>
    public async Task<int> TestAsync(CancellationToken ct)
    {
        using var doc = await SendAsync("asset_layouts?page=1", ct);
        return doc.RootElement.TryGetProperty("asset_layouts", out var layouts) ? layouts.GetArrayLength() : 0;
    }

    private async IAsyncEnumerable<JsonElement> GetPagedAsync(
        string path, string rootProperty, string? query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, int? pageSize = null)
    {
        pageSize ??= settings.Hudu.PageSize;
        string? firstIdOfPreviousPage = null;
        for (var page = 1; page <= 10_000; page++)
        {
            var uri = $"{path}?page={page}&page_size={pageSize}" + (query is null ? "" : "&" + query);
            using var doc = await SendAsync(uri, ct);
            // Alcuni endpoint (es. ip_addresses) restituiscono direttamente l'array.
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement
                : doc.RootElement.TryGetProperty(rootProperty, out var inner) ? inner : default;
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            {
                yield break;
            }

            // Protezione: se l'API ignorasse la paginazione si ripeterebbe sempre la stessa pagina.
            var firstId = GetInt(items[0], "id")?.ToString(CultureInfo.InvariantCulture) ?? items[0].GetRawText();
            if (firstId == firstIdOfPreviousPage)
            {
                logger.LogWarning("Hudu ha restituito due volte la stessa pagina per {Path}: interrompo", path);
                yield break;
            }

            firstIdOfPreviousPage = firstId;
            foreach (var item in items.EnumerateArray())
            {
                yield return item.Clone();
            }
        }
    }

    private async Task<JsonDocument> SendAsync(string relative, CancellationToken ct)
    {
        var hudu = settings.Hudu;
        if (!hudu.IsConfigured)
        {
            throw new HuduException("Hudu non è configurato (indirizzo e chiave API nella sezione admin).");
        }

        var uri = new Uri(BuildApiBase(hudu.BaseUrl!, environment.IsDevelopment()), relative);
        var client = httpFactory.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            await ThrottleAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("x-api-key", hudu.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception ex) when (IsNetworkError(ex, ct) && attempt < 3)
            {
                logger.LogWarning(ex, "Errore di rete verso Hudu, tentativo {Attempt}", attempt);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                continue;
            }
            catch (Exception ex) when (IsNetworkError(ex, ct))
            {
                throw new HuduException($"Hudu non raggiungibile ({uri.Host}): {NetworkErrorText(ex)}", ex);
            }

            using (response)
            {
                if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 4)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
                    logger.LogWarning("Hudu ha risposto {Status}, attendo {Wait}", (int)response.StatusCode, wait);
                    await Task.Delay(wait, ct);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new HuduException("Hudu ha rifiutato la chiave API (verificare chiave e permessi, incluso l'accesso alle password).");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HuduException($"Hudu ha risposto {(int)response.StatusCode} per {relative.Split('?')[0]}.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            }
        }
    }

    private static async Task ThrottleAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var wait = _lastRequest + MinInterval - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }

            _lastRequest = DateTimeOffset.UtcNow;
        }
        finally
        {
            Gate.Release();
        }
    }

    private string? AbsoluteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && (absolute.Scheme == Uri.UriSchemeHttps || environment.IsDevelopment()))
        {
            return absolute.ToString();
        }

        if (url.StartsWith('/') && settings.Hudu.BaseUrl is { } baseUrl && Uri.TryCreate(baseUrl, UriKind.Absolute, out var root))
        {
            return new Uri(root, url).ToString();
        }

        return null;
    }

    /// <summary>Errore di rete o timeout (non un annullamento richiesto dall'utente).</summary>
    internal static bool IsNetworkError(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    internal static string NetworkErrorText(Exception ex) =>
        ex is TaskCanceledException
            ? "nessuna risposta entro il tempo limite. Controllare indirizzo, porta, DNS e firewall dal server Docker."
            : ex.Message;

    internal static string? ValueToText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(ValueToText).Where(v => !string.IsNullOrWhiteSpace(v))),
        _ => null,
    };

    internal static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? ValueToText(value) : null;

    internal static int? GetInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), out var s) => s,
            _ => null,
        };
    }
}

/// <summary>
/// Sola lettura garantita: qualsiasi richiesta verso Hudu che non sia GET viene rifiutata prima di
/// partire, anche se un futuro errore nel codice provasse a modificare o cancellare qualcosa.
/// </summary>
public sealed class ReadOnlyHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.Method == HttpMethod.Get
            ? base.SendAsync(request, cancellationToken)
            : throw new HuduException($"Bloccata una richiesta {request.Method} verso Hudu: il Launcher accede solo in lettura.");
}
