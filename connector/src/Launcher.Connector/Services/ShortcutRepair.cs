using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using Launcher.Connector.Core;

namespace Launcher.Connector.Services;

/// <summary>
/// L'MSI di Velopack scrive nel commento dei collegamenti il nome di una proprietà
/// ("[MsiDesktopShortcutDescription]") invece del testo: la colonna Description della tabella
/// Shortcut non viene risolta da Windows Installer. Il Launcher corregge i propri collegamenti
/// sul desktop e nel menu Start, e tocca solo quelli che puntano al suo eseguibile e hanno quel
/// commento.
/// </summary>
public static partial class ShortcutRepair
{
    private const string Description = "Apri Hudu Launcher";

    [GeneratedRegex(@"^\[Msi\w*ShortcutDescription\]$", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    public static void Run()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return;
        // Il collegamento punta allo stub nella cartella dell'installazione (sopra "current").
        var stub = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(exe)) ?? "", Path.GetFileName(exe));

        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs })
        {
            try
            {
                var dir = Environment.GetFolderPath(folder);
                if (dir.Length == 0 || !Directory.Exists(dir))
                    continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.lnk"))
                    Fix(file, exe, stub);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidCastException)
            {
                Log.Warn($"Commento dei collegamenti non corretto: {ex.Message}");
            }
        }
    }

    private static void Fix(string file, string exe, string stub)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(file, 0);
            var buffer = new char[1024];
            link.GetDescription(buffer, buffer.Length);
            if (!Placeholder().IsMatch(Text(buffer)))
                return;
            link.GetPath(buffer, buffer.Length, IntPtr.Zero, 0x4 /* SLGP_RAWPATH */);
            var target = Environment.ExpandEnvironmentVariables(Text(buffer));
            if (!string.Equals(target, stub, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target, exe, StringComparison.OrdinalIgnoreCase))
                return;
            link.SetDescription(Description);
            ((IPersistFile)link).Save(file, true);
            Log.Info($"Commento del collegamento corretto: {Path.GetFileName(file)}");
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    private static string Text(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    /// <summary>IShellLinkW (shobjidl.h): l'ordine dei metodi è quello della vtable.</summary>
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] file, int size, IntPtr findData, uint flags);

        void GetIDList(out IntPtr list);

        void SetIDList(IntPtr list);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] name, int size);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] dir, int size);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] args, int size);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);

        void GetHotkey(out short hotkey);

        void SetHotkey(short hotkey);

        void GetShowCmd(out int showCmd);

        void SetShowCmd(int showCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] path, int size, out int index);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);

        void Resolve(IntPtr hwnd, uint flags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
