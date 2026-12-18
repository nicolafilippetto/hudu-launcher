using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Serial;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Connessione rapida senza portale: protocollo, indirizzo e (facoltativi) utente e password, come la barra
/// "connetti a" dei client più diffusi. Per la seriale la porta COM si sceglie da sola: l'adattatore usato
/// l'ultima volta, altrimenti il cavo console o l'adattatore USB-seriale; collegando un cavo mentre la
/// finestra è aperta, si passa a quello. Nessun dato si salva tranne protocollo, adattatore e velocità, salvo
/// che il tecnico chieda di salvare la connessione tra quelle locali.
/// La stessa finestra crea e modifica le connessioni locali.
/// </summary>
public sealed record QuickConnectResult(ConnectionInfo Info, LocalConnection? Saved);

public sealed class QuickConnectDialog
{
    private readonly Window _window;
    private readonly Dictionary<ConnectionProtocol, ToggleButton> _chips = [];
    private readonly TextBox _address = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _port = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _user = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly PasswordBox _password = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _serialPort = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly ComboBox _baud = new() { IsEditable = true, Margin = new Thickness(0, 4, 0, 0) };
    private readonly ComboBox _dataBits = Choice(["8", "7", "6", "5"]);
    private readonly ComboBox _parity = Choice(["Nessuna", "Dispari", "Pari", "Mark", "Space"]);
    private readonly ComboBox _stopBits = Choice(["1", "1.5", "2"]);
    private readonly ComboBox _flow = Choice(["Nessuno", "XON/XOFF", "RTS/CTS"]);
    private readonly TextBlock _serialStatus = Hint("");
    private readonly TextBlock _note = Hint("");
    private readonly TextBlock _credentialHint = Hint("");
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private readonly StackPanel _networkPanel = new();
    private readonly StackPanel _serialPanel = new();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly LocalConnectionStore? _store;
    private readonly LocalConnection? _editing;
    private readonly bool _editMode;
    private readonly CheckBox _saveToggle = new() { Content = "Salva anche tra le connessioni", Margin = new Thickness(0, 12, 0, 0) };
    private readonly StackPanel _saveSection = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBox _name = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center, MaxLength = LocalConnectionBook.MaxName };
    private readonly ComboBox _folder = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBox _notes = new() { Margin = new Thickness(0, 4, 0, 0), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 54, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxLength = LocalConnectionBook.MaxNotes };
    private readonly CheckBox _remember = new() { Content = LocalSecrets.SaveLabel, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _rememberHint = Hint("");

    private ConnectionProtocol _protocol;
    private IReadOnlyList<string> _present = [];
    private IReadOnlyList<RankedSerialPort> _ranked = [];
    private bool _portEdited;
    private bool _settingPort;
    private bool _scanning;
    private QuickConnectResult? _result;
    private LocalConnection? _saved;
    private SerialOptions? _preferredSerial;
    private bool _closed;

    private QuickConnectDialog(Window owner, LocalConnectionStore? store, LocalConnection? editing, bool editMode, Guid? folder)
    {
        _store = store is { ReadOnly: false } ? store : null;
        _editing = editing;
        _editMode = editMode;
        _window = new Window
        {
            Title = editMode ? (editing is null ? "Nuova connessione" : "Modifica connessione") : "Connessione rapida",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
        };
        _window.Content = Build();
        FillFolders(editing?.FolderId ?? folder);
        if (editing is not null)
        {
            LoadEditing(editing);
        }

        _window.Loaded += (_, _) =>
        {
            Select(editing?.Protocol ?? InitialProtocol());
            _watch.Tick += (_, _) => _ = WatchPortsAsync();
            _watch.Start();
        };
        _window.Closed += (_, _) =>
        {
            _closed = true;
            _watch.Stop();
        };
    }

    /// <summary>
    /// Connessione rapida; restituisce la connessione da aprire (e quella salvata, se il tecnico l'ha chiesto),
    /// o null se si annulla.
    /// </summary>
    public static QuickConnectResult? Show(Window owner, LocalConnectionStore? store)
    {
        var dialog = new QuickConnectDialog(owner, store, null, editMode: false, folder: null);
        dialog._window.ShowDialog();
        return dialog._result;
    }

    /// <summary>Crea (<paramref name="existing"/> null) o modifica una connessione locale; restituisce quella salvata.</summary>
    public static LocalConnection? Edit(Window owner, LocalConnectionStore store, LocalConnection? existing, Guid? folder)
    {
        var dialog = new QuickConnectDialog(owner, store, existing, editMode: true, folder);
        dialog._window.ShowDialog();
        return dialog._saved;
    }

    private static ConnectionProtocol InitialProtocol() =>
        Enum.TryParse<ConnectionProtocol>(ConnectorSettings.QuickConnectProtocol, out var saved) && QuickConnect.Protocols.Contains(saved)
            ? saved
            : ConnectionProtocol.Ssh;

    private StackPanel Build()
    {
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock { Text = _window.Title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        root.Children.Add(Hint(_editMode
            ? "Connessione salvata su questo PC, senza portale: rete locale, VPN o cavo console."
            : "Senza portale: rete locale, VPN o cavo console. Utente e password restano in memoria solo per questa sessione, salvo che tu salvi la connessione."));

        // Protocolli come pulsanti con icona, nell'ordine dei client più diffusi.
        var chips = new WrapPanel { Margin = new Thickness(-2, 12, 0, 4) };
        foreach (var protocol in QuickConnect.Protocols)
        {
            var content = new StackPanel { MinWidth = 50 };
            content.Children.Add(new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = Glyph(protocol), FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center });
            content.Children.Add(new TextBlock { Text = ShortLabel(protocol), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
            var chip = new ToggleButton
            {
                Style = (Style)Application.Current.FindResource("RibbonToggle"),
                Content = content,
                ToolTip = QuickConnect.Label(protocol),
                Padding = new Thickness(6, 6, 6, 4),
                Margin = new Thickness(2),
            };
            chip.Click += (_, _) => Select(protocol);
            _chips[protocol] = chip;
            chips.Children.Add(chip);
        }

        root.Children.Add(chips);
        root.Children.Add(BuildNetwork());
        root.Children.Add(BuildSerial());

        var credentials = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        credentials.ColumnDefinitions.Add(new ColumnDefinition());
        credentials.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        credentials.ColumnDefinitions.Add(new ColumnDefinition());
        credentials.Children.Add(Field("Utente", _user, 0));
        credentials.Children.Add(Field("Password", _password, 2));
        root.Children.Add(credentials);
        root.Children.Add(_credentialHint);
        root.Children.Add(_note);
        root.Children.Add(BuildSave());
        root.Children.Add(_error);

        var connect = new Button { Content = _editMode ? "Salva" : "Connetti", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        connect.Click += async (_, _) =>
        {
            // La cifratura con la chiave del portale passa dalla rete: niente doppio clic nel frattempo.
            connect.IsEnabled = false;
            try
            {
                await ConnectAsync();
            }
            finally
            {
                connect.IsEnabled = true;
            }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(connect);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        return root;
    }

    /// <summary>Nome, cartella, note e password ricordata: sempre in modifica, a richiesta nella connessione rapida.</summary>
    private StackPanel BuildSave()
    {
        var panel = new StackPanel();
        if (_store is null)
        {
            return panel;
        }

        var where = new Grid();
        where.ColumnDefinitions.Add(new ColumnDefinition());
        where.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        where.ColumnDefinitions.Add(new ColumnDefinition());
        where.Children.Add(Field("Nome", _name, 0));
        where.Children.Add(Field("Cartella", _folder, 2));
        _saveSection.Children.Add(where);
        var notes = Field("Note (non cifrate: niente password qui)", _notes, 0);
        notes.Margin = new Thickness(0, 8, 0, 0);
        _saveSection.Children.Add(notes);
        if (ConnectorSettings.LocalPasswordsAllowed)
        {
            _saveSection.Children.Add(_remember);
            _saveSection.Children.Add(_rememberHint);
            _rememberHint.Text = (LocalSecrets.UsePortal
                ? "Si apre solo con il tuo accesso Microsoft 365 al portale: copiato altrove, il file non la rivela."
                : "Solo per questo utente di Windows: copiato altrove, il file non la rivela.")
                + " Per le credenziali dei clienti usa il portale.";
        }
        else
        {
            _saveSection.Children.Add(Hint("Le password non si salvano (impostato dall'amministratore): si chiedono a ogni connessione."));
        }

        if (_editMode)
        {
            panel.Children.Add(_saveSection);
        }
        else
        {
            panel.Children.Add(_saveToggle);
            panel.Children.Add(_saveSection);
            _saveSection.Visibility = Visibility.Collapsed;
            _saveToggle.Checked += (_, _) =>
            {
                _saveSection.Visibility = Visibility.Visible;
                if (_name.Text.Length == 0)
                {
                    _name.Text = _protocol == ConnectionProtocol.Serial ? SelectedSerialPort?.Port ?? "" : _address.Text.Trim();
                }
            };
            _saveToggle.Unchecked += (_, _) => _saveSection.Visibility = Visibility.Collapsed;
        }

        return panel;
    }

    private void FillFolders(Guid? selected)
    {
        if (_store is null)
        {
            return;
        }

        _folder.Items.Add(new ComboBoxItem { Content = LocalConnectionBook.RootName, Tag = null });
        foreach (var (folder, _, depth) in _store.Book.FlattenFolders())
        {
            _folder.Items.Add(new ComboBoxItem { Content = new string(' ', depth * 4) + folder.Name, Tag = folder.Id });
        }

        _folder.SelectedItem = _folder.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag is Guid id && id == selected) ?? _folder.Items[0];
    }

    private void LoadEditing(LocalConnection editing)
    {
        _name.Text = editing.Name;
        _user.Text = editing.Username ?? "";
        _notes.Text = editing.Notes ?? "";
        _remember.IsChecked = editing.HasPassword;
        if (editing.HasPassword)
        {
            _credentialHintSuffix = _store?.Secrets.ReadableHere(editing) == false
                ? " La password salvata viene da un altro PC e qui non si legge: scrivila per usarla anche su questo PC (resta valida anche sull'altro)."
                : " Password salvata: lascia vuoto per tenerla.";
        }

        if (editing.Serial is { } serial)
        {
            _preferredSerial = serial;
            ApplySerialFormat(serial);
        }
        else
        {
            _address.Text = editing.Address;
            if (editing.Port is { } port)
            {
                _settingPort = true;
                _port.Text = port.ToString(CultureInfo.InvariantCulture);
                _settingPort = false;
                _portEdited = true;
            }
        }
    }

    private string _credentialHintSuffix = "";

    private RankedSerialPort? SelectedSerialPort => (_serialPort.SelectedItem as ComboBoxItem)?.Tag as RankedSerialPort;

    private void ApplySerialFormat(SerialOptions options)
    {
        _baud.Text = options.BaudRate.ToString(CultureInfo.InvariantCulture);
        _dataBits.SelectedItem = options.DataBits.ToString(CultureInfo.InvariantCulture);
        _parity.SelectedIndex = (int)options.Parity;
        _stopBits.SelectedItem = options.StopBits.ToString("0.#", CultureInfo.InvariantCulture);
        _flow.SelectedIndex = (int)options.Flow;
    }

    private StackPanel BuildNetwork()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.Children.Add(Field("Indirizzo", _address, 0));
        grid.Children.Add(Field("Porta", _port, 2));
        _port.TextChanged += (_, _) =>
        {
            if (!_settingPort)
            {
                _portEdited = true;
            }
        };
        _networkPanel.Children.Add(grid);
        _networkPanel.Children.Add(Hint("Nome o IP, anche con la porta dopo i due punti: server.example.com, 192.0.2.10:2222, [2001:db8::1]."));
        return _networkPanel;
    }

    private StackPanel BuildSerial()
    {
        var line = new DockPanel();
        var refresh = new Button
        {
            Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = "\uE72C" },
            ToolTip = "Rileggi le porte",
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(8, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        refresh.Click += (_, _) => _ = ScanAsync(keepSelection: false);
        DockPanel.SetDock(refresh, Dock.Right);
        line.Children.Add(refresh);
        var port = new StackPanel();
        port.Children.Add(new TextBlock { Text = "Porta", FontWeight = FontWeights.SemiBold });
        port.Children.Add(_serialPort);
        line.Children.Add(port);
        _serialPanel.Children.Add(line);
        _serialPanel.Children.Add(_serialStatus);

        foreach (var rate in SerialOptions.CommonBaudRates)
        {
            _baud.Items.Add(rate.ToString(CultureInfo.InvariantCulture));
        }

        var speed = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        speed.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        speed.ColumnDefinitions.Add(new ColumnDefinition());
        speed.Children.Add(Field("Velocità (baud)", _baud, 0));
        var speedHint = Hint("9600 per la maggior parte degli apparati, 115200 per molti recenti.");
        speedHint.VerticalAlignment = VerticalAlignment.Bottom;
        speedHint.Margin = new Thickness(12, 0, 0, 4);
        Grid.SetColumn(speedHint, 1);
        speed.Children.Add(speedHint);
        _serialPanel.Children.Add(speed);

        var advanced = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        for (var i = 0; i < 7; i++)
        {
            advanced.ColumnDefinitions.Add(i % 2 == 1 ? new ColumnDefinition { Width = new GridLength(10) } : new ColumnDefinition());
        }

        advanced.Children.Add(Field("Bit di dati", _dataBits, 0));
        advanced.Children.Add(Field("Parità", _parity, 2));
        advanced.Children.Add(Field("Bit di stop", _stopBits, 4));
        advanced.Children.Add(Field("Flusso", _flow, 6));
        _serialPanel.Children.Add(new Expander { Header = "Formato (predefinito 8N1, senza controllo di flusso)", Content = advanced, Margin = new Thickness(0, 8, 0, 0) });

        ApplySerialFormat(SerialOptions.FromSetting("COM1", ConnectorSettings.SerialFormat));
        return _serialPanel;
    }

    private void Select(ConnectionProtocol protocol)
    {
        _protocol = protocol;
        foreach (var (key, chip) in _chips)
        {
            chip.IsChecked = key == protocol;
        }

        var serial = protocol == ConnectionProtocol.Serial;
        _networkPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        _serialPanel.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        _error.Visibility = Visibility.Collapsed;
        if (!_portEdited || _port.Text.Length == 0)
        {
            _settingPort = true;
            _port.Text = QuickConnect.DefaultPort(protocol) is > 0 and var port ? port.ToString(CultureInfo.InvariantCulture) : "";
            _settingPort = false;
            _portEdited = false;
        }

        _credentialHint.Text = protocol switch
        {
            ConnectionProtocol.Serial => "Facoltativi: servono solo al pulsante Password, per scriverla quando l'apparato la chiede.",
            ConnectionProtocol.Http or ConnectionProtocol.Https => "Facoltativi: la pagina chiede l'accesso come sempre.",
            ConnectionProtocol.Telnet => "Facoltativi: il Launcher li scrive quando il server li chiede.",
            ConnectionProtocol.Rdp => "Se mancano, li chiede Windows al collegamento.",
            _ => "Se la password manca, si chiede al collegamento.",
        } + _credentialHintSuffix;
        _note.Text = protocol switch
        {
            ConnectionProtocol.Ftp => "FTP: prima si prova la cifratura (FTPS); se il server non la offre, il Launcher chiede prima di mandare la password in chiaro.",
            ConnectionProtocol.Telnet => "Telnet non è cifrato: usalo solo dove non c'è SSH.",
            ConnectionProtocol.Http => "HTTP non è cifrato: se l'apparato lo permette usa HTTPS.",
            _ => "",
        };
        _note.Visibility = _note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        if (serial)
        {
            _ = ScanAsync(keepSelection: true);
            _serialPort.Focus();
        }
        else
        {
            _address.Focus();
            _address.SelectAll();
        }
    }

    /// <summary>Rilegge le porte (con i dettagli dal registro) e propone la più adatta.</summary>
    private async Task ScanAsync(bool keepSelection, IReadOnlyList<string>? arrived = null)
    {
        if (_scanning)
        {
            return;
        }

        _scanning = true;
        try
        {
            var current = (_serialPort.SelectedItem as ComboBoxItem)?.Tag as RankedSerialPort;
            var ports = await Task.Run(SerialPortDiscovery.Discover);
            _present = [.. ports.Select(p => p.Port)];
            _ranked = SerialPorts.Rank(ports, ConnectorSettings.SerialDevice, ConnectorSettings.SerialPort);
            _serialPort.Items.Clear();
            foreach (var port in _ranked)
            {
                _serialPort.Items.Add(new ComboBoxItem { Content = port.Label, Tag = port, Opacity = port.Recommended ? 1 : 0.6 });
            }

            var plugged = arrived is { Count: > 0 }
                ? _ranked.FirstOrDefault(p => p.Recommended && arrived.Contains(p.Port, StringComparer.OrdinalIgnoreCase))
                : null;
            var keep = keepSelection && current is not null
                ? _ranked.FirstOrDefault(p => string.Equals(p.Port, current.Port, StringComparison.OrdinalIgnoreCase))
                : null;
            // Connessione salvata: il suo adattatore (anche se ora ha un'altra COM), poi la sua porta.
            var preferred = _preferredSerial is { } wanted
                ? _ranked.FirstOrDefault(p => wanted.DeviceKey is not null && string.Equals(p.Info.DeviceKey, wanted.DeviceKey, StringComparison.OrdinalIgnoreCase))
                  ?? _ranked.FirstOrDefault(p => string.Equals(p.Port, wanted.Port, StringComparison.OrdinalIgnoreCase))
                : null;
            if (_preferredSerial is { } missing && preferred is null)
            {
                // Adattatore non collegato adesso: resta scelta la sua porta, per salvare senza cambiarla.
                preferred = new RankedSerialPort(new SerialPortInfo(missing.Port, null, missing.DeviceKey), SerialPortKind.Usb, 0, LastUsed: false);
                _serialPort.Items.Insert(0, new ComboBoxItem { Content = missing.Port + " (non collegata adesso)", Tag = preferred });
            }

            var choice = plugged ?? keep ?? preferred ?? SerialPorts.Best(_ranked) ?? _ranked.FirstOrDefault();
            _serialPort.SelectedItem = _serialPort.Items.Cast<ComboBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, choice));
            _serialStatus.Text = (choice, plugged) switch
            {
                (null, _) => "Nessuna porta seriale: collega il cavo, la porta viene scelta da sola.",
                (_, not null) => $"Cavo appena collegato: scelta {plugged.Port}.",
                _ when ReferenceEquals(choice, preferred) && choice.Score == 0 && preferred is not null && !_present.Contains(choice.Port, StringComparer.OrdinalIgnoreCase) =>
                    $"{choice.Port} non è collegata adesso: collegando il cavo si sceglie da sola.",
                _ when ReferenceEquals(choice, preferred) => $"{choice.Port}: la porta di questa connessione.",
                ({ LastUsed: true }, _) => $"{choice.Port}: l'adattatore usato l'ultima volta.",
                ({ Recommended: true }, _) => $"Scelta {choice.Port}, la più adatta a una console. Collegando un altro cavo, si passa a quello.",
                _ => "Nessun cavo console o adattatore USB riconosciuto: controlla che sia collegato.",
            };
        }
        finally
        {
            _scanning = false;
        }
    }

    /// <summary>Ogni secondo, finché la finestra è aperta: si accorge dei cavi collegati o scollegati.</summary>
    private async Task WatchPortsAsync()
    {
        if (_protocol != ConnectionProtocol.Serial || _scanning)
        {
            return;
        }

        var now = SerialPortDiscovery.PortNames();
        if (now.Count == _present.Count && now.All(p => _present.Contains(p, StringComparer.OrdinalIgnoreCase)))
        {
            return;
        }

        await ScanAsync(keepSelection: true, SerialPorts.Arrived(_present, now));
    }

    private async Task ConnectAsync()
    {
        var user = _user.Text;
        var password = _password.Password;
        ConnectionInfo info;
        SerialOptions? serial = null;
        if (_protocol == ConnectionProtocol.Serial)
        {
            if (SelectedSerialPort is not { } port)
            {
                ShowError("Scegli la porta: se l'elenco è vuoto, collega il cavo.");
                return;
            }

            if (!int.TryParse(_baud.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var baud))
            {
                ShowError("La velocità è un numero, per esempio 9600 o 115200.");
                return;
            }

            serial = new SerialOptions(
                port.Port,
                baud,
                int.Parse((string)_dataBits.SelectedItem, CultureInfo.InvariantCulture),
                (SerialParity)_parity.SelectedIndex,
                double.Parse((string)_stopBits.SelectedItem, CultureInfo.InvariantCulture),
                (SerialFlow)_flow.SelectedIndex,
                port.Info.DeviceKey);
            if (!serial.IsValid)
            {
                ShowError("Impostazioni della porta non valide: la velocità va da 50 a 4000000 baud.");
                return;
            }

            info = QuickConnect.CreateSerial(serial, user, password);
        }
        else
        {
            var (target, url, error) = QuickConnect.ParseAddress(_protocol, _address.Text, _port.Text);
            if (target is null)
            {
                ShowError(error ?? "Indirizzo non valido.");
                return;
            }

            info = QuickConnect.Create(_protocol, target, url, user, password);
        }

        LocalConnection? saved = null;
        if (_store is not null && (_editMode || _saveToggle.IsChecked == true))
        {
            saved = await SaveLocalAsync(serial, user, password);
            if (saved is null || _closed)
            {
                return;
            }
        }

        if (!_editMode)
        {
            // Preferenze della connessione rapida (le connessioni salvate hanno le loro).
            ConnectorSettings.QuickConnectProtocol = _protocol.ToString();
            if (serial is not null)
            {
                ConnectorSettings.SerialDevice = serial.DeviceKey;
                ConnectorSettings.SerialPort = serial.Port;
                ConnectorSettings.SerialFormat = serial.ToSetting();
            }

            info = saved is null ? info : info with { Name = saved.Name, Company = _store!.Book.PathOf(saved.FolderId) };
        }

        _saved = saved;
        _result = new QuickConnectResult(info, saved);
        _window.DialogResult = true;
    }

    /// <summary>Salva la connessione tra quelle locali; null (con l'errore mostrato) se non si può.</summary>
    private async Task<LocalConnection?> SaveLocalAsync(SerialOptions? serial, string user, string password)
    {
        var store = _store!;
        var id = _editing?.Id ?? Guid.NewGuid();
        var name = _name.Text.Trim();
        if (name.Length == 0)
        {
            name = serial?.Port ?? _address.Text.Trim();
        }

        // Password: cifrata per questa connessione (Windows o chiave del portale), solo se il tecnico lo chiede e
        // il criterio lo permette. Se la chiave del portale non arriva non si salva niente: mai un ripiego muto.
        string? stored = null;
        if (ConnectorSettings.LocalPasswordsAllowed && _remember.IsChecked == true)
        {
            try
            {
                stored = password.Length > 0 ? await store.Secrets.SaveAsync(id, password, _editing?.Password, CancellationToken.None) : _editing?.Password;
            }
            catch (PortalException ex)
            {
                if (_closed)
                {
                    return null;
                }

                ShowError("Password non salvata: " + ex.Message + " Togli la spunta \"Ricorda la password\" oppure scegli la cifratura con Windows nelle Impostazioni.");
                return null;
            }
        }

        // Annullata mentre si aspettava la chiave del portale: non si salva niente.
        if (_closed)
        {
            return null;
        }

        var portText = _port.Text.Trim();
        var connection = new LocalConnection(
            id,
            name,
            _protocol,
            serial?.Port ?? _address.Text.Trim(),
            serial is null && int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null,
            (_folder.SelectedItem as ComboBoxItem)?.Tag as Guid?,
            string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
            stored,
            serial,
            string.IsNullOrWhiteSpace(_notes.Text) ? null : _notes.Text.Trim(),
            _editMode ? _editing?.LastUsedAt : DateTimeOffset.Now);
        try
        {
            store.Update(book => book.Save(connection));
            return connection;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowError(ex.Message);
            return null;
        }
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    public static string Glyph(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Rdp => "\uE7F4",
        ConnectionProtocol.Ssh or ConnectionProtocol.Telnet => "\uE756",
        ConnectionProtocol.Serial => "\uE88E",
        ConnectionProtocol.Sftp or ConnectionProtocol.Scp or ConnectionProtocol.Ftp => "\uE8B7",
        _ => "\uE774",
    };

    private static string ShortLabel(ConnectionProtocol protocol) => protocol == ConnectionProtocol.Rdp ? "RDP" : QuickConnect.Label(protocol);

    private static StackPanel Field(string title, Control input, int column)
    {
        var field = new StackPanel();
        field.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        field.Children.Add(input);
        Grid.SetColumn(field, column);
        return field;
    }

    private static ComboBox Choice(string[] items)
    {
        var combo = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var item in items)
        {
            combo.Items.Add(item);
        }

        combo.SelectedIndex = 0;
        return combo;
    }

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        Opacity = 0.7,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
    };
}
