using System.Globalization;
using System.Text;

namespace FitOSC.Utilities.BLE;

/// <summary>
/// Logs what a connection exchanges with the device, for diagnostics: its advertisement, its services and what it
/// reports about itself, then every packet sent, received or read. A packet the same as one of the last few in its
/// direction on its characteristic is left out, so repeated polls log once while every change shows.
/// </summary>
public sealed class BluetoothTrace(ILogger logger)
{
    // Polls that alternate between a few requests still log each request once.
    private const int RecentPerStream = 8;

    // A bound for a device that floods; a walk's worth of changing telemetry stays well under it.
    private const int MaxPacketsPerConnection = 50_000;

    private const int MaxAdvertisementsPerConnection = 4;

    private static readonly Guid SigBase = Guid.Parse("00000000-0000-1000-8000-00805f9b34fb");

    /// <summary>The standard Device Information service.</summary>
    public static readonly Guid DeviceInformationService = Sig(0x180A);

    /// <summary>
    /// The Device Information fields worth logging. Serial Number (2A25) and System ID (2A23) identify the unit, so they
    /// are never read.
    /// </summary>
    public static readonly IReadOnlyList<(Guid Uuid, string Name, bool Text)> DeviceInformationFields =
    [
        (Sig(0x2A29), "manufacturer", true),
        (Sig(0x2A24), "model", true),
        (Sig(0x2A27), "hardware", true),
        (Sig(0x2A26), "firmware", true),
        (Sig(0x2A28), "software", true),
        (Sig(0x2A50), "PnP ID", false)
    ];

    private readonly object _gate = new();
    private readonly Dictionary<(string Direction, string Characteristic), Queue<string>> _recent = new();
    private readonly HashSet<string> _advertisements = new();
    private int _packets;

    /// <summary>Starts a new connection's trace.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _recent.Clear();
            _advertisements.Clear();
            _packets = 0;
        }
    }

    /// <summary>Logs a raw advertisement or scan response from the connection's device, once per payload.</summary>
    public void Advertisement(string address, ReadOnlySpan<byte> data)
    {
        var hex = Convert.ToHexString(data);
        lock (_gate)
        {
            if (_advertisements.Count >= MaxAdvertisementsPerConnection || !_advertisements.Add(hex))
                return;
        }
        logger.LogInformation("Advertisement from {Address}: {Data}", address, hex);
    }

    /// <summary>Logs the device's services and characteristics; null characteristics could not be listed.</summary>
    public void Services(string device,
        IReadOnlyCollection<(Guid Uuid, IReadOnlyCollection<(Guid Uuid, uint Properties)>? Characteristics)> services)
    {
        var description = new StringBuilder();
        foreach (var (uuid, characteristics) in services)
        {
            description.Append(CultureInfo.InvariantCulture, $"\n  {uuid}");
            if (characteristics == null)
            {
                description.Append(" (characteristics unavailable)");
                continue;
            }
            foreach (var characteristic in characteristics)
                description.Append(CultureInfo.InvariantCulture,
                    $"\n    {characteristic.Uuid} [{DescribeProperties(characteristic.Properties)}]");
        }
        logger.LogInformation("{Name} exposes {Count} services:{Services}", device, services.Count, description.ToString());
    }

    /// <summary>Logs the Device Information fields the device answered, named as in <see cref="DeviceInformationFields"/>.</summary>
    public void DeviceInformation(string device, IEnumerable<(Guid Uuid, byte[] Value)> values)
    {
        var parts = values
            .Select(value => (Field: DeviceInformationFields.FirstOrDefault(field => field.Uuid == value.Uuid), value.Value))
            .Where(value => value.Field.Name != null)
            .Select(value => value.Field.Text
                ? $"{value.Field.Name} \"{Encoding.UTF8.GetString(value.Value).TrimEnd('\0').Trim()}\""
                : $"{value.Field.Name} {Convert.ToHexString(value.Value)}")
            .ToList();
        if (parts.Count > 0)
            logger.LogInformation("{Name} reports {Information}", device, string.Join(", ", parts));
    }

    public void Sent(Guid characteristic, byte[] data) => Packet("TX", Describe(characteristic), data);

    public void Received(Guid characteristic, byte[] data) => Packet("RX", Describe(characteristic), data);

    /// <summary>Logs a notification from a characteristic the client could not name, by its handle.</summary>
    public void Received(uint handle, byte[] data) =>
        Packet("RX", string.Create(CultureInfo.InvariantCulture, $"handle 0x{handle:X4}"), data);

    public void Read(Guid characteristic, byte[] data) => Packet("Read", Describe(characteristic), data);

    private void Packet(string direction, string characteristic, byte[] data)
    {
        var hex = Convert.ToHexString(data);
        lock (_gate)
        {
            if (_packets >= MaxPacketsPerConnection)
                return;
            var key = (direction, characteristic);
            if (!_recent.TryGetValue(key, out var recent))
                _recent[key] = recent = new Queue<string>(RecentPerStream);
            if (recent.Contains(hex))
                return;
            if (recent.Count == RecentPerStream)
                recent.Dequeue();
            recent.Enqueue(hex);

            if (++_packets == MaxPacketsPerConnection)
            {
                logger.LogInformation("Stopped tracing packets after {Count} on this connection", MaxPacketsPerConnection);
                return;
            }
        }
        logger.LogDebug("{Direction} {Characteristic} {Data}", direction, characteristic, hex);
    }

    /// <summary>A standard characteristic or service by its 16-bit number, any other by its full UUID.</summary>
    public static string Describe(Guid uuid)
    {
        var bytes = uuid.ToByteArray();
        var sig = SigBase.ToByteArray();
        // Guid bytes 0-3 hold the 32-bit prefix; a standard UUID differs from the base only in its low 16 bits.
        return bytes.AsSpan(2).SequenceEqual(sig.AsSpan(2))
            ? BitConverter.ToUInt16(bytes, 0).ToString("x4", CultureInfo.InvariantCulture)
            : uuid.ToString();
    }

    /// <summary>A characteristic's property bits by their Bluetooth names, as Windows spells them.</summary>
    public static string DescribeProperties(uint properties)
    {
        string[] names =
        [
            "Broadcast", "Read", "WriteWithoutResponse", "Write", "Notify", "Indicate", "AuthenticatedSignedWrites",
            "ExtendedProperties"
        ];
        var set = names.Where((_, bit) => (properties & (1u << bit)) != 0).ToList();
        return set.Count == 0 ? "None" : string.Join(", ", set);
    }

    private static Guid Sig(ushort number) => Guid.Parse($"0000{number:x4}-0000-1000-8000-00805f9b34fb");
}
