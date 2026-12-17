using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Connector.Core.Files;

namespace Launcher.Connector.Sessions;

/// <summary>Riga di un elenco di file.</summary>
public sealed class FileRow(RemoteEntry entry)
{
    public RemoteEntry Entry => entry;

    public string Name => entry.Name;

    public string Glyph => entry switch
    {
        { IsDirectory: true, IsLink: true } => "\uE8F0",
        { IsDirectory: true } => "\uE8B7",
        { IsLink: true } => "\uE71B",
        _ => "\uE7C3",
    };

    public string SizeText => entry.IsDirectory ? "" : RemotePath.FormatSize(entry.Size);

    public string ModifiedText => entry.Modified?.ToString("g", CultureInfo.CurrentCulture) ?? "";

    public string Permissions => entry.Permissions is { } text ? $"{text}  {FilePermissions.ToOctal(entry.Mode ?? 0)}" : "";

    public string Owner => entry.Owner ?? "";
}

/// <summary>
/// Un pannello della scheda File (PC o server): percorso modificabile, cartella superiore, aggiorna, elenco con
/// colonne ordinabili e trascinamento. Il contenuto lo legge <see cref="Load"/>.
/// </summary>
public sealed class FilePane : DockPanel
{
    private readonly TextBox _path = new() { VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) };
    private readonly TextBlock _status = new() { Opacity = 0.7, Margin = new Thickness(6, 3, 6, 3), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ListView _list = new() { BorderThickness = new Thickness(0), AllowDrop = true };
    private readonly bool _remote;
    private CancellationTokenSource? _loading;
    private List<FileRow> _rows = [];
    private string _sortColumn = nameof(FileRow.Name);
    private bool _sortDescending;
    private Point? _dragStart;

    public FilePane(string title, bool remote)
    {
        _remote = remote;
        var header = new DockPanel { Margin = new Thickness(6, 6, 6, 4) };
        var label = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) };
        DockPanel.SetDock(label, Dock.Left);
        header.Children.Add(label);
        foreach (var (glyph, tip, action) in new (string, string, Action)[]
        {
            ("\uE80F", "Cartella iniziale", () => _ = NavigateAsync(Home?.Invoke() ?? CurrentPath)),
            ("\uE74A", "Cartella superiore (Backspace)", () => _ = GoUpAsync()),
            ("\uE895", "Aggiorna (F5)", () => _ = RefreshAsync()),
        })
        {
            var button = new Button
            {
                Style = (Style)Application.Current.FindResource("RibbonButton"),
                Content = new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = glyph, FontSize = 14 },
                ToolTip = tip,
                Padding = new Thickness(6, 3, 6, 3),
            };
            button.Click += (_, _) => action();
            DockPanel.SetDock(button, Dock.Right);
            header.Children.Insert(1, button);
        }

        _path.ToolTip = "Percorso: scrivilo e premi Invio per aprirlo";
        _path.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = NavigateAsync(_path.Text.Trim());
            }
        };
        header.Children.Add(_path);

        var grid = new GridView();
        AddColumn(grid, "Nome", nameof(FileRow.Name), 260, icon: true);
        AddColumn(grid, "Dimensione", nameof(FileRow.SizeText), 90, alignRight: true);
        AddColumn(grid, "Modificato", nameof(FileRow.ModifiedText), 130);
        if (remote)
        {
            AddColumn(grid, "Permessi", nameof(FileRow.Permissions), 120);
            AddColumn(grid, "Proprietario", nameof(FileRow.Owner), 90);
        }

        _list.View = grid;
        _list.SelectionMode = SelectionMode.Extended;
        _list.MouseDoubleClick += (_, e) =>
        {
            if (RowAt(e.OriginalSource) is { } row)
            {
                Activate([row.Entry]);
            }
        };
        _list.KeyDown += OnListKeyDown;
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        _list.PreviewMouseLeftButtonDown += (_, e) => _dragStart = RowAt(e.OriginalSource) is null ? null : e.GetPosition(_list);
        _list.PreviewMouseMove += OnListMouseMove;
        _list.DragOver += OnDragOver;
        _list.Drop += OnDrop;

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        Children.Add(header);
        Children.Add(_status);
        Children.Add(_list);
    }

    /// <summary>Legge il contenuto di una cartella.</summary>
    public required Func<string, CancellationToken, Task<IReadOnlyList<RemoteEntry>>> Load { get; init; }

    /// <summary>Cartella superiore; null alla radice.</summary>
    public required Func<string, string?> ParentOf { get; init; }

    public required Func<string> Home { get; init; }

    /// <summary>Doppio clic o Invio su file (le cartelle si aprono da sole).</summary>
    public event Action<IReadOnlyList<RemoteEntry>>? FilesActivated;

    public event Action? SelectionChanged;

    /// <summary>Tasti dei comandi: F2, Canc.</summary>
    public event Action<Key>? CommandKey;

    /// <summary>Dati per trascinare gli elementi scelti fuori dal pannello; null se non si trascinano.</summary>
    public Func<IReadOnlyList<RemoteEntry>, DataObject?>? DragData { get; init; }

    /// <summary>Il pannello accetta questi dati trascinati.</summary>
    public Func<IDataObject, bool>? Accepts { get; init; }

    /// <summary>Dati lasciati sul pannello, con la cartella su cui sono stati lasciati (o quella aperta).</summary>
    public event Action<IDataObject, string>? Dropped;

    public string CurrentPath { get; private set; } = "";

    public ListView List => _list;

    public IReadOnlyList<RemoteEntry> Selected => [.. _list.SelectedItems.OfType<FileRow>().Select(row => row.Entry)];

    /// <summary>Messaggio sotto l'elenco (numero di elementi, errore, avviso).</summary>
    public void SetStatus(string text) => _status.Text = text;

    public Task RefreshAsync() => NavigateAsync(CurrentPath, keepSelection: true);

    public async Task GoUpAsync()
    {
        if (ParentOf(CurrentPath) is { } parent)
        {
            var from = CurrentPath;
            await NavigateAsync(parent);
            Select(from);
        }
    }

    /// <summary>Apre la cartella; se non si legge resta il contenuto di prima e si mostra l'errore.</summary>
    public async Task NavigateAsync(string path, bool keepSelection = false)
    {
        if (_loading is { } previous)
        {
            await previous.CancelAsync();
        }

        using var cts = new CancellationTokenSource();
        _loading = cts;
        var selected = keepSelection ? Selected.Select(e => e.Path).ToHashSet(StringComparer.Ordinal) : [];
        _path.Text = path;
        SetStatus("Lettura…");
        try
        {
            var entries = await Load(path, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            CurrentPath = path;
            _rows = [.. entries.Select(entry => new FileRow(entry))];
            ShowRows();
            foreach (var row in _rows.Where(row => selected.Contains(row.Entry.Path)))
            {
                _list.SelectedItems.Add(row);
            }

            var folders = entries.Count(e => e.IsDirectory);
            SetStatus($"{folders} cartelle, {entries.Count - folders} file");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is RemoteFilesException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!cts.IsCancellationRequested)
            {
                _path.Text = CurrentPath;
                SetStatus(ex.Message);
                Dialogs.Show(Window.GetWindow(this), "Cartella non aperta", $"{path}\n\n{ex.Message}", DialogKind.Warning);
            }
        }
        finally
        {
            if (_loading == cts)
            {
                _loading = null;
            }
        }
    }

    /// <summary>Mostra il percorso senza leggerlo (server che non sa elencare i file).</summary>
    public void ShowPathOnly(string path, string message)
    {
        CurrentPath = path;
        _path.Text = path;
        _rows = [];
        ShowRows();
        SetStatus(message);
    }

    public void Select(string path)
    {
        if (_rows.FirstOrDefault(row => row.Entry.Path == path) is { } row)
        {
            _list.SelectedItem = row;
            _list.ScrollIntoView(row);
        }
    }

    private void Activate(IReadOnlyList<RemoteEntry> entries)
    {
        if (entries is [{ IsDirectory: true } folder])
        {
            _ = NavigateAsync(folder.Path);
        }
        else if (entries.Count > 0 && entries.All(e => !e.IsDirectory))
        {
            FilesActivated?.Invoke(entries);
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Activate(Selected);
                break;
            case Key.Back:
                _ = GoUpAsync();
                break;
            case Key.F5:
                _ = RefreshAsync();
                break;
            case Key.F2 or Key.Delete:
                CommandKey?.Invoke(e.Key);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // ------------------------------------------------------------------ ordinamento

    private void AddColumn(GridView grid, string title, string property, double width, bool icon = false, bool alignRight = false)
    {
        var header = new GridViewColumnHeader { Content = title, Padding = new Thickness(6, 2, 6, 2), HorizontalContentAlignment = HorizontalAlignment.Left };
        header.Click += (_, _) =>
        {
            _sortDescending = _sortColumn == property && !_sortDescending;
            _sortColumn = property;
            ShowRows();
        };

        var cell = new FrameworkElementFactory(typeof(StackPanel));
        cell.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        if (icon)
        {
            var glyph = new FrameworkElementFactory(typeof(TextBlock));
            glyph.SetValue(StyleProperty, Application.Current.FindResource("Icon"));
            glyph.SetBinding(TextBlock.TextProperty, new Binding(nameof(FileRow.Glyph)));
            glyph.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
            glyph.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0xDF, 0x9C, 0x31)));
            cell.AppendChild(glyph);
        }

        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(property));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        if (alignRight)
        {
            cell.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Right);
        }

        if (property == nameof(FileRow.Permissions))
        {
            text.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        }

        cell.AppendChild(text);
        grid.Columns.Add(new GridViewColumn { Header = header, Width = width, CellTemplate = new DataTemplate { VisualTree = cell } });
    }

    /// <summary>Cartelle sempre prima dei file, poi la colonna scelta.</summary>
    private void ShowRows()
    {
        IEnumerable<FileRow> sorted = _sortColumn switch
        {
            nameof(FileRow.SizeText) => _sortDescending ? _rows.OrderByDescending(r => r.Entry.Size) : _rows.OrderBy(r => r.Entry.Size),
            nameof(FileRow.ModifiedText) => _sortDescending ? _rows.OrderByDescending(r => r.Entry.Modified) : _rows.OrderBy(r => r.Entry.Modified),
            nameof(FileRow.Permissions) => _sortDescending ? _rows.OrderByDescending(r => r.Entry.Mode) : _rows.OrderBy(r => r.Entry.Mode),
            nameof(FileRow.Owner) => _sortDescending ? _rows.OrderByDescending(r => r.Owner, StringComparer.CurrentCultureIgnoreCase) : _rows.OrderBy(r => r.Owner, StringComparer.CurrentCultureIgnoreCase),
            _ => _sortDescending ? _rows.OrderByDescending(r => r.Name, NameComparer) : _rows.OrderBy(r => r.Name, NameComparer),
        };
        _list.ItemsSource = sorted.OrderBy(r => r.Entry.IsDirectory ? 0 : 1).ToList();
    }

    private static readonly StringComparer NameComparer = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    // ------------------------------------------------------------------ trascinamento

    private FileRow? RowAt(object source) =>
        source is DependencyObject element && ItemsControl.ContainerFromElement(_list, element) is ListViewItem { DataContext: FileRow row } ? row : null;

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || DragData is null)
        {
            return;
        }

        var delta = e.GetPosition(_list) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStart = null;
        if (Selected is { Count: > 0 } entries && DragData(entries) is { } data)
        {
            data.SetData(SourceFormat, _remote ? "remote" : "local");
            DragDrop.DoDragDrop(_list, data, DragDropEffects.Copy);
        }
    }

    /// <summary>Pannello da cui parte un trascinamento interno, per non accettare i propri elementi.</summary>
    public const string SourceFormat = "HuduLauncher.FilePane";

    private bool CanAccept(IDataObject data) =>
        Accepts?.Invoke(data) == true && (data.GetData(SourceFormat) as string) != (_remote ? "remote" : "local");

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanAccept(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!CanAccept(e.Data))
        {
            return;
        }

        // Lasciati su una cartella: dentro quella; altrimenti nella cartella aperta.
        var target = RowAt(e.OriginalSource) is { Entry.IsDirectory: true } row ? row.Entry.Path : CurrentPath;
        Dropped?.Invoke(e.Data, target);
    }
}
