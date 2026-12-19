using System.Reflection;
using Microsoft.Win32;

namespace Launcher.Connector.Services;

/// <summary>
/// Impostazioni del Launcher. Si leggono dal registro (prima i criteri distribuiti da Intune,
/// poi le preferenze dell'utente); l'indirizzo del portale ha un valore predefinito di compilazione.
/// </summary>
public static class ConnectorSettings
{
    private const string PolicyKey = @"Software\Policies\HuduLauncher";
    private const string UserKey = @"Software\HuduLauncher";

    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuduLauncherData");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string KnownHostsFile => Path.Combine(DataDirectory, "known_hosts.json");

    public static string WebViewDataDirectory => Path.Combine(DataDirectory, "WebView2");

    /// <summary>Profili del browser integrato delle pagine web: uno per scheda, o per asset se si ricorda l'accesso.</summary>
    public static string WebProfilesDirectory => Path.Combine(DataDirectory, "WebProfiles");

    /// <summary>Cancella i profili web temporanei rimasti da una chiusura improvvisa.</summary>
    public static void CleanupWebProfiles()
    {
        if (!Directory.Exists(WebProfilesDirectory))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(WebProfilesDirectory, "tmp-*"))
        {
            TryDeleteDirectory(directory);
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // ancora in uso: si riprova più tardi o al prossimo avvio
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static string Version { get; } =
        typeof(ConnectorSettings).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    /// <summary>Indirizzo del portale (es. https://launcher.example.com).</summary>
    public static string? PortalUrl => Read("PortalUrl") ?? DefaultPortalUrl;

    /// <summary>true se l'indirizzo del portale è imposto da un criterio (Intune/GPO) e non è modificabile.</summary>
    public static bool PortalUrlFromPolicy => ReadFrom("PortalUrl", policyOnly: true) is not null;

    /// <summary>Salva l'indirizzo del portale nelle preferenze dell'utente (HKCU).</summary>
    public static void SavePortalUrl(string url)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UserKey);
        key.SetValue("PortalUrl", url, RegistryValueKind.String);
        Log.Info("Indirizzo del portale impostato: " + url);
    }

    /// <summary>Barra dei comandi delle sessioni ridotta alle sole icone (preferenza dell'utente).</summary>
    public static bool CompactToolbar
    {
        get => Read("CompactToolbar") == "1";
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(UserKey);
            key.SetValue("CompactToolbar", value ? "1" : "0", RegistryValueKind.String);
        }
    }

    /// <summary>Il tecnico ha già visto l'avviso che il Launcher, chiuso, resta nell'area di notifica.</summary>
    public static bool TrayHintShown
    {
        get => Read("TrayHintShown") == "1";
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(UserKey);
            key.SetValue("TrayHintShown", value ? "1" : "0", RegistryValueKind.String);
        }
    }

    /// <summary>Criterio dell'amministratore per la modalità in background: true, false o null (sceglie il tecnico).</summary>
    public static bool? AutoStartPolicy => ParseFlag(ReadFrom("AutoStart", policyOnly: true));

    /// <summary>Criterio dell'amministratore o, se non c'è, scelta del tecnico; null se nessuno ha scelto.</summary>
    public static bool? AutoStartChoice => ParseFlag(Read("AutoStart"));

    public static void SaveAutoStartChoice(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UserKey);
        key.SetValue("AutoStart", enabled ? "1" : "0", RegistryValueKind.String);
    }

    private static bool? ParseFlag(string? value) => value switch
    {
        "1" => true,
        "0" => false,
        _ => null,
    };

    /// <summary>Percorso del client RustDesk, se non è in una posizione standard.</summary>
    public static string? RustDeskPath => Read("RustDeskPath");

    /// <summary>winbox.exe di MikroTik: criterio dell'amministratore o scelta del tecnico alla prima connessione.</summary>
    public static string? WinboxPath => Read("WinboxPath");

    public static bool WinboxPathFromPolicy => ReadFrom("WinboxPath", policyOnly: true) is not null;

    public static void SaveWinboxPath(string? path) => SaveUserValue("WinboxPath", path);

    /// <summary>tnsnames.ora del tecnico in cui il Launcher aggiunge le voci HUDULAUNCHER_n.</summary>
    public static string? TnsNamesPath => Read("TnsNamesPath");

    public static bool TnsNamesPathFromPolicy => ReadFrom("TnsNamesPath", policyOnly: true) is not null;

    public static void SaveTnsNamesPath(string? path) => SaveUserValue("TnsNamesPath", path);

    /// <summary>
    /// Connessione rapida (senza portale) permessa: l'amministratore la può spegnere con il criterio
    /// <c>QuickConnect = 0</c>, per esempio dove si vuole che si passi sempre dal portale.
    /// </summary>
    public static bool QuickConnectAllowed => ParseFlag(ReadFrom("QuickConnect", policyOnly: true)) != false;

    /// <summary>
    /// Senza portale, aggiornamenti dalle Release di GitHub (feed firmato dalla pipeline): l'amministratore
    /// li spegne con il criterio <c>GitHubUpdates = 0</c>, per esempio se il Launcher si aggiorna con Intune.
    /// </summary>
    public static bool GitHubUpdatesAllowed => ParseFlag(ReadFrom("GitHubUpdates", policyOnly: true)) != false;

    /// <summary>
    /// Password delle connessioni locali salvabili (cifrate con DPAPI): l'amministratore lo può vietare con
    /// <c>LocalPasswords = 0</c>; allora si scrivono a ogni connessione.
    /// </summary>
    public static bool LocalPasswordsAllowed => ParseFlag(ReadFrom("LocalPasswords", policyOnly: true)) != false;

    /// <summary>
    /// File delle connessioni locali (cartelle e connessioni; password solo cifrate), nei Documenti accanto alla
    /// cassaforte delle credenziali personali: segue l'utente se i Documenti sono sincronizzati (OneDrive) o
    /// reindirizzati. Senza cartella Documenti resta nei dati locali del Launcher.
    /// </summary>
    public static string LocalConnectionsFile
    {
        get
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return string.IsNullOrEmpty(documents)
                ? Path.Combine(DataDirectory, "connessioni.json")
                : Path.Combine(documents, "Hudu Launcher", "connessioni.json");
        }
    }

    /// <summary>Pannello delle connessioni aperto ("1") o chiuso ("0") e la sua larghezza.</summary>
    /// <summary>
    /// Password delle connessioni locali salvate d'ora in poi cifrate con la chiave del portale (valgono su tutti
    /// i PC del tecnico, serve l'accesso 365) invece che con Windows (solo questo PC). Quelle già salvate restano
    /// come sono. Si può imporre con un criterio (LocalPasswordsPortal = 1 o 0).
    /// </summary>
    public static bool LocalPasswordsPortal
    {
        get => ParseFlag(Read("LocalPasswordsPortal")) == true;
        set => SaveUserValue("LocalPasswordsPortal", value ? "1" : "0");
    }

    public static bool LocalPasswordsPortalFromPolicy => ReadFrom("LocalPasswordsPortal", policyOnly: true) is not null;

    public static string? LocalPanel
    {
        get => ReadFrom("LocalPanel", policyOnly: false);
        set => SaveUserValue("LocalPanel", value);
    }

    public static string? LocalPanelWidth
    {
        get => ReadFrom("LocalPanelWidth", policyOnly: false);
        set => SaveUserValue("LocalPanelWidth", value);
    }

    /// <summary>Tema scelto dal tecnico: "Light", "Dark" o niente (come Windows).</summary>
    public static string? Theme
    {
        get => ReadFrom("Theme", policyOnly: false);
        set => SaveUserValue("Theme", value);
    }

    /// <summary>
    /// Agent SSH da usare per le chiavi: nome della named pipe (di solito quella di OpenSSH; un'altra per
    /// gestori che ne espongono una propria). Solo da criterio o dal registro, senza interfaccia.
    /// </summary>
    public static string SshAgentPipe => Read("SshAgentPipe") is { } pipe && IsPipeName(pipe) ? pipe : Core.Ssh.SshAgentClient.DefaultPipe;

    private static bool IsPipeName(string value) =>
        value.Length is > 0 and <= 200 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Ultimo protocollo scelto nella connessione rapida.</summary>
    public static string? QuickConnectProtocol
    {
        get => ReadFrom("QuickConnectProtocol", policyOnly: false);
        set => SaveUserValue("QuickConnectProtocol", value);
    }

    /// <summary>Ultimo adattatore seriale usato (identificativo del dispositivo, nessun dato personale).</summary>
    public static string? SerialDevice
    {
        get => ReadFrom("SerialDevice", policyOnly: false);
        set => SaveUserValue("SerialDevice", value);
    }

    /// <summary>Ultima porta COM usata, per i PC dove il dispositivo non si riconosce.</summary>
    public static string? SerialPort
    {
        get => ReadFrom("SerialPort", policyOnly: false);
        set => SaveUserValue("SerialPort", value);
    }

    /// <summary>Velocità e formato dell'ultima console seriale (es. "9600,8,None,1,None").</summary>
    public static string? SerialFormat
    {
        get => ReadFrom("SerialFormat", policyOnly: false);
        set => SaveUserValue("SerialFormat", value);
    }

    /// <summary>Posizione, dimensione e stato della finestra principale (vedi <see cref="Core.WindowBounds"/>).</summary>
    public static string? WindowPlacement
    {
        get => ReadFrom("WindowPlacement", policyOnly: false);
        set => SaveUserValue("WindowPlacement", value);
    }

    /// <summary>
    /// Credenziali personali: quante sono nella cassaforte e quando si è sincronizzato l'ultima volta (solo per
    /// la barra in basso; nessun dato delle credenziali nel registro).
    /// </summary>
    public static (int Count, DateTimeOffset? LastSync) PersonalStatus
    {
        get
        {
            var count = int.TryParse(Read("PersonalCount"), out var n) ? n : 0;
            var last = DateTimeOffset.TryParse(Read("PersonalLastSync"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
            return (count, last);
        }
    }

    public static void SavePersonalStatus(int count, DateTimeOffset lastSync)
    {
        SaveUserValue("PersonalCount", count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        SaveUserValue("PersonalLastSync", lastSync.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Preferenze da non copiare nella cassaforte: legate a questo PC o allo stato della cassaforte stessa.</summary>
    private static readonly HashSet<string> NotBackedUp = new(StringComparer.OrdinalIgnoreCase) { "WindowPlacement", "PersonalCount", "PersonalLastSync" };

    /// <summary>Preferenze dell'utente (HKCU, non i criteri), da copiare nella cassaforte per un PC nuovo.</summary>
    public static Dictionary<string, string> UserValues()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(UserKey);
        foreach (var name in key?.GetValueNames() ?? [])
        {
            if (!NotBackedUp.Contains(name) && key!.GetValue(name) is string value)
            {
                values[name] = value;
            }
        }

        return values;
    }

    /// <summary>Ripristina dalla copia le preferenze che su questo PC mancano (non sovrascrive mai). Restituisce quante.</summary>
    public static int RestoreMissingUserValues(IReadOnlyDictionary<string, string> backup)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UserKey);
        var existing = key.GetValueNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restored = 0;
        foreach (var (name, value) in backup)
        {
            if (!NotBackedUp.Contains(name) && !existing.Contains(name) && name.Length <= 64 && value.Length <= 4096)
            {
                key.SetValue(name, value, RegistryValueKind.String);
                restored++;
            }
        }

        return restored;
    }

    /// <summary>Copia del tnsnames.ora prima della prima modifica del Launcher (per sicurezza).</summary>
    public static string TnsNamesBackupFile => Path.Combine(DataDirectory, "tnsnames.backup.ora");

    private static void SaveUserValue(string name, string? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UserKey);
        if (string.IsNullOrEmpty(value))
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }

    private static string? DefaultPortalUrl =>
        typeof(ConnectorSettings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "DefaultPortalUrl")?.Value is { Length: > 0 } value ? value : null;

    private static string? Read(string name) => ReadFrom(name, policyOnly: false);

    private static string? ReadFrom(string name, bool policyOnly)
    {
        var sources = new List<(RegistryKey Hive, string Key)> { (Registry.CurrentUser, PolicyKey), (Registry.LocalMachine, PolicyKey) };
        if (!policyOnly)
        {
            sources.Add((Registry.CurrentUser, UserKey));
        }

        foreach (var (hive, key) in sources)
        {
            using var subKey = hive.OpenSubKey(key);
            if (subKey?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}

/// <summary>Registro su file, senza segreti. Un file al giorno, conservati 14 giorni.</summary>
public static class Log
{
    private static readonly Lock Gate = new();

    public static string CurrentFile => Path.Combine(ConnectorSettings.LogDirectory, $"launcher-{DateTime.Now:yyyyMMdd}.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(ConnectorSettings.LogDirectory);
                File.AppendAllText(CurrentFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
            // il registro non deve mai bloccare l'app
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static void Cleanup()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(ConnectorSettings.LogDirectory, "launcher-*.log"))
            {
                if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-14))
                {
                    File.Delete(file);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
