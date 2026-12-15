using System.Diagnostics;
using FitOSC.Services;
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
        // Must run first: installs a downloaded update, and handles Setup's hooks, which exit before the app starts.
        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
        {
            // Registering the SteamVR driver at install means SteamVR loads it from its first start.
            var driver = new SteamVRDriverRegistration(NullLogger.Instance);
            velopack
                .OnAfterInstallFastCallback(_ => driver.Register())
                .OnBeforeUninstallFastCallback(_ => driver.Unregister());
        }
        else if (OperatingSystem.IsLinux())
            velopack.SetLocator(new AppImageLocator());
        velopack.Run();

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
