using System.Runtime.InteropServices;
using FitOSC.Services.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FitOSC.Services.Diagnostics;

/// <summary>
/// Sends diagnostics from a terminal with <c>FitOSC.exe --send-diagnostics</c> and prints the code, for when the
/// window can't be opened. It sends the same bundle as the Send diagnostics card and never opens the window.
/// </summary>
public static class DiagnosticsCommand
{
    public const string Flag = "--send-diagnostics";

    private const int AttachParentProcess = -1;

    /// <summary>Sends a bundle and returns the process exit code: 0 when sent, 1 when not.</summary>
    public static int Run()
    {
        // FitOSC is a window app, so it has no console of its own: write to the terminal it was started from,
        // unless its output is already piped or redirected.
        if (Console.IsOutputRedirected is false || Console.IsErrorRedirected is false)
            AttachConsole(AttachParentProcess);

        // Nothing is written to FitOSC's log: a second process writing to it would start a new log file, which
        // would then be sent as the latest log.
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance);
        var diagnostics = new DiagnosticsService(NullLogger<DiagnosticsService>.Instance, configService,
            new UpdateService(configService, NullLogger<UpdateService>.Instance));

        // ASCII, because the terminal may not use a code page with an ellipsis.
        Console.WriteLine("Uploading...");
        diagnostics.SendAsync().GetAwaiter().GetResult();

        if (diagnostics.Receipt is { } receipt)
        {
            var format = new DateTimeFormatService(configService);
            var expires = receipt.ExpiresAt.LocalDateTime;
            Console.WriteLine($"Code {receipt.Code}");
            Console.WriteLine($"Expires {format.Date(expires)} {format.Time(expires)}");
            return 0;
        }

        Console.Error.WriteLine((diagnostics.LastFailure ?? DiagnosticsFailure.Failed).Message());
        return 1;
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
