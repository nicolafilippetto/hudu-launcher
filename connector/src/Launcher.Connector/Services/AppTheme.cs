using System.Windows;
using Microsoft.Win32;

namespace Launcher.Connector.Services;

/// <summary>Tema del Launcher scelto dal tecnico.</summary>
public enum ThemeChoice
{
    /// <summary>Come Windows (chiaro o scuro secondo le impostazioni di sistema).</summary>
    System,
    Light,
    Dark,
}

/// <summary>
/// Tema chiaro, scuro o come Windows: si applica a tutte le finestre (tema Fluent di WPF) e ai terminali, che
/// ricevono <see cref="Changed"/>. Con "come Windows" segue anche i cambi fatti mentre il Launcher è aperto.
/// </summary>
public static class AppTheme
{
    private static bool s_listening;

    /// <summary>Il tema effettivo è cambiato (scelta del tecnico o di Windows): i terminali aggiornano i colori.</summary>
    public static event Action? Changed;

    public static ThemeChoice Choice => Enum.TryParse<ThemeChoice>(ConnectorSettings.Theme, ignoreCase: true, out var choice) && Enum.IsDefined(choice)
        ? choice
        : ThemeChoice.System;

    /// <summary>True se il tema effettivo è scuro.</summary>
    public static bool IsDark => Choice switch
    {
        ThemeChoice.Dark => true,
        ThemeChoice.Light => false,
        _ => SystemIsDark(),
    };

    /// <summary>Applica il tema salvato (all'avvio e dopo le Impostazioni).</summary>
    public static void Apply()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        app.ThemeMode = Choice switch
        {
            ThemeChoice.Light => ThemeMode.Light,
            ThemeChoice.Dark => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        if (!s_listening)
        {
            s_listening = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }

        Changed?.Invoke();
    }

    /// <summary>Salva la scelta e la applica subito.</summary>
    public static void Save(ThemeChoice choice)
    {
        ConnectorSettings.Theme = choice == ThemeChoice.System ? null : choice.ToString();
        Log.Info("Tema: " + choice);
        Apply();
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && Choice == ThemeChoice.System)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
        }
    }

    private static bool SystemIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }
}
