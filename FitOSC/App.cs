using FitOSC.Services;
using FitOSC.Services.Configuration;
using FitOSC.Services.SteamVRDriver;
using FitOSC.Services.Treadmill;
using Photino.Blazor;
using Photino.NET;
using PhotinoX.App;
using Serilog;

namespace FitOSC;

internal static class App
{
    public static bool DisableVR { get; private set; }

    // Start, close and crash lines mark where each run begins and how it ended; a log that stops without a closing
    // line was ended from outside, such as by End task or a power loss.
    private static Serilog.ILogger Lifetime => Log.ForContext(typeof(App));

    public static void Run(string[] args, SingleInstance instance)
    {
        DisableVR = args.Contains("--no-vr", StringComparer.OrdinalIgnoreCase);

        try
        {
            var builder = PhotinoBlazorAppExtensions.CreateBuilder(new PhotinoAppOptions
            {
                Args = args,
                ContentRootPath = AppContext.BaseDirectory,
                WebRootPath = "wwwroot"
            });
            builder.Logging.RegisterLogger();
            builder.Services.RegisterServices();
            builder.RootComponents.Add<Main>("#app");
            var app = builder.Build();
            StartLifetimeLogging(app.Services, args);
            var configuration = app.Services.GetRequiredService<ConfigurationService>();
            var user = configuration.GetConfiguration().User;
            var window = app.MainWindow;
            window.SetTitle("FitOSC")
                .SetIconFile(Path.Combine(AppContext.BaseDirectory, "Assets", OperatingSystem.IsWindows() ? "icon.ico" : "icon.png"))
                .SetMediaAutoplayEnabled(true)
                .SetJavascriptClipboardAccessEnabled(true)
                .SetDevToolsEnabled(true)
                .SetContextMenuEnabled(false)
                .SetZoomEnabled(false)
                .RegisterCreatedHandler((_, _) => _ = ShowOnNextLaunchAsync(instance, window));
            new WindowLayout(window, configuration).Configure();
#if WINDOWS
            WindowsWindow.Configure(window, user.UseHardwareAcceleration);
#else
            if (!user.UseHardwareAcceleration)
                Environment.SetEnvironmentVariable("WEBKIT_DISABLE_COMPOSITING_MODE", "1");
#endif
            // Validate driver registrations before the first connection.
            _ = TreadmillDrivers.All;
            try
            {
                Task.Run(async () =>
                {
                    foreach (var service in app.Services.GetServices<IHostedService>())
                        await service.StartAsync(CancellationToken.None);
                }).GetAwaiter().GetResult();
                Environment.ExitCode = app.Run();
                Lifetime.Information("FitOSC is closing");
            }
            finally
            {
                Disconnect(app.Services);
            }
        }
        catch (Exception ex)
        {
            Lifetime.Fatal(ex, "FitOSC failed");
            Console.Error.WriteLine(ex);
#if WINDOWS
            WindowsWindow.ShowError(ex.ToString());
#endif
            Environment.ExitCode = 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }

        // Native VR polling and the host live for the process lifetime. Keep shutdown bounded.
        Environment.Exit(Environment.ExitCode);
    }

    private static async Task ShowOnNextLaunchAsync(SingleInstance instance, PhotinoWindow window)
    {
        try
        {
            await instance.ListenAsync(() => window.Invoke(() =>
            {
                if (window.WindowState == PhotinoWindowState.Minimized)
                    window.Restore();
                window.Activate();
                Lifetime.Information("FitOSC was launched again; showing this window");
            }));
        }
        catch (Exception ex)
        {
            Lifetime.Warning(ex, "Launching FitOSC again will no longer show this window");
        }
    }

    private static void StartLifetimeLogging(IServiceProvider services, string[] args)
    {
        var updates = services.GetRequiredService<UpdateService>();
        Lifetime.Information("FitOSC {Version} ({Channel} channel) starting as process {ProcessId} with arguments {Arguments}",
            updates.CurrentVersion, updates.InstalledChannel.ToString(), Environment.ProcessId, args);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Lifetime.Fatal(e.ExceptionObject as Exception, "FitOSC crashed");
            Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) => Lifetime.Error(e.Exception, "A background task failed unobserved");
    }

    private static void Disconnect(IServiceProvider services)
    {
        // A stalled treadmill link must not keep the app open.
        var treadmill = services.GetRequiredService<TreadmillManager>();
        try
        {
            Task.Run(treadmill.DisconnectAsync).Wait(TimeSpan.FromSeconds(3));
        }
        finally
        {
            services.GetRequiredService<SteamVRDriverService>().Shutdown();
        }
    }
}
