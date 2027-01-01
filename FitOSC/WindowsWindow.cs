#if WINDOWS
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Photino.NET;

namespace FitOSC;

internal static class WindowsWindow
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private const uint WmNcDestroy = 0x0082;
    private const uint WmSizing = 0x0214;

    private const int WmszLeft = 1;
    private const int WmszRight = 2;
    private const int WmszTop = 3;
    private const int WmszTopLeft = 4;
    private const int WmszTopRight = 5;
    private const int WmszBottom = 6;
    private const int WmszBottomLeft = 7;
    private const int WmszBottomRight = 8;

    private static readonly nuint AspectSubclassId = 0x4649544F; // "FITO"
    private static readonly SubclassProc AspectSubclassCallback = AspectRatioSubclassProc;
    private static readonly ConcurrentDictionary<IntPtr, AspectConstraints> Subclasses = new();

    internal readonly record struct WindowMetrics(int FrameHeightLogical, int ContentHeight);

    private readonly record struct AspectConstraints(
        int AspectWidth, int AspectHeight, int MinContentWidth, int MinContentHeight);

    public static void Configure(PhotinoWindow window, bool hardwareAcceleration)
    {
        window.SetStatusBarEnabled(false)
            .SetBrowserAcceleratorKeysEnabled(true)
            .SetGeneralAutofillEnabled(false)
            .SetPasswordAutosaveEnabled(false)
            .SetUserDataFolder(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FitOSC", "WebView2"));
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
    // Convert the Win32 frame and monitor work area into logical units, lock the content aspect ratio,
    // enforce a minimum size without an upper cap, and clamp startup geometry to fit the monitor.
    public static WindowMetrics ApplyStartupLayout(
        PhotinoWindow window,
        int aspectWidth,
        int aspectHeight,
        int minContentWidth,
        int minContentHeight,
        int preferredContentHeight)
    {
        var handle = window.WindowHandle;

        // Maximizing breaks the fixed content aspect ratio, so disable Maximize while keeping resize borders.
        DisableMaximizeBox(handle);

        if (!GetWindowRect(handle, out var outer) || !GetClientRect(handle, out var client))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var dpi = GetDpiForWindow(handle);
        if (dpi == 0)
            throw new InvalidOperationException("Cannot determine the FitOSC window DPI.");

        // PhotinoX uses logical units. Only the Win32 frame and monitor measurements are in physical pixels.
        var toLogical = 96.0 / dpi;
        var frameWidth = (outer.Right - outer.Left) - (client.Right - client.Left);
        var frameHeight = (outer.Bottom - outer.Top) - (client.Bottom - client.Top);
        var frameWidthLogical = (int)Math.Round(frameWidth * toLogical);
        var frameHeightLogical = (int)Math.Round(frameHeight * toLogical);

        int? availableContentWidth = null;
        int? availableContentHeight = null;
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var hasMonitor = GetMonitorInfoW(MonitorFromWindow(handle, MonitorDefaultToNearest), ref monitorInfo);
        if (hasMonitor)
        {
            var workWidthLogical = (int)Math.Floor((monitorInfo.Work.Right - monitorInfo.Work.Left) * toLogical);
            var workHeightLogical = (int)Math.Floor((monitorInfo.Work.Bottom - monitorInfo.Work.Top) * toLogical);
            availableContentWidth = workWidthLogical - frameWidthLogical;
            availableContentHeight = workHeightLogical - frameHeightLogical;
        }

        var contentHeight = WindowLayout.ClampStartupHeight(
            preferredContentHeight, availableContentWidth, availableContentHeight);
        var contentWidth = WindowLayout.ContentWidthForHeight(contentHeight);

        InstallAspectRatioLock(handle, new AspectConstraints(aspectWidth, aspectHeight, minContentWidth, minContentHeight));

        window.SetMinSize(minContentWidth + frameWidthLogical, minContentHeight + frameHeightLogical)
            .SetSize(contentWidth + frameWidthLogical, contentHeight + frameHeightLogical);

        if (hasMonitor)
            KeepInsideWorkArea(handle, monitorInfo.Work);

        const int useImmersiveDarkMode = 20;
        int enabled = 1;
        DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref enabled, sizeof(int));

        return new WindowMetrics(frameHeightLogical, contentHeight);
    }

    private static void InstallAspectRatioLock(IntPtr handle, AspectConstraints constraints)
    {
        Subclasses[handle] = constraints;
        if (!SetWindowSubclass(handle, AspectSubclassCallback, AspectSubclassId, nuint.Zero))
            Subclasses.TryRemove(handle, out _);
    }

    private static nint AspectRatioSubclassProc(
        IntPtr hwnd, uint msg, nuint wParam, nint lParam, nuint subclassId, nuint refData)
    {
        if (msg == WmSizing && Subclasses.TryGetValue(hwnd, out var constraints))
        {
            var rect = Marshal.PtrToStructure<Rect>(lParam);
            if (EnforceAspectRatio(hwnd, (int)wParam, constraints, ref rect))
            {
                Marshal.StructureToPtr(rect, lParam, fDeleteOld: false);
                return 1;
            }
        }
        else if (msg == WmNcDestroy)
        {
            RemoveWindowSubclass(hwnd, AspectSubclassCallback, subclassId);
            Subclasses.TryRemove(hwnd, out _);
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private static bool EnforceAspectRatio(
        IntPtr hwnd, int edge, AspectConstraints constraints, ref Rect rect)
    {
        if (!GetWindowRect(hwnd, out var curOuter) || !GetClientRect(hwnd, out var curClient))
            return false;

        var dpi = GetDpiForWindow(hwnd);
        var scale = (dpi == 0 ? 96.0 : dpi) / 96.0;
        var frameW = (curOuter.Right - curOuter.Left) - (curClient.Right - curClient.Left);
        var frameH = (curOuter.Bottom - curOuter.Top) - (curClient.Bottom - curClient.Top);
        var minContentW = (int)Math.Round(constraints.MinContentWidth * scale);
        var minContentH = (int)Math.Round(constraints.MinContentHeight * scale);

        var proposedW = (rect.Right - rect.Left) - frameW;
        var proposedH = (rect.Bottom - rect.Top) - frameH;

        double aw = constraints.AspectWidth;
        double ah = constraints.AspectHeight;
        int contentW;
        int contentH;

        switch (edge)
        {
            case WmszLeft:
            case WmszRight:
                contentW = Math.Max(minContentW, proposedW);
                contentH = (int)Math.Round(contentW * ah / aw);
                break;

            case WmszTop:
            case WmszBottom:
                contentH = Math.Max(minContentH, proposedH);
                contentW = (int)Math.Round(contentH * aw / ah);
                break;

            case WmszTopLeft:
            case WmszTopRight:
            case WmszBottomLeft:
            case WmszBottomRight:
                // Project the proposed content size onto the (aw, ah) diagonal so corner drags stay smooth in all directions.
                var unit = (proposedW * aw + proposedH * ah) / (aw * aw + ah * ah);
                var minUnit = Math.Max(minContentW / aw, minContentH / ah);
                unit = Math.Max(minUnit, unit);
                contentW = (int)Math.Round(unit * aw);
                contentH = (int)Math.Round(unit * ah);
                break;

            default:
                return false;
        }

        var outerW = contentW + frameW;
        var outerH = contentH + frameH;

        switch (edge)
        {
            case WmszLeft:
                rect.Left = rect.Right - outerW;
                rect.Bottom = rect.Top + outerH;
                break;
            case WmszRight:
                rect.Right = rect.Left + outerW;
                rect.Bottom = rect.Top + outerH;
                break;
            case WmszTop:
                rect.Top = rect.Bottom - outerH;
                rect.Right = rect.Left + outerW;
                break;
            case WmszBottom:
                rect.Bottom = rect.Top + outerH;
                rect.Right = rect.Left + outerW;
                break;
            case WmszTopLeft:
                rect.Left = rect.Right - outerW;
                rect.Top = rect.Bottom - outerH;
                break;
            case WmszTopRight:
                rect.Right = rect.Left + outerW;
                rect.Top = rect.Bottom - outerH;
                break;
            case WmszBottomLeft:
                rect.Left = rect.Right - outerW;
                rect.Bottom = rect.Top + outerH;
                break;
            case WmszBottomRight:
                rect.Right = rect.Left + outerW;
                rect.Bottom = rect.Top + outerH;
                break;
        }

        return true;
    }

    private static void DisableMaximizeBox(IntPtr handle)
    {
        const int gwlStyle = -16;
        const nint wsMaximizeBox = 0x00010000;
        var style = GetWindowLongPtrW(handle, gwlStyle);
        if ((style & wsMaximizeBox) == 0)
            return;

        SetWindowLongPtrW(handle, gwlStyle, style & ~wsMaximizeBox);
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private static void KeepInsideWorkArea(IntPtr handle, Rect work)
    {
        if (!GetWindowRect(handle, out var rect))
            return;

        var left = rect.Left;
        var top = rect.Top;

        if (rect.Right > work.Right)
            left -= rect.Right - work.Right;
        if (left < work.Left)
            left = work.Left;

        if (rect.Bottom > work.Bottom)
            top -= rect.Bottom - work.Bottom;
        if (top < work.Top)
            top = work.Top;

        if (left != rect.Left || top != rect.Top)
            SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private delegate nint SubclassProc(
        IntPtr hwnd, uint msg, nuint wParam, nint lParam, nuint subclassId, nuint refData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr hwnd, SubclassProc proc, nuint subclassId, nuint refData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hwnd, SubclassProc proc, nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(
        IntPtr hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(IntPtr window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(IntPtr window, int index, nint newValue);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
#endif
