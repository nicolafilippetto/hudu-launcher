using System.Windows.Controls;
using System.Windows.Input;

namespace Launcher.Connector.Sessions;

/// <summary>
/// Striscia delle schede. Il TabControl di WPF usa Home e Fine per andare alla prima e all'ultima scheda anche
/// quando il tasto arriva dal contenuto: WebView2 (terminale, pagine) gli passa i tasti che non scrivono
/// caratteri, e così Home e Fine non arrivavano mai alla sessione. Qui valgono solo sulle intestazioni.
/// </summary>
public sealed class SessionTabControl : TabControl
{
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Home or Key.End && e.OriginalSource is not TabItem)
        {
            return;
        }

        base.OnKeyDown(e);
    }
}
