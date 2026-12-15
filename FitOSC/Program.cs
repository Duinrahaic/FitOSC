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
        var driver = new SteamVRDriverRegistration(NullLogger.Instance);
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => driver.Register())
            .OnBeforeUninstallFastCallback(_ => driver.Unregister())
            .Run();

        // Runs alongside an open FitOSC too, since it only reads FitOSC's files.
        if (args.Contains(DiagnosticsCommand.Flag, StringComparer.OrdinalIgnoreCase))
        {
            Environment.ExitCode = DiagnosticsCommand.Run();
            return;
        }

        var globalMutex = new Mutex(true, @"Local\FitOSC.exe", out var mutexSuccess);
        if (!mutexSuccess)
        {
            Debug.Print("App is already running. Quitting...");
            globalMutex.Close();
            return;
        }

        App.Run(args);
        globalMutex.Close();
    }
}