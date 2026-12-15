using FitOSC.Models;
using FitOSC.Services;
using FitOSC.Services.Configuration;
using FitOSC.Services.Debug;
using FitOSC.Services.Diagnostics;
using FitOSC.Services.History;
using FitOSC.Services.Logger;
using FitOSC.Services.OSC;
using FitOSC.Services.State;
using FitOSC.Services.SteamVRDriver;
using FitOSC.Services.Treadmill;
using FitOSC.Services.Midi;
using FitOSC.Services.Pulsoid;
using FitOSC.Services.VRChat;
using FitOSC.Services.WebSocket;
using FitOSC.Utilities.BLE;
using Serilog;
using Valve.VR;

namespace FitOSC.Services;

public static class ServiceExtensions
{
    public static IServiceCollection RegisterServices(this IServiceCollection services)
    {
        services.AddSingleton<ConfigurationService>();
        services.AddSingleton<DateTimeFormatService>();
        services.AddSingleton<BluetoothClientFactory>();
        services.AddSingleton<TreadmillManager>();
        services.AddSingleton<IOscService, OscService>();
        services.AddSingleton<AppStateService>();

        // Register OpenVRService as both singleton (for injection) and hosted service (for auto-start)
        services.AddSingleton<SteamVRDriverService>();
        if (OperatingSystem.IsWindows())
            services.AddHostedService(sp => sp.GetRequiredService<SteamVRDriverService>());
        services.AddSingleton<OpenVRService>();
        services.AddHostedService(sp => sp.GetRequiredService<OpenVRService>());

        // Register VRChatLocomotionService as both singleton (for injection) and hosted service (for auto-start)
        services.AddSingleton<VRChatLocomotionService>();
        services.AddHostedService(sp => sp.GetRequiredService<VRChatLocomotionService>());

        // Register VRChatParameterHandlerService as both singleton (for injection) and hosted service (for auto-start)
        services.AddSingleton<VRChatParameterHandlerService>();
        services.AddHostedService(sp => sp.GetRequiredService<VRChatParameterHandlerService>());

        services.AddSingleton<DebugConsoleService>();
        services.AddSingleton<OnboardingService>();

        // Register HistoryService as both singleton (for injection) and hosted service (for auto-start)
        services.AddSingleton<HistoryService>();
        services.AddHostedService(sp => sp.GetRequiredService<HistoryService>());

        // Register WebSocketService for telemetry broadcasting
        services.AddSingleton<WebSocketService>();
        services.AddHostedService(sp => sp.GetRequiredService<WebSocketService>());

        // Register PulsoidService for heart rate monitoring
        services.AddSingleton<PulsoidService>();
        services.AddHostedService(sp => sp.GetRequiredService<PulsoidService>());

        // Register MidiService for telemetry output
        services.AddSingleton<MidiService>();
        services.AddHostedService(sp => sp.GetRequiredService<MidiService>());

        // Checks for, downloads and installs app updates
        services.AddSingleton<UpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());

        // Sends a scrubbed diagnostics bundle to the developer and returns its pickup code
        services.AddSingleton<DiagnosticsService>();

        return services;
    }

    public static ILoggingBuilder RegisterLogger(this ILoggingBuilder builder)
    {
        var console = new WebViewSink();
        builder.Services.AddSingleton(console);
        var logConfig = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Information)
            .Enrich.FromLogContext()
#if DEBUG
            .WriteTo.Console()
#endif
            .WriteTo.Sink(console)
            // A daily file a user can send when reporting a problem; the last week is kept.
            .WriteTo.Async(a => a.File(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FitOSC", "logs", "fitosc-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:HH:mm:ss.fff} {Level:u3} [{SourceContext}] {Message:lj}{NewLine}{Exception}"));

        Log.Logger = logConfig.CreateLogger();
        builder
            .ClearProviders()
            .AddSerilog(dispose: true);
        return builder;
    }

}
