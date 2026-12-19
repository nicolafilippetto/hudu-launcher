using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Files;
using Launcher.Connector.Core.Ssh;
using Launcher.Connector.Services;
using Renci.SshNet.Common;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Scheda File: a sinistra le cartelle del PC, a destra quelle del server (SFTP, SCP o FTP). Si trasferisce
/// con i pulsanti o trascinando, anche da Esplora risorse. Con SFTP e SCP verso server Unix c'è la modalità
/// amministratore: le operazioni passano da sudo, con la password dell'accesso.
/// </summary>
public sealed class FileSessionView : ISessionView
{
    /// <summary>Formato interno per trascinare file del server sul pannello del PC.</summary>
    private const string RemoteFormat = "HuduLauncher.RemoteEntries";

    /// <summary>Ultima cartella del PC usata, per le schede File successive.</summary>
    private static string? s_lastLocal;

    private readonly ConnectionInfo _info;
    private readonly SessionEndpoint _endpoint;
    private readonly KnownHosts _knownHosts;
    private readonly ConnectionProtocol _protocol;
    private readonly (string User, string Password, SshKeyCredential? Key)? _login;
    private readonly Grid _root = new();
    private readonly FilePane _local;
    private readonly FilePane _remote;
    private readonly Border _transfer;
    private readonly ProgressBar _transferBar = new() { Height = 6, Minimum = 0, Maximum = 1000, Width = 220, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _transferText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _notice;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _dragId = Guid.NewGuid().ToString("N");
    private IReadOnlyList<RemoteEntry> _dragged = [];
    private IRemoteFiles? _files;
    private FilePane _active;
    private CancellationTokenSource? _operation;
    private bool _connecting;
    private bool _sudoAsked;
    private SessionState _state = SessionState.Connecting;
    private string _statusText = "Connessione in corso…";

    /// <param name="protocol">Sftp, Scp o Ftp.</param>
    /// <param name="login">Utente, password e chiave già usati (scheda aperta dal terminale SSH).</param>
    public FileSessionView(ConnectionInfo info, SessionEndpoint endpoint, KnownHosts knownHosts, ConnectionProtocol protocol,
        (string User, string Password, SshKeyCredential? Key)? login = null)
    {
        _info = info;
        _endpoint = endpoint;
        _knownHosts = knownHosts;
        _protocol = protocol;
        _login = login;

        _local = new FilePane("Questo PC", remote: false)
        {
            Load = LoadLocalAsync,
            ParentOf = LocalParent,
            Home = LocalHome,
            DragData = entries => new DataObject(DataFormats.FileDrop, entries.Select(e => e.Path).ToArray()),
            Accepts = data => data.GetDataPresent(RemoteFormat),
        };
        _remote = new FilePane("Server", remote: true)
        {
            Load = LoadRemoteAsync,
            ParentOf = RemotePath.Parent,
            Home = () => _files?.HomeDirectory ?? "/",
            DragData = entries =>
            {
                // Nel trascinamento solo un segno (le stringhe passano ovunque); gli elementi restano qui.
                _dragged = [.. entries];
                return new DataObject(RemoteFormat, _dragId);
            },
            Accepts = data => data.GetDataPresent(DataFormats.FileDrop),
        };
        _active = _remote;
        _local.FilesActivated += OpenLocal;
        _remote.FilesActivated += entries => _ = DownloadAsync(entries, _local.CurrentPath);
        _local.Dropped += (data, target) =>
        {
            if (data.GetData(RemoteFormat) as string == _dragId)
            {
                _ = DownloadAsync(_dragged, target);
            }
        };
        _remote.Dropped += (data, target) =>
        {
            if (data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                _ = UploadAsync(paths, target);
            }
        };
        foreach (var pane in new[] { _local, _remote })
        {
            pane.GotKeyboardFocus += (_, _) =>
            {
                if (_active != pane)
                {
                    _active = pane;
                    StateChanged?.Invoke();
                }
            };
            pane.SelectionChanged += () => StateChanged?.Invoke();
            pane.CommandKey += key =>
            {
                _active = pane;
                if (key == Key.F2)
                {
                    _ = RenameAsync();
                }
                else
                {
                    _ = DeleteAsync();
                }
            };
        }

        _notice = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xE5, 0x53, 0x4B)),
            Padding = new Thickness(12, 5, 12, 5),
        };

        var cancel = new Button { Content = "Annulla", Padding = new Thickness(12, 2, 12, 2) };
        cancel.Click += (_, _) => _operation?.Cancel();
        var transferRow = new DockPanel();
        DockPanel.SetDock(_transferBar, Dock.Left);
        DockPanel.SetDock(cancel, Dock.Right);
        transferRow.Children.Add(_transferBar);
        transferRow.Children.Add(cancel);
        transferRow.Children.Add(_transferText);
        _transfer = new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0x80, 0x80, 0x80)),
            Child = transferRow,
        };

        var panes = new Grid();
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var splitter = PaneSplitter.Create();
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_remote, 2);
        panes.Children.Add(_local);
        panes.Children.Add(splitter);
        panes.Children.Add(_remote);

        var layout = new DockPanel();
        DockPanel.SetDock(_notice, Dock.Top);
        DockPanel.SetDock(_transfer, Dock.Bottom);
        layout.Children.Add(_notice);
        layout.Children.Add(_transfer);
        layout.Children.Add(panes);
        _root.Children.Add(layout);
        Commands = BuildCommands();
    }

    public UIElement View => _root;

    public SessionState State => _state;

    public string StatusText => _statusText;

    public IReadOnlyList<CommandGroup> Commands { get; }

    public event Action? StateChanged;

    private bool Connected => _state == SessionState.Connected && _files is not null;

    private bool Idle => Connected && _operation is null;

    private Window? Owner => Window.GetWindow(_root);

    private IReadOnlyList<CommandGroup> BuildCommands() =>
    [
        new("File",
        [
            new SessionCommand("\uE898", "Carica", "Copia sul server i file scelti a sinistra (o trascinali)", () => _ = UploadAsync([.. _local.Selected.Select(e => e.Path)], _remote.CurrentPath))
            {
                CanExecute = () => Idle && _local.Selected.Count > 0 && _local.CurrentPath.Length > 0,
            },
            new SessionCommand("\uE896", "Scarica", "Copia sul PC i file scelti a destra (o trascinali)", () => _ = DownloadSelectedAsync())
            {
                CanExecute = () => Idle && _local.CurrentPath.Length > 0 && (_remote.Selected.Count > 0 || _files?.CanList == false),
            },
            new SessionCommand("\uE8F4", "Nuova cartella", "Crea una cartella nel pannello attivo", () => _ = CreateFolderAsync())
            {
                CanExecute = () => Idle && (_active == _remote ? _files?.CanList == true : _local.CurrentPath.Length > 0),
            },
            new SessionCommand("\uE8AC", "Rinomina", "Rinomina (F2)", () => _ = RenameAsync())
            {
                CanExecute = () => Idle && _active.Selected.Count == 1,
            },
            new SessionCommand("\uE74D", "Elimina", "Elimina (Canc)", () => _ = DeleteAsync())
            {
                CanExecute = () => Idle && _active.Selected.Count > 0,
            },
            new SessionCommand("\uE72E", "Permessi", "Cambia i permessi (chmod) dell'elemento scelto sul server", () => _ = ChangePermissionsAsync())
            {
                CanExecute = () => Idle && _files?.CanChangePermissions == true && _remote.Selected.Count == 1,
            },
        ]),
        new("Server",
        [
            new SessionCommand("\uE7EF", "Amministratore", "Usa sudo per le cartelle di sistema", ToggleElevated)
            {
                CanExecute = () => Idle && _files?.CanElevate == true,
                IsChecked = () => _files?.Elevated == true,
            },
            new SessionCommand("\uE72C", "Riconnetti", "Chiude il collegamento e lo riapre", () => _ = ConnectAsync())
            {
                CanExecute = () => !_connecting && _operation is null,
            },
        ]),
    ];

    public async Task StartAsync()
    {
        await _local.NavigateAsync(s_lastLocal is { } last && Directory.Exists(last) ? last : LocalHome());
        await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_connecting || _cts.IsCancellationRequested)
        {
            return;
        }

        _connecting = true;
        if (_files is { } old)
        {
            _files = null;
            await old.DisposeAsync();
        }

        SetStatus("Connessione in corso…", SessionState.Connecting);
        HideNotice();
        _remote.ShowPathOnly("", "Connessione in corso…");
        try
        {
            _files = await OpenAsync(_cts.Token);
            var name = _files.Protocol;
            SetStatus($"Connesso ({name})", SessionState.Connected);
            if (_files is FtpFiles { IsEncrypted: false })
            {
                ShowNotice("Connessione FTP in chiaro: utente, password e file non sono cifrati.");
            }

            if (_files.CanList)
            {
                await _remote.NavigateAsync(_files.HomeDirectory);
            }
            else
            {
                _remote.ShowPathOnly(_files.HomeDirectory,
                    "Il server non mostra l'elenco dei file: scrivi il percorso a mano.");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Connessione annullata", SessionState.Disconnected);
            _remote.SetStatus("Connessione annullata.");
        }
        catch (Exception ex) when (ex is RemoteFilesException or InvalidOperationException or IOException or System.Net.Sockets.SocketException)
        {
            Log.Warn($"Connessione {_protocol} non riuscita: " + ex.Message);
            SetStatus(ex.Message.TrimEnd('.'), SessionState.Failed);
            _remote.SetStatus(ex.Message);
        }
        finally
        {
            _connecting = false;
            StateChanged?.Invoke();
        }
    }

    /// <summary>Collegamento con il protocollo della scheda; se il server non ha SFTP si passa a SCP.</summary>
    private async Task<IRemoteFiles> OpenAsync(CancellationToken ct)
    {
        var (user, password, key) = _login ?? Credentials();
        try
        {
            return await OpenAsync(user, password, key, ct);
        }
        catch (RemoteFilesException ex) when (key is not null && password.Length == 0 && ex.InnerException is SshAuthenticationException or SshKeyException or SshAgentException)
        {
            // La chiave non è passata: si prova la password.
            var typed = CredentialPrompt.Ask($"{_protocol.ToString().ToUpperInvariant()} — {_info.Name}", user,
                "La chiave SSH non è stata accettata. Scrivi la password per entrare.") ?? throw new OperationCanceledException();
            return await OpenAsync(typed.User, typed.Password, null, ct);
        }
    }

    private async Task<IRemoteFiles> OpenAsync(string user, string password, SshKeyCredential? key, CancellationToken ct)
    {
        if (_protocol == ConnectionProtocol.Ftp)
        {
            var ftp = new FtpFiles(new FtpTarget(_endpoint.Host, _endpoint.Port, user, password,
                (fingerprint, problem) => TrustPrompts.Certificate(_info, _knownHosts, fingerprint, problem),
                problem => TrustPrompts.PlainFtp(_info, problem)));
            return await ConnectOrDisposeAsync(ftp, ct);
        }

        var target = new SshTarget(_endpoint.Host, _endpoint.Port, user, password,
            fingerprint => TrustPrompts.HostKey(_info, _knownHosts, fingerprint), key);
        if (_protocol == ConnectionProtocol.Scp)
        {
            return await ConnectOrDisposeAsync(new ScpFiles(target), ct);
        }

        try
        {
            return await ConnectOrDisposeAsync(new SftpFiles(target), ct);
        }
        catch (RemoteFilesException ex) when (ex.InnerException?.Message.Contains("Subsystem", StringComparison.OrdinalIgnoreCase) == true)
        {
            var scp = await ConnectOrDisposeAsync(new ScpFiles(target), ct);
            ShowNotice("Il server non ha SFTP: la scheda usa SCP.", warning: false);
            return scp;
        }
    }

    private static async Task<IRemoteFiles> ConnectOrDisposeAsync(IRemoteFiles files, CancellationToken ct)
    {
        try
        {
            await files.ConnectAsync(ct);
            return files;
        }
        catch
        {
            await files.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Credenziale del portale o della connessione; se manca la si chiede (per l'FTP anonimo basta lasciare la
    /// password vuota; con la chiave SSH basta l'utente).
    /// </summary>
    private (string User, string Password, SshKeyCredential? Key) Credentials()
    {
        var key = _protocol == ConnectionProtocol.Ftp ? null : _info.Credential?.SshKey;
        if (_info.Credential is { Username: { Length: > 0 } user } credential
            && (!string.IsNullOrEmpty(credential.Password) || _protocol == ConnectionProtocol.Ftp || key is not null))
        {
            return (user, credential.Password ?? "", key);
        }

        var typed = CredentialPrompt.Ask($"{_protocol.ToString().ToUpperInvariant()} — {_info.Name}", _info.Credential?.Username,
                key is null ? null : "Scrivi l'utente per l'accesso con la chiave SSH (la password è facoltativa).")
            ?? throw new OperationCanceledException();
        return (typed.User, typed.Password, key);
    }

    private void SetStatus(string text, SessionState state)
    {
        _statusText = text;
        _state = state;
        StateChanged?.Invoke();
    }

    private void ShowNotice(string text, bool warning = true)
    {
        _notice.Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        _notice.Background = new System.Windows.Media.SolidColorBrush(warning
            ? System.Windows.Media.Color.FromArgb(0x33, 0xE5, 0x53, 0x4B)
            : System.Windows.Media.Color.FromArgb(0x33, 0x00, 0x78, 0xD4));
        _notice.Visibility = Visibility.Visible;
    }

    private void HideNotice() => _notice.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ PC

    private static string LocalHome()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// <summary>Cartella superiore; dalla radice di un'unità si torna all'elenco delle unità ("").</summary>
    private static string? LocalParent(string path) => path.Length == 0 ? null : new DirectoryInfo(path).Parent?.FullName ?? "";

    private static Task<IReadOnlyList<RemoteEntry>> LoadLocalAsync(string path, CancellationToken ct) => Task.Run<IReadOnlyList<RemoteEntry>>(() =>
    {
        if (path.Length == 0)
        {
            return [.. DriveInfo.GetDrives().Where(d => d.IsReady)
                .Select(d => new RemoteEntry(string.IsNullOrEmpty(d.VolumeLabel) ? d.Name : $"{d.Name} ({d.VolumeLabel})", d.RootDirectory.FullName, true, 0, null))];
        }

        var entries = new List<RemoteEntry>();
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            // Come in Esplora risorse: i file nascosti di sistema non si mostrano.
            if (item.Attributes.HasFlag(FileAttributes.Hidden) && item.Attributes.HasFlag(FileAttributes.System))
            {
                continue;
            }

            var isDirectory = item is DirectoryInfo;
            entries.Add(new RemoteEntry(item.Name, item.FullName, isDirectory, isDirectory ? 0 : ((FileInfo)item).Length,
                item.LastWriteTime, IsLink: item.LinkTarget is not null));
        }

        s_lastLocal = path;
        return entries;
    }, ct);

    private void OpenLocal(IReadOnlyList<RemoteEntry> entries)
    {
        if (entries is not [var entry])
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Dialogs.Show(Owner, "File non aperto", ex.Message, DialogKind.Warning);
        }
    }

    // ------------------------------------------------------------------ server

    /// <summary>Contenuto di una cartella del server; se il server non sa elencare, si apre solo il percorso.</summary>
    private Task<IReadOnlyList<RemoteEntry>> LoadRemoteAsync(string path, CancellationToken ct) =>
        _files is { CanList: true } files ? files.ListAsync(path, ct) : Task.FromResult<IReadOnlyList<RemoteEntry>>([]);

    private void ToggleElevated()
    {
        if (_files is not { CanElevate: true } files)
        {
            return;
        }

        // Accesso con la chiave e senza password: sudo potrebbe chiederla. Si chiede una volta (vuota se sudo non
        // la vuole) e resta solo in memoria per la scheda.
        if (!files.Elevated && files is SshFiles { SudoPassword.Length: 0 } ssh && _sudoAsked is false)
        {
            if (PasswordPrompt.Ask(Window.GetWindow(_root), "Amministratore (sudo)",
                    "Password per sudo su questo server. Lascia vuoto se sudo non la chiede.") is not { } sudo)
            {
                return;
            }

            ssh.SudoPassword = sudo;
            _sudoAsked = true;
        }

        files.Elevated = !files.Elevated;
        if (files.Elevated)
        {
            ShowNotice("Modalità amministratore (sudo): attenzione ai file di sistema.");
        }
        else
        {
            HideNotice();
        }

        StateChanged?.Invoke();
        _ = _remote.RefreshAsync();
    }

    // ------------------------------------------------------------------ operazioni

    /// <summary>
    /// Un'operazione alla volta, con la barra di avanzamento e Annulla. Gli errori diventano messaggi; alla fine
    /// si aggiornano i pannelli toccati.
    /// </summary>
    private async Task RunAsync(string title, Func<CancellationToken, Task> operation, params FilePane[] refresh)
    {
        if (_operation is not null || _files is null)
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _operation = cts;
        _transferText.Text = title + "…";
        _transferBar.IsIndeterminate = true;
        _transfer.Visibility = Visibility.Visible;
        StateChanged?.Invoke();
        try
        {
            await operation(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // annullata dal tecnico
        }
        catch (Exception ex) when (ex is RemoteFilesException or IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or System.Net.Sockets.SocketException)
        {
            Log.Warn($"{title} non riuscito: " + ex.Message);
            if (!_cts.IsCancellationRequested)
            {
                Dialogs.Show(Owner, $"{title}: operazione non riuscita", ex.Message, DialogKind.Error);
            }
        }
        finally
        {
            _operation = null;
            if (!_cts.IsCancellationRequested)
            {
                _transfer.Visibility = Visibility.Collapsed;
                StateChanged?.Invoke();
            }
        }

        if (!_cts.IsCancellationRequested)
        {
            foreach (var pane in refresh)
            {
                await pane.RefreshAsync();
            }
        }
    }

    private Task UploadAsync(IReadOnlyList<string> localPaths, string remoteDirectory)
    {
        if (localPaths.Count == 0 || _files is null || remoteDirectory.Length == 0)
        {
            return Task.CompletedTask;
        }

        return RunAsync("Caricamento", async ct =>
        {
            var plan = await Task.Run(() => FileTransfers.PlanUpload(localPaths, remoteDirectory), ct);
            var run = NewRun(plan);
            await run.UploadAsync(ct);
            Done(run, "caricati");
        }, _remote);
    }

    private Task DownloadSelectedAsync()
    {
        if (_files is { CanList: false })
        {
            // Server che non elenca i file: si scrive il percorso del file da scaricare.
            var path = TextPrompt.Ask(Owner, "Scarica", "Percorso completo del file sul server:", RemotePath.Combine(_remote.CurrentPath, ""),
                p => p.StartsWith('/') && !p.EndsWith('/') ? null : "Scrivi il percorso completo, per esempio /var/log/messages.");
            return path is null
                ? Task.CompletedTask
                : DownloadAsync([new RemoteEntry(RemotePath.Name(path), path, false, 0, null)], _local.CurrentPath);
        }

        return DownloadAsync(_remote.Selected, _local.CurrentPath);
    }

    private Task DownloadAsync(IReadOnlyList<RemoteEntry> entries, string localDirectory)
    {
        if (entries.Count == 0 || _files is not { } files || localDirectory.Length == 0)
        {
            return Task.CompletedTask;
        }

        return RunAsync("Download", async ct =>
        {
            var plan = await FileTransfers.PlanDownloadAsync(files, entries, localDirectory, ct);
            var run = NewRun(plan);
            await run.DownloadAsync(ct);
            Done(run, "scaricati");
        }, _local);
    }

    private TransferRun NewRun(IReadOnlyList<TransferItem> plan)
    {
        var lastUpdate = 0L;
        _transferBar.IsIndeterminate = false;
        _transferBar.Value = 0;
        return new TransferRun(_files!, plan)
        {
            AskOverwrite = name => Task.FromResult(OverwritePrompt.Ask(Owner, name)),
            Progress = progress =>
            {
                // Dal thread del trasferimento: al massimo una decina di aggiornamenti al secondo.
                var now = Environment.TickCount64;
                if (now - Interlocked.Exchange(ref lastUpdate, now) < 100 && progress.Done < progress.Total)
                {
                    return;
                }

                _root.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    _transferBar.Value = progress.Total == 0 ? 0 : 1000.0 * progress.Done / progress.Total;
                    _transferText.Text = $"{progress.Name} · {RemotePath.FormatSize(progress.Done)} di {RemotePath.FormatSize(progress.Total)}";
                });
            },
        };
    }

    private void Done(TransferRun run, string verb)
    {
        var text = run.Skipped > 0 ? $"{run.Copied} file {verb}, {run.Skipped} saltati" : $"{run.Copied} file {verb}";
        (verb == "caricati" ? _remote : _local).SetStatus(text);
    }

    private Task CreateFolderAsync()
    {
        var pane = _active;
        var name = TextPrompt.Ask(Owner, "Nuova cartella", $"Nome della cartella in {pane.CurrentPath}:", "Nuova cartella", ValidateName);
        if (name is null)
        {
            return Task.CompletedTask;
        }

        return RunAsync("Nuova cartella", ct => pane == _remote
            ? _files!.CreateDirectoryAsync(RemotePath.Combine(pane.CurrentPath, name), ct)
            : Task.Run(() => Directory.CreateDirectory(Path.Combine(pane.CurrentPath, name)), ct), pane);
    }

    private Task RenameAsync()
    {
        var pane = _active;
        if (pane.Selected is not [var entry] || (pane == _local && pane.CurrentPath.Length == 0))
        {
            return Task.CompletedTask;
        }

        var name = TextPrompt.Ask(Owner, "Rinomina", $"Nuovo nome per {entry.Name}:", entry.Name, ValidateName);
        if (name is null || name == entry.Name)
        {
            return Task.CompletedTask;
        }

        return RunAsync("Rinomina", ct =>
        {
            if (pane == _remote)
            {
                return _files!.RenameAsync(entry.Path, RemotePath.Combine(RemotePath.Parent(entry.Path) ?? "/", name), ct);
            }

            var target = Path.Combine(Path.GetDirectoryName(entry.Path)!, name);
            return Task.Run(() =>
            {
                if (entry.IsDirectory)
                {
                    Directory.Move(entry.Path, target);
                }
                else
                {
                    File.Move(entry.Path, target);
                }
            }, ct);
        }, pane);
    }

    private Task DeleteAsync()
    {
        var pane = _active;
        var entries = pane.Selected;
        if (entries.Count == 0 || (pane == _local && pane.CurrentPath.Length == 0))
        {
            return Task.CompletedTask;
        }

        var what = entries.Count == 1 ? entries[0].Name : $"{entries.Count} elementi";
        var where = pane == _remote ? "dal server" : "dal PC (senza passare dal Cestino)";
        if (!Dialogs.Confirm(Owner, $"Eliminare {what}?",
            $"Si eliminano per sempre {where}, con tutto il contenuto." +
            (pane == _remote && _files?.Elevated == true ? " Con sudo." : ""),
            "Elimina", kind: DialogKind.Warning, confirmIsDefault: false))
        {
            return Task.CompletedTask;
        }

        return RunAsync("Eliminazione", async ct =>
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                _transferText.Text = "Eliminazione di " + entry.Name + "…";
                if (pane == _remote)
                {
                    await _files!.DeleteAsync(entry, ct);
                }
                else
                {
                    await Task.Run(() =>
                    {
                        if (entry.IsDirectory)
                        {
                            Directory.Delete(entry.Path, recursive: !entry.IsLink);
                        }
                        else
                        {
                            File.Delete(entry.Path);
                        }
                    }, ct);
                }
            }
        }, pane);
    }

    private Task ChangePermissionsAsync()
    {
        if (_remote.Selected is not [var entry] || _files is null)
        {
            return Task.CompletedTask;
        }

        var current = entry.Mode is { } mode ? FilePermissions.ToOctal(mode) : "644";
        var text = TextPrompt.Ask(Owner, "Permessi", $"Permessi di {entry.Name} in ottale (es. 644 per rw-r--r--, 755 per rwxr-xr-x):",
            current, t => FilePermissions.ParseOctal(t) is null ? "Scrivi 3 o 4 cifre da 0 a 7." : null);
        if (text is null || FilePermissions.ParseOctal(text) is not { } value)
        {
            return Task.CompletedTask;
        }

        return RunAsync("Permessi", ct => _files.ChangePermissionsAsync(entry.Path, value, ct), _remote);
    }

    private static string? ValidateName(string name) =>
        RemotePath.IsValidName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Contains('\\', StringComparison.Ordinal)
            ? null
            : "Nome non valido: niente barre, caratteri speciali di Windows (\\ / : * ? \" < > |) o nomi \".\" e \"..\".";

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_files is { } files)
        {
            _files = null;
            try
            {
                await files.DisposeAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn("Chiusura della scheda File: " + ex.Message);
            }
        }

        _cts.Dispose();
    }
}

