namespace FitOSC.Utilities.BLE.ESPHome;

/// <summary>
/// A recognised reason the relay cannot serve a treadmill: its API session could not be opened, or it is stuck on an
/// earlier Bluetooth connection. The message
/// is safe to show to the user; it never contains the encryption key.
/// </summary>
public sealed class ESPHomeConnectionException(string message, Exception? innerException = null)
    : IOException(message, innerException);
