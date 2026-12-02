using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FitOSC.Utilities.BLE.ESPHome.Protocol;
using Noise;

namespace FitOSC.Utilities.BLE.ESPHome;

internal sealed class ESPHomeNoiseTransport(Stream stream) : ESPHomeApiTransport(stream)
{
    private Transport? _transport;

    public async Task HandshakeAsync(string encryptionKey, CancellationToken cancellationToken)
    {
        var key = Convert.FromBase64String(encryptionKey);
        try
        {
            // Same Noise suite and prologue as aioesphomeapi/_frame_helper/noise.py.
            var protocol = new Noise.Protocol(HandshakePattern.NN, CipherFunction.ChaChaPoly,
                HashFunction.Sha256, PatternModifiers.Psk0);
            using var handshake = protocol.Create(true, Encoding.ASCII.GetBytes("NoiseAPIInit\0\0"), psks: new[] { key });
            await WriteFrameAsync(Array.Empty<byte>(), cancellationToken);
            var outgoing = new byte[ProtocolMaxLength];
            var first = handshake.WriteMessage(Array.Empty<byte>(), outgoing);
            var clientHandshake = new byte[first.BytesWritten + 1];
            outgoing.AsSpan(0, first.BytesWritten).CopyTo(clientHandshake.AsSpan(1));
            await WriteFrameAsync(clientHandshake, cancellationToken);

            byte[] hello;
            try { hello = await ReadFrameAsync(cancellationToken); }
            catch (Exception ex) when (ex is EndOfStreamException || ex is IOException { InnerException: SocketException })
            {
                // Matches aioesphomeapi's EncryptionHelloAPIError: a plaintext-only API drops encrypted clients here.
                throw new ESPHomeConnectionException("The relay closed the connection at the encrypted hello. Its firmware may not have API encryption enabled. Clear the API encryption key in FitOSC if the relay uses an unencrypted API.", ex);
            }
            if (hello.Length == 0 || hello[0] != 1)
                throw new ESPHomeConnectionException("The relay offered an encryption protocol FitOSC does not support. Update its ESPHome firmware.");
            var reply = await ReadFrameAsync(cancellationToken);
            if (reply.Length == 0)
                throw new ESPHomeConnectionException("The relay sent an empty encryption handshake.");
            if (reply[0] != 0)
            {
                // ESPHome names a PSK mismatch explicitly; any other reason is not a key problem.
                var reason = Encoding.UTF8.GetString(reply, 1, reply.Length - 1);
                throw new ESPHomeConnectionException(reason == "Handshake MAC failure"
                    ? KeyRejected
                    : $"The relay rejected the encryption handshake: {SanitizeDeviceText(reason)}");
            }
            try
            {
                var completed = handshake.ReadMessage(reply.AsSpan(1), outgoing);
                _transport = completed.Transport ?? throw new IOException("ESPHome encryption handshake did not complete.");
            }
            catch (CryptographicException ex)
            {
                // Noise.NET raises this only when the handshake reply fails authentication.
                throw new ESPHomeConnectionException(KeyRejected, ex);
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private const string KeyRejected = "The relay rejected the API encryption key. Copy the key from its api: encryption: key setting.";

    private static string SanitizeDeviceText(string text)
    {
        var printable = new string(text.Where(character => !char.IsControl(character)).Take(120).ToArray()).Trim();
        return printable.Length == 0 ? "no reason given" : printable;
    }

    public override async Task WritePacketAsync(ApiMessageType type, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length > ProtocolMaxLength - 20)
            throw new ArgumentException("ESPHome API message is too large.");
        var plaintext = new byte[payload.Length + 4];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(plaintext, 4);
        var ciphertext = new byte[plaintext.Length + 16];
        var length = _transport!.WriteMessage(plaintext, ciphertext);
        await WriteFrameAsync(ciphertext.AsMemory(0, length), cancellationToken);
    }

    public override async Task<ESPHomePacket> ReadPacketAsync(CancellationToken cancellationToken)
    {
        var frame = await ReadFrameAsync(cancellationToken);
        if (frame.Length < 20)
            throw new IOException("ESPHome sent a truncated encrypted message.");
        var plaintext = new byte[frame.Length - 16];
        var length = _transport!.ReadMessage(frame, plaintext);
        if (length < 4 || BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(2)) != length - 4)
            throw new IOException("ESPHome sent an invalid message length.");
        return new ESPHomePacket((ApiMessageType)BinaryPrimitives.ReadUInt16BigEndian(plaintext), plaintext[4..length]);
    }

    private async Task WriteFrameAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var frame = new byte[payload.Length + 3];
        frame[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(frame.AsMemory(3));
        await Stream.WriteAsync(frame, cancellationToken);
    }

    private async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[3];
        await Stream.ReadExactlyAsync(header, cancellationToken);
        if (header[0] == 0)
            throw new ESPHomeConnectionException("The relay is using the unencrypted ESPHome API. Clear the API encryption key in FitOSC, or enable api: encryption in the relay firmware.");
        if (header[0] != 1)
            throw new ESPHomeConnectionException("Something other than the ESPHome native API answered on this port. Check the port.");
        var payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1))];
        await Stream.ReadExactlyAsync(payload, cancellationToken);
        return payload;
    }

    public override void Dispose() => _transport?.Dispose();
}
