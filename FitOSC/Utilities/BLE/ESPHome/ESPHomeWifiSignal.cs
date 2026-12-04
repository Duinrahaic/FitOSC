using FitOSC.Utilities.BLE.ESPHome.Protocol;

namespace FitOSC.Utilities.BLE.ESPHome;

/// <summary>
/// Follows the relay's Wi-Fi signal, read from the <c>wifi_signal</c> sensor when its firmware has one. Disposing stops
/// following it; the API session is left open.
/// </summary>
internal sealed class ESPHomeWifiSignal : IDisposable
{
    // What ESPHome's wifi_signal sensor declares about itself.
    private const string SignalDeviceClass = "signal_strength";
    private const string SignalUnit = "dBm";

    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    private readonly ESPHomeApiConnection _connection;
    private readonly uint _key;
    private readonly TaskCompletionSource _firstReading = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int? _dbm;

    private ESPHomeWifiSignal(ESPHomeApiConnection connection, uint key)
    {
        _connection = connection;
        _key = key;
    }

    /// <summary>The relay's latest Wi-Fi signal in dBm, or null before it reports one.</summary>
    public int? Dbm => _dbm;

    /// <summary>
    /// Starts following the relay's Wi-Fi signal sensor, or returns null when its firmware has none. ESPHome sends every
    /// sensor's current state on subscribing, so a reading follows shortly.
    /// </summary>
    public static async Task<ESPHomeWifiSignal?> StartAsync(ESPHomeApiConnection connection, CancellationToken cancellationToken)
    {
        // Not RequestAsync: its timeout closes the session, and an optional reading must never end a treadmill's link.
        var sensors = new List<ListEntitiesSensorResponse>();
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Collect(ESPHomePacket packet)
        {
            if (packet.Type == ApiMessageType.ListEntitiesSensorResponse)
                sensors.Add(ListEntitiesSensorResponse.Parser.ParseFrom(packet.Payload));
            else if (packet.Type == ApiMessageType.ListEntitiesDoneResponse)
                listed.TrySetResult();
        }

        connection.PacketReceived += Collect;
        try
        {
            await connection.SendAsync(ApiMessageType.ListEntitiesRequest, new ListEntitiesRequest(), cancellationToken);
            // The receive loop delivers every entity before Done, so the list is complete once it arrives.
            await listed.Task.WaitAsync(ListTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally { connection.PacketReceived -= Collect; }

        // Bluetooth signal sensors share the class and unit; wifi_signal is the diagnostic one.
        var sensor = sensors
            .Where(candidate => candidate.DeviceClass == SignalDeviceClass && candidate.UnitOfMeasurement == SignalUnit &&
                                candidate.EntityCategory == EntityCategory.Diagnostic)
            .OrderByDescending(candidate => candidate.ObjectId.Contains("wifi", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        if (sensor == null)
            return null;

        var signal = new ESPHomeWifiSignal(connection, sensor.Key);
        connection.PacketReceived += signal.HandlePacket;
        try
        {
            await connection.SendAsync(ApiMessageType.SubscribeStatesRequest, new SubscribeStatesRequest(), cancellationToken);
        }
        catch
        {
            signal.Dispose();
            throw;
        }
        return signal;
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the first reading and returns the latest one, if any.</summary>
    public async Task<int?> WaitForReadingAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { await _firstReading.Task.WaitAsync(timeout, cancellationToken); }
        catch (TimeoutException) { }
        return Dbm;
    }

    private void HandlePacket(ESPHomePacket packet)
    {
        if (packet.Type != ApiMessageType.SensorStateResponse)
            return;
        var state = SensorStateResponse.Parser.ParseFrom(packet.Payload);
        if (state.Key != _key || state.MissingState || !float.IsFinite(state.State))
            return;
        _dbm = (int)MathF.Round(state.State);
        _firstReading.TrySetResult();
    }

    public void Dispose() => _connection.PacketReceived -= HandlePacket;
}
