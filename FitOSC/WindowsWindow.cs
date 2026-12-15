#if WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using Photino.NET;

namespace FitOSC;

internal static class WindowsWindow
{
    public static void Configure(PhotinoWindow window, bool hardwareAcceleration)
    {
        window.SetStatusBarEnabled(false)
            .SetBrowserAcceleratorKeysEnabled(true)
            .SetGeneralAutofillEnabled(false)
            .SetPasswordAutosaveEnabled(false)
            .SetUserDataFolder(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FitOSC", "WebView2"))
            .RegisterCreatedHandler((_, _) => SetContentSize(window));
        if (!hardwareAcceleration)
            window.SetBrowserControlInitParameters("--disable-gpu --disable-gpu-compositing");
    }

    public static void ShowError(string message) => MessageBoxW(IntPtr.Zero, message, "FitOSC Fatal Error", 0x10);

    public static void AllowOthersToTakeFocus()
    {
        const uint anyProcess = 0xFFFFFFFF;
        AllowSetForegroundWindow(anyProcess);
    }

    // Photino's Windows size includes decorations; GTK's size is the content area.
    private static void SetContentSize(PhotinoWindow window)
    {
        var handle = window.WindowHandle;
        if (!GetWindowRect(handle, out var outer) || !GetClientRect(handle, out var client))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var dpi = GetDpiForWindow(handle);
        if (dpi == 0)
            throw new InvalidOperationException("Cannot determine the FitOSC window DPI.");

        // PhotinoX uses logical units. Only the Win32 frame measurements are in physical pixels.
        var content = window.Size;
        var toLogical = 96.0 / dpi;
        var frameWidth = (outer.Right - outer.Left) - (client.Right - client.Left);
        var frameHeight = (outer.Bottom - outer.Top) - (client.Bottom - client.Top);
        window.SetSize(
            content.Width + (int)Math.Round(frameWidth * toLogical),
            content.Height + (int)Math.Round(frameHeight * toLogical));

        const int useImmersiveDarkMode = 20;
        int enabled = 1;
        DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref enabled, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
#endif