/// <summary>Domanda per un file che esiste già nella destinazione.</summary>
public static class OverwritePrompt
{
    public static OverwriteChoice Ask(Window? owner, string name)
    {
        owner ??= Application.Current.MainWindow;
        var choice = OverwriteChoice.Cancel;
        var window = new Window
        {
            Title = "File già presente",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
        };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var (label, value) in new[]
        {
            ("Sovrascrivi", OverwriteChoice.Overwrite),
            ("Salta", OverwriteChoice.Skip),
            ("Sovrascrivi tutti", OverwriteChoice.OverwriteAll),
            ("Salta tutti", OverwriteChoice.SkipAll),
            ("Annulla", OverwriteChoice.Cancel),
        })
        {
            var button = new Button
            {
                Content = label,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(6, 4, 0, 0),
                IsCancel = value == OverwriteChoice.Cancel,
                IsDefault = value == OverwriteChoice.Skip,
            };
            button.Click += (_, _) =>
            {
                choice = value;
                window.DialogResult = true;
            };
            buttons.Children.Add(button);
        }

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = $"«{name}» esiste già nella destinazione.", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Sovrascriverlo con quello che stai copiando?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(buttons);
        window.Content = panel;
        window.ShowDialog();
        return choice;
    }
}

/// <summary>Divisore verticale visibile tra due pannelli affiancati.</summary>
internal static class PaneSplitter
{
    /// <summary>
    /// Divisore tra i due pannelli: una linea scura sempre visibile (prima si vedeva solo il cursore passandoci
    /// sopra), che sotto il mouse diventa del colore del Launcher. La zona da afferrare è più larga della linea.
    /// </summary>
    public static GridSplitter Create()
    {
        var line = new FrameworkElementFactory(typeof(Border)) { Name = "Line" };
        line.SetValue(FrameworkElement.WidthProperty, 2.0);
        line.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        line.SetValue(Border.BackgroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55)));
        var area = new FrameworkElementFactory(typeof(Border));
        area.SetValue(Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
        area.AppendChild(line);
        var template = new ControlTemplate(typeof(GridSplitter)) { VisualTree = area };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Application.Current.FindResource("AccentBrush"), "Line"));
        hover.Setters.Add(new Setter(FrameworkElement.WidthProperty, 3.0, "Line"));
        template.Triggers.Add(hover);
        return new GridSplitter
        {
            Width = 9,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Template = template,
            Focusable = false,
            ToolTip = "Trascina per allargare un pannello",
        };
    }
}
