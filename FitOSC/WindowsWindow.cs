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

    // Photino's Windows size includes decorations; GTK's size is the content area.
    private static void SetContentSize(PhotinoWindow window)
    {
        var handle = window.WindowHandle;
        if (!GetWindowRect(handle, out var outer) || !GetClientRect(handle, out var client))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var dpi = GetDpiForWindow(handle);
        if (dpi == 0)
            throw new InvalidOperationException("Cannot determine the FitOSC window DPI.");

        var contentWidth = (int)Math.Round(window.Width * dpi / 96.0);
        var contentHeight = (int)Math.Round(window.Height * dpi / 96.0);
        window.SetSize(
            contentWidth + outer.Right - outer.Left - (client.Right - client.Left),
            contentHeight + outer.Bottom - outer.Top - (client.Bottom - client.Top));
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
#endif
