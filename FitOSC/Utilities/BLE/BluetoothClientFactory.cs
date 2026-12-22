using FitOSC.Models;

namespace FitOSC.Utilities.BLE;

public sealed class BluetoothClientFactory(ILoggerFactory loggerFactory)
{
    public BaseBluetoothClient Create(BluetoothConnectionSettings settings)
    {
        settings.Validate();
        return settings.Type switch
        {
#if WINDOWS
            BluetoothConnectionType.Local => new WindowsBluetoothClient(loggerFactory.CreateLogger<WindowsBluetoothClient>()),
#else
            BluetoothConnectionType.Local => new LinuxBluetoothClient(loggerFactory.CreateLogger<LinuxBluetoothClient>()),
#endif
            BluetoothConnectionType.ESPHome => new ESPHomeBluetoothClient(settings, loggerFactory.CreateLogger<ESPHomeBluetoothClient>()),
            _ => throw new ArgumentException("Unsupported Bluetooth connection.")
        };
    }
}
