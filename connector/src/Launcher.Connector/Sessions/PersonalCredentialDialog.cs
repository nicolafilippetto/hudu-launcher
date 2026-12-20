using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Core;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Dati scritti dal tecnico. Password null = lascia quella attuale; OtpSecret null = lascia il segreto attuale
/// (salvo <see cref="RemoveOtp"/>).
/// </summary>
public sealed record PersonalInput(string? Username, string? Password, string? OtpSecret, bool RemoveOtp);

/// <summary>
/// Utente, password e segreto OTP di una credenziale personale. Si scrivono solo qui, nel Launcher: non
/// passano mai dal browser né dal portale.
/// </summary>
public static class PersonalCredentialDialog
{
    public static PersonalInput? Show(Window owner, PersonalTicketInfo info)
    {
        var window = new Window
        {
            Title = info.Saved ? "Cambia credenziale personale" : "Salva credenziale personale",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner.IsVisible ? owner : null,
            ShowInTaskbar = !owner.IsVisible,
            Topmost = !owner.IsVisible,
        };

        var username = new TextBox { Text = info.Username ?? "", Margin = new Thickness(0, 4, 0, 10) };
        var password = new PasswordBox { Margin = new Thickness(0, 4, 0, 0) };
        var passwordText = new TextBox { Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        var showPassword = new CheckBox { Content = "Mostra", Margin = new Thickness(0, 4, 0, 10) };
        showPassword.Checked += (_, _) =>
        {
            passwordText.Text = password.Password;
            password.Visibility = Visibility.Collapsed;
            passwordText.Visibility = Visibility.Visible;
        };
        showPassword.Unchecked += (_, _) =>
        {
            password.Password = passwordText.Text;
            passwordText.Visibility = Visibility.Collapsed;
            password.Visibility = Visibility.Visible;
        };
        // Il segreto OTP vale quanto la password (genera i codici per sempre): nascosto come lei, con "Mostra".
        var otp = new PasswordBox { Margin = new Thickness(0, 4, 0, 0) };
        var otpVisible = new TextBox { Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        var showOtp = new CheckBox { Content = "Mostra", Margin = new Thickness(0, 4, 0, 0) };
        string OtpValue() => showOtp.IsChecked == true ? otpVisible.Text : otp.Password;
        var otpPreview = new TextBlock { Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        var removeOtp = new CheckBox { Content = "Togli il codice OTP salvato", Visibility = info.HasOtp ? Visibility.Visible : Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        void UpdateOtpPreview()
        {
            var value = OtpValue();
            var code = Totp.Compute(value, DateTimeOffset.UtcNow);
            otpPreview.Text = value.Trim().Length == 0
                ? (info.HasOtp ? "Vuoto: resta il segreto OTP già salvato." : "Facoltativo: il segreto (base32) o l'indirizzo otpauth:// del QR code.")
                : code is { } c ? $"Codice attuale: {c.Code} (controlla che sia uguale a quello della tua app)" : "Segreto non valido: serve il testo base32 o l'indirizzo otpauth://.";
        }
        otp.PasswordChanged += (_, _) => UpdateOtpPreview();
        otpVisible.TextChanged += (_, _) => UpdateOtpPreview();
        showOtp.Checked += (_, _) =>
        {
            otpVisible.Text = otp.Password;
            otp.Visibility = Visibility.Collapsed;
            otpVisible.Visibility = Visibility.Visible;
        };
        showOtp.Unchecked += (_, _) =>
        {
            otp.Password = otpVisible.Text;
            otpVisible.Text = "";
            otpVisible.Visibility = Visibility.Collapsed;
            otp.Visibility = Visibility.Visible;
        };
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        var save = new Button { Content = "Salva nel Launcher", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };

        PersonalInput? result = null;
        save.Click += (_, _) =>
        {
            var secret = showPassword.IsChecked == true ? passwordText.Text : password.Password;
            var otpText = OtpValue().Trim();
            if (!info.Saved && secret.Length == 0)
            {
                error.Text = "Scrivi la password.";
            }
            else if (otpText.Length > 0 && !Totp.IsValid(otpText))
            {
                error.Text = "Il segreto OTP non è valido.";
            }
            else
            {
                result = new PersonalInput(
                    string.IsNullOrWhiteSpace(username.Text) ? null : username.Text.Trim(),
                    secret.Length == 0 ? null : secret,
                    otpText.Length == 0 ? null : otpText,
                    removeOtp.IsChecked == true);
                window.DialogResult = true;
                return;
            }

            error.Visibility = Visibility.Visible;
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = info.Name, FontWeight = FontWeights.SemiBold, FontSize = 16, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = (info.Companies.Count > 0 ? "Clienti: " + string.Join(", ", info.Companies) + "\n" : "")
                   + "Restano cifrate solo su questo PC: il portale conosce solo il nome utente.",
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 14),
        });
        panel.Children.Add(new TextBlock { Text = "Nome utente", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(username);
        panel.Children.Add(new TextBlock { Text = info.Saved ? "Password (vuota = lascia quella attuale)" : "Password", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(password);
        panel.Children.Add(passwordText);
        panel.Children.Add(showPassword);
        panel.Children.Add(new TextBlock { Text = "Codice OTP (2FA)", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(otp);
        panel.Children.Add(otpVisible);
        panel.Children.Add(showOtp);
        panel.Children.Add(otpPreview);
        panel.Children.Add(removeOtp);
        panel.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) =>
        {
            otp.Password = "";
            otpPreview.Text = info.HasOtp ? "Vuoto: resta il segreto OTP già salvato." : "Facoltativo: il segreto (base32) o l'indirizzo otpauth:// del QR code.";
            if (username.Text.Length == 0)
            {
                username.Focus();
            }
            else
            {
                password.Focus();
            }
        };

        return window.ShowDialog() == true ? result : null;
    }
}
