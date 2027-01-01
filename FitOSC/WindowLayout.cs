using FitOSC.Services.Configuration;
using Photino.NET;

namespace FitOSC;

// Scales the dashboard proportionally (7:8) with a readable floor, no upper limit, and startup clamping to fit the monitor.
internal sealed class WindowLayout
{
    public const int BaseContentWidth = 700;
    public const int BaseContentHeight = 800;
    public const int MinContentWidth = 455;
    public const int MinContentHeight = 520;

    // GTK sizes exclude server-side window decorations; reserve room for a typical title bar when clamping on startup.
    private const int LinuxFrameHeightAllowance = 40;

    private readonly PhotinoWindow _window;
    private readonly ConfigurationService _configuration;
    private readonly int _preferredContentHeight;

    private bool _initialized;
    private int _frameHeightLogical = 0;
    private int _startupContentHeight;
    private int? _resizedContentHeight;
#if !WINDOWS
    private int _lastContentWidth;
    private int _lastContentHeight;
#endif

    public WindowLayout(PhotinoWindow window, ConfigurationService configuration)
    {
        _window = window;
        _configuration = configuration;
        _preferredContentHeight = Math.Max(
            MinContentHeight,
            configuration.GetConfiguration().User.WindowHeight ?? BaseContentHeight);
        _startupContentHeight = _preferredContentHeight;
#if !WINDOWS
        _lastContentWidth = ContentWidthForHeight(_preferredContentHeight);
        _lastContentHeight = _preferredContentHeight;
#endif
    }

    public static int ContentWidthForHeight(int contentHeight) =>
        (int)Math.Round(contentHeight * (double)BaseContentWidth / BaseContentHeight);

    public static int ContentHeightForWidth(int contentWidth) =>
        (int)Math.Round(contentWidth * (double)BaseContentHeight / BaseContentWidth);

    public static int ClampStartupHeight(
        int preferredHeight, int? maxFittingContentWidth, int? maxFittingContentHeight)
    {
        var height = Math.Max(MinContentHeight, preferredHeight);
        if (maxFittingContentHeight is int maxH)
            height = Math.Min(height, maxH);
        if (maxFittingContentWidth is int maxW)
            height = Math.Min(height, (int)Math.Floor(maxW * (double)BaseContentHeight / BaseContentWidth));
        return Math.Max(MinContentHeight, height);
    }

    internal static int ResolveAspectHeight(int width, int height, int previousWidth, int previousHeight)
    {
        var dw = Math.Abs(width - previousWidth);
        var dh = Math.Abs(height - previousHeight);

        int targetHeight;
        if (dw > 0 && dh == 0)
        {
            targetHeight = ContentHeightForWidth(Math.Max(MinContentWidth, width));
        }
        else if (dh > 0 && dw == 0)
        {
            targetHeight = Math.Max(MinContentHeight, height);
        }
        else
        {
            double aw = BaseContentWidth;
            double ah = BaseContentHeight;
            var unit = (width * aw + height * ah) / (aw * aw + ah * ah);
            targetHeight = (int)Math.Round(unit * ah);
        }

        return Math.Max(MinContentHeight, targetHeight);
    }

    public void Configure()
    {
        _window.SetSize(ContentWidthForHeight(_preferredContentHeight), _preferredContentHeight)
            .SetResizable(true)
            .RegisterCreatedHandler((_, _) => ApplyInitialLayout())
            .RegisterSizeChangedHandler((_, e) => OnSizeChanged(e))
            .RegisterClosingHandler((_, _) => SaveIfResized());
    }

    private void ApplyInitialLayout()
    {
#if WINDOWS
        var metrics = WindowsWindow.ApplyStartupLayout(
            _window,
            BaseContentWidth,
            BaseContentHeight,
            MinContentWidth,
            MinContentHeight,
            _preferredContentHeight);
        _frameHeightLogical = metrics.FrameHeightLogical;
        _startupContentHeight = metrics.ContentHeight;
#else
        var (maxW, maxH) = GetLinuxAvailableContentSize();
        _startupContentHeight = ClampStartupHeight(_preferredContentHeight, maxW, maxH);
        var startupWidth = ContentWidthForHeight(_startupContentHeight);
        _lastContentWidth = startupWidth;
        _lastContentHeight = _startupContentHeight;

        LinuxWindow.DisableMaximize(_window);
        _window.SetMinSize(MinContentWidth, MinContentHeight);
        LinuxWindow.ApplyAspectRatioHints(
            _window, BaseContentWidth, BaseContentHeight, MinContentWidth, MinContentHeight);

        if (_startupContentHeight != _preferredContentHeight)
            _window.SetSize(startupWidth, _startupContentHeight);
#endif
        _initialized = true;
    }

    private void OnSizeChanged(SizeChangedEventArgs e)
    {
        if (!_initialized || _window.WindowState != PhotinoWindowState.Normal)
            return;

        if (e.Height <= _frameHeightLogical)
            return;

#if !WINDOWS
        if (e.Width <= 0)
            return;

        // Enforce 7:8 even when a Wayland compositor or window manager ignores GTK's aspect-ratio geometry hints.
        var expectedWidth = ContentWidthForHeight(Math.Max(MinContentHeight, e.Height));
        if (e.Width < MinContentWidth || e.Height < MinContentHeight || Math.Abs(e.Width - expectedWidth) > 2)
        {
            var targetHeight = ResolveAspectHeight(e.Width, e.Height, _lastContentWidth, _lastContentHeight);
            var targetWidth = ContentWidthForHeight(targetHeight);
            _lastContentWidth = targetWidth;
            _lastContentHeight = targetHeight;
            RecordUserResize(targetHeight);
            if (targetWidth != e.Width || targetHeight != e.Height)
                _window.SetSize(targetWidth, targetHeight);
            return;
        }

        _lastContentWidth = e.Width;
        _lastContentHeight = e.Height;
#endif

        var contentHeight = Math.Max(MinContentHeight, e.Height - _frameHeightLogical);
        RecordUserResize(contentHeight);
    }

    private void RecordUserResize(int contentHeight)
    {
        // Ignore small rounding drift (such as moving across monitors with different DPIs) unless the user has resized.
        if (_resizedContentHeight is null && Math.Abs(contentHeight - _startupContentHeight) <= 2)
            return;

        _resizedContentHeight = contentHeight;
    }

    private void SaveIfResized()
    {
        if (_resizedContentHeight is not int height)
            return;

        var config = _configuration.GetConfiguration();
        if (config.User.WindowHeight == height)
            return;

        config.User.WindowHeight = height;
        _configuration.SaveConfiguration(config);
    }

#if !WINDOWS
    private (int? Width, int? Height) GetLinuxAvailableContentSize()
    {
        try
        {
            var work = _window.MainMonitor.WorkArea;
            var width = work.Width > 0 ? work.Width : (int?)null;
            var height = work.Height > 0 ? work.Height - LinuxFrameHeightAllowance : (int?)null;
            return (width, height);
        }
        catch
        {
            return (null, null);
        }
    }
#endif
}
