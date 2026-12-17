using System.Globalization;
using Tmds.DBus;

namespace FitOSC.Utilities.BLE.BlueZ;

/// <summary>A device BlueZ knows. <paramref name="Rssi"/> is null unless a running discovery is hearing it.</summary>
internal sealed record BlueZDevice(ObjectPath Path, ulong Address, string? Name, int? Rssi, bool Paired, bool Connected,
    bool ServicesResolved, IReadOnlyList<Guid> Services, string Advertisement);

internal sealed record BlueZService(Guid Uuid, IReadOnlyList<BlueZCharacteristic> Characteristics);

/// <summary>A characteristic with its property bits as the Bluetooth specification numbers them.</summary>
internal sealed record BlueZCharacteristic(ObjectPath Path, Guid Uuid, uint Properties)
{
    public bool CanRead => (Properties & 0x02) != 0;
    public bool CanWriteWithoutResponse => (Properties & 0x04) != 0;
    public bool CanNotify => (Properties & 0x30) != 0;
}

/// <summary>Everything BlueZ exposed at one moment: its adapters, devices and connected devices' GATT services.</summary>
internal sealed class BlueZObjects(IDictionary<ObjectPath, IDictionary<string, IDictionary<string, object>>> objects)
{
    private const string AdapterInterface = "org.bluez.Adapter1";
    public const string DeviceInterface = "org.bluez.Device1";
    private const string ServiceInterface = "org.bluez.GattService1";
    private const string CharacteristicInterface = "org.bluez.GattCharacteristic1";

    // BlueZ's names for the property bits, lowest first.
    private static readonly string[] Flags =
    [
        "broadcast", "read", "write-without-response", "write", "notify", "indicate", "authenticated-signed-writes",
        "extended-properties"
    ];

    /// <summary>The first adapter that is on; throws with what to do when there is none.</summary>
    public ObjectPath PoweredAdapter()
    {
        var adapters = With(AdapterInterface).ToList();
        if (adapters.Count == 0)
            throw new BluetoothUnavailableException("No Bluetooth adapter was found on this PC.");
        foreach (var (path, properties) in adapters)
            if (Get<bool>(properties, "Powered"))
                return path;
        throw new BluetoothUnavailableException(BlueZConnection.BluetoothOff);
    }

    public IEnumerable<BlueZDevice> Devices(ObjectPath adapter) =>
        With(DeviceInterface).Where(item => IsUnder(item.Path, adapter)).Select(item => ReadDevice(item.Path, item.Properties))
            .OfType<BlueZDevice>();

    public BlueZDevice? Device(ObjectPath path) =>
        objects.TryGetValue(path, out var interfaces) && interfaces.TryGetValue(DeviceInterface, out var properties)
            ? ReadDevice(path, properties) : null;

    /// <summary>A connected device's services, in the order the device lists them.</summary>
    public IReadOnlyList<BlueZService> Services(ObjectPath device)
    {
        var characteristics = With(CharacteristicInterface).Where(item => IsUnder(item.Path, device)).ToList();
        return With(ServiceInterface).Where(item => IsUnder(item.Path, device))
            .Select(service => new BlueZService(ReadUuid(service.Properties), characteristics
                .Where(item => IsUnder(item.Path, service.Path))
                .Select(item => new BlueZCharacteristic(item.Path, ReadUuid(item.Properties), ReadFlags(item.Properties)))
                .ToList()))
            .ToList();
    }

    private IEnumerable<(ObjectPath Path, IDictionary<string, object> Properties)> With(string name) =>
        objects.Where(item => item.Value.ContainsKey(name)).Select(item => (item.Key, item.Value[name]))
            .OrderBy(item => item.Key.ToString(), StringComparer.Ordinal);

    private static bool IsUnder(ObjectPath path, ObjectPath parent) =>
        path.ToString().StartsWith(parent + "/", StringComparison.Ordinal);

    private static BlueZDevice? ReadDevice(ObjectPath path, IDictionary<string, object> properties)
    {
        if (!BaseBluetoothClient.TryParseAddress(Get<string>(properties, "Address"), out var address))
            return null;
        var services = (Get<string[]>(properties, "UUIDs") ?? [])
            .Select(text => Guid.TryParse(text, out var uuid) ? uuid : Guid.Empty).Where(uuid => uuid != Guid.Empty).ToList();
        var rssi = Get<short>(properties, "RSSI");
        return new BlueZDevice(path, address, Get<string>(properties, "Name"), rssi == 0 ? null : rssi,
            Get<bool>(properties, "Paired"), Get<bool>(properties, "Connected"), Get<bool>(properties, "ServicesResolved"), services,
            DescribeAdvertisement(properties, services));
    }

    /// <summary>What a device advertises, as far as BlueZ tells: it passes on the decoded fields, not the raw packet.</summary>
    private static string DescribeAdvertisement(IDictionary<string, object> properties, IReadOnlyList<Guid> services)
    {
        var parts = new List<string>();
        if (Get<byte[]>(properties, "AdvertisingFlags") is { } flags)
            parts.Add($"flags {Convert.ToHexString(flags)}");
        if (services.Count > 0)
            parts.Add($"services {string.Join(", ", services.Select(BluetoothTrace.Describe))}");
        foreach (var (company, data) in Get<IDictionary<ushort, object>>(properties, "ManufacturerData") ?? new Dictionary<ushort, object>())
            if (data is byte[] bytes)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"manufacturer {company:X4} {Convert.ToHexString(bytes)}"));
        foreach (var (service, data) in Get<IDictionary<string, object>>(properties, "ServiceData") ?? new Dictionary<string, object>())
            if (data is byte[] bytes && Guid.TryParse(service, out var uuid))
                parts.Add($"service data {BluetoothTrace.Describe(uuid)} {Convert.ToHexString(bytes)}");
        return parts.Count == 0 ? "name only" : string.Join("; ", parts);
    }

    private static Guid ReadUuid(IDictionary<string, object> properties) =>
        Guid.TryParse(Get<string>(properties, "UUID"), out var uuid) ? uuid : Guid.Empty;

    private static uint ReadFlags(IDictionary<string, object> properties) =>
        (Get<string[]>(properties, "Flags") ?? []).Select(flag => Array.IndexOf(Flags, flag)).Where(bit => bit >= 0)
            .Aggregate(0u, (bits, bit) => bits | (1u << bit));

    private static T? Get<T>(IDictionary<string, object> properties, string name) =>
        properties.TryGetValue(name, out var value) && value is T typed ? typed : default;
}
