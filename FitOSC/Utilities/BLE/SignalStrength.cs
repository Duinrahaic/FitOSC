namespace FitOSC.Utilities.BLE;

public enum SignalKind { Bluetooth, WiFi }

public enum SignalLevel { Unknown, Poor, Fair, Good }

/// <summary>A device found by a scan, with the strength of its latest advertisement in dBm.</summary>
public sealed record ScannedDevice(string Name, int Rssi);

/// <summary>How usable a received signal strength is, by the kind of link it was measured on.</summary>
public static class SignalStrength
{
    public static SignalLevel Classify(SignalKind kind, int? dbm)
    {
        if (dbm is not { } value)
            return SignalLevel.Unknown;

        var (good, fair) = kind == SignalKind.WiFi ? (-67, -80) : (-70, -85);
        return value >= good ? SignalLevel.Good : value >= fair ? SignalLevel.Fair : SignalLevel.Poor;
    }
}
