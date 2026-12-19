using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Ssh;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Pannello delle connessioni locali, a sinistra delle schede come nei client più diffusi: cartelle e
/// connessioni in un albero, ricerca, doppio clic (o Invio) per connettersi, menu con il tasto destro, F2 per
/// rinominare, Canc per eliminare e trascinamento per spostare nelle cartelle. Sotto, i preferiti e i recenti
/// del portale (solo nomi, si aprono nel portale), ed esportazione e importazione delle connessioni locali.
/// </summary>
public sealed class LocalConnectionsPanel : Border
{
    private const string DragFormat = "HuduLauncher.LocalItem";

    private readonly LocalConnectionStore _store;
    private readonly Action<LocalConnection> _connect;
    private readonly PortalSource? _portal;
    private readonly TextBox _search = new() { Margin = new Thickness(8, 0, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _searchHint = new() { Text = "Cerca", Opacity = 0.5, IsHitTestVisible = false, Margin = new Thickness(13, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
    private readonly TreeView _tree = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, AllowDrop = true };
    private readonly TextBlock _empty = new()
    {
        Text = "Nessuna connessione salvata: premi + per crearne una.",
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(16, 8, 16, 8),
        VerticalAlignment = VerticalAlignment.Top,
    };

    private readonly TextBlock _readOnly = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6), Visibility = Visibility.Collapsed };
    private bool _rendering;

    // Modifiche già visibili nell'albero (cartella aperta o chiusa): non serve ridisegnarlo.
    private int _quietChanges;
    private Point? _dragStart;

    // Portale: in memoria, mai nel file. Null finché non si carica; nascosto se il portale non ha l'elenco.
    private (Uri Portal, PortalConnections Items)? _portalData;
    private string? _portalState;
    private bool _portalLoading;
    private bool _portalHidden;
    private DateTimeOffset _portalLoadedAt;
    private readonly HashSet<string> _portalExpanded = [Favorites];
    private const string Favorites = "favorites";
    private const string Recent = "recent";

    public LocalConnectionsPanel(LocalConnectionStore store, Action<LocalConnection> connect, PortalSource? portal = null)
    {
        _store = store;
        _connect = connect;
        _portal = portal;
        BorderThickness = new Thickness(0, 0, 1, 0);
        BorderBrush = SystemColors.ActiveBorderBrush;

        var header = new DockPanel { Margin = new Thickness(10, 8, 6, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(HeaderButton("\uE710", "Nuova connessione", () => NewConnection(SelectedFolder())));
        buttons.Children.Add(HeaderButton("\uE8F4", "Nuova cartella", () => NewFolder(SelectedFolder())));
        buttons.Children.Add(HeaderButton("\uE72C", "Aggiorna (F5)", Refresh, allowReadOnly: true));
        buttons.Children.Add(MoreButton());
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);
        header.Children.Add(new TextBlock { Text = "Connessioni", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var search = new Grid();
        search.Children.Add(_search);
        search.Children.Add(_searchHint);
        _search.TextChanged += (_, _) =>
        {
            _searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Render();
        };
        _search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _search.Text.Length > 0)
            {
                _search.Clear();
                e.Handled = true;
            }
            else if (e.Key == Key.Down && _tree.Items.Count > 0 && _tree.Items[0] is TreeViewItem first)
            {
                first.IsSelected = true;
                first.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Connections(_tree.Items).FirstOrDefault() is { } match)
            {
                _connect(match);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && _tree.Items.OfType<TreeViewItem>().Select(i => i.Tag).OfType<PortalEntry>().FirstOrDefault() is { } entry)
            {
                OpenPortal(entry);
                e.Handled = true;
            }
        };

        var body = new DockPanel();
        DockPanel.SetDock(_empty, Dock.Top);
        body.Children.Add(_empty);
        body.Children.Add(_tree);

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(_readOnly, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(search);
        layout.Children.Add(_readOnly);
        layout.Children.Add(body);
        Child = layout;

        _tree.MouseDoubleClick += OnDoubleClick;
        _tree.KeyDown += OnKeyDown;
        _tree.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (ItemAt(e.OriginalSource) is { } item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        };
        _tree.MouseRightButtonUp += (_, e) =>
        {
            OpenMenu(ItemAt(e.OriginalSource)?.Tag);
            e.Handled = true;
        };
        _tree.PreviewMouseLeftButtonDown += (_, e) => _dragStart = ItemAt(e.OriginalSource) is null ? null : e.GetPosition(_tree);
        _tree.PreviewMouseMove += OnDragMove;
        _tree.DragOver += OnDragOver;
        _tree.Drop += OnDrop;

        _store.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_quietChanges > 0)
            {
                _quietChanges--;
                return;
            }

            Render();
        });
        Render();

        // Preferiti del portale con l'accesso 365 già fatto (mai una finestra di accesso all'avvio).
        var loaded = false;
        Loaded += (_, _) =>
        {
            if (!loaded)
            {
                loaded = true;
                _ = LoadPortalAsync(interactive: false);
            }
        };
    }

