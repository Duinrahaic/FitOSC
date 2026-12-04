using FitOSC.Models;

namespace FitOSC.Utilities.BLE.ESPHome;

public static class ESPHomeRelayProbe
{
    // How long the probe waits for the Wi-Fi sensor's state once subscribed; ESPHome sends it straight away.
    private static readonly TimeSpan WifiReadingTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Opens a temporary API session with the same transport, API version, and
    /// Bluetooth proxy checks a treadmill connection uses, then closes it. It never scans,
    /// connects to, or writes to a Bluetooth device.
    /// </summary>
    /// <returns>The relay's Wi-Fi signal in dBm, or null when its firmware has no <c>wifi_signal</c> sensor.</returns>
    public static async Task<int?> ProbeAsync(BluetoothConnectionSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Type != BluetoothConnectionType.ESPHome)
            throw new ArgumentException("Select ESPHome relay to check a relay connection.");
        await using var connection = new ESPHomeApiConnection();
        await connection.ConnectAsync(settings, cancellationToken);
        return await ReadWifiSignalAsync(connection, cancellationToken);
    }

    // The relay is reachable by now; failing to read its signal leaves that result standing.
    private static async Task<int?> ReadWifiSignalAsync(ESPHomeApiConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            using var signal = await ESPHomeWifiSignal.StartAsync(connection, cancellationToken);
            return signal == null ? null : await signal.WaitForReadingAsync(WifiReadingTimeout, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
