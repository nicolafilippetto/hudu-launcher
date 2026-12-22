using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Files;
using Launcher.Connector.Core.Ssh;
using Launcher.Connector.Services;
using Renci.SshNet;
using Renci.SshNet.Common;
using ConnectionInfo = Launcher.Connector.Core.ConnectionInfo;

namespace Launcher.Connector.Sessions;

/// <summary>Collegamento testuale (SSH o Telnet) mostrato nel terminale della scheda.</summary>
public interface ITerminalBackend : IDisposable
{
    event Action<byte[]>? DataReceived;

    event Action<string>? Closed;

    /// <summary>Password usata per l'accesso, per riscriverla quando il server la chiede di nuovo (sudo…).</summary>
    string? Password { get; }

    Task ConnectAsync(int columns, int rows, CancellationToken ct);

    void Send(string text);

    void Resize(int columns, int rows);
}

/// <summary>
/// Collegamento SSH condiviso tra una scheda e le sue schede collegate (sessioni tmux o screen): ognuna apre il
/// suo terminale sullo stesso collegamento, senza un nuovo accesso. Si chiude quando nessuna lo usa più.
/// </summary>
public sealed class SshConnection(SshClient client, string user, string password, SshKeyCredential? key = null)
{
    private readonly object _lock = new();
    private int _users = 1;

    public SshClient Client => client;

    /// <summary>Utente dell'accesso (quello del portale o quello scritto dal tecnico).</summary>
    public string User => user;

    /// <summary>Password dell'accesso, anche per le schede collegate (che non rifanno l'accesso).</summary>
    public string Password => password;

    /// <summary>Chiave dell'accesso (salvata, del portale, dell'agent o un file), per le schede File collegate.</summary>
    public SshKeyCredential? Key => key;

    /// <summary>Un utente in più, se il collegamento è ancora aperto; null altrimenti.</summary>
    public SshConnection? TryShare()
    {
        lock (_lock)
        {
            if (_users == 0 || !client.IsConnected)
            {
                return null;
            }

            _users++;
            return this;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            if (--_users > 0)
            {
                return;
            }
        }

        if (client.IsConnected)
        {
            client.Disconnect();
        }

        client.Dispose();
    }

    /// <summary>Comando sul server in un canale a parte, senza terminale: nella shell non si vede niente.</summary>
    public Task<(int? ExitStatus, string Output, string Error)> RunAsync(string text) => Task.Run(() =>
    {
        using var command = client.CreateCommand(text);
        command.CommandTimeout = TimeSpan.FromSeconds(15);
        command.Execute();
        return ((int?)command.ExitStatus, command.Result, command.Error);
    });
}

