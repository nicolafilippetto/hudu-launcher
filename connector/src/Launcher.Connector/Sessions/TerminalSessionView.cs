using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Serial;
using Launcher.Connector.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace Launcher.Connector.Sessions;

public enum TerminalKind
{
    Ssh,
    Telnet,
    Serial,
}

/// <summary>Terminale SSH, Telnet o seriale: xterm.js in WebView2, collegamento gestito dal Launcher.</summary>
public sealed class TerminalSessionView : ISessionView
{
    private const string VirtualHost = "launcher.terminal";

    // Non readonly: sulla seriale la velocità si può cambiare dalla barra (e si riconnette).
    private ConnectionInfo _info;
    private readonly SessionEndpoint _endpoint;
    private readonly TerminalKind _kind;
    private readonly KnownHosts _knownHosts;
    private readonly WebView2 _web = new();
    private readonly Grid _root = new();
    private readonly TaskCompletionSource<(int Cols, int Rows)> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private ITerminalBackend? _backend;
    private (int Cols, int Rows) _size = (80, 24);
    private bool _connecting;
    private SessionState _state = SessionState.Connecting;
    private string _statusText = "Connessione in corso…";

    private readonly RustDeskTunnels? _tunnels;
    private readonly TerminalSessionView? _origin;
    private readonly string? _startCommand;
    private readonly string? _reconnectCommand;
    private bool _started;
    private bool _passwordRequested;

    public TerminalSessionView(ConnectionInfo info, SessionEndpoint endpoint, TerminalKind kind, KnownHosts knownHosts, RustDeskTunnels? tunnels = null)
        : this(info, endpoint, kind, knownHosts, tunnels, null, null, null, null)
    {
    }

    /// <summary>
    /// Scheda collegata a <paramref name="origin"/>: una sessione tmux o screen sullo stesso collegamento SSH.
    /// La prima volta scrive <paramref name="startCommand"/>, riconnettendo <paramref name="reconnectCommand"/>.
    /// </summary>
    private TerminalSessionView(ConnectionInfo info, SessionEndpoint endpoint, TerminalKind kind, KnownHosts knownHosts,
        RustDeskTunnels? tunnels, TerminalSessionView? origin, string? linkKey, string? startCommand, string? reconnectCommand)
    {
        _info = info;
        _endpoint = endpoint;
        _kind = kind;
        _knownHosts = knownHosts;
        _tunnels = tunnels;
        _origin = origin;
        LinkKey = linkKey;
        _startCommand = startCommand;
        _reconnectCommand = reconnectCommand;
        _root.Children.Add(_web);
        Commands = BuildCommands();
        if (_tunnels is not null)
        {
            _tunnels.Restarted += OnTunnelsRestarted;
        }
    }

    /// <summary>
    /// Il tunnel del jump host è stato riaperto (per un'altra connessione): il collegamento che passava da
    /// lì è caduto. Appena la porta locale torna in ascolto il terminale si ricollega da solo.
    /// </summary>
    private void OnTunnelsRestarted(IReadOnlyCollection<string> peers) => _root.Dispatcher.BeginInvoke(async () =>
    {
        if (_info.Gateway is not { } gateway || !peers.Contains(gateway.Id) || _cts.IsCancellationRequested)
        {
            return;
        }

        SetStatus("Tunnel riaperto, riconnessione automatica…", SessionState.Connecting);
        var deadline = DateTime.UtcNow.AddSeconds(40);
        try
        {
            while (DateTime.UtcNow < deadline && !IsListening(_endpoint.Port))
            {
                await Task.Delay(500, _cts.Token);
            }

            await ConnectAsync();
        }
        catch (OperationCanceledException)
        {
            // scheda chiusa nel frattempo
        }
        catch (ObjectDisposedException)
        {
        }
    });

    private static bool IsListening(int port) =>
        System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(l => l.Port == port && System.Net.IPAddress.IsLoopback(l.Address));

    public UIElement View => _root;

    public SessionState State => _state;

    public string StatusText => _statusText;

    public IReadOnlyList<CommandGroup> Commands { get; }

    /// <summary>Ctrl+W va al server (in bash e in molti editor cancella la parola): la scheda si chiude con Ctrl+Maiusc+W.</summary>
    public CloseTabKeys CloseKeys => CloseTabKeys.CtrlShiftW;

