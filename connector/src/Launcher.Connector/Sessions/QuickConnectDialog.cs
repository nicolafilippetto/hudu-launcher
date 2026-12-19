using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Serial;
using Launcher.Connector.Core.Ssh;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Connessione rapida senza portale: protocollo, indirizzo e (facoltativi) utente e password, come la barra
/// "connetti a" dei client più diffusi. Per la seriale la porta COM si sceglie da sola: l'adattatore usato
/// l'ultima volta, altrimenti il cavo console o l'adattatore USB-seriale; collegando un cavo mentre la
/// finestra è aperta, si passa a quello. Nessun dato si salva tranne protocollo, adattatore e velocità, salvo
/// che il tecnico chieda di salvare la connessione tra quelle locali.
/// La stessa finestra crea e modifica le connessioni locali. Per SSH, SFTP e SCP l'accesso può usare una
/// chiave: nella connessione rapida un file letto dal disco al collegamento (mai copiato), nelle connessioni
/// salvate una chiave importata e cifrata come le password; in entrambe l'agent SSH di Windows.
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
    private readonly StackPanel _accessPanel = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly ComboBox _access = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly StackPanel _keyPanel = new();
    private readonly StackPanel _agentPanel = new();
    private readonly TextBlock _keyStatus = Hint("");
    private readonly PasswordBox _keyPassphrase = new() { Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _agentKey = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _agentStatus = Hint("");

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
    private string? _keyPath;
    private bool _loadingAgent;
    private readonly Dictionary<string, string> _agentLabels = [];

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
            ? "Connessione salvata su questo PC, senza portale."
            : "Collegati senza portale: in rete locale, in VPN o con il cavo console."));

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
        root.Children.Add(BuildAccess());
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

    private enum Access
    {
        Password,
        Key,
        Agent,
    }

    private Access SelectedAccess => (_access.SelectedItem as ComboBoxItem)?.Tag is Access access ? access : Access.Password;

    /// <summary>Chiave importata permessa: nelle connessioni salvate si cifra come le password, se il criterio lo permette.</summary>
    private static bool StoredKeysAllowed => ConnectorSettings.LocalPasswordsAllowed;

    /// <summary>Accesso per SSH, SFTP e SCP: password, chiave (file o importata) o agent SSH.</summary>
    private StackPanel BuildAccess()
    {
        _access.Items.Add(new ComboBoxItem { Content = "Password", Tag = Access.Password });
        if (!_editMode || StoredKeysAllowed)
        {
            _access.Items.Add(new ComboBoxItem { Content = _editMode ? "Chiave SSH importata" : "File di chiave SSH", Tag = Access.Key });
        }

        _access.Items.Add(new ComboBoxItem { Content = "Agent SSH (OpenSSH, 1Password, Bitwarden, KeePassXC…)", Tag = Access.Agent });
        _access.SelectedIndex = 0;
        _access.SelectionChanged += (_, _) => ShowAccess();
        _accessPanel.Children.Add(new TextBlock { Text = "Accesso", FontWeight = FontWeights.SemiBold });
        _accessPanel.Children.Add(_access);

        // Chiave: il file si sceglie dal disco. Nella connessione rapida si legge al collegamento; salvando si
        // importa (cifrata) e il file non serve più.
        var choose = new Button { Content = "Scegli il file della chiave…", Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        choose.Click += (_, _) => ChooseKeyFile();
        _keyPanel.Children.Add(choose);
        _keyPanel.Children.Add(_keyStatus);
        var passphrase = Field("Passphrase della chiave (se è protetta)", _keyPassphrase, 0);
        passphrase.Margin = new Thickness(0, 8, 0, 0);
        _keyPanel.Children.Add(passphrase);
        _keyPassphrase.LostFocus += (_, _) => InspectKeyFile();
        _keyPanel.Children.Add(Hint(_editMode
            ? "La chiave si salva cifrata come le password e si esporta solo nel file protetto dalla frase."
            : "Il file si legge al collegamento, senza copiarlo. Salvando la connessione, la chiave si importa cifrata."));
        _accessPanel.Children.Add(_keyPanel);

        // Agent: le chiavi restano nel gestore; il Launcher chiede solo le firme.
        var agentLine = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var refresh = new Button
        {
            Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = "\uE72C", FontSize = 16 },
            ToolTip = "Rileggi le chiavi dell'agent",
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        refresh.SetBinding(FrameworkElement.HeightProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualHeight)) { Source = _agentKey });
        refresh.SetBinding(FrameworkElement.WidthProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualHeight)) { Source = _agentKey });
        refresh.Click += (_, _) => _ = LoadAgentKeysAsync(KeyFingerprintChoice());
        DockPanel.SetDock(refresh, Dock.Right);
        agentLine.Children.Add(refresh);
        agentLine.Children.Add(_agentKey);
        _agentPanel.Children.Add(agentLine);
        _agentPanel.Children.Add(_agentStatus);
        _agentPanel.Children.Add(Hint("La chiave resta nel gestore delle chiavi: il Launcher chiede solo la firma per entrare."));
        _accessPanel.Children.Add(_agentPanel);
        ShowAccess();
        return _accessPanel;
    }

    private void ShowAccess()
    {
        var supports = LocalConnection.SupportsKeys(_protocol);
        _accessPanel.Visibility = supports ? Visibility.Visible : Visibility.Collapsed;
        var access = supports ? SelectedAccess : Access.Password;
        _keyPanel.Visibility = access == Access.Key ? Visibility.Visible : Visibility.Collapsed;
        _agentPanel.Visibility = access == Access.Agent ? Visibility.Visible : Visibility.Collapsed;
        if (access == Access.Agent && _agentKey.Items.Count == 0)
        {
            _ = LoadAgentKeysAsync(_editing?.KeySource == SshKeySource.Agent ? _editing.KeyFingerprint : null);
        }

        UpdateCredentialHint();
    }

    private string? KeyFingerprintChoice() => (_agentKey.SelectedItem as ComboBoxItem)?.Tag as string;

    /// <summary>Chiavi dell'agent (fuori dal thread della finestra: la pipe può far attendere).</summary>
    private async Task LoadAgentKeysAsync(string? wanted)
    {
        if (_loadingAgent)
        {
            return;
        }

        _loadingAgent = true;
        _agentStatus.Text = "Lettura delle chiavi dell'agent…";
        try
        {
            var keys = await Task.Run(() => SshAgentClient.Default.ListKeys().Where(SshAgentKeySource.Supports).ToList());
            if (_closed)
            {
                return;
            }

            _agentKey.Items.Clear();
            _agentKey.Items.Add(new ComboBoxItem { Content = "Tutte le chiavi dell'agent, in ordine", Tag = null });
            foreach (var key in keys)
            {
                _agentKey.Items.Add(new ComboBoxItem { Content = key.Info.Display, Tag = key.Info.Fingerprint });
                _agentLabels[key.Info.Fingerprint] = key.Info.Display;
            }

            if (wanted is not null && keys.All(k => k.Info.Fingerprint != wanted))
            {
                // Chiave scelta ma non nell'agent adesso (gestore bloccato): resta scelta, per salvare senza cambiarla.
                _agentKey.Items.Add(new ComboBoxItem { Content = (_editing?.KeyLabel ?? wanted) + " (non nell'agent adesso)", Tag = wanted });
            }

            _agentKey.SelectedItem = _agentKey.Items.Cast<ComboBoxItem>().FirstOrDefault(i => wanted is not null && i.Tag as string == wanted) ?? _agentKey.Items[0];
            _agentStatus.Text = keys.Count == 0
                ? "L'agent non ha chiavi: sblocca il gestore delle chiavi o aggiungine una."
                : $"Chiavi nell'agent: {keys.Count}.";
        }
        catch (SshAgentException ex)
        {
            if (_closed)
            {
                return;
            }

            _agentKey.Items.Clear();
            _agentKey.Items.Add(new ComboBoxItem { Content = "Tutte le chiavi dell'agent, in ordine", Tag = null });
            if (wanted is not null)
            {
                _agentKey.Items.Add(new ComboBoxItem { Content = (_editing?.KeyLabel ?? wanted) + " (agent non raggiungibile)", Tag = wanted });
            }

            _agentKey.SelectedIndex = _agentKey.Items.Count - 1;
            _agentStatus.Text = ex.Message;
        }
        finally
        {
            _loadingAgent = false;
        }
    }

    private void ChooseKeyFile()
    {
        var ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var open = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chiave privata SSH",
            Filter = "Chiavi SSH (id_*, *.pem, *.key, *.ppk)|id_*;*.pem;*.key;*.ppk|Tutti i file (*.*)|*.*",
            InitialDirectory = Directory.Exists(ssh) ? ssh : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (open.ShowDialog(_window) != true)
        {
            return;
        }

        _keyPath = open.FileName;
        _keyPassphrase.Password = "";
        InspectKeyFile();
    }

    /// <summary>Controlla il file scelto (tipo e impronta); la chiave non resta in memoria.</summary>
    private SshKeyInfo? InspectKeyFile()
    {
        if (_keyPath is null)
        {
            return null;
        }

        try
        {
            var info = SshKeys.Inspect(new SshKeyMaterial(SshKeys.ReadFile(_keyPath), NullIfEmpty(_keyPassphrase.Password)));
            _keyStatus.Text = $"{Path.GetFileName(_keyPath)}: {info.Display}";
            return info;
        }
        catch (SshKeyException ex)
        {
            _keyStatus.Text = $"{Path.GetFileName(_keyPath)}: {ex.Message}";
            return null;
        }
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>La chiave per la connessione da aprire ora; null (con l'errore mostrato) se manca qualcosa.</summary>
    private (bool Ok, SshKeyCredential? Key) KeyForConnect()
    {
        if (!LocalConnection.SupportsKeys(_protocol))
        {
            return (true, null);
        }

        switch (SelectedAccess)
        {
            case Access.Agent:
                return (true, new SshKeyCredential(SshKeySource.Agent, AgentFingerprint: KeyFingerprintChoice()));
            case Access.Key when _keyPath is not null:
                return InspectKeyFile() is null
                    ? Fail("La chiave non si apre: " + _keyStatus.Text)
                    : (true, new SshKeyCredential(SshKeySource.File, FilePath: _keyPath, FilePassphrase: NullIfEmpty(_keyPassphrase.Password)));
            case Access.Key when _editing is { KeySource: SshKeySource.Stored, HasPrivateKey: true }:
                return (true, null);
            case Access.Key:
                return Fail("Scegli il file della chiave privata.");
            default:
                return (true, null);
        }

        (bool, SshKeyCredential?) Fail(string message)
        {
            ShowError(message);
            return (false, null);
        }
    }

    private void UpdateCredentialHint() =>
        _credentialHint.Text = (LocalConnection.SupportsKeys(_protocol) && SelectedAccess != Access.Password
            ? "Con la chiave serve l'utente; la password è facoltativa: si usa se la chiave non basta e per sudo nella scheda File."
            : _protocol switch
            {
                ConnectionProtocol.Serial => "Facoltativi: il pulsante Password li scrive quando l'apparato li chiede.",
                ConnectionProtocol.Http or ConnectionProtocol.Https => "Facoltativi: di solito li chiede la pagina.",
                ConnectionProtocol.Telnet => "Facoltativi: il Launcher li scrive quando il server li chiede.",
                ConnectionProtocol.Rdp => "Se mancano, li chiede Windows al collegamento.",
                _ => "Se manca la password, si chiede al collegamento.",
            }) + _credentialHintSuffix;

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
        var notes = Field("Note (non cifrate)", _notes, 0);
        notes.Margin = new Thickness(0, 8, 0, 0);
        _saveSection.Children.Add(notes);
        if (ConnectorSettings.LocalPasswordsAllowed)
        {
            _saveSection.Children.Add(_remember);
            _saveSection.Children.Add(_rememberHint);
            _rememberHint.Text = LocalSecrets.SaveHint;
        }
        else
        {
            _saveSection.Children.Add(Hint("L'amministratore non permette di salvare le password."));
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
                ? " La password salvata è di un altro PC: riscrivila per usarla anche qui."
                : " Lascia vuoto per tenere la password salvata.";
        }

        if (editing.KeySource is { } source)
        {
            var wanted = source == SshKeySource.Agent ? Access.Agent : Access.Key;
            _access.SelectedItem = _access.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag is Access a && a == wanted) ?? _access.Items[0];
            _keyStatus.Text = source == SshKeySource.Stored
                ? (editing.HasPrivateKey ? $"Chiave salvata: {editing.KeyLabel}. Scegli un file solo per sostituirla." : "Nessuna chiave salvata: scegli il file.")
                : "";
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
        _networkPanel.Children.Add(Hint("Nome o IP, con la porta dopo i due punti se serve (192.0.2.10:2222)."));
        return _networkPanel;
    }

    private StackPanel BuildSerial()
    {
        var line = new DockPanel();
        var refresh = new Button
        {
            Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = "\uE72C", FontSize = 16 },
            ToolTip = "Cerca di nuovo le porte",
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        };

        // Pulsante quadrato, alto quanto l'elenco delle porte accanto.
        refresh.SetBinding(FrameworkElement.HeightProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualHeight)) { Source = _serialPort });
        refresh.SetBinding(FrameworkElement.WidthProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualHeight)) { Source = _serialPort });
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
        var speedHint = Hint("Di solito 9600; molti apparati recenti usano 115200.");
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
        _serialPanel.Children.Add(new Expander { Header = "Formato (di solito 8N1)", Content = advanced, Margin = new Thickness(0, 8, 0, 0) });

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

        _note.Text = protocol switch
        {
            ConnectionProtocol.Ftp => "Se il server FTP non è cifrato, il Launcher ti avvisa prima di mandare la password.",
            ConnectionProtocol.Telnet => "Telnet non è cifrato: usa SSH se puoi.",
            ConnectionProtocol.Http => "HTTP non è cifrato: usa HTTPS se puoi.",
            _ => "",
        };
        _note.Visibility = _note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowAccess();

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
                (null, _) => "Nessuna porta seriale: collega il cavo.",
                (_, not null) => $"Cavo appena collegato: scelta {plugged.Port}.",
                _ when ReferenceEquals(choice, preferred) && choice.Score == 0 && preferred is not null && !_present.Contains(choice.Port, StringComparer.OrdinalIgnoreCase) =>
                    $"{choice.Port} non è collegata: collega il cavo.",
                _ when ReferenceEquals(choice, preferred) => $"{choice.Port}: la porta di questa connessione.",
                ({ LastUsed: true }, _) => $"{choice.Port}: l'adattatore usato l'ultima volta.",
                ({ Recommended: true }, _) => $"Scelta {choice.Port}, la più adatta per una console.",
                _ => "Nessun cavo console riconosciuto: controlla che sia collegato.",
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
                ShowError("La velocità va da 50 a 4000000 baud.");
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

        var (keyOk, key) = KeyForConnect();
        if (!keyOk)
        {
            return;
        }

        if (key is not null)
        {
            if (string.IsNullOrWhiteSpace(user))
            {
                ShowError("Con la chiave SSH serve l'utente.");
                return;
            }

            info = info with { Credential = (info.Credential ?? new CredentialInfo(user.Trim(), null)) with { SshKey = key } };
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

                ShowError("Password non salvata: " + ex.Message + " Togli \"Ricorda la password\" per continuare.");
                return null;
            }
        }

        // Chiave: importata (il file si legge ora e si cifra come le password) o l'agent con la chiave scelta.
        var access = LocalConnection.SupportsKeys(_protocol) ? SelectedAccess : Access.Password;
        SshKeySource? keySource = null;
        string? keyStored = null, keyFingerprint = null, keyLabel = null;
        if (access == Access.Agent)
        {
            keySource = SshKeySource.Agent;
            keyFingerprint = KeyFingerprintChoice();
            keyLabel = keyFingerprint is null ? null
                : _agentLabels.TryGetValue(keyFingerprint, out var label) ? label
                : _editing?.KeyFingerprint == keyFingerprint ? _editing.KeyLabel : null;
            keyLabel = keyLabel is { Length: > LocalConnection.MaxKeyLabel } ? keyLabel[..LocalConnection.MaxKeyLabel] : keyLabel;
        }
        else if (access == Access.Key)
        {
            if (!StoredKeysAllowed)
            {
                ShowError("L'amministratore non permette di salvare le chiavi: usa l'agent SSH, o togli \"Salva anche tra le connessioni\".");
                return null;
            }

            keySource = SshKeySource.Stored;
            if (_keyPath is null)
            {
                // Modifica senza un file nuovo: resta la chiave salvata.
                keyStored = _editing?.KeySource == SshKeySource.Stored ? _editing.PrivateKey : null;
                keyLabel = _editing?.KeyLabel;
                if (keyStored is null)
                {
                    ShowError("Scegli il file della chiave privata.");
                    return null;
                }
            }
            else
            {
                try
                {
                    var material = new SshKeyMaterial(SshKeys.ReadFile(_keyPath), NullIfEmpty(_keyPassphrase.Password));
                    var info = SshKeys.Inspect(material);
                    keyLabel = info.Display.Length > LocalConnection.MaxKeyLabel ? info.Display[..LocalConnection.MaxKeyLabel] : info.Display;
                    keyFingerprint = info.Fingerprint;
                    keyStored = await store.Secrets.SaveAsync(LocalConnection.KeySecretId(id), material.Serialize(),
                        _editing?.KeySource == SshKeySource.Stored ? _editing.PrivateKey : null, CancellationToken.None);
                }
                catch (SshKeyException ex)
                {
                    ShowError("La chiave non si apre: " + ex.Message);
                    return null;
                }
                catch (PortalException ex)
                {
                    if (!_closed)
                    {
                        ShowError("Chiave non salvata: " + ex.Message);
                    }

                    return null;
                }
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
            _editMode ? _editing?.LastUsedAt : DateTimeOffset.Now,
            keySource,
            keyStored,
            keyFingerprint,
            keyLabel?.ReplaceLineEndings(" "));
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
