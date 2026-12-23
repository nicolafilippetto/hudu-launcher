using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using Launcher.Connector.Core;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Sessione RDP nella scheda: utente e password vengono passati al controllo da codice, senza
/// credenziali salvate in Windows e senza file .rdp. Il desktop riempie sempre la scheda: la
/// risoluzione segue la finestra (o, se il server non lo consente, l'immagine viene scalata).
/// Le opzioni (reindirizzamenti, /admin, tasti…) arrivano dal portale.
/// </summary>
public sealed class RdpSessionView : ISessionView
{
    private readonly ConnectionInfo _info;
    private readonly SessionEndpoint _endpoint;
    private readonly RustDeskTunnels _tunnels;
    private readonly Grid _root = new();
    private readonly WindowsFormsHost _formsHost = new();
    private readonly StackPanel _ended = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520, Visibility = Visibility.Collapsed };
    private readonly TextBlock _endedTitle = new() { Text = "Sessione non attiva", FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _endedText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Opacity = 0.8, Margin = new Thickness(0, 6, 0, 16) };
    private readonly RdpClientHost _rdp = new();
    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly RdpOptions _options;
    private readonly RdpCredentialHelp? _help;
    private readonly Button _again = new() { Content = "Riconnetti", Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _credentialActions = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
    private readonly Button _updateButton = ActionButton("Correggi la password salvata e riprova");
    private readonly Button _otherButton = ActionButton("Usa un'altra credenziale personale");
    private readonly Button _manualButton = ActionButton("Inserisci utente e password a mano");
    private readonly StackPanel _otherPanel = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    private readonly ComboBox _choices = new() { MinWidth = 260, DisplayMemberPath = nameof(PersonalChoice.Label), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _useChoice = new() { Content = "Connetti", Padding = new Thickness(14, 4, 14, 4) };
    private readonly TextBlock _actionError = new() { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
    private readonly CancellationTokenSource _lifetime = new();
    private CredentialInfo? _credential;
    private PersonalCredentialRef? _personal;
    private bool _manual;
    private bool _promptDisabled;
    private bool _busy;
    private bool _reconnectPending;
    private bool _disconnectRequested;
    private bool _loggedIn;
    private bool _closing;
    private bool _smartSizing;
    private bool _resizeUnsupported;
    private bool _viewOnly;
    private bool _typing;
    private bool _stopTyping;
    private uint? _zoom;
    private (int Width, int Height, uint Scale) _sessionSize;
    private SessionState _state = SessionState.Connecting;
    private string _statusText = "Connessione in corso…";

    public RdpSessionView(ConnectionInfo info, SessionEndpoint endpoint, RustDeskTunnels tunnels, RdpCredentialHelp? help = null)
    {
        _info = info;
        _endpoint = endpoint;
        _tunnels = tunnels;
        _help = help;
        _credential = info.Credential;
        _personal = info.PersonalCredential;
        _options = info.Rdp ?? RdpOptions.Default;
        _smartSizing = _options.Display == "scale";

        _formsHost.Child = _rdp;
        _ended.Children.Add(_endedTitle);
        _ended.Children.Add(_endedText);
        BuildCredentialActions();
        _ended.Children.Add(_credentialActions);
        _again.Click += (_, _) => Reconnect();
        _ended.Children.Add(_again);
        _root.Children.Add(_formsHost);
        _root.Children.Add(_ended);

        _rdp.Status += text => SetStatus(text);
        _rdp.LoginComplete += () =>
        {
            _loggedIn = true;
            SetStatus("Connesso" + (_options.AdminSession ? " (sessione amministrativa)" : ""), SessionState.Connected);
            // La finestra può essere cambiata durante l'accesso: si allinea subito la risoluzione.
            UpdateResolution();
        };
        _rdp.Disconnected += OnDisconnected;
        _rdp.FatalError += code => SetStatus($"Errore grave del controllo RDP ({code})", SessionState.Failed);
        _rdp.LogonError += code =>
        {
            if (code is 0 or -1073741715)
            {
                SetStatus("Credenziali rifiutate: scrivile a mano o correggile nel portale");
            }
        };
        _formsHost.SizeChanged += (_, _) =>
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            UpdateResolution();
        };
        _tunnels.Restarted += OnTunnelsRestarted;
        Commands = BuildCommands();
    }

    public UIElement View => _root;

    public SessionState State => _state;

    public string StatusText => _statusText;

    public IReadOnlyList<CommandGroup> Commands { get; }

    /// <summary>Tutti i tasti vanno al computer remoto: nessuna combinazione chiude la scheda dal desktop remoto.</summary>
    public CloseTabKeys CloseKeys => CloseTabKeys.None;

    public event Action? StateChanged;

    /// <summary>La sessione è finita per scelta dell'utente (disconnessione o disconnetti/esci da Windows): la scheda si chiude.</summary>
    public event Action? Ended;

    private bool Ready => _loggedIn && !_closing;

    private bool CanType => Ready && !_viewOnly && !_typing;

    private IReadOnlyList<CommandGroup> BuildCommands() =>
    [
        new("Sessione",
        [
            new SessionCommand("\uE72C", "Riconnetti", "Chiude e riapre la sessione con le stesse impostazioni", Reconnect) { CanExecute = () => !_closing },
            new SessionCommand("\uEA14", "Disconnetti", "Disconnette e lascia aperta la scheda", Disconnect)
            {
                CanExecute = () => !_closing && _state is SessionState.Connected or SessionState.Connecting,
            },
            new SessionCommand("\uE740", "Schermo intero", "Schermo intero (Ctrl+Alt+Pausa per uscire)", SetFullScreen) { CanExecute = () => Ready },
        ]),
        new("Appunti",
        [
            new SessionCommand("\uE77F", "Digita appunti", "Scrive gli appunti tasto per tasto, dove incollare non funziona. Premi di nuovo per fermare", ToggleTyping)
            {
                CanExecute = () => CanType || _typing,
                IsChecked = () => _typing,
            },
            new SessionCommand("\uE722", "Screenshot", "Copia negli appunti un'immagine della sessione", () => _ = ScreenshotAsync(save: false)) { CanExecute = () => Ready },
            new SessionCommand("\uE74E", "Salva immagine", "Salva un'immagine della sessione in un file PNG", () => _ = ScreenshotAsync(save: true)) { CanExecute = () => Ready },
        ]),
        new("Tastiera",
        [
            new SessionCommand("\uE72E", "Ctrl+Alt+Canc", RemoteKeys.CtrlAltDel.ToolTip, () => Send(RemoteKeys.CtrlAltDel)) { CanExecute = () => CanType },
            new SessionCommand("\uE80F", "Start", "Apre il menu Start del server", OpenStart) { CanExecute = () => CanType },
            new SessionCommand("\uE92E", "Altri tasti", "Combinazioni da inviare alla sessione")
            {
                CanExecute = () => CanType,
                Menu = [.. RemoteKeys.Others.Select(k => new SessionCommand("\uE765", k.Label, k.ToolTip, () => Send(k)) { CanExecute = () => CanType })],
            },
        ]),
        new("Visualizzazione",
        [
            new SessionCommand("\uE9A6", "Adatta", "Adatta l'immagine alla scheda", ToggleSmartSizing)
            {
                CanExecute = () => _rdp.IsHandleCreated && !_closing && !_resizeUnsupported,
                IsChecked = () => _smartSizing || _resizeUnsupported,
            },
            new SessionCommand("\uE71F", "Riduci", "Rimpicciolisce testi e finestre nella sessione", () => Zoom(-1)) { CanExecute = () => CanZoom(-1) },
            new SessionCommand("\uE8A3", "Ingrandisci", "Ingrandisce testi e finestre nella sessione", () => Zoom(1)) { CanExecute = () => CanZoom(1) },
            new SessionCommand("\uE890", "Solo visualizzazione", "Guarda la sessione senza mouse e tastiera", ToggleViewOnly)
            {
                CanExecute = () => Ready,
                IsChecked = () => _viewOnly,
            },
        ]),
    ];

    private void SetStatus(string text, SessionState? state = null)
    {
        _statusText = text;
        if (state is { } value)
        {
            _state = value;
        }

        StateChanged?.Invoke();
    }

    public async Task StartAsync()
    {
        // La dimensione del desktop si decide quando la scheda è già disposta a schermo.
        await WaitForLayoutAsync();
        await _root.Dispatcher.InvokeAsync(() =>
        {
            // Il controllo ActiveX va configurato dopo la creazione dell'handle.
            _rdp.CreateControl();
            Configure();
            SetStatus("Connessione in corso…", SessionState.Connecting);
            _rdp.Rdp.Connect();
        }, DispatcherPriority.Loaded);
    }

    private Task WaitForLayoutAsync()
    {
        if (_formsHost.ActualWidth > 0 && _formsHost.ActualHeight > 0)
        {
            return Task.CompletedTask;
        }

        var laidOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSize(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                _formsHost.SizeChanged -= OnSize;
                laidOut.TrySetResult();
            }
        }

        _formsHost.SizeChanged += OnSize;
        return laidOut.Task.WaitAsync(TimeSpan.FromSeconds(3)).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private void Configure()
    {
        var rdp = _rdp.Rdp;
        var (width, height, windowsScale) = DesktopSize();
        var desktopScale = _zoom ?? windowsScale;
        _sessionSize = (width, height, desktopScale);
        rdp.Server = _endpoint.Host;
        rdp.DesktopWidth = width;
        rdp.DesktopHeight = height;
        rdp.ColorDepth = _options.SafeColorDepth;
        TrySet(rdp, "ConnectingText", $"Connessione a {_info.Name}…");
        TrySet(rdp, "FullScreenTitle", $"{_info.Name} — {_info.Company}");

        var settings = rdp.AdvancedSettings9;
        settings.RDPPort = _endpoint.Port;
        settings.EnableCredSspSupport = _options.Nla;
        // Tramite tunnel il certificato non corrisponde a 127.0.0.1 e il canale è già cifrato end-to-end
        // da RustDesk: nessun avviso. In diretta si viaggia sulla rete del cliente: se il certificato
        // del server non è verificabile, Windows avvisa (come mstsc).
        settings.AuthenticationLevel = _endpoint.Direct ? 2 : 0;

        // Se una versione del controllo non supporta un'impostazione, si registra e si va avanti.
        object advanced = settings;
        TrySet(advanced, "SmartSizing", _smartSizing || _resizeUnsupported);
        TrySet(advanced, "EnableAutoReconnect", true);
        TrySet(advanced, "MaxReconnectAttempts", 20);
        TrySet(advanced, "BitmapPeristence", 1);
        TrySet(advanced, "Compress", 1);
        TrySet(advanced, "GrabFocusOnConnect", true);
        TrySet(advanced, "ConnectToAdministerServer", _options.AdminSession);

        // Reindirizzamenti: solo quelli scelti nel portale.
        TrySet(advanced, "RedirectClipboard", _options.Clipboard);
        TrySet(advanced, "RedirectDrives", _options.Drives);
        TrySet(advanced, "RedirectPrinters", _options.Printers);
        TrySet(advanced, "RedirectSmartCards", _options.SmartCards);
        TrySet(advanced, "RedirectPorts", _options.Ports);
        TrySet(advanced, "RedirectDevices", _options.Devices);
        TrySet(advanced, "RedirectPOSDevices", false);
        TrySet(advanced, "AudioCaptureRedirectionMode", _options.Microphone);

        if ((TryGet(rdp, "SecuredSettings3") ?? TryGet(rdp, "SecuredSettings2")) is { } secured)
        {
            TrySet(secured, "AudioRedirectionMode", _options.AudioMode);
            TrySet(secured, "KeyboardHookMode", _options.KeyboardMode);
        }

        // Proprietà estese: WebAuthn (nome usato anche da mRemoteNG) e scala per gli schermi ad alta densità.
        if (!_rdp.TrySetExtended("RedirectWebAuthn", _options.WebAuthn) && _options.WebAuthn)
        {
            Log.Warn("Il controllo RDP di questo Windows non accetta il reindirizzamento WebAuthn");
        }

        _rdp.TrySetExtended("DesktopScaleFactor", desktopScale);
        _rdp.TrySetExtended("DeviceScaleFactor", DisplayScale.DeviceScale(desktopScale));

        var credential = _credential;
        if (credential is not null)
        {
            // Sempre entrambi: riconnettendo con un'altra credenziale non devono restare quelli di prima.
            var (domain, user) = SplitUser(credential.Username);
            object client = rdp;
            TrySet(client, "UserName", user ?? "");
            TrySet(client, "Domain", domain ?? "");
        }

        if (_manual)
        {
            _rdp.ResetPassword();
        }
        else if (!string.IsNullOrEmpty(credential?.Password))
        {
            settings.ClearTextPassword = credential.Password;
        }

        // Con utente e password dal Launcher la finestra di Windows (anche il PIN di Windows Hello) non serve:
        // se il server le rifiuta la scheda propone cosa fare. Senza utente, o "a mano", Windows le chiede come sempre.
        var supplied = !_manual && !string.IsNullOrEmpty(credential?.Username) && !string.IsNullOrEmpty(credential?.Password);

        _promptDisabled = _rdp.SetCredentialPrompting(!supplied) && supplied;
        if (supplied && !_promptDisabled)
        {
            Log.Warn("Il controllo RDP di questo Windows non consente di disattivare la richiesta di credenziali");
        }
    }

    private static Button ActionButton(string text) =>
        new() { Content = text, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 0, 8), MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Center };

    private void BuildCredentialActions()
    {
        _otherPanel.Children.Add(_choices);
        _otherPanel.Children.Add(_useChoice);
        _credentialActions.Children.Add(_updateButton);
        _credentialActions.Children.Add(_otherButton);
        _credentialActions.Children.Add(_otherPanel);
        _credentialActions.Children.Add(_manualButton);
        _credentialActions.Children.Add(_actionError);

        _updateButton.Click += (_, _) => _ = RunActionAsync(UpdatePersonalAsync);
        _otherButton.Click += (_, _) => _ = RunActionAsync(ListOthersAsync);
        _useChoice.Click += (_, _) => _ = RunActionAsync(UseOtherAsync);
        _manualButton.Click += (_, _) =>
        {
            Log.Info($"RDP {_info.Name}: credenziali inserite a mano dopo un rifiuto");
            _manual = true;
            Reconnect();
        };
    }

    /// <summary>Credenziali rifiutate dal server: al posto della finestra di Windows, cosa si può fare.</summary>
    private void ShowCredentialFailure(int reason, string failure)
    {
        var text = failure;
        if (!_manual && _personal is { } personal)
        {
            text += $" Era la tua credenziale personale \"{personal.Name}\".";
        }
        else if (!_manual && !string.IsNullOrEmpty(_credential?.Password))
        {
            text += " Era la credenziale salvata in Hudu: se è vecchia, va aggiornata lì.";
        }

        if (RdpLogonFailure.NeedsAdministrator(reason))
        {
            text += " Va sistemato sul server o nel dominio.";
        }

        ShowEnded("Credenziali rifiutate", text);
        ShowCredentialActions(update: _help is not null && _personal is not null);
    }

    private void ShowCredentialActions(bool update)
    {
        _updateButton.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        _otherButton.Visibility = _help is not null ? Visibility.Visible : Visibility.Collapsed;
        _otherPanel.Visibility = Visibility.Collapsed;
        _actionError.Visibility = Visibility.Collapsed;
        _credentialActions.Visibility = Visibility.Visible;
        _again.Content = "Riprova";
    }

    /// <summary>Azione del pannello: una alla volta, gli errori restano visibili nel pannello.</summary>
    private async Task RunActionAsync(Func<CancellationToken, Task> action)
    {
        if (_busy || _closing)
        {
            return;
        }

        _busy = true;
        _credentialActions.IsEnabled = false;
        _actionError.Visibility = Visibility.Collapsed;
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"RDP {_info.Name}, credenziali: {ex.Message}");
            _actionError.Text = ex.Message;
            _actionError.Visibility = Visibility.Visible;
        }
        finally
        {
            _busy = false;
            _credentialActions.IsEnabled = true;
        }
    }

    private async Task UpdatePersonalAsync(CancellationToken ct)
    {
        if (_help is null || _personal is not { } personal)
        {
            return;
        }

        var owner = Window.GetWindow(_root) ?? Application.Current.MainWindow;
        if (await _help.UpdatePersonal(personal, owner, ct) is { } credential && !_closing)
        {
            UseCredential(credential, personal);
        }
    }

    private async Task ListOthersAsync(CancellationToken ct)
    {
        if (_help is null)
        {
            return;
        }

        var choices = (await _help.ListPersonal(ct)).Where(c => c.Id != _personal?.Id).ToList();
        if (choices.Count == 0)
        {
            throw new InvalidOperationException("Su questo PC non ci sono altre credenziali personali salvate con una password.");
        }

        _choices.ItemsSource = choices;
        _choices.SelectedIndex = 0;
        _otherPanel.Visibility = Visibility.Visible;
    }

    private async Task UseOtherAsync(CancellationToken ct)
    {
        if (_help is null || _choices.SelectedItem is not PersonalChoice choice)
        {
            return;
        }

        var credential = await _help.LoadPersonal(choice.Id, ct)
            ?? throw new InvalidOperationException($"La credenziale \"{choice.Name}\" non è più salvata su questo PC.");
        if (!_closing)
        {
            // Solo per questa scheda: l'abbinamento nel portale resta quello di prima.
            Log.Info($"RDP {_info.Name}: provo la credenziale personale \"{choice.Name}\"");
            UseCredential(credential, new PersonalCredentialRef(choice.Id, choice.Name));
        }
    }

    private void UseCredential(CredentialInfo credential, PersonalCredentialRef personal)
    {
        _credential = credential;
        _personal = personal;
        _manual = false;
        Reconnect();
    }

    private static object? TryGet(object target, string property)
    {
        try
        {
            return target.GetType().InvokeMember(property, System.Reflection.BindingFlags.GetProperty, null, target, null, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or MissingMethodException or System.Reflection.TargetInvocationException)
        {
            Log.Warn($"Proprietà RDP {property} non disponibile: {ex.Message}");
            return null;
        }
    }

    private static void TrySet(object target, string property, object value)
    {
        try
        {
            target.GetType().InvokeMember(property, System.Reflection.BindingFlags.SetProperty, null, target, [value], System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or MissingMethodException or System.Reflection.TargetInvocationException)
        {
            Log.Warn($"Impostazione RDP {property} non applicata: {ex.Message}");
        }
    }

    /// <summary>"DOMINIO\utente" → dominio e utente; "utente@dominio" resta intero.</summary>
    internal static (string? Domain, string? User) SplitUser(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return (null, null);
        }

        var slash = username.IndexOf('\\', StringComparison.Ordinal);
        return slash > 0 ? (username[..slash], username[(slash + 1)..]) : (null, username);
    }

    /// <summary>Area della scheda in pixel reali, con la scala di Windows da riportare nella sessione.</summary>
    private (int Width, int Height, uint Scale) DesktopSize()
    {
        var source = PresentationSource.FromVisual(_root);
        var scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var width = (int)Math.Clamp(_formsHost.ActualWidth * scale, 200, 8192);
        var height = (int)Math.Clamp(_formsHost.ActualHeight * scale, 200, 8192);
        var desktopScale = (uint)Math.Clamp(Math.Round(scale * 100), 100, 500);
        return (width & ~1, height & ~1, desktopScale);
    }

    private void UpdateResolution()
    {
        if (!_loggedIn || _closing || _smartSizing || _resizeUnsupported)
        {
            return;
        }

        var (width, height, windowsScale) = DesktopSize();
        ApplyDisplay(width, height, _zoom ?? windowsScale);
    }

    /// <summary>Risoluzione e scala della sessione senza riconnettersi (server 2012 R2 e successivi).</summary>
    private bool ApplyDisplay(int width, int height, uint desktopScale)
    {
        if ((width, height, desktopScale) == _sessionSize)
        {
            return true;
        }

        try
        {
            _rdp.Rdp.UpdateSessionDisplaySettings((uint)width, (uint)height, (uint)width, (uint)height, 0u, desktopScale, DisplayScale.DeviceScale(desktopScale));
            _sessionSize = (width, height, desktopScale);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // Server vecchio (prima di 2012 R2) o criterio che lo vieta: l'immagine si scala nella scheda.
            Log.Warn("Ridimensionamento RDP non supportato dal server, passo alla scala: " + ex.Message);
            _resizeUnsupported = true;
            TrySet(_rdp.Rdp.AdvancedSettings9, "SmartSizing", true);
            SetStatus("Il server non consente di cambiare risoluzione: l'immagine viene scalata");
            return false;
        }
    }

    private void ToggleSmartSizing()
    {
        _smartSizing = !_smartSizing;
        TrySet(_rdp.Rdp.AdvancedSettings9, "SmartSizing", _smartSizing);
        UpdateResolution();
        StateChanged?.Invoke();
    }

    private bool CanZoom(int direction)
    {
        if (!Ready || _smartSizing || _resizeUnsupported)
        {
            return false;
        }

        return DisplayScale.Step(_sessionSize.Scale, direction) is not null;
    }

    private void Zoom(int direction)
    {
        if (!CanZoom(direction) || DisplayScale.Step(_sessionSize.Scale, direction) is not { } scale)
        {
            return;
        }

        var (width, height, windowsScale) = DesktopSize();
        if (ApplyDisplay(width, height, scale))
        {
            _zoom = scale == windowsScale ? null : scale;
            SetStatus($"Zoom {scale}%");
        }
    }

    private void ToggleViewOnly()
    {
        _viewOnly = !_viewOnly;
        // Con il controllo disabilitato mouse e tastiera non arrivano alla sessione; l'immagine resta aggiornata.
        _rdp.Enabled = !_viewOnly;
        SetStatus(_viewOnly ? "Solo visualizzazione: mouse e tastiera bloccati" : "Connesso");
    }

    private void Send(KeyCombination keys)
    {
        if (!CanType)
        {
            return;
        }

        SetStatus(_rdp.SendKeys(keys.Strokes) ? $"Inviato {keys.Label}" : $"{keys.Label} non inviato: il controllo RDP non lo consente");
    }

    private void OpenStart()
    {
        if (!CanType)
        {
            return;
        }

        try
        {
            // Azione remota del controllo (Windows 8 / Server 2012 e successivi); se manca, Ctrl+Esc.
            _rdp.Focus();
            _rdp.Rdp.SendRemoteAction(3);
            SetStatus("Menu Start aperto");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Send(RemoteKeys.CtrlEsc);
        }
    }

    private void ToggleTyping()
    {
        if (_typing)
        {
            // Si ferma dopo il carattere in corso, così nessun tasto resta premuto.
            _stopTyping = true;
            return;
        }

        _ = TypeClipboardAsync();
    }

    /// <summary>Digita il testo degli appunti nella sessione come tasti della tastiera, un carattere per volta.</summary>
    private async Task TypeClipboardAsync()
    {
        if (!CanType)
        {
            return;
        }

        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            text = "";
        }

        if (text.Length == 0)
        {
            SetStatus("Gli appunti non contengono testo");
            return;
        }

        if (text.Length > ClipboardTyping.MaxCharacters)
        {
            Dialogs.Show(Window.GetWindow(_root), "Testo troppo lungo",
                $"Si possono scrivere al massimo {ClipboardTyping.MaxCharacters} caratteri; gli appunti ne hanno {text.Length}.", DialogKind.Warning);
            return;
        }

        // Ogni carattere diventa i tasti del layout in uso; quelli che il layout non ha si saltano.
        var characters = new List<IReadOnlyList<KeyStroke>>(text.Length);
        var skipped = 0;
        foreach (var key in ClipboardTyping.Plan(text))
        {
            if (Native.StrokesFor(key) is { } strokes)
            {
                characters.Add(strokes);
            }
            else
            {
                skipped++;
            }
        }

        _typing = true;
        _stopTyping = false;
        SetStatus($"Digitazione di {characters.Count} caratteri… premi di nuovo Digita appunti per fermare");
        try
        {
            _rdp.Focus();
            var typed = 0;
            foreach (var character in characters)
            {
                // Con la scheda nascosta o bloccata il controllo non riceve più i tasti: meglio fermarsi che scriverne metà.
                if (_stopTyping || _viewOnly || !_root.IsVisible)
                {
                    SetStatus($"Digitazione fermata: scritti {typed} caratteri su {characters.Count}");
                    return;
                }

                foreach (var step in KeyStrokes.Steps(character))
                {
                    // I tasti vanno solo al controllo RDP, mai ad altre finestre; ci si ferma se la sessione cade.
                    if (!Ready || !_rdp.SendKeys(step))
                    {
                        SetStatus($"Digitazione interrotta dopo {typed} caratteri: la sessione non è più disponibile");
                        return;
                    }

                    await Task.Delay(ClipboardTyping.Pause);
                }

                typed++;
            }

            SetStatus(skipped == 0
                ? $"Digitati {characters.Count} caratteri dagli appunti"
                : $"Digitati {characters.Count} caratteri; {skipped} saltati perché assenti dal layout di tastiera");
        }
        finally
        {
            _typing = false;
            StateChanged?.Invoke();
        }
    }

    /// <summary>Immagine dell'area della sessione così com'è a schermo.</summary>
    private async Task ScreenshotAsync(bool save)
    {
        if (!Ready)
        {
            return;
        }

        // Si lascia chiudere il suggerimento del pulsante, che potrebbe coprire la sessione.
        await Task.Delay(200);
        using var bitmap = Capture();
        if (bitmap is null)
        {
            SetStatus("Immagine non acquisita: la sessione non è visibile");
            return;
        }

        if (!save)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetImage(bitmap);
                SetStatus("Immagine della sessione copiata negli appunti");
            }
            catch (System.Runtime.InteropServices.ExternalException ex)
            {
                SetStatus("Appunti non disponibili: " + ex.Message);
            }

            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Salva l'immagine della sessione",
            FileName = FileNames.For(_info.Name, "png", DateTime.Now),
            Filter = "Immagine PNG|*.png",
            DefaultExt = ".png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        var owner = Window.GetWindow(_root);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true)
        {
            return;
        }

        try
        {
            bitmap.Save(dialog.FileName, System.Drawing.Imaging.ImageFormat.Png);
            SetStatus("Immagine salvata: " + Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            Dialogs.Show(Window.GetWindow(_root), "Immagine non salvata", ex.Message, DialogKind.Error);
        }
    }

    private System.Drawing.Bitmap? Capture()
    {
        if (!_rdp.IsHandleCreated || !_rdp.Visible || _rdp.Width <= 0 || _rdp.Height <= 0)
        {
            return null;
        }

        var bounds = _rdp.RectangleToScreen(_rdp.ClientRectangle);
        var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
        try
        {
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
            return bitmap;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            bitmap.Dispose();
            return null;
        }
    }

    private void SetFullScreen()
    {
        if (_loggedIn)
        {
            _rdp.Rdp.FullScreen = true;
        }
    }

    private void Reconnect()
    {
        try
        {
            if ((int)_rdp.Rdp.Connected != 0)
            {
                // Si riconnette quando arriva l'evento di disconnessione.
                _reconnectPending = true;
                SetStatus("Riconnessione…", SessionState.Connecting);
                _rdp.Rdp.Disconnect();
                return;
            }

            ShowDesktop();
            Configure();
            SetStatus("Connessione in corso…", SessionState.Connecting);
            _rdp.Rdp.Connect();
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            SetStatus("Riconnessione non riuscita: " + ex.Message, SessionState.Disconnected);
        }
    }

    /// <summary>Disconnette senza chiudere la scheda; la sessione sul server resta aperta.</summary>
    private void Disconnect()
    {
        try
        {
            if ((int)_rdp.Rdp.Connected != 0)
            {
                _disconnectRequested = true;
                _rdp.Rdp.Disconnect();
            }
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            _disconnectRequested = false;
            SetStatus("Disconnessione non riuscita: " + ex.Message);
        }
    }

    private void ShowDesktop()
    {
        _ended.Visibility = Visibility.Collapsed;
        _formsHost.Visibility = Visibility.Visible;
    }

    private void ShowEnded(string title, string message)
    {
        // Il controllo ActiveX resterebbe un rettangolo bianco: lo si nasconde e si mostra un pannello.
        _formsHost.Visibility = Visibility.Collapsed;
        _credentialActions.Visibility = Visibility.Collapsed;
        _again.Content = "Riconnetti";
        _endedTitle.Text = title;
        _endedText.Text = message;
        _ended.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Fine della sessione voluta dall'utente: disconnessione locale (barra a schermo intero),
    /// disconnetti o esci dal menu Start del server (motivo 2) o uscita segnalata dal server.
    /// </summary>
    internal static bool EndedByUser(int reason, int extendedReason) =>
        reason is 1 or 2 || (reason == 3 && extendedReason is 2 or 11 or 12);

    private void OnTunnelsRestarted(IReadOnlyCollection<string> peers) => _root.Dispatcher.BeginInvoke(() =>
    {
        // Solo le sessioni che passano dal jump host riavviato.
        if (!_closing && _info.Gateway is { } gateway && peers.Contains(gateway.Id))
        {
            SetStatus("Tunnel riaperto, riconnessione automatica…");
        }
    });

    private void OnDisconnected(int reason)
    {
        var wasLoggedIn = _loggedIn;
        _loggedIn = false;
        if (_viewOnly)
        {
            _viewOnly = false;
            _rdp.Enabled = true;
        }

        if (_closing)
        {
            return;
        }

        string description;
        try
        {
            description = (string)_rdp.Rdp.GetErrorDescription((uint)reason, (uint)_rdp.Rdp.ExtendedDisconnectReason);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            description = $"codice {reason}";
        }

        int extended;
        try
        {
            extended = (int)_rdp.Rdp.ExtendedDisconnectReason;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            extended = 0;
        }

        Log.Info($"RDP {_info.Name} disconnesso: {reason}/{extended} {description}");
        if (_reconnectPending)
        {
            _reconnectPending = false;
            Reconnect();
            return;
        }

        if (_disconnectRequested)
        {
            _disconnectRequested = false;
            SetStatus("Disconnesso", SessionState.Disconnected);
            ShowEnded("Disconnesso", "La sessione resta attiva sul server: premi Riconnetti per riprenderla.");
            return;
        }

        if (EndedByUser(reason, extended))
        {
            SetStatus("Sessione chiusa", SessionState.Disconnected);
            Ended?.Invoke();
            return;
        }

        if (RdpLogonFailure.Describe(reason) is { } failure)
        {
            SetStatus("Credenziali rifiutate dal server", SessionState.Disconnected);
            ShowCredentialFailure(reason, failure);
            return;
        }

        SetStatus("Disconnesso", SessionState.Disconnected);
        ShowEnded("Sessione non attiva", reason == 3 ? "Il server ha chiuso la connessione (" + description + ")." : description);
        if (!wasLoggedIn && _promptDisabled)
        {
            // Accesso non riuscito per un motivo non previsto, con la finestra di Windows disattivata:
            // resta la possibilità di scrivere le credenziali a mano (o di sceglierne un'altra).
            _endedText.Text += " Puoi scegliere altre credenziali o scriverle a mano.";
            ShowCredentialActions(update: false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _closing = true;
        _lifetime.Cancel();
        _tunnels.Restarted -= OnTunnelsRestarted;
        _resizeTimer.Stop();
        try
        {
            if ((int)_rdp.Rdp.Connected != 0)
            {
                _rdp.Rdp.Disconnect();
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Log.Warn("Chiusura RDP: " + ex.Message);
        }

        _formsHost.Child = null;
        _rdp.Dispose();
        _formsHost.Dispose();
        return ValueTask.CompletedTask;
    }
}