    public event Action? StateChanged;

    /// <summary>La connessione con le impostazioni in uso (sulla seriale la velocità può cambiare).</summary>
    public ConnectionInfo Info => _info;

    private string Protocol => _kind switch
    {
        TerminalKind.Ssh => "SSH",
        TerminalKind.Telnet => "Telnet",
        _ => "seriale",
    };

    /// <summary>Sessione tmux o screen di questa scheda collegata (null nella scheda principale).</summary>
    public string? LinkKey { get; }

    /// <summary>Il collegamento SSH aperto, per i comandi sul server e per le schede collegate.</summary>
    public SshConnection? Connection => (_backend as SshBackend)?.Connection;

    private TerminalSessionView Root => _origin ?? this;

    private bool WebReady => _web.CoreWebView2 is not null;

    private IReadOnlyList<CommandGroup> BuildCommands() =>
    [
        new("Sessione",
        [
            new SessionCommand("\uE72C", "Riconnetti", "Chiude il collegamento e lo riapre nello stesso terminale", () => _ = ConnectAsync())
            {
                CanExecute = () => WebReady && !_connecting,
            },
            new SessionCommand("\uEA14", "Disconnetti", "Chiude il collegamento lasciando aperta la scheda con il testo ricevuto", Disconnect)
            {
                CanExecute = () => _state == SessionState.Connected,
            },
            new SessionCommand("\uE8D7", "Password", "Scrive la password dell'accesso quando il server la chiede di nuovo (sudo, su…) e preme Invio", RequestPassword)
            {
                CanExecute = () => _state == SessionState.Connected && !string.IsNullOrEmpty(_backend?.Password),
            },
        ]),
        .. _kind == TerminalKind.Serial
            ? new[]
            {
                new CommandGroup("Seriale",
                [
                    new SessionCommand("\uEC48", "Velocità", "Cambia la velocità della porta e la riapre: se compaiono caratteri strani, la velocità non è quella dell'apparato")
                    {
                        CanExecute = () => WebReady && !_connecting,
                        LoadMenu = () => Task.FromResult(BaudMenu()),
                    },
                    new SessionCommand("\uE945", "Break", "Invia il segnale di interruzione (Break): serve, per esempio, a entrare nella modalità di recupero di alcuni apparati mentre si avviano", () => _ = SendBreakAsync())
                    {
                        CanExecute = () => _state == SessionState.Connected,
                    },
                ]),
            }
            : [],
        .. _kind == TerminalKind.Ssh
            ? new[]
            {
                new CommandGroup("Server",
                [
                    new SessionCommand("\uE7C4", "Sessioni", "Sessioni tmux o screen sul server: restano attive anche se il collegamento cade")
                    {
                        CanExecute = () => _state == SessionState.Connected,
                        LoadMenu = LoadSessionsAsync,
                    },
                    new SessionCommand("\uE8B7", "File", "File del server e del PC in una scheda collegata (SFTP, o SCP se il server non ha SFTP): trasferimenti anche con sudo", OpenFiles)
                    {
                        CanExecute = () => _state == SessionState.Connected && Connection is not null,
                    },
                ]),
            }
            : [],
        new("Appunti",
        [
            new SessionCommand("\uE8C8", "Copia", "Copia il testo selezionato (anche Ctrl+Maiusc+C; selezionando si copia già)", () => PostJson(new { type = "copy-selection" }))
            {
                CanExecute = () => WebReady,
            },
            new SessionCommand("\uE77F", "Incolla", "Incolla gli appunti nel terminale (anche tasto destro o Ctrl+Maiusc+V)", Paste)
            {
                CanExecute = () => _state == SessionState.Connected,
            },
            new SessionCommand("\uE8B3", "Seleziona tutto", "Seleziona tutto il testo del terminale", () => PostJson(new { type = "select-all" }))
            {
                CanExecute = () => WebReady,
            },
        ]),
        new("Terminale",
        [
            new SessionCommand("\uE75C", "Pulisci", "Svuota lo schermo e la cronologia del terminale (non invia nulla al server)", () => PostJson(new { type = "clear" }))
            {
                CanExecute = () => WebReady,
            },
            new SessionCommand("\uE74E", "Salva testo", "Salva in un file di testo tutto l'output del terminale", () => PostJson(new { type = "export" }))
            {
                CanExecute = () => WebReady,
            },
            new SessionCommand("\uE8E7", "Riduci", "Testo più piccolo (anche Ctrl+rotellina)", () => PostJson(new { type = "zoom", delta = -1 }))
            {
                CanExecute = () => WebReady,
            },
            new SessionCommand("\uE8E8", "Ingrandisci", "Testo più grande (anche Ctrl+rotellina)", () => PostJson(new { type = "zoom", delta = 1 }))
            {
                CanExecute = () => WebReady,
            },
        ]),
    ];

