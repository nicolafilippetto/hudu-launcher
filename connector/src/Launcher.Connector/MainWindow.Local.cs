using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Local;
using Launcher.Connector.Core.Serial;
using Launcher.Connector.Services;
using Launcher.Connector.Sessions;

namespace Launcher.Connector;

/// <summary>Connessioni locali: pannello a sinistra delle schede e apertura delle connessioni salvate.</summary>
public partial class MainWindow
{
    private const double DefaultLocalPanelWidth = 280;
    private LocalConnectionStore? _local;
    private LocalConnectionsPanel? _localPanel;

    /// <summary>
    /// Con il criterio QuickConnect = 0 le connessioni senza portale sono spente: niente pannello e il file non
    /// si legge nemmeno.
    /// </summary>
    private void SetUpLocalConnections()
    {
        if (!ConnectorSettings.QuickConnectAllowed)
        {
            LocalPanelButton.Visibility = Visibility.Collapsed;
            return;
        }

        _local = new LocalConnectionStore(ConnectorSettings.LocalConnectionsFile, new LocalSecrets(new DpapiProtector(), _workflow, () => Handle));
        _local.Load();
        _local.Watch(Dispatcher);
        _localPanel = new LocalConnectionsPanel(_local, connection => _ = OpenLocalAsync(connection), new PortalSource(_workflow, () => Handle));
        LocalPanelHost.Content = _localPanel;

        // Prima volta: il pannello si vede solo se ci sono connessioni salvate, poi vale la scelta del tecnico.
        var visible = ConnectorSettings.LocalPanel switch
        {
            "1" => true,
            "0" => false,
            _ => _local.Book.Connections.Count > 0,
        };
        ShowLocalPanel(visible, remember: false);

        if (_local.Problem is { } problem)
        {
            Dispatcher.BeginInvoke(() => Dialogs.Show(this, "Connessioni locali", problem, DialogKind.Warning));
        }
    }

    private void OnToggleLocalPanel(object sender, RoutedEventArgs e) => ShowLocalPanel(LocalPanelHost.Visibility != Visibility.Visible);

    private void ShowLocalPanel(bool visible, bool remember = true)
    {
        if (_localPanel is null)
        {
            return;
        }

        LocalPanelHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        LocalSplitter.Visibility = LocalPanelHost.Visibility;
        LocalPanelColumn.MinWidth = visible ? 180 : 0;
        LocalPanelColumn.Width = visible ? new GridLength(SavedLocalPanelWidth()) : new GridLength(0);
        if (remember)
        {
            ConnectorSettings.LocalPanel = visible ? "1" : "0";
        }
    }

    private static double SavedLocalPanelWidth() =>
        double.TryParse(ConnectorSettings.LocalPanelWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out var width) && width is >= 180 and <= 600
            ? width
            : DefaultLocalPanelWidth;

    private void OnLocalSplitterDragged(object sender, DragCompletedEventArgs e)
    {
        var width = Math.Clamp(LocalPanelColumn.ActualWidth, 180, 600);
        ConnectorSettings.LocalPanelWidth = width.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Apre una connessione salvata: password decifrata solo adesso (con la chiave del portale, se è stata
    /// salvata così), in memoria per la scheda.
    /// </summary>
    private async Task OpenLocalAsync(LocalConnection connection)
    {
        if (_local is null || !ConnectorSettings.QuickConnectAllowed)
        {
            return;
        }

        connection = WithCurrentSerialPort(connection);
        Core.ConnectionInfo info;
        string? problem;
        try
        {
            (info, problem) = await _local.ToConnectionInfoAsync(connection, CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            Dialogs.Show(this, "Connessione non valida", ex.Message, DialogKind.Warning);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mai un'apertura che fallisce in silenzio.
            Log.Error($"Connessione locale {connection.Name} non aperta", ex);
            Dialogs.Show(this, "Connessione non aperta", ex.Message, DialogKind.Warning);
            return;
        }

        if (problem is not null)
        {
            Log.Warn($"Connessione locale {connection.Name}: password salvata non decifrabile");
            Dialogs.Show(this, "Password non leggibile", problem + " Per adesso verrà chiesta al collegamento.", DialogKind.Warning);
        }

        if (!_local.ReadOnly)
        {
            try
            {
                _local.Update(book => book.Connection(connection.Id) is { } saved ? book.Save(saved with { LastUsedAt = DateTimeOffset.Now }) : book);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // Solo la data dell'ultimo uso: la connessione si apre lo stesso.
                Log.Warn("Ultimo uso non salvato: " + ex.Message);
            }
        }

        var tab = NewTab();
        _ = _workflow.RunLocalAsync(info, tab);
    }

    /// <summary>
    /// Seriale salvata: se Windows ha dato un'altra COM allo stesso adattatore (altra presa USB), si usa
    /// quella. Se l'adattatore non c'è, resta la porta salvata.
    /// </summary>
    private static LocalConnection WithCurrentSerialPort(LocalConnection connection)
    {
        if (connection.Serial is not { DeviceKey: { } key } serial)
        {
            return connection;
        }

        var match = SerialPortDiscovery.Discover().FirstOrDefault(p => string.Equals(p.DeviceKey, key, StringComparison.OrdinalIgnoreCase));
        if (match is null || string.Equals(match.Port, serial.Port, StringComparison.OrdinalIgnoreCase) || !SerialPorts.IsPortName(match.Port))
        {
            return connection;
        }

        Log.Info($"Connessione locale {connection.Name}: l'adattatore ora è su {match.Port} (era {serial.Port})");
        return connection with { Address = match.Port, Serial = serial with { Port = match.Port } };
    }
}
