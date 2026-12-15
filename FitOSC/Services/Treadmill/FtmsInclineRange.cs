using System.Buffers.Binary;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// The Fitness Machine Service's Supported Inclination Range (0x2AD5), in percent. Some treadmills with their own
/// protocol expose it too, and it is then the only place they report their incline step.
/// </summary>
public sealed record FtmsInclineRange(decimal Min, decimal Max, decimal Step)
{
    private static readonly Guid Characteristic = Guid.Parse("00002ad5-0000-1000-8000-00805f9b34fb");

    /// <summary>Reads the connected treadmill's range, or null when it has none or doesn't answer.</summary>
    public static async Task<FtmsInclineRange?> ReadAsync(BaseBluetoothClient client, CancellationToken cancellationToken)
    {
        if (!await client.SubscribeAsync(Characteristic, null, cancellationToken))
            return null;

        var data = await client.ReadAsync(Characteristic, cancellationToken);
        if (data == null || data.Length < 6)
            return null;

        // Min and max are sint16, the step uint16, little endian, in 0.1 %.
        return new FtmsInclineRange(
            BinaryPrimitives.ReadInt16LittleEndian(data) / 10m,
            BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(2)) / 10m,
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)) / 10m);
    }
}