/// <summary>
/// SSH con SSH.NET. La chiave del server si verifica con <see cref="KnownHosts"/> (prima fiducia). Con
/// <paramref name="shared"/> usa il collegamento di un'altra scheda, se è ancora aperto; con
/// <paramref name="startCommand"/> lo scrive nella shell appena aperta (per agganciarsi a tmux o screen).
/// </summary>
public sealed class SshBackend(ConnectionInfo info, SessionEndpoint endpoint, KnownHosts knownHosts,
    SshConnection? shared = null, string? startCommand = null) : ITerminalBackend
{
    private SshConnection? _connection;
    private ShellStream? _shell;
    private readonly TerminalWindowSize _size = new(80, 24);

    public event Action<byte[]>? DataReceived;

    public event Action<string>? Closed;

    public string? Password => _connection?.Password;

    /// <summary>Il collegamento, per i comandi sul server e per le schede collegate.</summary>
    public SshConnection? Connection => _connection;

    public async Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        _size.Request(columns, rows);
        _connection = shared?.TryShare() ?? await OpenAsync(ct);
        _connection.Client.ErrorOccurred += OnError;

        // La dimensione di adesso, non quella di quando è iniziata la connessione: nel frattempo la
        // finestra può essere cambiata (password, chiave host, scheda che compare).
        var size = _size.Current;
        try
        {
            _shell = _connection.Client.CreateShellStream("xterm-256color", (uint)size.Columns, (uint)size.Rows, 0, 0, 16 * 1024);
        }
        catch (SshException ex)
        {
            throw new InvalidOperationException("Il server SSH non ha aperto il terminale: " + ex.Message);
        }

        if (_size.Opened(size) is { } changed)
        {
            _shell.ChangeWindowSize((uint)changed.Columns, (uint)changed.Rows, 0, 0);
        }

        _shell.DataReceived += (_, e) => DataReceived?.Invoke(e.Data);
        _shell.Closed += (_, _) => Closed?.Invoke("Sessione SSH terminata.");
        if (startCommand is not null)
        {
            Send(startCommand + "\r");
        }
    }

    private async Task<SshConnection> OpenAsync(CancellationToken ct)
    {
        var user = info.Credential?.Username;
        var password = info.Credential?.Password ?? "";
        var key = info.Credential?.SshKey;
        if (string.IsNullOrEmpty(user) || (key is null && password.Length == 0))
        {
            var typed = Application.Current.Dispatcher.Invoke(() => CredentialPrompt.Ask($"SSH — {info.Name}", user,
                    key is null ? null : "Scrivi l'utente per l'accesso con la chiave SSH (la password è facoltativa)."))
                ?? throw new OperationCanceledException();
            (user, password) = typed;
        }

        try
        {
            return await LoginAsync(user, password, key, ct);
        }
        catch (KeyRejectedException) when (password.Length == 0)
        {
            // La chiave non è passata (non autorizzata sul server, agent bloccato o rifiutato): si prova la password.
            var typed = Application.Current.Dispatcher.Invoke(() => CredentialPrompt.Ask($"SSH — {info.Name}", user,
                    "La chiave SSH non è stata accettata. Scrivi la password per entrare."))
                ?? throw new OperationCanceledException();
            return await LoginAsync(typed.User, typed.Password, null, ct);
        }
    }

    private async Task<SshConnection> LoginAsync(string user, string password, SshKeyCredential? key, CancellationToken ct)
    {
        // Avvisi del server durante l'accesso (es. password in scadenza) e banner prima dell'accesso.
        var target = new SshTarget(endpoint.Host, endpoint.Port, user, password, ConfirmHostKey, key);
        Renci.SshNet.ConnectionInfo connection;
        try
        {
            connection = SshLogin.Create(target, ShowNotice, await SshLogin.KeysAsync(target, ct));
        }
        catch (Exception ex) when (ex is SshKeyException or SshAgentException)
        {
            throw new KeyRejectedException(ex.Message, ex);
        }

        // Keep-alive: senza traffico, firewall e NAT chiudono le sessioni ferme.
        var client = new SshClient(connection) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        client.HostKeyReceived += (_, e) => e.CanTrust = ConfirmHostKey(e.FingerPrintSHA256);

        try
        {
            await client.ConnectAsync(ct);
        }
        catch (Exception ex) when (ex is SshException or SocketException or OperationCanceledException or SshAgentException)
        {
            client.Dispose();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw ex switch
            {
                SshAgentException => new KeyRejectedException(ex.Message, ex),
                SshAuthenticationException when key is not null => new KeyRejectedException("Chiave SSH rifiutata dal server.", ex),
                SshAuthenticationException => new InvalidOperationException("Credenziali SSH rifiutate dal server."),
                SshConnectionException { DisconnectReason: Renci.SshNet.Messages.Transport.DisconnectReason.HostKeyNotVerifiable } =>
                    new InvalidOperationException("Connessione annullata: chiave del server non accettata."),
                SshException when ex.Message.Contains("Host key", StringComparison.OrdinalIgnoreCase) =>
                    new InvalidOperationException("Connessione annullata: chiave del server non accettata."),
                SocketException => new InvalidOperationException($"{endpoint.Host}:{endpoint.Port} non raggiungibile: " + ex.Message),
                _ => new InvalidOperationException("Connessione SSH non riuscita: " + ex.Message),
            };
        }

        return new SshConnection(client, user, password, key);
    }

    /// <summary>Accesso con la chiave non riuscito (chiave rifiutata, non apribile o agent che non firma).</summary>
    private sealed class KeyRejectedException(string message, Exception inner) : InvalidOperationException(message, inner);

    private void OnError(object? sender, ExceptionEventArgs e) => Closed?.Invoke("Errore SSH: " + e.Exception.Message);

    /// <summary>Messaggio del server mostrato nel terminale, colorato, prima della sessione.</summary>
    private void ShowNotice(string? text)
    {
        if (ServerNotice.Format(text) is { } notice)
        {
            DataReceived?.Invoke(Encoding.UTF8.GetBytes(notice));
        }
    }

    private bool ConfirmHostKey(string fingerprint) => TrustPrompts.HostKey(info, knownHosts, fingerprint);

    public void Send(string text)
    {
        if (_shell is { CanWrite: true })
        {
            _shell.Write(text);
            _shell.Flush();
        }
    }

    public void Resize(int columns, int rows)
    {
        if (_size.Request(columns, rows) is { } size && _shell is { } shell)
        {
            shell.ChangeWindowSize((uint)size.Columns, (uint)size.Rows, 0, 0);
        }
    }

    public void Dispose()
    {
        _shell?.Dispose();
        if (_connection is { } connection)
        {
            _connection = null;
            connection.Client.ErrorOccurred -= OnError;
            connection.Release();
        }
    }
}

