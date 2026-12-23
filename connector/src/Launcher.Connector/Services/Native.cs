using System.Diagnostics;
using System.Runtime.InteropServices;

// Le DLL di Windows si caricano solo da System32, mai dalla cartella dell'app o corrente (DLL hijacking).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Launcher.Connector.Services;

/// <summary>Funzioni di Windows per trovare, ridurre a icona e chiudere le finestre di RustDesk.</summary>
internal static partial class Native
{
    private const int SwShowMinNoActive = 7;
    private const uint WmClose = 0x0010;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    // DllImport: il marshalling dei delegate non è supportato da LibraryImport.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowText(IntPtr hwnd, [Out] char[] text, int maxCount);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hwnd, int command);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetKeyboardLayout(uint threadId);

    [LibraryImport("user32.dll", EntryPoint = "VkKeyScanExW")]
    private static partial short VkKeyScanEx(ushort character, IntPtr layout);

    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static partial uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);

    [LibraryImport("user32.dll")]
    private static unsafe partial int ToUnicodeEx(uint virtualKey, uint scanCode, byte* keyState, char* buffer, int bufferLength, uint flags, IntPtr layout);

    private const uint MapVirtualKeyToScanCode = 0;
    private const uint MapScanCodeToVirtualKey = 1;

    /// <summary>
    /// Tasti della tastiera fisica che producono il carattere con il layout in uso (lo stesso che
    /// il controllo RDP comunica al server); null se il layout non ha un tasto per quel carattere.
    /// </summary>
    public static IReadOnlyList<Launcher.Connector.Core.KeyStroke>? StrokesFor(Launcher.Connector.Core.TypedKey key)
    {
        var layout = GetKeyboardLayout(0);
        uint virtualKey;
        bool shift = false, ctrl = false, alt = false;
        if (key.IsVirtual)
        {
            virtualKey = key.VirtualKey;
        }
        else
        {
            var scan = VkKeyScanEx(key.Character, layout);
            if (scan == -1)
            {
                return null;
            }

            virtualKey = (uint)(scan & 0xFF);
            var state = (scan >> 8) & 0xFF;
            shift = (state & 1) != 0;
            ctrl = (state & 2) != 0;
            alt = (state & 4) != 0;

            if (Launcher.Connector.Core.KeyStrokes.IsKeypad(virtualKey)
                && Launcher.Connector.Core.KeyStrokes.FindMainKey(key.Character, (code, withShift) => CharacterOf(code, withShift, layout)) is { } main)
            {
                return Launcher.Connector.Core.KeyStrokes.Key(main.ScanCode, main.Shift);
            }
        }

        var scanCode = MapVirtualKeyEx(virtualKey, MapVirtualKeyToScanCode, layout);
        return scanCode is 0 or > 0x7F ? null : Launcher.Connector.Core.KeyStrokes.Key((int)scanCode, shift, ctrl, alt);
    }

    /// <summary>Carattere che il layout scrive con un tasto, da solo o con Maiusc; null se nessuno (o un accento da comporre).</summary>
    private static unsafe char? CharacterOf(int scanCode, bool shift, IntPtr layout)
    {
        const int vkShift = 0x10;
        const uint keepKeyboardState = 1 << 2;
        var virtualKey = MapVirtualKeyEx((uint)scanCode, MapScanCodeToVirtualKey, layout);
        if (virtualKey == 0)
        {
            return null;
        }

        var state = stackalloc byte[256];
        new Span<byte>(state, 256).Clear();
        state[vkShift] = shift ? (byte)0x80 : (byte)0;
        var buffer = stackalloc char[4];
        return ToUnicodeEx(virtualKey, (uint)scanCode, state, buffer, 4, keepKeyboardState, layout) == 1 ? buffer[0] : null;
    }

    /// <summary>Finestre visibili dei processi indicati il cui titolo contiene il testo dato.</summary>
    public static List<IntPtr> FindWindows(IReadOnlySet<int> processIds, string titleContains)
    {
        var result = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            if (!processIds.Contains((int)pid))
            {
                return true;
            }

            var buffer = new char[512];
            var length = GetWindowText(hwnd, buffer, buffer.Length);
            if (length > 0 && new string(buffer, 0, length).Contains(titleContains, StringComparison.Ordinal))
            {
                result.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>Titoli di tutte le finestre principali dei processi indicati (per il registro), con "[nascosta]" per quelle non visibili.</summary>
    public static List<string> WindowTitles(IReadOnlySet<int> processIds)
    {
        var result = new List<string>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (processIds.Contains((int)pid))
            {
                var buffer = new char[512];
                var length = GetWindowText(hwnd, buffer, buffer.Length);
                if (length > 0)
                {
                    result.Add(new string(buffer, 0, length) + (IsWindowVisible(hwnd) ? "" : " [nascosta]"));
                }
            }

            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static void Minimize(IntPtr hwnd) => ShowWindow(hwnd, SwShowMinNoActive);

    public static void Close(IntPtr hwnd) => PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

    public static HashSet<int> ProcessIds(string processName) =>
        Process.GetProcessesByName(processName).Select(p =>
        {
            using (p)
            {
                return p.Id;
            }
        }).ToHashSet();
}