    /// <summary>Porta il cursore nella ricerca (Ctrl+F nel pannello, o dalla finestra).</summary>
    public void FocusSearch()
    {
        _search.Focus();
        _search.SelectAll();
    }

    private sealed record Node(Guid Id, bool IsFolder);

    private sealed record PortalGroup(string Kind);

    /// <summary>Elemento finto "Vuota" dentro una cartella senza contenuto.</summary>
    private sealed record EmptyFolder(Guid FolderId);

    private sealed record PortalEntry(PortalAssetItem Item);

    // ------------------------------------------------------------------ albero

    private void Render()
    {
        _rendering = true;
        try
        {
            var selected = (_tree.SelectedItem as TreeViewItem)?.Tag as Node;
            _tree.Items.Clear();
            var book = _store.Book;
            var query = _search.Text.Trim();
            if (query.Length > 0)
            {
                // Ricerca: elenco piatto, con la cartella sotto il nome.
                foreach (var connection in book.Search(query))
                {
                    _tree.Items.Add(ConnectionItem(connection, book.PathOf(connection.FolderId), 0));
                }

                foreach (var item in SearchPortal(query))
                {
                    _tree.Items.Add(PortalItem(item, "Portale · " + item.Company, 0));
                }
            }
            else
            {
                AddChildren(_tree.Items, book, null, 0);
                AddPortal(_tree.Items);
            }

            _empty.Visibility = book.Connections.Count == 0 && book.Folders.Count == 0 && query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _readOnly.Visibility = _store.ReadOnly ? Visibility.Visible : Visibility.Collapsed;
            _readOnly.Text = _store.Problem ?? "Sola lettura.";
            if (selected is not null && Find(_tree.Items, selected) is { } again)
            {
                again.IsSelected = true;
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private void AddChildren(ItemCollection items, LocalConnectionBook book, Guid? parent, int depth)
    {
        foreach (var folder in book.SubFolders(parent))
        {
            var item = new TreeViewItem
            {
                Header = Row("\uE8B7", folder.Name, null, depth),
                Tag = new Node(folder.Id, IsFolder: true),
                IsExpanded = folder.Expanded,
            };
            if (depth < LocalConnectionBook.MaxDepth)
            {
                AddChildren(item.Items, book, folder.Id, depth + 1);
            }

            // Cartella vuota: si apre e si chiude come le altre, con un elemento finto "Vuota" (ci si può
            // trascinare sopra una connessione per metterla dentro).
            if (item.Items.Count == 0)
            {
                var empty = Message("Vuota", depth + 1);
                empty.FontStyle = FontStyles.Italic;
                item.Items.Add(new TreeViewItem { Header = empty, Tag = new EmptyFolder(folder.Id), Focusable = false });
            }

            item.Expanded += (_, e) => RememberExpanded(e, folder.Id, expanded: true);
            item.Collapsed += (_, e) => RememberExpanded(e, folder.Id, expanded: false);
            items.Add(item);
        }

        foreach (var connection in book.ConnectionsIn(parent))
        {
            items.Add(ConnectionItem(connection, null, depth));
        }
    }

    private TreeViewItem ConnectionItem(LocalConnection connection, string? path, int depth)
    {
        var detail = $"{QuickConnect.Label(connection.Protocol)} · {connection.Display}";
        var item = new TreeViewItem
        {
            Header = Row(QuickConnectDialog.Glyph(connection.Protocol), connection.Name, path is null ? detail : $"{path} · {detail}", depth),
            Tag = new Node(connection.Id, IsFolder: false),
            ToolTip = $"{connection.Name}\n{detail}" + (connection.Username is { } user ? $"\nUtente: {user}" : "")
                      + (connection.HasPassword ? " (password salvata)" : "") + (connection.Notes is { } notes ? "\n\n" + notes : ""),
        };
        return item;
    }

    private const double RowHeight = 34;

    private StackPanel Row(string glyph, string name, string? detail, int depth)
    {
        // Stessa altezza per tutte le righe (cartelle e gruppi hanno una riga di testo, le connessioni due),
        // con il testo centrato: lo spazio sopra e sotto è uguale.
        var row = new StackPanel { Orientation = Orientation.Horizontal, MinHeight = RowHeight };
        row.Children.Add(new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = glyph, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
        if (detail is not null)
        {
            text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        }

        Fit(text, depth, 22);
        row.Children.Add(text);
        return row;
    }

    /// <summary>
    /// Larghezza massima legata a quella del pannello: le intestazioni dell'albero hanno spazio infinito, e
    /// senza questo i testi lunghi non vanno a capo né si accorciano con i puntini quando il pannello è stretto.
    /// </summary>
    private void Fit(FrameworkElement element, int depth, double extra)
    {
        element.SetBinding(MaxWidthProperty, new System.Windows.Data.Binding(nameof(ActualWidth))
        {
            Source = _tree,
            Converter = new Shrink((19 * (depth + 1)) + extra + 26),
        });
    }

    private sealed class Shrink(double amount) : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is double width && width > 0 ? Math.Max(60, width - amount) : double.PositiveInfinity;

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private TextBlock Message(string text, int depth)
    {
        var block = new TextBlock { Text = text, Opacity = 0.6, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        Fit(block, depth, 0);
        return block;
    }

    // ------------------------------------------------------------------ portale

    private bool ShowPortal => _portal is not null && !_portalHidden && PortalSource.Configured;

    private void AddPortal(ItemCollection items)
    {
        if (!ShowPortal)
        {
            return;
        }

        AddPortalGroup(items, Favorites, "Portale · Preferiti", _portalData?.Items.Favorites);
        AddPortalGroup(items, Recent, "Portale · Recenti", _portalData?.Items.Recent);
    }

    private void AddPortalGroup(ItemCollection items, string kind, string title, IReadOnlyList<PortalAssetItem>? entries)
    {
        var group = new TreeViewItem
        {
            Header = Row("\uE774", title, _portalLoading ? "Caricamento…" : null, 0),
            Tag = new PortalGroup(kind),
            IsExpanded = _portalExpanded.Contains(kind),
            ToolTip = "Doppio clic per aprirla nel portale.",
        };
        if (entries is null || _portalState is not null)
        {
            group.Items.Add(new TreeViewItem
            {
                Header = Message(_portalState ?? "Doppio clic per caricare", 1),
                Tag = new PortalGroup(kind),
            });
        }
        else if (entries.Count == 0)
        {
            group.Items.Add(new TreeViewItem
            {
                Header = Message(kind == Favorites ? "Nessun preferito: aggiungili con la stella nel portale." : "Nessuna connessione recente.", 1),
                Focusable = false,
            });
        }
        else
        {
            foreach (var entry in entries)
            {
                group.Items.Add(PortalItem(entry, entry.Company, 1));
            }
        }

        group.Expanded += (_, e) => RememberPortalExpanded(e, kind, expanded: true);
        group.Collapsed += (_, e) => RememberPortalExpanded(e, kind, expanded: false);
        items.Add(group);
    }

    private TreeViewItem PortalItem(PortalAssetItem item, string detail, int depth)
    {
        var glyph = Enum.TryParse<ConnectionProtocol>(item.Protocol, ignoreCase: true, out var protocol) ? QuickConnectDialog.Glyph(protocol) : "\uE774";
        return new TreeViewItem
        {
            Header = Row(glyph, item.Name, detail, depth),
            Tag = new PortalEntry(item),
            ToolTip = $"{item.Name}\n{item.Company}\n\nDoppio clic per aprirla nel portale.",
        };
    }

    private IEnumerable<PortalAssetItem> SearchPortal(string query)
    {
        if (!ShowPortal || _portalData is not { } data)
        {
            return [];
        }

        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return data.Items.Favorites.Concat(data.Items.Recent)
            .DistinctBy(i => i.AssetId)
            .Where(i => words.All(w => i.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase) || i.Company.Contains(w, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase);
    }

    private void RememberPortalExpanded(RoutedEventArgs e, string kind, bool expanded)
    {
        if (!ReferenceEquals(e.OriginalSource, e.Source) || _rendering)
        {
            return;
        }

        if (expanded)
        {
            _portalExpanded.Add(kind);

            // Recenti che cambiano con l'uso: si ricaricano se l'elenco ha qualche minuto.
            if (_portalData is not null && DateTimeOffset.Now - _portalLoadedAt > TimeSpan.FromMinutes(2))
            {
                _ = LoadPortalAsync(interactive: false);
            }
        }
        else
        {
            _portalExpanded.Remove(kind);
        }
    }

    /// <summary>
    /// Carica preferiti e recenti. Senza <paramref name="interactive"/> usa solo l'accesso 365 già fatto; con,
    /// può chiedere l'accesso (solo su richiesta del tecnico: doppio clic o Aggiorna).
    /// </summary>
    private async Task LoadPortalAsync(bool interactive)
    {
        if (_portal is null || !PortalSource.Configured || _portalLoading)
        {
            return;
        }

        _portalLoading = true;
        Render();
        try
        {
            var data = await _portal.LoadAsync(interactive, CancellationToken.None);
            if (data is null)
            {
                // Accesso 365 da fare: l'elenco già caricato (se c'è) resta.
                _portalState = _portalData is null ? "Doppio clic per accedere con Microsoft 365" : null;
            }
            else
            {
                _portalData = data;
                _portalLoadedAt = DateTimeOffset.Now;
                _portalState = null;
            }
        }
        catch (PortalException ex) when (ex.StatusCode == 404)
        {
            // Portale senza l'elenco per il Launcher (versione precedente): la sezione non si mostra.
            Log.Info("Il portale non fornisce preferiti e recenti al Launcher");
            _portalHidden = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("Preferiti del portale non caricati: " + ex.Message);
            if (_portalData is null)
            {
                _portalState = "Non caricati: " + ex.Message + " Doppio clic per riprovare.";
            }

            if (interactive)
            {
                Dialogs.Show(Window.GetWindow(this), "Portale", "Preferiti e recenti non caricati: " + ex.Message, DialogKind.Warning);
            }
        }
        finally
        {
            _portalLoading = false;
            Render();
        }
    }

    /// <summary>
    /// Pulsante Aggiorna (F5): rilegge il file (cambiato da un altro PC con OneDrive) e, se l'accesso 365 è già
    /// fatto, i preferiti e i recenti del portale. Non chiede mai l'accesso.
    /// </summary>
    private void Refresh()
    {
        if (_store.Reload() is { } problem)
        {
            Dialogs.Show(Window.GetWindow(this), "Connessioni", problem, DialogKind.Warning);
        }

        if (ShowPortal)
        {
            _ = LoadPortalAsync(interactive: false);
        }
        else
        {
            Render();
        }
    }

    private void OpenPortal(PortalEntry entry)
    {
        if (_portalData is { } data)
        {
            PortalSource.Open(data.Portal, entry.Item);
        }
    }

    private void RememberExpanded(RoutedEventArgs e, Guid folder, bool expanded)
    {
        // Gli eventi salgono dalle cartelle interne: vale solo quella dell'elemento.
        if (!ReferenceEquals(e.OriginalSource, e.Source) || _rendering || _store.ReadOnly || _store.Book.Folder(folder) is not { } current || current.Expanded == expanded)
        {
            return;
        }

        _quietChanges++;
        if (!TryUpdate(book => book.SaveFolder(current with { Expanded = expanded }), render: false))
        {
            _quietChanges--;
        }
    }

    private static TreeViewItem? Find(ItemCollection items, Node node)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            if (Equals(item.Tag, node))
            {
                return item;
            }

            if (Find(item.Items, node) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }

    private IEnumerable<LocalConnection> Connections(ItemCollection items)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            if (item.Tag is Node { IsFolder: false } node && _store.Book.Connection(node.Id) is { } connection)
            {
                yield return connection;
            }
        }
    }

    private static TreeViewItem? ItemAt(object source)
    {
        for (var current = source as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current))
        {
            if (current is TreeViewItem item)
            {
                return item;
            }

            if (current is TreeView)
            {
                return null;
            }
        }

        return null;
    }

    private Node? SelectedNode => (_tree.SelectedItem as TreeViewItem)?.Tag as Node;

    /// <summary>Cartella dove creare: quella scelta, o quella della connessione scelta.</summary>
    private Guid? SelectedFolder() => SelectedNode switch
    {
        { IsFolder: true } folder => folder.Id,
        { } connection => _store.Book.Connection(connection.Id)?.FolderId,
        _ => null,
    };

    // ------------------------------------------------------------------ comandi

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        switch (ItemAt(e.OriginalSource)?.Tag)
        {
            case Node { IsFolder: false } node when _store.Book.Connection(node.Id) is { } connection:
                e.Handled = true;
                _connect(connection);
                break;
            case PortalEntry entry:
                e.Handled = true;
                OpenPortal(entry);
                break;
            case PortalGroup when _portalData is null || _portalState is not null:
                e.Handled = true;
                _ = LoadPortalAsync(interactive: true);
                break;
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var node = SelectedNode;
        switch (e.Key)
        {
            case Key.Enter when node is { IsFolder: false } && _store.Book.Connection(node.Id) is { } connection:
                _connect(connection);
                break;
            case Key.Enter when (_tree.SelectedItem as TreeViewItem)?.Tag is PortalEntry entry:
                OpenPortal(entry);
                break;
            case Key.F2 when node is not null:
                Rename(node);
                break;
            case Key.Delete when node is not null:
                Delete(node);
                break;
            case Key.F5:
                Refresh();
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                FocusSearch();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OpenMenu(object? tag)
    {
        var canEdit = !_store.ReadOnly;
        var menu = new ContextMenu { PlacementTarget = _tree };
        var node = tag is EmptyFolder empty ? new Node(empty.FolderId, IsFolder: true) : tag as Node;
        if (tag is PortalEntry entry)
        {
            menu.Items.Add(MenuItem("\uE8A7", "Apri nel portale", () => OpenPortal(entry), bold: true));
            menu.Items.Add(MenuItem("\uE72C", "Aggiorna dal portale", () => _ = LoadPortalAsync(interactive: true)));
        }
        else if (tag is PortalGroup)
        {
            menu.Items.Add(MenuItem("\uE72C", "Aggiorna dal portale", () => _ = LoadPortalAsync(interactive: true)));
        }
        else if (node is { IsFolder: false } && _store.Book.Connection(node.Id) is { } connection)
        {
            menu.Items.Add(MenuItem("\uE768", "Connetti", () => _connect(connection), bold: true));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem("\uE70F", "Modifica…", () => Edit(connection), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE8C8", "Duplica", () => Duplicate(connection), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE8AC", "Rinomina…\tF2", () => Rename(node), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE74D", "Elimina\tCanc", () => Delete(node), enabled: canEdit));
        }
        else if (node is { IsFolder: true })
        {
            menu.Items.Add(MenuItem("\uE710", "Nuova connessione qui…", () => NewConnection(node.Id), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE8F4", "Nuova cartella qui…", () => NewFolder(node.Id), enabled: canEdit));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem("\uE8AC", "Rinomina…\tF2", () => Rename(node), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE74D", "Elimina cartella…\tCanc", () => Delete(node), enabled: canEdit));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem("\uEDE1", "Esporta questa cartella…", () => _ = ExportAsync(node.Id)));
        }
        else
        {
            menu.Items.Add(MenuItem("\uE710", "Nuova connessione…", () => NewConnection(null), enabled: canEdit));
            menu.Items.Add(MenuItem("\uE8F4", "Nuova cartella…", () => NewFolder(null), enabled: canEdit));
        }

        menu.IsOpen = true;
    }

    private static MenuItem MenuItem(string glyph, string label, Action action, bool enabled = true, bool bold = false)
    {
        var parts = label.Split('\t');
        var item = new MenuItem
        {
            Header = new TextBlock { Text = parts[0], FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal },
            InputGestureText = parts.Length > 1 ? parts[1] : "",
            Icon = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = glyph },
            IsEnabled = enabled,
        };
        item.Click += (_, _) => action();
        return item;
    }

    private Button HeaderButton(string glyph, string toolTip, Action action, bool allowReadOnly = false)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.FindResource("RibbonButton"),
            Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = glyph, FontSize = 13 },
            ToolTip = toolTip,
            Padding = new Thickness(6, 4, 6, 4),
        };
        button.Click += (_, _) =>
        {
            if (_store.ReadOnly && !allowReadOnly)
            {
                Dialogs.Show(Window.GetWindow(this), "Connessioni in sola lettura", _store.Problem ?? "Le connessioni locali non si possono modificare.", DialogKind.Warning);
                return;
            }

            action();
        };
        return button;
    }

    private void NewConnection(Guid? folder)
    {
        if (QuickConnectDialog.Edit(Window.GetWindow(this), _store, null, folder) is { } saved)
        {
            Select(new Node(saved.Id, IsFolder: false));
        }
    }

    private void Edit(LocalConnection connection)
    {
        if (QuickConnectDialog.Edit(Window.GetWindow(this), _store, connection, connection.FolderId) is { } saved)
        {
            Select(new Node(saved.Id, IsFolder: false));
        }
    }

    private void Duplicate(LocalConnection connection)
    {
        LocalConnection? copy = null;
        if (TryUpdate(book => book.Duplicate(connection.Id, out copy)) && copy is not null)
        {
            Select(new Node(copy.Id, IsFolder: false));
        }
    }

    private void NewFolder(Guid? parent)
    {
        var name = TextPrompt.Ask(Window.GetWindow(this), "Nuova cartella", $"Nome della cartella in \"{_store.Book.PathOf(parent)}\":", "", n => LocalConnectionBook.CheckName(n));
        if (name is null)
        {
            return;
        }

        var folder = new LocalFolder(Guid.NewGuid(), name, parent);
        if (TryUpdate(book => book.SaveFolder(folder)))
        {
            Select(new Node(folder.Id, IsFolder: true));
        }
    }

    private void Rename(Node node)
    {
        if (_store.ReadOnly)
        {
            return;
        }

        var book = _store.Book;
        var current = node.IsFolder ? book.Folder(node.Id)?.Name : book.Connection(node.Id)?.Name;
        if (current is null)
        {
            return;
        }

        var name = TextPrompt.Ask(Window.GetWindow(this), "Rinomina", "Nuovo nome:", current, n => LocalConnectionBook.CheckName(n));
        if (name is null || name == current)
        {
            return;
        }

        TryUpdate(b => node.IsFolder
            ? b.Folder(node.Id) is { } folder ? b.SaveFolder(folder with { Name = name }) : b
            : b.Connection(node.Id) is { } connection ? b.Save(connection with { Name = name }) : b);
    }

    private void Delete(Node node)
    {
        if (_store.ReadOnly)
        {
            return;
        }

        var book = _store.Book;
        var owner = Window.GetWindow(this);
        string message;
        if (node.IsFolder)
        {
            if (book.Folder(node.Id) is not { } folder)
            {
                return;
            }

            var (folders, connections) = book.CountInside(node.Id);
            message = folders + connections == 0
                ? $"Eliminare la cartella \"{folder.Name}\"? È vuota."
                : $"Eliminare la cartella \"{folder.Name}\" con tutto il contenuto ({connections} connessioni e {folders} cartelle)?";
        }
        else
        {
            if (book.Connection(node.Id) is not { } connection)
            {
                return;
            }

            message = $"Eliminare la connessione \"{connection.Name}\"?";
        }

        if (Dialogs.Confirm(owner, "Elimina", message, "Elimina", kind: DialogKind.Warning, confirmIsDefault: false))
        {
            TryUpdate(b => b.Delete(node.Id));
        }
    }

    private void Select(Node node)
    {
        if (_search.Text.Length > 0)
        {
            _search.Clear();
        }

        Render();
        if (Find(_tree.Items, node) is { } item)
        {
            for (var parent = ItemsControl.ItemsControlFromItemContainer(item) as TreeViewItem; parent is not null; parent = ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem)
            {
                parent.IsExpanded = true;
            }

            item.IsSelected = true;
            item.BringIntoView();
            item.Focus();
        }
    }

    private bool TryUpdate(Func<LocalConnectionBook, LocalConnectionBook> change, bool render = true)
    {
        try
        {
            _store.Update(change);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or LocalExportException)
        {
            Dialogs.Show(Window.GetWindow(this), "Modifica non riuscita", ex.Message, DialogKind.Warning);
            if (render)
            {
                Render();
            }

            return false;
        }
    }

    // ------------------------------------------------------------------ esporta e importa

    private Button MoreButton()
    {
        var button = new Button
        {
            Style = (Style)Application.Current.FindResource("RibbonButton"),
            Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = "\uE712", FontSize = 13 },
            ToolTip = "Altro",
            Padding = new Thickness(6, 4, 6, 4),
        };
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            menu.Items.Add(MenuItem("\uEDE1", "Esporta tutte le connessioni…", () => _ = ExportAsync(null), enabled: _store.Book.Connections.Count > 0));
            menu.Items.Add(MenuItem("\uE8B5", "Importa connessioni…", () => _ = ImportAsync(), enabled: !_store.ReadOnly));
            if (ShowPortal)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MenuItem("\uE72C", "Aggiorna preferiti e recenti del portale", () => _ = LoadPortalAsync(interactive: true)));
            }

            menu.IsOpen = true;
        };
        return button;
    }

    /// <summary>
    /// Esporta tutto o una cartella. Le password escono solo se il tecnico lo sceglie, e allora tutto il file è
    /// cifrato con la sua frase; quelle che non si decifrano su questo PC restano fuori (con un avviso).
    /// </summary>
    private async Task ExportAsync(Guid? folder)
    {
        var owner = Window.GetWindow(this);
        LocalConnectionBook selected;
        try
        {
            selected = LocalConnectionExport.Select(_store.Book, folder);
        }
        catch (LocalExportException ex)
        {
            Dialogs.Show(owner, "Esportazione", ex.Message, DialogKind.Warning);
            return;
        }

        if (selected.Connections.Count == 0 && selected.Folders.Count == 0)
        {
            Dialogs.Show(owner, "Esportazione", "Non c'è niente da esportare.");
            return;
        }

        var what = folder is null ? "Tutte le connessioni" : $"Cartella \"{_store.Book.PathOf(folder)}\"";
        var withPassword = ConnectorSettings.LocalPasswordsAllowed
            ? selected.Connections.Count(c => c.HasPassword || (c.KeySource == SshKeySource.Stored && c.HasPrivateKey))
            : 0;
        if (LocalExportDialogs.AskExport(owner, what, selected.Connections.Count, withPassword) is not { } choice)
        {
            return;
        }

        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Esporta connessioni",
            Filter = $"Connessioni Hudu Launcher (*{LocalConnectionExport.Extension})|*{LocalConnectionExport.Extension}",
            DefaultExt = LocalConnectionExport.Extension,
            AddExtension = true,
            FileName = "connessioni-" + DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + LocalConnectionExport.Extension,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (save.ShowDialog(owner) != true)
        {
            return;
        }

        Cursor = Cursors.Wait;
        try
        {
            IReadOnlyDictionary<Guid, string>? passwords = null;
            IReadOnlyDictionary<Guid, string>? keys = null;
            if (choice.IncludePasswords)
            {
                var opened = await _store.Secrets.UnprotectAllAsync(selected.Connections, CancellationToken.None);
                if (opened.Unreadable > 0 && !Dialogs.Confirm(owner, "Esportazione",
                        $"{opened.Unreadable} tra password e chiavi SSH non si leggono su questo PC e non saranno nel file. Esportare lo stesso?",
                        "Esporta", kind: DialogKind.Warning))
                {
                    return;
                }

                passwords = opened.Passwords;
                keys = opened.Keys;
            }

            // La derivazione della chiave dalla frase è lenta di proposito: fuori dal thread della finestra.
            var text = await Task.Run(() => LocalConnectionExport.Create(selected, passwords, choice.Passphrase, keys: keys));
            await File.WriteAllTextAsync(save.FileName, text);
            var secretsNote = passwords is null ? "" : $" Con {passwords.Count} password" + (keys is { Count: > 0 } ? $" e {keys.Count} chiavi SSH" : "") + ", cifrate con la frase.";
            Log.Info($"Connessioni locali esportate: {selected.Connections.Count}" + (passwords is null ? " senza password" : $", {passwords.Count} password e {keys?.Count ?? 0} chiavi SSH cifrate con frase"));
            Dialogs.Show(owner, "Esportazione completata",
                $"Esportate {selected.Connections.Count} connessioni in {Path.GetFileName(save.FileName)}." + secretsNote);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalExportException or PortalException)
        {
            Log.Error("Esportazione non riuscita", ex);
            Dialogs.Show(owner, "Esportazione non riuscita", ex.Message, DialogKind.Warning);
        }
        finally
        {
            Cursor = null;
        }
    }

    /// <summary>
    /// Importa in una cartella nuova, con Id nuovi (niente si sovrascrive). Le password del file si cifrano di
    /// nuovo come quelle salvate su questo PC; se non si può, si importa senza (con conferma).
    /// </summary>
    private async Task ImportAsync()
    {
        var owner = Window.GetWindow(this);
        if (_store.ReadOnly)
        {
            Dialogs.Show(owner, "Connessioni in sola lettura", _store.Problem ?? "Le connessioni locali non si possono modificare.", DialogKind.Warning);
            return;
        }

        var open = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Importa connessioni",
            Filter = $"Connessioni Hudu Launcher (*{LocalConnectionExport.Extension})|*{LocalConnectionExport.Extension}|Tutti i file (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (open.ShowDialog(owner) != true)
        {
            return;
        }

        var name = Path.GetFileName(open.FileName);
        Cursor = Cursors.Wait;
        try
        {
            if (new FileInfo(open.FileName).Length > LocalConnectionExport.MaxBytes)
            {
                throw new LocalExportException("Il file è troppo grande.");
            }

            var text = await File.ReadAllTextAsync(open.FileName);
            var warnings = new List<string>();
            LocalExportContent content;
            if (LocalConnectionExport.IsEncrypted(text))
            {
                string? error = null;
                while (true)
                {
                    Cursor = null;
                    if (LocalExportDialogs.AskPassphrase(owner, name, error) is not { } phrase)
                    {
                        return;
                    }

                    Cursor = Cursors.Wait;
                    try
                    {
                        warnings.Clear();
                        content = await Task.Run(() => LocalConnectionExport.Open(text, phrase, warnings));
                        break;
                    }
                    catch (LocalExportException ex) when (ex.WrongPassphrase)
                    {
                        error = ex.Message;
                    }
                }
            }
            else
            {
                content = LocalConnectionExport.Open(text, null, warnings);
            }

            foreach (var warning in warnings)
            {
                Log.Warn("Importazione connessioni: " + warning);
            }

            if (content.Book.Connections.Count == 0 && content.Book.Folders.Count == 0)
            {
                Dialogs.Show(owner, "Importazione", "Il file non contiene connessioni valide.", DialogKind.Warning);
                return;
            }

            var result = LocalConnectionExport.Import(LocalConnectionBook.Empty, content, LocalConnectionExport.ContainerName(DateTime.Now));
            IReadOnlyDictionary<Guid, string> protectedPasswords = new Dictionary<Guid, string>();
            IReadOnlyDictionary<Guid, string> protectedKeys = new Dictionary<Guid, string>();
            var passwordNote = "";
            var secretCount = result.Passwords.Count + result.Keys.Count;
            if (secretCount > 0 && !ConnectorSettings.LocalPasswordsAllowed)
            {
                passwordNote = " Password e chiavi SSH non importate: l'amministratore non permette di salvarle.";
            }
            else if (secretCount > 0)
            {
                try
                {
                    (protectedPasswords, protectedKeys) = await _store.Secrets.ProtectAllAsync(result.Passwords, result.Keys, CancellationToken.None);
                    passwordNote = $" Con {protectedPasswords.Count} password" + (protectedKeys.Count > 0 ? $" e {protectedKeys.Count} chiavi SSH." : ".");
                }
                catch (PortalException ex)
                {
                    if (!Dialogs.Confirm(owner, "Importazione", $"Le password non si possono cifrare ({ex.Message}). Importare le connessioni senza password e chiavi?",
                            "Importa senza password", kind: DialogKind.Warning))
                    {
                        return;
                    }

                    passwordNote = " Password e chiavi SSH non sono state importate.";
                }
            }

            var imported = result.Book with
            {
                Connections =
                [
                    .. result.Book.Connections.Select(c => c with
                    {
                        Password = protectedPasswords.TryGetValue(c.Id, out var stored) ? stored : c.Password,
                        PrivateKey = protectedKeys.TryGetValue(c.Id, out var key) ? key : c.PrivateKey,
                    }),
                ],
            };
            if (TryUpdate(book => LocalConnectionExport.AddTo(book, imported)))
            {
                Log.Info($"Connessioni locali importate da {name}: {result.Connections}");
                Select(new Node(result.ContainerId, IsFolder: true));
                Dialogs.Show(owner, "Importazione completata",
                    $"Importate {result.Connections} connessioni nella cartella \"{imported.Folder(result.ContainerId)?.Name}\".{passwordNote}" +
                    (warnings.Count > 0 ? $" {warnings.Count} elementi non validi scartati." : ""));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalExportException)
        {
            Log.Warn($"Importazione da {name} non riuscita: {ex.Message}");
            Dialogs.Show(owner, "Importazione non riuscita", ex.Message, DialogKind.Warning);
        }
        finally
        {
            Cursor = null;
        }
    }

    // ------------------------------------------------------------------ trascinamento

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start || _store.ReadOnly || _search.Text.Length > 0)
        {
            return;
        }

        var delta = e.GetPosition(_tree) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStart = null;
        if (SelectedNode is { } node)
        {
            // Solo l'Id come testo, in un formato del Launcher: niente oggetti tra processi.
            var data = new DataObject();
            data.SetData(DragFormat, node.Id.ToString());
            DragDrop.DoDragDrop(_tree, data, DragDropEffects.Move);
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DraggedId(e.Data) is not null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DraggedId(e.Data) is not { } item)
        {
            return;
        }

        // Sopra una cartella: dentro; sopra una connessione: nella sua cartella; nel vuoto: nella radice.
        // Sopra il portale: niente (le connessioni locali non vanno nel portale).
        var dropTag = ItemAt(e.OriginalSource)?.Tag;
        if (dropTag is not (null or Node or EmptyFolder))
        {
            return;
        }

        Guid? target = dropTag switch
        {
            EmptyFolder empty => empty.FolderId,
            Node { IsFolder: true } folder => folder.Id,
            Node connection => _store.Book.Connection(connection.Id)?.FolderId,
            _ => null,
        };
        var book = _store.Book;
        var current = book.Connection(item)?.FolderId ?? book.Folder(item)?.ParentId;
        if (target == item || current == target)
        {
            return;
        }

        if (TryUpdate(b => b.Move(item, target)))
        {
            Select(new Node(item, book.Folder(item) is not null));
        }
    }

    private static Guid? DraggedId(IDataObject data) =>
        data.GetDataPresent(DragFormat) && data.GetData(DragFormat) is string text && Guid.TryParse(text, out var id) ? id : null;
}
