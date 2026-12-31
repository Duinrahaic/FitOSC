#if !WINDOWS
using System.Runtime.InteropServices;
using Photino.NET;

namespace FitOSC;

internal static class LinuxWindow
{
    private const int GdkHintMinSize = 1 << 1;
    private const int GdkHintAspect = 1 << 4;

    // Applies GTK3 minimum-size and aspect-ratio geometry hints so X11 window managers enforce 7:8 during drags.
    // Wayland compositors may ignore GDK_HINT_ASPECT; WindowLayout enforces the ratio on resize events as a fallback.
    public static void ApplyAspectRatioHints(
        PhotinoWindow window, int aspectWidth, int aspectHeight, int minContentWidth, int minContentHeight)
    {
        var gtkWindow = window.WindowHandle;
        if (gtkWindow == IntPtr.Zero)
            return;

        var aspect = (double)aspectWidth / aspectHeight;
        var geometry = new GdkGeometry
        {
            MinWidth = minContentWidth,
            MinHeight = minContentHeight,
            MinAspect = aspect,
            MaxAspect = aspect
        };

        try
        {
            gtk_window_set_geometry_hints(gtkWindow, IntPtr.Zero, ref geometry, GdkHintMinSize | GdkHintAspect);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdkGeometry
    {
        public int MinWidth;
        public int MinHeight;
        public int MaxWidth;
        public int MaxHeight;
        public int BaseWidth;
        public int BaseHeight;
        public int WidthInc;
        public int HeightInc;
        public double MinAspect;
        public double MaxAspect;
        public int WinGravity;
    }

    [DllImport("libgtk-3.so.0", CallingConvention = CallingConvention.Cdecl)]
    private static extern void gtk_window_set_geometry_hints(
        IntPtr window, IntPtr geometryWidget, ref GdkGeometry geometry, int geomMask);
}
#endif
