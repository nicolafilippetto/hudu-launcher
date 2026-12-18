using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Core.Local;

namespace Launcher.Connector.Sessions;

/// <summary>Scelte dell'esportazione: con le password serve la frase (già controllata).</summary>
public sealed record ExportChoice(bool IncludePasswords, string? Passphrase);

/// <summary>Finestre dell'esportazione e dell'importazione delle connessioni locali.</summary>
public static class LocalExportDialogs
{
    /// <summary>Senza password o con le password cifrate da una frase (scritta due volte); null se si annulla.</summary>
    public static ExportChoice? AskExport(Window? owner, string what, int connections, int withPassword)
    {
        var window = NewWindow(owner, "Esporta connessioni", 460);
        var without = new RadioButton { Content = "Senza password", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
        var with = new RadioButton
        {
            Content = $"Con le password ({withPassword}), cifrate con una frase",
            IsEnabled = withPassword > 0,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var phrase = new PasswordBox { Margin = new Thickness(0, 4, 0, 0) };
        var again = new PasswordBox { Margin = new Thickness(0, 4, 0, 0) };
        var phrasePanel = new StackPanel { Margin = new Thickness(20, 6, 0, 0), Visibility = Visibility.Collapsed };
        phrasePanel.Children.Add(Label($"Frase (almeno {LocalConnectionExport.MinPassphrase} caratteri)"));
        phrasePanel.Children.Add(phrase);
        phrasePanel.Children.Add(Label("Ripeti la frase"));
        phrasePanel.Children.Add(again);
        phrasePanel.Children.Add(Hint("Tutto il file viene cifrato, anche nomi e indirizzi. Senza la frase non si apre e non si recupera: " +
                                      "comunicala a parte, mai insieme al file."));
        with.Checked += (_, _) =>
        {
            phrasePanel.Visibility = Visibility.Visible;
            phrase.Focus();
        };
        with.Unchecked += (_, _) => phrasePanel.Visibility = Visibility.Collapsed;

        var error = Error();
        ExportChoice? choice = null;
        var ok = new Button { Content = "Esporta…", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += (_, _) =>
        {
            if (with.IsChecked != true)
            {
                choice = new ExportChoice(false, null);
                window.DialogResult = true;
                return;
            }

            var message = LocalConnectionExport.CheckPassphrase(phrase.Password)
                ?? (phrase.Password != again.Password ? "Le due frasi non coincidono." : null);
            if (message is not null)
            {
                error.Text = message;
                error.Visibility = Visibility.Visible;
                phrase.Focus();
                return;
            }

            choice = new ExportChoice(true, phrase.Password);
            window.DialogResult = true;
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"{what}: {connections} connessioni.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(without);
        panel.Children.Add(Hint("Il file si legge con qualsiasi editor: nomi, indirizzi e utenti, niente password."));
        panel.Children.Add(with);
        panel.Children.Add(phrasePanel);
        panel.Children.Add(error);
        panel.Children.Add(Buttons(ok));
        window.Content = panel;
        window.ShowDialog();
        return choice;
    }

    /// <summary>Frase per aprire un file con password; null se si annulla.</summary>
    public static string? AskPassphrase(Window? owner, string file, string? error)
    {
        var window = NewWindow(owner, "File protetto", 420);
        var phrase = new PasswordBox { Margin = new Thickness(0, 8, 0, 6) };
        var message = Error();
        if (error is not null)
        {
            message.Text = error;
            message.Visibility = Visibility.Visible;
        }

        var ok = new Button { Content = "Apri", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += (_, _) =>
        {
            // Frase vuota: la finestra resta aperta (DialogResult = false la chiuderebbe come Annulla).
            if (phrase.Password.Length > 0)
            {
                window.DialogResult = true;
            }
            else
            {
                phrase.Focus();
            }
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = $"\"{file}\" contiene password ed è cifrato: scrivi la frase scelta all'esportazione.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(phrase);
        panel.Children.Add(message);
        panel.Children.Add(Buttons(ok));
        window.Content = panel;
        window.Loaded += (_, _) => phrase.Focus();
        return window.ShowDialog() == true ? phrase.Password : null;
    }

    private static Window NewWindow(Window? owner, string title, double width) => new()
    {
        Title = title,
        Width = width,
        SizeToContent = SizeToContent.Height,
        ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Owner = owner ?? Application.Current.MainWindow,
        ShowInTaskbar = false,
    };

    private static StackPanel Buttons(Button ok)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) });
        return buttons;
    }

    private static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 6, 0, 0) };

    private static TextBlock Hint(string text) => new() { Text = text, Opacity = 0.7, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 2, 0, 0) };

    private static TextBlock Error() => new()
    {
        Foreground = System.Windows.Media.Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 8, 0, 0),
    };
}
