using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Pannello delle connessioni locali, a sinistra delle schede come nei client più diffusi: cartelle e
/// connessioni in un albero, ricerca, doppio clic (o Invio) per connettersi, menu con il tasto destro, F2 per
/// rinominare, Canc per eliminare e trascinamento per spostare nelle cartelle.
/// </summary>
public sealed class LocalConnectionsPanel : Border
{
    private const string DragFormat = "HuduLauncher.LocalItem";

    private readonly LocalConnectionStore _store;
    private readonly Action<LocalConnection> _connect;
    private readonly TextBox _search = new() { Margin = new Thickness(8, 0, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _searchHint = new() { Text = "Cerca", Opacity = 0.5, IsHitTestVisible = false, Margin = new Thickness(13, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
    private readonly TreeView _tree = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, AllowDrop = true };
    private readonly TextBlock _empty = new()
    {
        Text = "Nessuna connessione salvata.\nPremi + per crearne una, oppure spunta \"Salva anche tra le connessioni\" nella connessione rapida.",
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(16, 24, 16, 0),
        VerticalAlignment = VerticalAlignment.Top,
    };

    private readonly TextBlock _readOnly = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6), Visibility = Visibility.Collapsed };
    private bool _rendering;

    // Modifiche già visibili nell'albero (cartella aperta o chiusa): non serve ridisegnarlo.
    private int _quietChanges;
    private Point? _dragStart;

    public LocalConnectionsPanel(LocalConnectionStore store, Action<LocalConnection> connect)
    {
        _store = store;
        _connect = connect;
        BorderThickness = new Thickness(0, 0, 1, 0);
        BorderBrush = SystemColors.ActiveBorderBrush;

        var header = new DockPanel { Margin = new Thickness(10, 8, 6, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(HeaderButton("\uE710", "Nuova connessione", () => NewConnection(SelectedFolder())));
        buttons.Children.Add(HeaderButton("\uE8F4", "Nuova cartella", () => NewFolder(SelectedFolder())));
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
        };

        var body = new Grid();
        body.Children.Add(_tree);
        body.Children.Add(_empty);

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
            OpenMenu(ItemAt(e.OriginalSource)?.Tag as Node);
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
    }

    /// <summary>Porta il cursore nella ricerca (Ctrl+F nel pannello, o dalla finestra).</summary>
    public void FocusSearch()
    {
        _search.Focus();
        _search.SelectAll();
    }

    private sealed record Node(Guid Id, bool IsFolder);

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
                    _tree.Items.Add(ConnectionItem(connection, book.PathOf(connection.FolderId)));
                }
            }
            else
            {
                AddChildren(_tree.Items, book, null, 0);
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
                Header = Row("\uE8B7", folder.Name, null),
                Tag = new Node(folder.Id, IsFolder: true),
                IsExpanded = folder.Expanded,
            };
            if (depth < LocalConnectionBook.MaxDepth)
            {
                AddChildren(item.Items, book, folder.Id, depth + 1);
            }

            item.Expanded += (_, e) => RememberExpanded(e, folder.Id, expanded: true);
            item.Collapsed += (_, e) => RememberExpanded(e, folder.Id, expanded: false);
            items.Add(item);
        }

        foreach (var connection in book.ConnectionsIn(parent))
        {
            items.Add(ConnectionItem(connection, null));
        }
    }

    private TreeViewItem ConnectionItem(LocalConnection connection, string? path)
    {
        var detail = $"{QuickConnect.Label(connection.Protocol)} · {connection.Display}";
        var item = new TreeViewItem
        {
            Header = Row(QuickConnectDialog.Glyph(connection.Protocol), connection.Name, path is null ? detail : $"{path} · {detail}"),
            Tag = new Node(connection.Id, IsFolder: false),
            ToolTip = $"{connection.Name}\n{detail}" + (connection.Username is { } user ? $"\nUtente: {user}" : "")
                      + (connection.HasPassword ? " (password salvata)" : "") + (connection.Notes is { } notes ? "\n\n" + notes : ""),
        };
        return item;
    }

    private static StackPanel Row(string glyph, string name, string? detail)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
        row.Children.Add(new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = glyph, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
        if (detail is not null)
        {
            text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        }

        row.Children.Add(text);
        return row;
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
        if (ItemAt(e.OriginalSource)?.Tag is Node { IsFolder: false } node && _store.Book.Connection(node.Id) is { } connection)
        {
            e.Handled = true;
            _connect(connection);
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
            case Key.F2 when node is not null:
                Rename(node);
                break;
            case Key.Delete when node is not null:
                Delete(node);
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                FocusSearch();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OpenMenu(Node? node)
    {
        var canEdit = !_store.ReadOnly;
        var menu = new ContextMenu { PlacementTarget = _tree };
        if (node is { IsFolder: false } && _store.Book.Connection(node.Id) is { } connection)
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

    private Button HeaderButton(string glyph, string toolTip, Action action)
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
            if (_store.ReadOnly)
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
                : $"Eliminare la cartella \"{folder.Name}\" con tutto il contenuto ({connections} connessioni e {folders} cartelle)? Le password salvate vengono cancellate.";
        }
        else
        {
            if (book.Connection(node.Id) is not { } connection)
            {
                return;
            }

            message = $"Eliminare la connessione \"{connection.Name}\"?" + (connection.HasPassword ? " Anche la password salvata viene cancellata." : "");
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
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Dialogs.Show(Window.GetWindow(this), "Modifica non riuscita", ex.Message, DialogKind.Warning);
            if (render)
            {
                Render();
            }

            return false;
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
        Guid? target = ItemAt(e.OriginalSource)?.Tag switch
        {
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
