using System.Threading.Channels;
using Serilog.Core;
using Serilog.Events;

namespace FitOSC.Services.Logger;

public sealed class WebViewSink : ILogEventSink
{
    // Bound startup and stalled-renderer logs without retaining full events or the native window.
    private readonly Channel<(string Level, string Line)> _lines =
        Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(500)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });

    public ChannelReader<(string Level, string Line)> Lines => _lines.Reader;

    public void Emit(LogEvent logEvent)
    {
        var level = logEvent.Level switch
        {
            LogEventLevel.Verbose or LogEventLevel.Debug => "debug",
            LogEventLevel.Information => "info",
            LogEventLevel.Warning => "warn",
            LogEventLevel.Error or LogEventLevel.Fatal => "error",
            _ => "log"
        };

        var message = logEvent.RenderMessage();
        if (logEvent.Exception is not null)
            message += $" | Exception: {logEvent.Exception}";

        var source = "General";
        if (logEvent.Properties.TryGetValue("SourceContext", out var context))
        {
            var fullName = context.ToString().Trim('"');
            source = fullName[(fullName.LastIndexOf('.') + 1)..];
        }

        _lines.Writer.TryWrite((level, $"{logEvent.Timestamp:HH:mm:ss.fff} [{source}] {message}"));
    }
}
