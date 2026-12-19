using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Core;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Impostazioni del Launcher: indirizzo del portale, tema, avvio all'accesso a Windows, cifratura delle
/// password delle connessioni locali, WinBox e tnsnames.ora.
/// </summary>
public static class SettingsDialog
{
    /// <summary>Mostra la finestra; restituisce true se è stato salvato qualcosa.</summary>
    public static bool Show(Window owner)
    {
        var fromPolicy = ConnectorSettings.PortalUrlFromPolicy;
        var window = new Window
        {
            Title = "Impostazioni",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
        };

        var url = new TextBox
        {
            Text = ConnectorSettings.PortalUrl ?? "https://",
            IsReadOnly = fromPolicy,
            Margin = new Thickness(0, 4, 0, 6),
        };
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var autoStartPolicy = ConnectorSettings.AutoStartPolicy;
        var autoStart = new CheckBox
        {
            Content = "Avvia con Windows, in background",
            IsChecked = AutoStart.IsWanted,
            IsEnabled = autoStartPolicy is null,
            Margin = new Thickness(0, 6, 0, 4),
        };
        // Password delle connessioni locali: con Windows (questo PC) o con la chiave del portale (tutti i PC).
        var showPasswords = ConnectorSettings.QuickConnectAllowed && ConnectorSettings.LocalPasswordsAllowed;
        var passwordsPolicy = ConnectorSettings.LocalPasswordsPortalFromPolicy;
        var windowsKey = new RadioButton
        {
            Content = "Cifrate con Windows: solo su questo PC",
            IsChecked = !ConnectorSettings.LocalPasswordsPortal,
            IsEnabled = !passwordsPolicy,
            Margin = new Thickness(0, 6, 0, 0),
        };
        // Senza portale in https la chiave non c'è: la scelta resterebbe solo sulla carta.
        var portalReady = ConnectionWorkflow.ConfiguredPortal is not null;
        var portalKey = new RadioButton
        {
            Content = "Cifrate con il portale: su tutti i tuoi PC",
            IsChecked = ConnectorSettings.LocalPasswordsPortal,
            IsEnabled = !passwordsPolicy && (portalReady || ConnectorSettings.LocalPasswordsPortal),
            Margin = new Thickness(0, 4, 0, 0),
        };
        var theme = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (choice, label) in new[] { (ThemeChoice.System, "Come Windows"), (ThemeChoice.Light, "Chiaro"), (ThemeChoice.Dark, "Scuro") })
        {
            theme.Items.Add(new ComboBoxItem { Content = label, Tag = choice });
        }

        theme.SelectedItem = theme.Items.Cast<ComboBoxItem>().First(i => (ThemeChoice)i.Tag == AppTheme.Choice);
        var save = new Button { Content = "Salva", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };

        save.Click += (_, _) =>
        {
            try
            {
                // Indirizzo lasciato vuoto: resta da proporre con il primo link del portale.
                var empty = ConnectorSettings.PortalUrl is null && url.Text.Trim() is "" or "https://" or "http://";
                if (!fromPolicy && !empty)
                {
                    var normalized = PortalClient.ValidatePortalUrl(url.Text).ToString().TrimEnd('/');
                    ConnectorSettings.SavePortalUrl(normalized);
                }

                if ((theme.SelectedItem as ComboBoxItem)?.Tag is ThemeChoice chosen && chosen != AppTheme.Choice)
                {
                    AppTheme.Save(chosen);
                }

                if (autoStartPolicy is null && autoStart.IsChecked != AutoStart.IsWanted)
                {
                    AutoStart.Choose(autoStart.IsChecked == true);
                }

                if (showPasswords && !passwordsPolicy && (portalKey.IsChecked == true) != ConnectorSettings.LocalPasswordsPortal)
                {
                    ConnectorSettings.LocalPasswordsPortal = portalKey.IsChecked == true;
                    Log.Info("Password delle connessioni locali: " + (portalKey.IsChecked == true ? "chiave del portale" : "Windows"));
                }

                window.DialogResult = true;
            }
            catch (PortalException)
            {
                error.Text = "Indirizzo non valido: deve iniziare con https://, ad esempio https://launcher.example.com.";
                error.Visibility = Visibility.Visible;
            }
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Indirizzo del portale", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(url);
        panel.Children.Add(new TextBlock
        {
            Text = fromPolicy
                ? "Impostato dall'amministratore."
                : "Lo stesso indirizzo che apri nel browser.",
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(error);
        panel.Children.Add(new TextBlock { Text = "Tema", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) });
        panel.Children.Add(theme);
        panel.Children.Add(autoStart);
        panel.Children.Add(new TextBlock
        {
            Text = autoStartPolicy is null
                ? "Le connessioni partono subito; per chiuderlo del tutto usa Esci dall'icona vicino all'orologio."
                : "Impostato dall'amministratore.",
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        if (showPasswords)
        {
            panel.Children.Add(new TextBlock { Text = "Password delle connessioni locali", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) });
            panel.Children.Add(windowsKey);
            panel.Children.Add(portalKey);
            panel.Children.Add(new TextBlock
            {
                Text = passwordsPolicy
                    ? "Impostato dall'amministratore."
                    : portalReady
                        ? "Vale per le password che salvi da adesso."
                        : "Per usare il portale, indica prima il suo indirizzo qui sopra.",
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        panel.Children.Add(PathRow(window, "WinBox (MikroTik)", () => ConnectorSettings.WinboxPath, ConnectorSettings.WinboxPathFromPolicy,
            Winbox.Browse, "Se manca, si chiede alla prima connessione WinBox."));
        panel.Children.Add(PathRow(window, "tnsnames.ora per le connessioni Oracle", () => ConnectorSettings.TnsNamesPath, ConnectorSettings.TnsNamesPathFromPolicy,
            OracleTnsNames.Browse, "Se manca, si chiede alla prima connessione Oracle."));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) =>
        {
            url.Focus();
            url.CaretIndex = url.Text.Length;
        };

        return window.ShowDialog() == true;
    }

    /// <summary>Percorso di un programma o file del tecnico, con "Sfoglia…" (si salva subito, se valido).</summary>
    private static StackPanel PathRow(Window window, string title, Func<string?> current, bool fromPolicy, Func<Window, string?> browse, string hint)
    {
        var row = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var path = new TextBox { Text = current() ?? "", IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center };
        var browseButton = new Button { Content = "Sfoglia…", Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(8, 0, 0, 0), IsEnabled = !fromPolicy };
        browseButton.Click += (_, _) =>
        {
            if (browse(window) is { } chosen)
            {
                path.Text = chosen;
            }
        };
        DockPanel.SetDock(browseButton, Dock.Right);
        line.Children.Add(browseButton);
        line.Children.Add(path);
        row.Children.Add(line);
        row.Children.Add(new TextBlock
        {
            Text = fromPolicy ? "Impostato dall'amministratore." : hint,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        return row;
    }
}
