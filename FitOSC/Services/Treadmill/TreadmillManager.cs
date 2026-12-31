using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using FitOSC.Models;
using FitOSC.Services.Configuration;
using FitOSC.Services.State;
using FitOSC.Utilities;
using FitOSC.Utilities.BLE;
using FitOSC.Utilities.BLE.ESPHome;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// The outcome of checking an ESPHome relay: busy when a connect, scan or disconnect is running and it should be checked
/// again later; otherwise reachable, with its Wi-Fi signal in dBm when its firmware reports one.
/// </summary>
public sealed record RelayCheckResult(bool Busy, int? WifiRssi = null)
{
    public static readonly RelayCheckResult Later = new(true);
}

internal sealed class RelayInUseException()
    : InvalidOperationException("Disconnect the treadmill before scanning this ESPHome relay.");

/// <summary>
/// Manages treadmill services (FTMS and the vendor drivers)
/// and provides a unified interface for connecting and controlling treadmills.
/// </summary>
/// <remarks>
/// Uses dependency injection for logging and app state.
/// Keeps track of the currently active treadmill service.
/// SINGLE ENTRY POINT for all treadmill operations.
/// Each connection attempt gets a fresh Bluetooth client for the session's connection (this PC or an ESPHome relay),
/// owned by the driver instance it is given to.
/// </remarks>
public class TreadmillManager(ILoggerFactory loggerFactory, AppStateService appState,
    BluetoothClientFactory clientFactory, ConfigurationService configurationService)
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(30);

    // A first connect retries a few times within the connection timeout before it reports a failure.
    private const int ConnectAttempts = 3;
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromSeconds(1);

    // A Bluetooth stack that stalls while releasing a treadmill must not hold the session lock.
    private static readonly TimeSpan RetireTimeout = TimeSpan.FromSeconds(10);

    // A dropped treadmill usually comes back within seconds, so reconnecting starts at once and backs off only a little.
    private static readonly TimeSpan FirstReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(5);

    // A relay that cannot open a session or is stuck on an old link gets longer to recover between attempts.
    private static readonly TimeSpan MaxRelayReconnectDelay = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = loggerFactory.CreateLogger<TreadmillManager>();

    /// <summary>Serializes connect, reconnect and disconnect so only one session exists at a time.</summary>
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    /// <summary>
    /// The currently active treadmill service implementation.
    /// </summary>
    private ITreadmillService? _active = null;

    /// <summary>The Bluetooth client <see cref="_active"/> was created with; it is disposed along with the service.</summary>
    private BaseBluetoothClient? _activeClient;

    /// <summary>
    /// Cancelled when the active session ends, stopping any in-flight connect or reconnect. Never disposed, so it can be
    /// cancelled without the lock and its token read by late callbacks.
    /// </summary>
    private CancellationTokenSource? _session;

    // The treadmill the session is for, from its first attempt until it ends.
    private string? _sessionDevice;
    private TreadmillType _sessionType;
    private BluetoothConnectionSettings? _sessionConnection;

    private int _reconnecting;

    // Why the relay itself failed the last attempt, or null when it did not. Written under the session lock.
    private string? _relayFailure;

    // When the current connection came up, for logging how long it lasted before a drop.
    private long _connectedSince;

    // The last published status and signal level, so the log records changes rather than repeats.
    private (ConnectionStatus Status, string? Detail)? _loggedStatus;
    private SignalLevel _signalLevel;

    /// <summary>
    /// Why the last connect or scan failed, for the UI to show; null after one succeeds or a disconnect.
    /// </summary>
    public string? LastConnectionError { get; private set; }

    /// <summary>
    /// Connects to a treadmill by device name and type. Asking for the treadmill the session already has, connected or
    /// still connecting, changes nothing; any other treadmill replaces the session. A successful connect is saved as
    /// the treadmill to connect to next time.
    /// </summary>
    /// <param name="deviceName">The advertised BLE device name to connect to.</param>
    /// <param name="type">The treadmill type (default is FTMS).</param>
    /// <param name="connection">How to reach the treadmill; the saved connection when null.</param>
    /// <remarks>
    /// Runs on the thread pool, as <see cref="DisconnectAsync"/> does: a Bluetooth call that blocks its thread would
    /// otherwise freeze the window, and with it the connection timeout.
    /// </remarks>
    public Task ConnectAsync(string deviceName, TreadmillType type = TreadmillType.FTMS,
        BluetoothConnectionSettings? connection = null) => Task.Run(() => ConnectSessionAsync(deviceName, type, connection));

    private async Task ConnectSessionAsync(string deviceName, TreadmillType type, BluetoothConnectionSettings? connection)
    {
        BluetoothConnectionSettings settings;
        try
        {
            settings = ResolveConnection(connection);
        }
        catch (ArgumentException ex)
        {
            LastConnectionError = ex.Message;
            PublishStatus(ConnectionStatus.Error, ex.Message);
            return;
        }

        if (IsSessionFor(deviceName, type, settings))
            return;

        // Stop an in-flight connect or reconnect rather than waiting for it to finish.
        _session?.Cancel();
        await _sessionLock.WaitAsync();
        try
        {
            if (IsSessionFor(deviceName, type, settings))
                return;

            LastConnectionError = null;
            await EndSessionAsync();

            var driver = TreadmillDrivers.Find(type);
            if (driver == null)
            {
                _logger.LogError("No treadmill driver is registered for {Type}", type);
                LastConnectionError = $"No driver is available for {type}";
                PublishStatus(ConnectionStatus.Error, LastConnectionError);
                return;
            }

            var session = new CancellationTokenSource();
            _session = session;
            _sessionDevice = deviceName;
            _sessionType = type;
            _sessionConnection = settings;

            var started = Stopwatch.GetTimestamp();
            (ConnectionStatus Status, string? Reason) result;
            for (var attempt = 1; ; attempt++)
            {
                PublishStatus(ConnectionStatus.Connecting, attempt == 1
                    ? $"Connecting to {BaseBluetoothClient.Label(deviceName)}"
                    : $"Connecting to {BaseBluetoothClient.Label(deviceName)} (attempt {attempt} of {ConnectAttempts})");

                result = await TryConnectAsync(driver, deviceName, settings, session.Token);
                if (result.Status == ConnectionStatus.Connected || session.IsCancellationRequested ||
                    attempt == ConnectAttempts || Stopwatch.GetElapsedTime(started) >= ConnectionTimeout)
                    break;

                try
                {
                    await Task.Delay(ConnectRetryDelay, session.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            if (result.Status != ConnectionStatus.Connected)
            {
                // A session cancelled by another connect or a disconnect leaves the status to that call.
                if (session.IsCancellationRequested)
                {
                    LastConnectionError = $"Connecting to {BaseBluetoothClient.Label(deviceName)} was cancelled";
                    return;
                }

                await EndSessionAsync();
                LastConnectionError = result.Reason ?? $"Couldn't connect to {BaseBluetoothClient.Label(deviceName)}";
                PublishStatus(result.Status, result.Reason);
                return;
            }

            PublishStatus(ConnectionStatus.Connected, null, deviceName);
            SaveTreadmill(deviceName, type, settings);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private bool IsSessionFor(string deviceName, TreadmillType type, BluetoothConnectionSettings connection) =>
        _session is { IsCancellationRequested: false } && _sessionType == type && _sessionConnection == connection &&
        string.Equals(_sessionDevice?.Trim(), deviceName.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The given or saved connection, trimmed and validated; throws <see cref="ArgumentException"/> with a reason.</summary>
    private BluetoothConnectionSettings ResolveConnection(BluetoothConnectionSettings? connection)
    {
        var selected = connection ?? configurationService.GetConfiguration().Treadmill.Connection;
        var settings = selected with { Host = selected.Host.Trim(), EncryptionKey = selected.EncryptionKey.Trim() };
        settings.Validate();
        return settings;
    }

    /// <summary>Saves a treadmill that connected as the one to connect to next time.</summary>
    private void SaveTreadmill(string deviceName, TreadmillType type, BluetoothConnectionSettings connection)
    {
        var config = configurationService.GetConfiguration();
        config.Treadmill.Connection = connection with { };
        config.Treadmill.LastDeviceName = deviceName;
        config.Treadmill.TreadmillType = type;
        configurationService.SaveConfiguration(config);
    }

    /// <summary>Publishes the Bluetooth status with the connected device's name and a reason the user can read.</summary>
    private void PublishStatus(ConnectionStatus status, string? detail, string? deviceName = null)
    {
        if (status == ConnectionStatus.Connected)
            Interlocked.Exchange(ref _connectedSince, Stopwatch.GetTimestamp());
        if (_loggedStatus != (status, detail))
        {
            _loggedStatus = (status, detail);
            _logger.LogInformation("Treadmill connection {Status}{Detail}", status,
                status == ConnectionStatus.Connected ? $": {deviceName}" : detail == null ? "" : $": {detail}");
        }
        appState.SetConnectedDeviceName(deviceName);
        appState.PublishBluetoothStatus(status, detail);
    }

    /// <summary>
    /// Connects and initializes a fresh instance of the driver within <see cref="ConnectionTimeout"/>. On success it
    /// becomes the active service; on any failure it is disposed and the reason is returned. Callers hold the session lock.
    /// </summary>
    private async Task<(ConnectionStatus Status, string? Reason)> TryConnectAsync(TreadmillDriver driver, string deviceName,
        BluetoothConnectionSettings connection, CancellationToken session)
    {
        var client = clientFactory.Create(connection);
        ITreadmillService service;
        try
        {
            service = TreadmillDrivers.Create(driver, loggerFactory, appState, client);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not create the {Driver} driver", driver.Name);
            await client.DisposeAsync();
            return (ConnectionStatus.Error, $"The {driver.Name} driver could not start");
        }

        // Active before connecting so a drop during initialization is handled once the lock is free.
        _active = service;
        _activeClient = client;
        service.ConnectionLost += reason => OnConnectionLost(service, driver, deviceName, connection, session, reason);
        client.SignalChanged += () => OnSignalChanged(client, deviceName);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session);
        timeout.CancelAfter(ConnectionTimeout);

        var started = Stopwatch.GetTimestamp();
        (ConnectionStatus Status, string? Reason) result;
        _relayFailure = null;
        try
        {
            // Bounded here too, so a driver step that ignores the token cannot hold the session lock past the timeout.
            if (await service.ConnectAsync(deviceName, timeout.Token).WaitAsync(timeout.Token))
            {
                await service.RequestControlAsync().WaitAsync(timeout.Token);
                if (service.IsConnected)
                {
                    _logger.LogInformation("Attempt for {Device} connected in {Elapsed:F1} s", deviceName,
                        Stopwatch.GetElapsedTime(started).TotalSeconds);
                    return (ConnectionStatus.Connected, null);
                }

                _logger.LogWarning("{Device} set up but the link was already down", deviceName);
            }

            _logger.LogError("Treadmill {Device} did not finish connecting", deviceName);
            result = (ConnectionStatus.Disconnected, $"Couldn't find or set up {deviceName}");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!session.IsCancellationRequested)
                _logger.LogError("Connection timed out after {Timeout} seconds", ConnectionTimeout.TotalSeconds);
            result = session.IsCancellationRequested
                ? (ConnectionStatus.Disconnected, null)
                : (ConnectionStatus.Error, $"Timed out connecting to {BaseBluetoothClient.Label(deviceName)}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during treadmill connection");
            if (ex is ESPHomeConnectionException)
                _relayFailure = ex.Message;
            result = (ConnectionStatus.Error, $"Error connecting to {BaseBluetoothClient.Label(deviceName)}: {ex.Message}");
        }

        _logger.LogWarning("Attempt for {Device} failed after {Elapsed:F1} s: {Status} ({Reason})", deviceName,
            Stopwatch.GetElapsedTime(started).TotalSeconds, result.Status, result.Reason ?? "cancelled");
        await RetireActiveAsync();
        return result;
    }

    private void OnConnectionLost(ITreadmillService service, TreadmillDriver driver, string deviceName,
        BluetoothConnectionSettings connection, CancellationToken session, string reason)
    {
        if (session.IsCancellationRequested || service != _active || Interlocked.Exchange(ref _reconnecting, 1) == 1)
        {
            _logger.LogInformation("Ignoring a lost connection to {Device} from a retired or reconnecting session: {Reason}",
                deviceName, reason);
            return;
        }

        _ = ReconnectAsync(driver, deviceName, connection, session, reason);
    }

    /// <summary>Publishes the active treadmill's signal, logging when its level changes.</summary>
    private void OnSignalChanged(BaseBluetoothClient client, string deviceName)
    {
        if (client != _activeClient)
            return;

        var rssi = client.Rssi;
        var level = SignalStrength.Classify(SignalKind.Bluetooth, rssi);
        // A cleared reading is not logged: the drop that cleared it logs the last signal heard.
        if (level != _signalLevel)
        {
            _signalLevel = level;
            if (rssi is { } dbm)
                _logger.LogInformation("Signal from {Device} is {Level} ({Rssi} dBm)", BaseBluetoothClient.Label(deviceName),
                    level, dbm);
        }
        appState.PublishDeviceSignal(rssi);
    }

    /// <summary>
    /// Retires the dropped service and connects fresh instances of its driver, the first at once and then backing off
    /// up to <see cref="MaxReconnectDelay"/>, or <see cref="MaxRelayReconnectDelay"/> while the relay itself fails, until
    /// one succeeds or the session is ended by <see cref="DisconnectAsync"/> or a connect to another treadmill.
    /// </summary>
    private async Task ReconnectAsync(TreadmillDriver driver, string deviceName, BluetoothConnectionSettings connection,
        CancellationToken session, string reason)
    {
        try
        {
            var lostAt = Stopwatch.GetTimestamp();
            _logger.LogWarning("Lost connection to {Device} after {Uptime:F1} s connected: {Reason}; reconnecting", deviceName,
                Stopwatch.GetElapsedTime(Interlocked.Read(ref _connectedSince), lostAt).TotalSeconds, reason);
            await _sessionLock.WaitAsync(session);
            try
            {
                // Retire first so no late notification can republish the old reading. Connecting is published before
                // the idle reading so listeners such as history see a reconnect rather than a stopped treadmill.
                await RetireActiveAsync();
                PublishStatus(ConnectionStatus.Connecting, $"Lost {deviceName}; reconnecting");
                PublishIdleTreadmill();
            }
            finally
            {
                _sessionLock.Release();
            }

            var delay = TimeSpan.Zero;
            for (var attempt = 1; ; attempt++)
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, session);

                await _sessionLock.WaitAsync(session);
                try
                {
                    PublishStatus(ConnectionStatus.Connecting, $"Reconnecting to {deviceName} (attempt {attempt})");
                    if ((await TryConnectAsync(driver, deviceName, connection, session)).Status == ConnectionStatus.Connected)
                    {
                        // Losses are ignored while reconnecting, so re-check the link once they are handled again.
                        Interlocked.Exchange(ref _reconnecting, 0);
                        if (_active?.IsConnected == true)
                        {
                            PublishStatus(ConnectionStatus.Connected, null, deviceName);
                            _logger.LogInformation("Reconnected to {Device} after {Attempts} attempt(s) in {Elapsed:F1} s", deviceName,
                                attempt, Stopwatch.GetElapsedTime(lostAt).TotalSeconds);
                            return;
                        }

                        if (Interlocked.Exchange(ref _reconnecting, 1) == 1)
                            return; // A new loss started its own reconnect.
                        await RetireActiveAsync();
                    }
                }
                finally
                {
                    _sessionLock.Release();
                }

                var maxDelay = _relayFailure != null ? MaxRelayReconnectDelay : MaxReconnectDelay;
                delay = delay == TimeSpan.Zero
                    ? FirstReconnectDelay
                    : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            // The session was ended deliberately.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while reconnecting to {Device}", deviceName);
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    /// <summary>Ends the active session, if any, and clears everything it published. Callers hold the session lock.</summary>
    private async Task EndSessionAsync()
    {
        _session?.Cancel();
        _session = null;
        _sessionDevice = null;
        _sessionConnection = null;
        _relayFailure = null;
        Interlocked.Exchange(ref _reconnecting, 0);

        await RetireActiveAsync();
        PublishIdleTreadmill();
        appState.PublishTreadmillConfiguration(new TreadmillConfiguration());
    }

    /// <summary>Disconnects and disposes the active service; it publishes nothing afterwards. Callers hold the session lock.</summary>
    private async Task RetireActiveAsync()
    {
        var active = _active;
        _active = null;
        _activeClient = null;
        _signalLevel = SignalLevel.Unknown;
        appState.PublishDeviceSignal(null);
        if (active == null)
            return;

        try
        {
            await Task.Run(() => active.DisposeAsync().AsTask()).WaitAsync(RetireTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while disconnecting the treadmill");
        }
    }

    /// <summary>Replaces the last reading with an empty one so stale speed and state are not left on screen or in OSC.</summary>
    private void PublishIdleTreadmill()
    {
        appState.PublishTreadmillData(new TreadmillTelemetry());
        appState.PublishTreadmillState(TreadmillState.Stopped);
    }

    /// <summary>
    /// Starts the treadmill (begin workout).
    /// </summary>
    public async Task StartAsync()
    {
        if (Accepting(TreadmillCommands.Start, out var active, out _))
            await active.StartAsync();
    }

    /// <summary>
    /// Pauses the treadmill workout.
    /// </summary>
    public async Task PauseAsync()
    {
        if (Accepting(TreadmillCommands.Pause, out var active, out _))
            await active.PauseAsync();
    }

    /// <summary>
    /// Stops the treadmill workout.
    /// </summary>
    public async Task StopAsync()
    {
        if (Accepting(TreadmillCommands.Stop, out var active, out _))
            await active.StopAsync();
    }

    /// <summary>
    /// Sets treadmill speed, within the range the treadmill reported.
    /// </summary>
    /// <param name="speed">Speed in km/h.</param>
    public async Task SetSpeedAsync(decimal speed)
    {
        if (!Accepting(TreadmillCommands.Speed, out var active, out var configuration))
            return;

        var target = ClampToRange(speed, configuration.MinSpeed, configuration.MaxSpeed);
        _speedTarget.Set(ToIncrement(target, configuration.SpeedIncrement));
        await active.SetSpeedAsync(target);
    }

    /// <summary>
    /// Moves speed to the next 0.2 mph or 0.3 km/h mark in the user's units, never below
    /// <see cref="MinimumStepSpeed"/>. Steps build on the last target while the belt is still reaching it, so every
    /// press counts.
    /// </summary>
    public Task StepSpeedAsync(bool up)
    {
        var imperial = appState.Units == MeasurementType.Imperial;
        var step = imperial ? ImperialSpeedStep : MetricSpeedStep;
        var kph = _speedTarget.From(Reported(TreadmillTelemetryProperty.InstantaneousSpeed));

        // On marks rather than adding to the current speed, so the shown speed moves evenly and lands on round values.
        var marks = Math.Round(imperial ? kph.ConvertKphToMph() : kph, 1, MidpointRounding.AwayFromZero) / step;
        var target = (up ? Math.Floor(marks) + 1 : Math.Ceiling(marks) - 1) * step;
        return SetSpeedAsync(Math.Max(imperial ? target.ConvertMphToKph() : target, MinimumStepSpeed));
    }

    private const decimal ImperialSpeedStep = 0.2m; // mph
    private const decimal MetricSpeedStep = 0.3m; // km/h

    /// <summary>
    /// Sets treadmill incline, within the range the treadmill reported.
    /// </summary>
    /// <param name="incline">Incline in percent grade.</param>
    public async Task SetInclineAsync(decimal incline)
    {
        if (!Accepting(TreadmillCommands.Incline, out var active, out var configuration))
            return;

        var target = ClampToRange(incline, configuration.MinIncline, configuration.MaxIncline);
        _inclineTarget.Set(ToIncrement(target, configuration.InclineIncrement));
        await active.SetInclineAsync(target);
    }

    /// <summary>
    /// Changes incline by the treadmill's increment, up or down; steps build on the last target like speed steps.
    /// </summary>
    public Task StepInclineAsync(bool up)
    {
        var configuration = appState.LatestConfiguration;
        if (configuration is not { SupportsIncline: true })
            return Task.CompletedTask;

        var step = up ? configuration.InclineIncrement : -configuration.InclineIncrement;
        return SetInclineAsync(_inclineTarget.From(Reported(TreadmillTelemetryProperty.Incline)) + step);
    }

    /// <summary>Speed steps stop here (0.3 mph) even when the treadmill reports a lower minimum.</summary>
    public const decimal MinimumStepSpeed = 0.5m;

    private readonly StepTarget _speedTarget = new();
    private readonly StepTarget _inclineTarget = new();

    /// <summary>The speed just asked for (km/h), while the belt may still be reaching it; otherwise null.</summary>
    public decimal? PendingSpeed => _speedTarget.Pending;

    /// <summary>The incline just asked for (%), while the deck may still be reaching it; otherwise null.</summary>
    public decimal? PendingIncline => _inclineTarget.Pending;

    private decimal Reported(TreadmillTelemetryProperty property) =>
        appState.LatestData?.GetTelemetryValue(property)?.Value ?? 0m;

    // What the treadmill will be sent, so a step from it moves by the same amount every time.
    private static decimal ToIncrement(decimal value, decimal increment) =>
        increment > 0 ? Math.Round(value / increment, MidpointRounding.AwayFromZero) * increment : value;

    /// <summary>
    /// The last target, used as the base for the next step for a few seconds: a treadmill reports its belt or deck
    /// moving toward a new target, and stepping from that report would repeat the same target.
    /// </summary>
    private sealed class StepTarget
    {
        private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

        private sealed record Target(decimal Value, long At);

        private Target? _last;

        public void Set(decimal value) => _last = new Target(value, Environment.TickCount64);

        public decimal? Pending =>
            _last is { } last && Environment.TickCount64 - last.At < SettleTime.TotalMilliseconds ? last.Value : null;

        public decimal From(decimal reported) => Pending ?? reported;
    }

    /// <summary>
    /// Every control (UI, OSC, MIDI, debug console) comes through here, so a command the connected treadmill's
    /// published configuration leaves out is dropped for all of them alike.
    /// </summary>
    private bool Accepting(TreadmillCommands command, [NotNullWhen(true)] out ITreadmillService? active,
        out TreadmillConfiguration configuration)
    {
        active = _active;
        configuration = appState.LatestConfiguration ?? new TreadmillConfiguration();
        if (active == null)
            return false;
        if (configuration.Accepts(command))
            return true;

        _logger.LogDebug("The connected treadmill does not take {Command} commands from FitOSC", command);
        return false;
    }

    /// <summary>Limits a target to the treadmill's reported range; one that reported none is left to its driver.</summary>
    private static decimal ClampToRange(decimal value, decimal min, decimal max) =>
        max > min ? Math.Clamp(value, min, max) : value;

    /// <summary>
    /// Requests control of the treadmill (FTMS spec requires control before sending commands).
    /// </summary>
    public async Task RequestControlAsync() =>
        await (_active?.RequestControlAsync() ?? Task.CompletedTask);

    /// <summary>
    /// Sends a raw command to the treadmill.
    /// </summary>
    /// <param name="data"></param>
    public async Task SendCommandAsync(byte[] data) =>
        await (_active?.SendCommandAsync(data) ?? Task.CompletedTask);

    /// <summary>
    /// Disconnects from the current treadmill and clears the active service.
    /// </summary>
    public Task DisconnectAsync() => Task.Run(DisconnectSessionAsync);

    private async Task DisconnectSessionAsync()
    {
        // Stop an in-flight connect or reconnect rather than waiting for it to finish.
        _session?.Cancel();
        await _sessionLock.WaitAsync();
        try
        {
            await EndSessionAsync();
            LastConnectionError = null;
            PublishStatus(ConnectionStatus.Disconnected, null);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    /// <summary>
    /// Scans for available treadmills on a dedicated client. The active relay is reserved for treadmill commands.
    /// </summary>
    /// <param name="duration">How long to scan for devices.</param>
    /// <param name="connection">Where to scan; the saved connection when null.</param>
    /// <returns>Discovered devices with their signal.</returns>
    public async Task<IReadOnlyList<ScannedDevice>> ScanAsync(TimeSpan duration, BluetoothConnectionSettings? connection = null)
    {
        try
        {
            LastConnectionError = null;
            var settings = ResolveConnection(connection);
            if (settings.Type == BluetoothConnectionType.Local)
                return await ScanWithNewClientAsync(duration, settings);

            await _sessionLock.WaitAsync();
            try
            {
                // A live scan would hold the same lock as Stop and speed writes. ESPHome only streams
                // advertisements to one session, so a second client cannot scan this relay either.
                if (_activeClient is ESPHomeBluetoothClient { IsRelayConnected: true } && _sessionConnection == settings)
                    throw new RelayInUseException();

                return await ScanWithNewClientAsync(duration, settings);
            }
            finally
            {
                _sessionLock.Release();
            }
        }
        catch (Exception ex) when (ex is not RelayInUseException)
        {
            LastConnectionError = ex.Message;
            throw;
        }
    }

    private async Task<IReadOnlyList<ScannedDevice>> ScanWithNewClientAsync(TimeSpan duration, BluetoothConnectionSettings settings)
    {
        await using var client = clientFactory.Create(settings);
        return await client.ScanAsync(duration);
    }

    /// <summary>
    /// Checks that an ESPHome relay accepts an API session, without touching the treadmill, its Bluetooth
    /// client, or the saved configuration. A live relay session for the same settings answers directly; otherwise a
    /// temporary probe session is opened. Returns <see cref="RelayCheckResult.Later"/> at once while a connect, scan or
    /// disconnect is running, or while a session through this relay is between attempts, for the caller to check again
    /// later; the session's attempts are then the only check, so a struggling relay gets one client. Throws with a
    /// user-facing reason when the relay is not usable, including when the session's last attempt found it so.
    /// </summary>
    public async Task<RelayCheckResult> CheckRelayAsync(BluetoothConnectionSettings connection,
        CancellationToken cancellationToken)
    {
        var settings = connection with { Host = connection.Host.Trim(), EncryptionKey = connection.EncryptionKey.Trim() };
        if (!await _sessionLock.WaitAsync(0, cancellationToken))
            return RelayCheckResult.Later;
        ESPHomeBluetoothClient? live;
        try
        {
            var sessionRelay = _session is { IsCancellationRequested: false } && _sessionConnection == settings;
            live = sessionRelay && _activeClient is ESPHomeBluetoothClient { IsRelayConnected: true } client ? client : null;
            if (sessionRelay && live == null)
                return _relayFailure is { } failure ? throw new ESPHomeConnectionException(failure) : RelayCheckResult.Later;
        }
        finally
        {
            _sessionLock.Release();
        }

        var wifiRssi = live != null ? live.RelayWifiRssi : await ESPHomeRelayProbe.ProbeAsync(settings, cancellationToken);
        return new RelayCheckResult(false, wifiRssi);
    }

    /// <summary>
    /// Gets detailed information about the currently connected device.
    /// </summary>
    /// <returns>Device information string, or error message if not connected.</returns>
    public async Task<string> GetDeviceInfoAsync() =>
        await (_active?.GetDeviceInfoAsync() ?? Task.FromResult("No device connected"));
}