    public async Task StartAsync()
    {
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: ConnectorSettings.WebViewDataDirectory);
        await _web.EnsureCoreWebView2Async(environment);
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.SetVirtualHostNameToFolderMapping(VirtualHost, Path.Combine(AppContext.BaseDirectory, "Assets", "terminal"), CoreWebView2HostResourceAccessKind.Deny);
        // Solo la pagina del terminale: nessuna navigazione verso l'esterno.
        core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith($"https://{VirtualHost}/", StringComparison.Ordinal);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebMessageReceived += OnMessage;
        core.Navigate($"https://{VirtualHost}/index.html");

        _size = await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
        PostJson(new { type = "theme", dark = IsDarkTheme() });
        if (_info.Terminal is { Highlight: true, Rules: { Count: > 0 } rules })
        {
            // Regole di colore scritte dagli admin nel portale: applicate da terminal.js.
            PostJson(new { type = "highlight", rules = rules.Select(r => new { pattern = r.Pattern, color = r.Color }) });
        }

        await ConnectAsync();
    }

    /// <summary>Apre (o riapre) il collegamento: ogni volta un collegamento nuovo, nello stesso terminale.</summary>
    private async Task ConnectAsync()
    {
        if (_connecting || _cts.IsCancellationRequested)
        {
            return;
        }

        _connecting = true;
        if (_backend is not null)
        {
            var old = _backend;
            _backend = null;
            old.Dispose();
            WriteLine("\r\n\u001b[90m──────── riconnessione ────────\u001b[0m");
        }

        // Scheda collegata: sul collegamento della principale, se è ancora aperto; la prima volta crea o apre la
        // sessione tmux/screen, poi ci si riaggancia.
        var command = _started ? _reconnectCommand : _startCommand;
        _started = true;
        ITerminalBackend backend = _kind switch
        {
            TerminalKind.Ssh => new SshBackend(_info, _endpoint, _knownHosts, _origin?.Connection, command),
            TerminalKind.Serial => new SerialBackend(_info),
            _ => new TelnetBackend(_info, _endpoint),
        };
        _backend = backend;
        SetStatus("Connessione in corso…", SessionState.Connecting);
        WriteLine(_kind == TerminalKind.Serial
            ? $"Apertura della porta {_info.Address}…"
            : $"Connessione {Protocol} a {_info.Name} ({_info.Address}), {_info.Route}…");

        // Gli eventi di un collegamento sostituito non devono più arrivare al terminale.
        backend.DataReceived += data => _root.Dispatcher.BeginInvoke(() =>
        {
            if (_backend == backend)
            {
                PostJson(new { type = "data", data = Convert.ToBase64String(data) });
            }
        });
        backend.Closed += reason => _root.Dispatcher.BeginInvoke(() =>
        {
            if (_backend == backend)
            {
                WriteLine("\r\n\u001b[33m" + reason + "\u001b[0m");
                SetStatus(reason.TrimEnd('.'), SessionState.Disconnected);
            }
        });

        try
        {
            await backend.ConnectAsync(_size.Cols, _size.Rows, _cts.Token);
            if (_backend == backend)
            {
                SetStatus("Connesso", SessionState.Connected);
                if (_kind == TerminalKind.Serial)
                {
                    // Molte console non scrivono niente finché non si preme Invio: il Launcher non lo preme da
                    // solo (a un apparato in avvio arriverebbe una risposta non voluta).
                    WriteLine("\u001b[90mPorta aperta. Se il prompt non compare premi Invio; se compaiono caratteri strani cambia la velocità dal pulsante Velocità.\u001b[0m");
                }
            }
        }
        catch (OperationCanceledException)
        {
            WriteLine("\u001b[33mConnessione annullata.\u001b[0m");
            SetStatus("Connessione annullata", SessionState.Disconnected);
        }
        catch (InvalidOperationException ex)
        {
            WriteLine("\u001b[31m" + ex.Message + "\u001b[0m");
            SetStatus(ex.Message.TrimEnd('.'), SessionState.Failed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Qualsiasi altro errore (SSH, rete, shell): resta visibile nel terminale e nel registro.
            Log.Error($"Connessione {Protocol} non riuscita", ex);
            WriteLine("\u001b[31mConnessione non riuscita: " + ex.Message + "\u001b[0m");
            SetStatus("Connessione non riuscita", SessionState.Failed);
        }
        finally
        {
            _connecting = false;
            StateChanged?.Invoke();
        }

        PostJson(new { type = "focus" });
    }

    private void Disconnect()
    {
        if (_backend is not { } backend)
        {
            return;
        }

        _backend = null;
        backend.Dispose();
        WriteLine("\r\n\u001b[33mDisconnesso. Riconnetti per riaprire il collegamento.\u001b[0m");
        SetStatus("Disconnesso", SessionState.Disconnected);
    }

    private void Paste()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                PostJson(new { type = "paste", data = Clipboard.GetText() });
            }
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            Log.Warn("Appunti non disponibili: " + ex.Message);
        }

        PostJson(new { type = "focus" });
    }

    private void SetStatus(string text, SessionState state)
    {
        _statusText = text;
        _state = state;
        StateChanged?.Invoke();
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var root = doc.RootElement;
        switch (root.GetProperty("type").GetString())
        {
            case "ready":
                _ready.TrySetResult((root.GetProperty("cols").GetInt32(), root.GetProperty("rows").GetInt32()));
                break;
            case "input":
                SafeWrite(backend => backend.Send(root.GetProperty("data").GetString() ?? ""));
                break;
            case "resize":
                _size = (root.GetProperty("cols").GetInt32(), root.GetProperty("rows").GetInt32());
                SafeWrite(backend => backend.Resize(_size.Cols, _size.Rows));
                break;
            case "copy":
                ClipboardHelper.Copy(root.GetProperty("text").GetString() ?? "");
                break;
            case "paste-request":
                Paste();
                break;
            case "export":
                SaveText(root.GetProperty("text").GetString() ?? "");
                break;
            case "prompt-line" when _passwordRequested:
                _passwordRequested = false;
                WritePassword(root.GetProperty("text").GetString());
                break;
        }
    }

    // ------------------------------------------------------------------ password di nuovo (sudo, su…)

    /// <summary>Prima si legge la riga del cursore: la password si scrive solo se il server la sta chiedendo.</summary>
    private void RequestPassword()
    {
        _passwordRequested = true;
        PostJson(new { type = "prompt-line" });
    }

    private void WritePassword(string? line)
    {
        if (_backend?.Password is not { Length: > 0 } password)
        {
            return;
        }

        if (PasswordLine.IsPrompt(line))
        {
            SafeWrite(backend => backend.Send(password + "\r"));
        }
        else if (Dialogs.Confirm(Window.GetWindow(_root), "Il server non sta chiedendo la password",
            "La riga del terminale non è una richiesta di password: scritta lì resterebbe visibile sullo schermo. " +
            "Scriverla comunque, senza premere Invio?", "Scrivi senza Invio", kind: DialogKind.Warning, confirmIsDefault: false))
        {
            SafeWrite(backend => backend.Send(password));
        }

        PostJson(new { type = "focus" });
    }

    // ------------------------------------------------------------------ sessioni tmux e screen

    /// <summary>Elenco delle sessioni sul server, letto ogni volta che si apre il menu.</summary>
    private async Task<IReadOnlyList<SessionCommand>> LoadSessionsAsync()
    {
        if (Connection is not { } connection)
        {
            return [Note("Non connesso al server")];
        }

        var tmux = await connection.RunAsync(RemoteSessions.ListTmux);
        var screen = await connection.RunAsync(RemoteSessions.ListScreen);
        var hasTmux = RemoteSessions.HasTmux(tmux.ExitStatus, tmux.Output, tmux.Error);
        var hasScreen = RemoteSessions.HasScreen(screen.ExitStatus, screen.Output, screen.Error);
        if (!hasTmux && !hasScreen)
        {
            return [Note("Sul server non ci sono tmux né screen")];
        }

        var sessions = (hasTmux ? RemoteSessions.ParseTmux(tmux.Output) : Array.Empty<RemoteSession>())
            .Concat(hasScreen ? RemoteSessions.ParseScreen(screen.Output) : Array.Empty<RemoteSession>())
            .ToList();
        var items = sessions.Select(SessionItem).ToList();
        if (items.Count == 0)
        {
            items.Add(Note("Nessuna sessione aperta sul server"));
        }

        var kind = hasTmux ? MultiplexerKind.Tmux : MultiplexerKind.Screen;
        items.Add(new SessionCommand("\uE710", "Nuova sessione…", $"Crea una sessione {Name(kind)} e la apre in una scheda collegata",
            () => NewSession(kind, sessions)));
        return items;
    }

    private SessionCommand SessionItem(RemoteSession session)
    {
        var label = session.Attached ? $"{session.Name} (in uso)" : session.Name;
        var detail = session.Detail is null ? Name(session.Kind) : $"{Name(session.Kind)}, {session.Detail}";
        if (!session.CanManage)
        {
            return new SessionCommand("\uE756", label, $"{detail}. Il nome ha caratteri che il Launcher non gestisce: aprila dal terminale.")
            {
                CanExecute = () => false,
            };
        }

        return new SessionCommand("\uE756", label, detail)
        {
            Menu =
            [
                new SessionCommand("\uE8A7", "Apri in una scheda", "Si aggancia alla sessione in una scheda collegata a questa",
                    () => OpenLinked(session.Key, session.Name, RemoteSessions.Attach(session), RemoteSessions.Attach(session))),
                new SessionCommand("\uE711", "Termina", "Chiude la sessione sul server, con i programmi che ci girano",
                    () => _ = KillAsync(session)),
            ],
        };
    }

    private void NewSession(MultiplexerKind kind, IReadOnlyCollection<RemoteSession> existing)
    {
        var suggested = Enumerable.Range(1, 99).Select(i => $"sessione-{i}").First(n => existing.All(s => s.Name != n));
        var name = TextPrompt.Ask(Window.GetWindow(_root), "Nuova sessione",
            $"Nome della sessione {Name(kind)} sul server. Chiudendo la scheda la sessione resta attiva: si riapre da Sessioni.",
            suggested,
            n => !RemoteSessions.IsValidName(n)
                ? $"Solo lettere, cifre, punto, trattino e trattino basso (al massimo {RemoteSessions.MaxNameLength})."
                : existing.Any(s => s.Kind == kind && s.Name == n) ? "C'è già una sessione con questo nome: aprila dall'elenco." : null);
        if (name is null)
        {
            return;
        }

        var session = new RemoteSession(kind, name, name, Attached: false);
        OpenLinked(session.Key, name, RemoteSessions.Create(kind, name), RemoteSessions.Attach(session));
    }

    private void OpenLinked(string key, string name, string startCommand, string reconnectCommand)
    {
        var root = Root;
        (Window.GetWindow(_root) as ITabHost)?.OpenLinked(root, key, name, () =>
            new TerminalSessionView(_info, _endpoint, _kind, _knownHosts, _tunnels, root, key, startCommand, reconnectCommand));
    }

    private IReadOnlyList<SessionCommand> BaudMenu()
    {
        if (_info.Serial is not { } current)
        {
            return [];
        }

        return SerialOptions.CommonBaudRates.Append(current.BaudRate).Distinct().Order()
            .Select(rate => new SessionCommand(rate == current.BaudRate ? "\uE73E" : "", rate.ToString(CultureInfo.InvariantCulture), $"Riapre la porta a {rate} baud", () => ChangeBaudRate(rate)))
            .ToList();
    }

    private void ChangeBaudRate(int rate)
    {
        if (_info.Serial is not { } current || current.BaudRate == rate)
        {
            return;
        }

        var options = current with { BaudRate = rate };
        _info = _info with { Serial = options };
        // Si ricorda per la prossima connessione rapida, come quando la si sceglie nella finestra.
        ConnectorSettings.SerialFormat = options.ToSetting();
        Log.Info($"Seriale {options.Port}: velocità cambiata in {options.Summary}");
        _ = ConnectAsync();
    }

    private async Task SendBreakAsync()
    {
        if (_backend is SerialBackend serial)
        {
            try
            {
                await serial.SendBreakAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                WriteLine("\r\n\u001b[33mBreak non inviato: " + ex.Message + "\u001b[0m");
            }
        }

        PostJson(new { type = "focus" });
    }

    // ------------------------------------------------------------------ file

    /// <summary>
    /// Scheda File collegata: stesso server, stesso accesso (anche se scritto dal tecnico). Apre collegamenti suoi:
    /// SFTP e SCP non possono usare quello del terminale.
    /// </summary>
    private void OpenFiles()
    {
        if (Connection is not { } connection)
        {
            return;
        }

        var root = Root;
        var login = (connection.User, connection.Password);
        (Window.GetWindow(_root) as ITabHost)?.OpenLinked(root, "files", "File", () =>
            new FileSessionView(_info, _endpoint, _knownHosts, ConnectionProtocol.Sftp, login), "\uE8B7");
    }

    private async Task KillAsync(RemoteSession session)
    {
        var owner = Window.GetWindow(_root);
        if (Connection is not { } connection
            || !Dialogs.Confirm(owner, $"Terminare la sessione {session.Name}?",
                "La sessione si chiude sul server, con i programmi che ci girano, e chi la sta usando viene scollegato.",
                "Termina", kind: DialogKind.Warning, confirmIsDefault: false))
        {
            return;
        }

        try
        {
            var result = await connection.RunAsync(RemoteSessions.Kill(session));
            if (result.ExitStatus is not (null or 0))
            {
                Dialogs.Show(owner, "Sessione non terminata",
                    string.IsNullOrWhiteSpace(result.Error) ? "Il server non ha terminato la sessione." : result.Error.Trim(), DialogKind.Error);
                return;
            }
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            Dialogs.Show(owner, "Sessione non terminata", ex.Message, DialogKind.Error);
            return;
        }

        (owner as ITabHost)?.CloseLinked(Root, session.Key);
    }

    private static SessionCommand Note(string text) => new("\uE946", text, text) { CanExecute = () => false };

    private static string Name(MultiplexerKind kind) => kind == MultiplexerKind.Tmux ? "tmux" : "screen";

    /// <summary>Salva l'output del terminale in un file di testo scelto dall'utente.</summary>
    private void SaveText(string text)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Salva il testo del terminale",
            FileName = FileNames.For(_info.Name, "txt", DateTime.Now),
            Filter = "Testo|*.txt|Registro|*.log",
            DefaultExt = ".txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        var owner = Window.GetWindow(_root);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, text.Replace("\n", Environment.NewLine, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Show(owner, "Testo non salvato", ex.Message, DialogKind.Error);
        }
    }

    /// <summary>Scrittura sul collegamento: se è caduto nel frattempo lo si dice, senza far cadere il Launcher.</summary>
    private void SafeWrite(Action<ITerminalBackend> write)
    {
        if (_backend is not { } backend)
        {
            return;
        }

        try
        {
            write(backend);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
            or System.Net.Sockets.SocketException or Renci.SshNet.Common.SshException)
        {
            if (_backend == backend && _state != SessionState.Disconnected)
            {
                WriteLine("\r\n\u001b[33mCollegamento interrotto: " + ex.Message + ". Riconnetti per riaprirlo.\u001b[0m");
                SetStatus("Collegamento interrotto", SessionState.Disconnected);
            }
        }
    }

    private void WriteLine(string text) => PostJson(new { type = "text", data = text + "\r\n" });

    private void PostJson(object message) => _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    private static bool IsDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }

    public ValueTask DisposeAsync()
    {
        if (_tunnels is not null)
        {
            _tunnels.Restarted -= OnTunnelsRestarted;
        }

        _cts.Cancel();
        _backend?.Dispose();
        _backend = null;
        _web.Dispose();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
