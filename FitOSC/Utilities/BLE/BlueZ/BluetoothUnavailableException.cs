namespace FitOSC.Utilities.BLE.BlueZ;

/// <summary>This PC's Bluetooth cannot be used; the message tells the user why.</summary>
public sealed class BluetoothUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
