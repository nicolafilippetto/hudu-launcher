using System.Globalization;
using System.Text.RegularExpressions;

namespace Launcher.Connector.Core.Serial;

/// <summary>Parità della linea seriale.</summary>
public enum SerialParity
{
    None,
    Odd,
    Even,
    Mark,
    Space,
}

/// <summary>Controllo di flusso: nessuno (quasi tutte le console), software o hardware.</summary>
public enum SerialFlow
{
    None,
    XonXoff,
    RtsCts,
}

/// <summary>
/// Impostazioni della porta seriale. <paramref name="DeviceKey"/> identifica l'adattatore (per ritrovarlo anche
/// se Windows gli cambia numero di COM).
/// </summary>
public sealed record SerialOptions(
    string Port,
    int BaudRate = 9600,
    int DataBits = 8,
    SerialParity Parity = SerialParity.None,
    double StopBits = 1,
    SerialFlow Flow = SerialFlow.None,
    string? DeviceKey = null)
{
    /// <summary>Velocità più usate dalle console: 9600 per la maggior parte degli apparati, 115200 per molti recenti.</summary>
    public static IReadOnlyList<int> CommonBaudRates { get; } = [9600, 19200, 38400, 57600, 115200, 230400];

    /// <summary>In breve, come lo scrivono i manuali: "9600 8N1".</summary>
    public string Summary => string.Create(CultureInfo.InvariantCulture,
        $"{BaudRate} {DataBits}{Parity.ToString()[0]}{StopBits:0.#}{(Flow == SerialFlow.None ? "" : Flow == SerialFlow.XonXoff ? " XON/XOFF" : " RTS/CTS")}");

    /// <summary>Valori accettati dalla porta: niente velocità o bit fuori misura.</summary>
    public bool IsValid =>
        SerialPorts.IsPortName(Port) && BaudRate is >= 50 and <= 4_000_000 && DataBits is >= 5 and <= 8
        && StopBits is 1 or 1.5 or 2 && Enum.IsDefined(Parity) && Enum.IsDefined(Flow);

    /// <summary>Testo da ricordare tra un avvio e l'altro (velocità e formato, senza la porta).</summary>
    public string ToSetting() => string.Create(CultureInfo.InvariantCulture, $"{BaudRate},{DataBits},{Parity},{StopBits},{Flow}");

    /// <summary>Le impostazioni ricordate applicate alla porta indicata; i valori non validi tornano ai predefiniti.</summary>
    public static SerialOptions FromSetting(string port, string? setting, string? deviceKey = null)
    {
        var defaults = new SerialOptions(port, DeviceKey: deviceKey);
        if (setting?.Split(',') is not [var baud, var bits, var parity, var stop, var flow])
        {
            return defaults;
        }

        var options = defaults with
        {
            BaudRate = int.TryParse(baud, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : defaults.BaudRate,
            DataBits = int.TryParse(bits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : defaults.DataBits,
            Parity = Enum.TryParse<SerialParity>(parity, out var p) ? p : defaults.Parity,
            StopBits = double.TryParse(stop, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : defaults.StopBits,
            Flow = Enum.TryParse<SerialFlow>(flow, out var f) ? f : defaults.Flow,
        };
        return options.IsValid ? options : defaults;
    }
}

/// <summary>Che cosa c'è dietro una porta COM, per sceglierla da soli.</summary>
public enum SerialPortKind
{
    /// <summary>Cavo console (Cisco e simili).</summary>
    ConsoleCable,

    /// <summary>Adattatore USB-seriale noto (FTDI, Prolific, Silicon Labs, WCH…).</summary>
    UsbAdapter,

    /// <summary>Altra porta seriale USB.</summary>
    Usb,

    /// <summary>Porta del PC (COM1 sulla scheda madre).</summary>
    BuiltIn,

    /// <summary>Porta virtuale (emulatori, coppie di porte).</summary>
    Virtual,

    /// <summary>Bluetooth, modem, Serial over LAN di Intel AMT: non sono console.</summary>
    NotAConsole,
}

/// <summary>
/// Porta COM trovata nel PC. <paramref name="Description"/> è il nome del dispositivo in Gestione dispositivi,
/// <paramref name="InstanceId"/> il suo identificativo (es. USB\VID_0403&amp;PID_6001\A12345), <paramref name="DeviceClass"/>
/// la classe di Windows (Ports, Modem…).
/// </summary>
public sealed record SerialPortInfo(string Port, string? Description = null, string? InstanceId = null, string? DeviceClass = null)
{
    /// <summary>Identificativo dell'adattatore, per riconoscerlo anche su un'altra COM; null se non è noto.</summary>
    public string? DeviceKey => string.IsNullOrWhiteSpace(InstanceId) ? null : InstanceId.Trim().ToUpperInvariant();

    public int Number => SerialPorts.Number(Port);
}

/// <summary>Porta con il giudizio del Launcher: tipo, punteggio e testo da mostrare.</summary>
public sealed record RankedSerialPort(SerialPortInfo Info, SerialPortKind Kind, int Score, bool LastUsed)
{
    public string Port => Info.Port;

    public bool Recommended => Kind is not (SerialPortKind.NotAConsole or SerialPortKind.Virtual);

    /// <summary>"COM5 · USB Serial Port (FTDI)", con una nota per le porte che non sono console.</summary>
    public string Label
    {
        get
        {
            var description = SerialPorts.CleanDescription(Info.Description, Info.Port);
            var label = description is null ? Info.Port : $"{Info.Port} · {description}";
            return Kind switch
            {
                SerialPortKind.NotAConsole => label + " (non è una console)",
                SerialPortKind.Virtual => label + " (virtuale)",
                _ when LastUsed => label + " (usata l'ultima volta)",
                _ => label,
            };
        }
    }
}

/// <summary>
/// Sceglie la porta COM giusta senza farla cercare al tecnico: prima l'adattatore usato l'ultima volta, poi i
/// cavi console e gli adattatori USB-seriale noti, poi le altre porte USB, poi quelle del PC. Le porte che non
/// sono console (Bluetooth, modem, Serial over LAN di Intel AMT, che su molti portatili occupa una COM) vanno in
/// fondo. A parità, la COM con il numero più alto: di solito è l'adattatore collegato per ultimo.
/// </summary>
public static partial class SerialPorts
{
    /// <summary>Produttori dei chip USB-seriale dei cavi console (VID USB).</summary>
    private static readonly Dictionary<string, string> AdapterVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0403"] = "FTDI",
        ["067B"] = "Prolific",
        ["0557"] = "ATEN",
        ["10C4"] = "Silicon Labs",
        ["1A86"] = "WCH",
        ["04E2"] = "Exar",
        ["0711"] = "Magic Control",
        ["2478"] = "Tripp Lite",
    };

    /// <summary>VID dei cavi console dei produttori di apparati di rete.</summary>
    private static readonly HashSet<string> ConsoleVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "05A6", // Cisco (console USB degli switch e dei router)
    };

    public static bool IsPortName(string? port) => port is not null && PortNameRegex().IsMatch(port);

    /// <summary>Numero della porta (COM12 → 12); 0 se il nome non è una COM.</summary>
    public static int Number(string port) =>
        IsPortName(port) && int.TryParse(port.AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>Le porte presenti, dalla più adatta; <paramref name="lastDeviceKey"/> è l'adattatore usato l'ultima volta.</summary>
    public static IReadOnlyList<RankedSerialPort> Rank(IEnumerable<SerialPortInfo> ports, string? lastDeviceKey = null, string? lastPort = null)
    {
        var ranked = ports
            .Where(p => IsPortName(p.Port))
            .GroupBy(p => p.Port, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(p => p.Description is not null).First())
            .Select(p =>
            {
                var kind = Classify(p);
                var lastUsed = kind != SerialPortKind.NotAConsole
                    && (lastDeviceKey is not null && string.Equals(p.DeviceKey, lastDeviceKey, StringComparison.OrdinalIgnoreCase)
                        || (lastDeviceKey is null && p.DeviceKey is null && string.Equals(p.Port, lastPort, StringComparison.OrdinalIgnoreCase)));
                var score = kind switch
                {
                    SerialPortKind.ConsoleCable => 110,
                    SerialPortKind.UsbAdapter => 100,
                    SerialPortKind.Usb => 70,
                    SerialPortKind.BuiltIn => 40,
                    SerialPortKind.Virtual => 20,
                    _ => 0,
                } + (lastUsed ? 1000 : 0);
                return new RankedSerialPort(p, kind, score, lastUsed);
            })
            .OrderByDescending(p => p.Score)
            .ThenByDescending(p => p.Info.Number)
            .ToList();
        return ranked;
    }

    /// <summary>La porta da proporre: la prima consigliata, o null se non ce ne sono.</summary>
    public static RankedSerialPort? Best(IReadOnlyList<RankedSerialPort> ranked) => ranked.FirstOrDefault(p => p.Recommended);

    /// <summary>Porte comparse tra due letture (adattatore appena collegato).</summary>
    public static IReadOnlyList<string> Arrived(IEnumerable<string> before, IEnumerable<string> after)
    {
        var old = before.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. after.Where(p => !old.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public static SerialPortKind Classify(SerialPortInfo port)
    {
        var description = port.Description ?? "";
        var instance = port.InstanceId ?? "";
        if (string.Equals(port.DeviceClass, "Modem", StringComparison.OrdinalIgnoreCase)
            || instance.StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase)
            || Contains(description, "Bluetooth") || Contains(description, "Modem")
            || Contains(description, "Active Management Technology") || SolRegex().IsMatch(description))
        {
            return SerialPortKind.NotAConsole;
        }

        if (VendorRegex().Match(instance) is { Success: true } match)
        {
            var vendor = match.Groups["vid"].Value;
            return ConsoleVendors.Contains(vendor) ? SerialPortKind.ConsoleCable
                : AdapterVendors.ContainsKey(vendor) ? SerialPortKind.UsbAdapter
                : SerialPortKind.Usb;
        }

        if (instance.StartsWith("FTDIBUS", StringComparison.OrdinalIgnoreCase))
        {
            return SerialPortKind.UsbAdapter;
        }

        if (Contains(description, "console"))
        {
            return SerialPortKind.ConsoleCable;
        }

        if (instance.StartsWith("USB", StringComparison.OrdinalIgnoreCase) || Contains(description, "USB"))
        {
            return SerialPortKind.Usb;
        }

        if (instance.StartsWith("ACPI", StringComparison.OrdinalIgnoreCase) || instance.StartsWith("PCI", StringComparison.OrdinalIgnoreCase)
            || Contains(description, "Communications Port") || Contains(description, "Porta di comunicazione"))
        {
            return SerialPortKind.BuiltIn;
        }

        if (instance.Length > 0 || Contains(description, "virtual") || Contains(description, "com0com"))
        {
            return SerialPortKind.Virtual;
        }

        // Nessuna informazione (registro non leggibile): una porta qualsiasi, dopo quelle note.
        return port.Number <= 2 ? SerialPortKind.BuiltIn : SerialPortKind.Usb;
    }

    /// <summary>Nome del dispositivo senza la "(COM5)" finale che Windows aggiunge; null se vuoto.</summary>
    public static string? CleanDescription(string? description, string port)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var text = description.Trim();
        // Testo localizzato dal driver: "@oem12.inf,%ftdi.desc%;USB Serial Port".
        if (text.StartsWith('@') && text.LastIndexOf(';') is var semicolon and >= 0)
        {
            text = text[(semicolon + 1)..].Trim();
        }

        var suffix = $"({port})";
        if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^suffix.Length].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    private static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^COM[1-9][0-9]{0,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PortNameRegex();

    [GeneratedRegex(@"VID_(?<vid>[0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VendorRegex();

    /// <summary>Serial over LAN (Intel AMT): "... - SOL (COM3)".</summary>
    [GeneratedRegex(@"\bSOL\b", RegexOptions.CultureInvariant)]
    private static partial Regex SolRegex();
}
