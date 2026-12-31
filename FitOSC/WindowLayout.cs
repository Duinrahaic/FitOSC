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

    public WindowLayout(PhotinoWindow window, ConfigurationService configuration)
    {
        _window = window;
        _configuration = configuration;
        _preferredContentHeight = Math.Max(
            MinContentHeight,
            configuration.GetConfiguration().User.WindowHeight ?? BaseContentHeight);
        _startupContentHeight = _preferredContentHeight;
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
        _window.SetMinSize(MinContentWidth, MinContentHeight);
        if (_startupContentHeight != _preferredContentHeight)
            _window.SetSize(ContentWidthForHeight(_startupContentHeight), _startupContentHeight);
#endif
        _initialized = true;
    }

    private void OnSizeChanged(SizeChangedEventArgs e)
    {
        if (!_initialized || _window.WindowState != PhotinoWindowState.Normal)
            return;

        if (e.Height <= _frameHeightLogical)
            return;

        var contentHeight = Math.Max(MinContentHeight, e.Height - _frameHeightLogical);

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
