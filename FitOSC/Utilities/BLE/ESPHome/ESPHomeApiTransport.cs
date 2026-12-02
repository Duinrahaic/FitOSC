using FitOSC.Utilities.BLE.ESPHome.Protocol;

namespace FitOSC.Utilities.BLE.ESPHome;

internal readonly record struct ESPHomePacket(ApiMessageType Type, byte[] Payload);

// The connection owns the stream, request lifecycle, and write serialization.
// Each transport owns its wire framing and any cryptographic state.
internal abstract class ESPHomeApiTransport(Stream stream) : IDisposable
{
    protected readonly Stream Stream = stream;
    protected const int ProtocolMaxLength = ushort.MaxValue;

    public abstract Task WritePacketAsync(ApiMessageType type, byte[] payload, CancellationToken cancellationToken);
    public abstract Task<ESPHomePacket> ReadPacketAsync(CancellationToken cancellationToken);
    public virtual void Dispose() { }
}
