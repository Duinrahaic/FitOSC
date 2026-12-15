using System.Diagnostics;
using FitOSC.Services.Diagnostics;
using FitOSC.Services.SteamVRDriver;
using Microsoft.Extensions.Logging.Abstractions;
using Velopack;

namespace FitOSC;

internal class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run first: handles Setup's install, update and uninstall hooks, which exit before the app starts.
        // Registering the SteamVR driver at install means SteamVR loads it from its first start.
        if (OperatingSystem.IsWindows())
        {
            var driver = new SteamVRDriverRegistration(NullLogger.Instance);
            VelopackApp.Build()
                .OnAfterInstallFastCallback(_ => driver.Register())
                .OnBeforeUninstallFastCallback(_ => driver.Unregister())
                .Run();
        }

        // Runs alongside an open FitOSC too, since it only reads FitOSC's files.
        if (args.Contains(DiagnosticsCommand.Flag, StringComparer.OrdinalIgnoreCase))
        {
            Environment.ExitCode = DiagnosticsCommand.Run();
            return;
        }

        using var globalMutex = new Mutex(true, OperatingSystem.IsWindows() ? @"Local\FitOSC.exe" : "FitOSC", out var mutexSuccess);
        if (!mutexSuccess)
        {
            Debug.Print("App is already running. Quitting...");
            return;
        }

        App.Run(args);
    }
}