/// <summary>Telnet minimale, con accesso automatico quando il server chiede utente e password.</summary>
public sealed partial class TelnetBackend(ConnectionInfo info, SessionEndpoint endpoint) : ITerminalBackend
{
    private readonly TelnetFilter _filter = new();
    private readonly StringBuilder _recent = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private bool _userSent;
    private bool _passwordSent;

    public event Action<byte[]>? DataReceived;

    public event Action<string>? Closed;

    public string? Password => info.Credential?.Password;

    public async Task ConnectAsync(int columns, int rows, CancellationToken ct)
    {
        // Prima di aspettare la connessione: un Resize che arriva nel frattempo deve vincere.
        _filter.WindowSize = (columns, rows);
        _client = new TcpClient { NoDelay = true };
        try
        {
            await _client.ConnectAsync(endpoint.Host, endpoint.Port, ct);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"{endpoint.Host}:{endpoint.Port} non raggiungibile: " + ex.Message);
        }

        _stream = _client.GetStream();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = ReadLoopAsync(_cts.Token);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            int read;
            while ((read = await _stream!.ReadAsync(buffer, ct)) > 0)
            {
                var (data, reply) = _filter.Process(buffer.AsSpan(0, read));
                if (reply.Length > 0)
                {
                    await _stream.WriteAsync(reply, ct);
                }

                if (data.Length > 0)
                {
                    DataReceived?.Invoke(data);
                    AutoLogin(Encoding.UTF8.GetString(data));
                }
            }

            Closed?.Invoke("Connessione Telnet chiusa dal server.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException ex)
        {
            Closed?.Invoke("Connessione Telnet interrotta: " + ex.Message);
        }
    }

    private void AutoLogin(string text)
    {
        if (info.Credential is not { } credential || (_userSent && _passwordSent))
        {
            return;
        }

        _recent.Append(text);
        if (_recent.Length > 400)
        {
            _recent.Remove(0, _recent.Length - 400);
        }

        var tail = _recent.ToString();
        if (!_userSent && !string.IsNullOrEmpty(credential.Username) && LoginPrompt().IsMatch(tail))
        {
            _userSent = true;
            _recent.Clear();
            Send(credential.Username + "\r");
        }
        else if (!_passwordSent && !string.IsNullOrEmpty(credential.Password) && PasswordPrompt().IsMatch(tail))
        {
            _passwordSent = true;
            _recent.Clear();
            Send(credential.Password + "\r");
        }
    }

    public void Send(string text)
    {
        if (_stream is null)
        {
            return;
        }

        // Invio = CR LF in Telnet.
        var bytes = TelnetFilter.Escape(Encoding.UTF8.GetBytes(text.Replace("\r", "\r\n", StringComparison.Ordinal)));
        _stream.Write(bytes);
    }

    /// <summary>Con NAWS accettato dal server (RFC 1073) la nuova dimensione gli arriva subito.</summary>
    public void Resize(int columns, int rows)
    {
        _filter.WindowSize = (columns, rows);
        if (_stream is not null && _filter.WindowSizeEnabled)
        {
            _stream.Write(TelnetFilter.WindowSizeMessage(columns, rows));
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _stream?.Dispose();
        _client?.Dispose();
        _cts?.Dispose();
    }

    [GeneratedRegex(@"(login|username|user name|utente)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LoginPrompt();

    [GeneratedRegex(@"password\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordPrompt();
}
