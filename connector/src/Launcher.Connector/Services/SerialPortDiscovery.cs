using System.Security;
using Launcher.Connector.Core.Serial;
using Microsoft.Win32;

namespace Launcher.Connector.Services;

/// <summary>
/// Porte COM presenti, con il nome del dispositivo e il suo identificativo, letti dal registro di Windows
/// (le stesse informazioni di Gestione dispositivi, senza diritti di amministratore). Se il registro non si
/// legge restano almeno i nomi delle porte.
/// </summary>
public static class SerialPortDiscovery
{
    /// <summary>Rami dei dispositivi dove stanno le porte seriali (USB, FTDI, scheda madre, PCI, Bluetooth, virtuali).</summary>
    private static readonly string[] Buses = ["USB", "FTDIBUS", "ACPI", "PCI", "BTHENUM", "Root", "SWD"];

    /// <summary>Nomi delle porte presenti adesso: veloce, per accorgersi di un adattatore appena collegato.</summary>
    public static IReadOnlyList<string> PortNames()
    {
        try
        {
            return [.. System.IO.Ports.SerialPort.GetPortNames().Where(SerialPorts.IsPortName).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or System.ComponentModel.Win32Exception)
        {
            Log.Warn("Porte seriali non leggibili: " + ex.Message);
            return [];
        }
    }

    /// <summary>Le porte presenti con le informazioni del dispositivo.</summary>
    public static IReadOnlyList<SerialPortInfo> Discover()
    {
        var present = PortNames();
        if (present.Count == 0)
        {
            return [];
        }

        var devices = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum");
            foreach (var bus in Buses)
            {
                using var busKey = enumKey?.OpenSubKey(bus);
                if (busKey is null)
                {
                    continue;
                }

                foreach (var deviceName in busKey.GetSubKeyNames())
                {
                    using var deviceKey = busKey.OpenSubKey(deviceName);
                    foreach (var instanceName in deviceKey?.GetSubKeyNames() ?? [])
                    {
                        using var instance = deviceKey!.OpenSubKey(instanceName);
                        using var parameters = instance?.OpenSubKey("Device Parameters");
                        if (parameters?.GetValue("PortName") is not string port || !SerialPorts.IsPortName(port)
                            || !present.Contains(port, StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // Gli adattatori scollegati restano nel registro con la stessa COM: vale quello attivo, che
                        // ha la chiave volatile "Control".
                        using var control = instance!.OpenSubKey("Control");
                        if (control is null && devices.ContainsKey(port))
                        {
                            continue;
                        }

                        devices[port] = new SerialPortInfo(port.ToUpperInvariant(),
                            instance.GetValue("FriendlyName") as string ?? instance.GetValue("DeviceDesc") as string,
                            $@"{bus}\{deviceName}\{instanceName}",
                            instance.GetValue("Class") as string);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Info("Dettagli delle porte seriali non disponibili: " + ex.Message);
        }

        return [.. present.Select(port => devices.TryGetValue(port, out var info) ? info : new SerialPortInfo(port.ToUpperInvariant()))];
    }
}
