using System.Runtime.CompilerServices;
using Tmds.DBus;

// Tmds.DBus implements these interfaces in an assembly it generates at run time.
[assembly: InternalsVisibleTo(Connection.DynamicAssemblyName)]

namespace FitOSC.Utilities.BLE.BlueZ;

// The parts of BlueZ's D-Bus API FitOSC uses: https://github.com/bluez/bluez/tree/master/doc

[DBusInterface("org.freedesktop.DBus.ObjectManager")]
internal interface IObjectManager : IDBusObject
{
    Task<IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>>> GetManagedObjectsAsync();

    Task<IDisposable> WatchInterfacesRemovedAsync(Action<(ObjectPath path, string[] interfaces)> handler,
        Action<Exception>? onError = null);
}

[DBusInterface("org.bluez.Adapter1")]
internal interface IAdapter : IDBusObject
{
    Task SetDiscoveryFilterAsync(IDictionary<string, object> filter);
    Task StartDiscoveryAsync();
    Task StopDiscoveryAsync();

    /// <summary>Forgets a device and its pairing, disconnecting it first. Discovery finds it again as a new one.</summary>
    Task RemoveDeviceAsync(ObjectPath device);
}

[DBusInterface("org.bluez.Device1")]
internal interface IDevice : IDBusObject
{
    Task ConnectAsync();
    Task DisconnectAsync();

    /// <summary>Says why the link ended, just before <c>Connected</c> turns false. BlueZ 5.83 and later.</summary>
    Task<IDisposable> WatchDisconnectedAsync(Action<(string reason, string message)> handler, Action<Exception>? onError = null);

    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}

[DBusInterface("org.bluez.GattCharacteristic1")]
internal interface IGattCharacteristic : IDBusObject
{
    Task<byte[]> ReadValueAsync(IDictionary<string, object> options);
    Task WriteValueAsync(byte[] value, IDictionary<string, object> options);
    Task StartNotifyAsync();
    Task StopNotifyAsync();

    /// <summary>Notifications arrive as changes of <c>Value</c>.</summary>
    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);
}
