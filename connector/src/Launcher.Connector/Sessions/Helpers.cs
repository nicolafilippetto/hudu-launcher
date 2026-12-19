using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>Copia del testo selezionato nel terminale.</summary>
public static class ClipboardHelper
{
    public static void Copy(string value)
    {
        try
        {
            Clipboard.SetDataObject(value, copy: true);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            Log.Warn("Appunti non disponibili: " + ex.Message);
        }
    }
}

/// <summary>Finestra per chiedere un testo, con il controllo prima di confermare.</summary>
public static class TextPrompt
{
    /// <summary>Il testo scritto, o null se si annulla. <paramref name="validate"/> restituisce l'errore o null.</summary>
    public static string? Ask(Window? owner, string title, string message, string initial, Func<string, string?> validate)
    {
        owner ??= Application.Current.MainWindow;
        var window = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
        };
        var text = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 6) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.IndianRed, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
        var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 8, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 8, 0, 0) };
        ok.Click += (_, _) =>
        {
            if (validate(text.Text.Trim()) is { } message)
            {
                error.Text = message;
                error.Visibility = Visibility.Visible;
                text.Focus();
                return;
            }

            window.DialogResult = true;
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(text);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) =>
        {
            text.Focus();
            text.SelectAll();
        };

        return window.ShowDialog() == true ? text.Text.Trim() : null;
    }
}

/// <summary>Finestra per chiedere solo una password (sudo, passphrase): può restare vuota.</summary>
public static class PasswordPrompt
{
    /// <summary>La password scritta (anche vuota), o null se si annulla.</summary>
    public static string? Ask(Window? owner, string title, string message)
    {
        owner ??= Application.Current.MainWindow;
        var window = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
        };
        var password = new PasswordBox { Margin = new Thickness(0, 8, 0, 6) };
        var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 8, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 8, 0, 0) };
        ok.Click += (_, _) => window.DialogResult = true;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(password);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) => password.Focus();

        return window.ShowDialog() == true ? password.Password : null;
    }
}

/// <summary>Finestra per chiedere utente e password quando il portale non ha una credenziale.</summary>
public static class CredentialPrompt
{
    /// <param name="message">Frase sopra i campi; null per quella della credenziale mancante.</param>
    public static (string User, string Password)? Ask(string title, string? defaultUser, string? message = null)
    {
        var window = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            ShowInTaskbar = false,
        };
        var user = new TextBox { Text = defaultUser ?? "", Margin = new Thickness(0, 4, 0, 10) };
        var password = new PasswordBox { Margin = new Thickness(0, 4, 0, 14) };
        var ok = new Button { Content = "Connetti", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        ok.Click += (_, _) => window.DialogResult = true;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = message ?? "Nessuna credenziale associata nel portale. Inseriscila per questa connessione.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new TextBlock { Text = "Utente" });
        panel.Children.Add(user);
        panel.Children.Add(new TextBlock { Text = "Password" });
        panel.Children.Add(password);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) => (string.IsNullOrEmpty(user.Text) ? (Control)user : password).Focus();

        return window.ShowDialog() == true && !string.IsNullOrWhiteSpace(user.Text)
            ? (user.Text.Trim(), password.Password)
            : null;
    }
}
