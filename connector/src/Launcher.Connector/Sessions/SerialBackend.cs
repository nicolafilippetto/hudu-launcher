using System.IO.Ports;
using System.Text;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Serial;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Console su porta seriale (COM): cavo console di switch, router, firewall, UPS. I byte passano così come sono
/// tra la porta e il terminale.
/// </summary>
public sealed class SerialBackend(ConnectionInfo info) : ITerminalBackend
{
    private readonly CancellationTokenSource _cts = new();
    private SerialPort? _port;
    private volatile bool _disposed;

    public event Action<byte[]>? DataReceived;

    public event Action<string>? Closed;

    /// <summary>Password scritta nella connessione rapida, per il pulsante Password (la console la chiede di suo).</summary>
    public string? Password => info.Credential?.Password;

    public async Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        var options = info.Serial is { IsValid: true } valid ? valid : throw new InvalidOperationException("Impostazioni della porta seriale non valide.");
        var port = new SerialPort(options.Port, options.BaudRate, ToParity(options.Parity), options.DataBits, ToStopBits(options.StopBits))
        {
            Handshake = options.Flow switch
            {
                SerialFlow.XonXoff => Handshake.XOnXOff,
                SerialFlow.RtsCts => Handshake.RequestToSend,
                _ => Handshake.None,
            },
            // Breve: si scrive dal thread della finestra.
            WriteTimeout = 1000,
            ReadBufferSize = 64 * 1024,
        };
        // Come i terminali classici: DTR (e RTS, se non lo gestisce il controllo di flusso) attivi; alcuni cavi
        // non trasmettono senza.
        port.DtrEnable = true;
        if (options.Flow != SerialFlow.RtsCts)
        {
            port.RtsEnable = true;
        }

        try
        {
            await Task.Run(port.Open, ct);
        }
        catch (UnauthorizedAccessException)
        {
            port.Dispose();
            throw new InvalidOperationException(
                $"{options.Port} è già in uso da un altro programma (un altro terminale, PuTTY…): chiudilo e premi Riconnetti.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            port.Dispose();
            throw new InvalidOperationException($"{options.Port} non si apre: {ex.Message.TrimEnd('.')}. Il cavo è collegato?");
        }
        catch
        {
            port.Dispose();
            throw;
        }

        _port = port;
        _ = ReadLoopAsync(port);
    }

    private async Task ReadLoopAsync(SerialPort port)
    {
        var buffer = new byte[8192];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await port.BaseStream.ReadAsync(buffer, _cts.Token);
                if (read == 0)
                {
                    break;
                }

                DataReceived?.Invoke(buffer[..read]);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Porta chiusa dal Launcher o adattatore scollegato: qui sotto si distingue.
        }

        if (!_disposed)
        {
            Closed?.Invoke($"Porta {port.PortName} chiusa: il cavo è stato scollegato? Ricollegalo e premi Riconnetti.");
        }
    }

    public void Send(string text)
    {
        if (_port is not { IsOpen: true } port)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            port.BaseStream.Write(bytes, 0, bytes.Length);
        }
        catch (TimeoutException)
        {
            // L'apparato non riceve (controllo di flusso): la porta resta aperta, si avvisa nel terminale.
            DataReceived?.Invoke(Encoding.UTF8.GetBytes(
                "\r\n\u001b[33mL'apparato non accetta dati: controlla il controllo di flusso (di solito Nessuno).\u001b[0m\r\n"));
        }
    }

    /// <summary>
    /// Segnale di interruzione (Break) per un terzo di secondo: serve, per esempio, a entrare nella modalità di
    /// recupero di alcuni apparati mentre si avviano.
    /// </summary>
    public async Task SendBreakAsync()
    {
        if (_port is not { IsOpen: true } port)
        {
            return;
        }

        port.BreakState = true;
        try
        {
            await Task.Delay(300);
        }
        finally
        {
            if (port.IsOpen)
            {
                port.BreakState = false;
            }
        }
    }

    /// <summary>Le dimensioni del terminale non arrivano a una console seriale.</summary>
    public void Resize(int columns, int rows)
    {
    }

    public void Dispose()
    {
        _disposed = true;
        _cts.Cancel();
        if (_port is { } port)
        {
            _port = null;
            try
            {
                port.Close();
            }
            catch (IOException)
            {
                // Adattatore già scollegato.
            }

            port.Dispose();
        }

        _cts.Dispose();
    }

    private static Parity ToParity(SerialParity parity) => parity switch
    {
        SerialParity.Odd => Parity.Odd,
        SerialParity.Even => Parity.Even,
        SerialParity.Mark => Parity.Mark,
        SerialParity.Space => Parity.Space,
        _ => Parity.None,
    };

    private static StopBits ToStopBits(double stopBits) => stopBits switch
    {
        1.5 => StopBits.OnePointFive,
        2 => StopBits.Two,
        _ => StopBits.One,
    };
}
