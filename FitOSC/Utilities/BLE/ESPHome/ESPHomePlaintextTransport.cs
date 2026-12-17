using FitOSC.Utilities.BLE.ESPHome.Protocol;

namespace FitOSC.Utilities.BLE.ESPHome;

internal sealed class ESPHomePlaintextTransport(Stream stream) : ESPHomeApiTransport(stream)
{
    // ESPHome plaintext frames: 0x00, varuint payload length, varuint message type, payload.
    // https://developers.esphome.io/architecture/api/protocol_details/#plaintext-protocol
    public override async Task WritePacketAsync(ApiMessageType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > ProtocolMaxLength)
            throw new ArgumentException("ESPHome API message is too large.");
        var frame = new byte[payload.Length + 7];
        var offset = WriteVarUInt(frame, 1, payload.Length);
        offset = WriteVarUInt(frame, offset, (ushort)type);
        payload.CopyTo(frame, offset);
        await Stream.WriteAsync(frame.AsMemory(0, offset + payload.Length), cancellationToken);
    }

    public override async Task<ESPHomePacket> ReadPacketAsync(CancellationToken cancellationToken)
    {
        var indicator = await ReadByteAsync(cancellationToken);
        if (indicator == 1)
            throw new ESPHomeConnectionException("The relay requires API encryption. Enter the key from its api: encryption: key setting.");
        if (indicator != 0)
            throw new ESPHomeConnectionException("Something other than the ESPHome native API answered on this port. Check the port.");
        var length = await ReadVarUIntAsync(cancellationToken);
        var type = await ReadVarUIntAsync(cancellationToken);
        var payload = new byte[length];
        await Stream.ReadExactlyAsync(payload, cancellationToken);
        return new ESPHomePacket((ApiMessageType)type, payload);
    }

    private static int WriteVarUInt(byte[] buffer, int offset, int value)
    {
        do
        {
            var next = (byte)(value & 0x7f);
            value >>= 7;
            buffer[offset++] = (byte)(next | (value > 0 ? 0x80 : 0));
        } while (value > 0);
        return offset;
    }

    private async Task<int> ReadVarUIntAsync(CancellationToken cancellationToken)
    {
        var value = 0;
        for (var shift = 0; shift < 21; shift += 7)
        {
            var next = await ReadByteAsync(cancellationToken);
            value |= (next & 0x7f) << shift;
            if (value > ProtocolMaxLength)
                throw new IOException("ESPHome sent a frame length or message type exceeding 65535.");
            if ((next & 0x80) == 0)
                return value;
        }
        throw new IOException("ESPHome sent an invalid variable-length integer.");
    }

    private async Task<byte> ReadByteAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        await Stream.ReadExactlyAsync(buffer, cancellationToken);
        return buffer[0];
    }
}
