using System.Windows;
using System.Windows.Controls;
using Launcher.Connector.Core;
using Launcher.Connector.Core.Ssh;
using Launcher.Connector.Services;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Chiavi SSH allegate in Hudu alla credenziale della connessione: con una sola chiave valida si usa quella,
/// con più chiavi il tecnico sceglie quale (o la sola password). Se una chiave è protetta, la passphrase è la
/// password della credenziale. Le chiavi restano solo in memoria, per la connessione.
/// </summary>
public static class PortalKeyChooser
{
    /// <summary>La connessione con la chiave scelta; null se il tecnico annulla.</summary>
    public static ConnectionInfo? Apply(Window? owner, ConnectionInfo info)
    {
        if (info.Credential is not { SshKeys: { Count: > 0 } portalKeys, SshKey: null } credential
            || !Core.Local.LocalConnection.SupportsKeys(info.Protocol))
        {
            return info;
        }

        var usable = new List<(PortalSshKey Key, SshKeyMaterial Material, SshKeyInfo Info)>();
        foreach (var key in portalKeys)
        {
            if (SshKeys.FromPortal(key.PrivateKey, credential.Password) is { } opened)
            {
                usable.Add((key, opened.Material, opened.Info));
            }
            else
            {
                Log.Warn($"Chiave SSH \"{key.Name}\" della credenziale di {info.Name} non apribile: si usa la password.");
            }
        }

        // Le chiavi in chiaro non servono oltre: resta solo quella scelta.
        var clean = credential with { SshKeys = null };
        if (usable.Count == 0)
        {
            return info with { Credential = clean };
        }

        var chosen = usable.Count == 1 ? 0 : Ask(owner, info, usable.Select(u => $"{u.Key.Name} — {u.Info.Display}").ToList(), credential.Password is { Length: > 0 });
        return chosen switch
        {
            null => null,
            < 0 => info with { Credential = clean },
            { } index => info with { Credential = clean with { SshKey = new SshKeyCredential(SshKeySource.Stored, usable[index].Material) } },
        };
    }

    /// <summary>Indice della chiave scelta, -1 per la sola password, null se si annulla.</summary>
    private static int? Ask(Window? owner, ConnectionInfo info, IReadOnlyList<string> labels, bool hasPassword)
    {
        var window = new Window
        {
            Title = "Chiave SSH",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner ?? Application.Current.MainWindow,
            ShowInTaskbar = false,
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Più chiavi SSH nella credenziale", FontSize = 16, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = $"In Hudu la credenziale di {info.Name} ha più file di chiave. Scegli quale usare per entrare.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
            Margin = new Thickness(0, 6, 0, 8),
        });
        var options = new List<RadioButton>();
        foreach (var label in labels)
        {
            var option = new RadioButton { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 4, 0, 0), IsChecked = options.Count == 0 };
            options.Add(option);
            panel.Children.Add(option);
        }

        var password = new RadioButton { Content = "Nessuna chiave: solo la password", Margin = new Thickness(0, 8, 0, 0), IsEnabled = hasPassword };
        panel.Children.Add(password);
        var ok = new Button { Content = "Connetti", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        ok.Click += (_, _) => window.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;
        if (window.ShowDialog() != true)
        {
            return null;
        }

        return password.IsChecked == true ? -1 : Math.Max(0, options.FindIndex(o => o.IsChecked == true));
    }
}
