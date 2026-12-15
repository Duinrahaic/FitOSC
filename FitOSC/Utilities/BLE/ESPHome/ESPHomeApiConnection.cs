using System.Globalization;
using System.Net.Sockets;
using FitOSC.Models;
using FitOSC.Utilities.BLE.ESPHome.Protocol;
using Google.Protobuf;

namespace FitOSC.Utilities.BLE.ESPHome;

/// <summary>
/// One ESPHome native API session. A failed or timed-out session is
/// closed, never downgraded or resumed with outstanding commands.
/// </summary>
internal sealed class ESPHomeApiConnection : IAsyncDisposable
{
    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ESPHomeApiTransport? _transport;
    private Task? _receiveLoop;
    private Task? _keepAliveLoop;
    private Exception? _closeReason;

    public bool IsConnected => _transport != null && Volatile.Read(ref _closeReason) == null;
    public DeviceInfoResponse? DeviceInfo { get; private set; }
    public string? ApiVersion { get; private set; }
    public event Action<ESPHomePacket>? PacketReceived;
    public event Action<Exception>? ConnectionClosed;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public async Task ConnectAsync(BluetoothConnectionSettings settings, CancellationToken cancellationToken)
    {
        settings.Validate();
        var host = settings.Host.Trim();
        using var deadline = new CancellationTokenSource(ConnectTimeout);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token, deadline.Token);
        try
        {
            await OpenSocketAsync(host, settings.Port, timeout.Token);
            var stream = _tcp.GetStream();
            var encryptionKey = settings.EncryptionKey.Trim();
            if (encryptionKey.Length == 0)
                _transport = new ESPHomePlaintextTransport(stream);
            else
            {
                var transport = new ESPHomeNoiseTransport(stream);
                await transport.HandshakeAsync(encryptionKey, timeout.Token);
                _transport = transport;
            }
            // The API loops run on the thread pool, not the caller's (UI) context, so a busy or blocked UI thread
            // cannot stop replies, pings, or the timeouts that end a stalled session.
            _receiveLoop = Task.Run(ReceiveLoopAsync);

            var hello = await RequestAsync(ApiMessageType.HelloRequest,
                new HelloRequest { ClientInfo = "FitOSC", ApiVersionMajor = 1, ApiVersionMinor = 15 },
                ApiMessageType.HelloResponse, HelloResponse.Parser, cancellationToken: timeout.Token);
            ApiVersion = $"{hello.ApiVersionMajor}.{hello.ApiVersionMinor}";
            if (hello.ApiVersionMajor != 1 || hello.ApiVersionMinor < 15)
                throw new ESPHomeConnectionException($"The relay uses ESPHome API {ApiVersion}; FitOSC needs 1.15 or newer. Update the relay to ESPHome 2026.9.1 or newer.");

            DeviceInfo = await RequestAsync(ApiMessageType.DeviceInfoRequest, new DeviceInfoRequest(),
                ApiMessageType.DeviceInfoResponse, DeviceInfoResponse.Parser, cancellationToken: timeout.Token);
            var capabilities = await RequestAsync(ApiMessageType.DeviceCapabilitiesRequest, new DeviceCapabilitiesRequest(),
                ApiMessageType.DeviceCapabilitiesResponse, DeviceCapabilitiesResponse.Parser, cancellationToken: timeout.Token);
            // ACTIVE_CONNECTIONS | RAW_ADVERTISEMENTS, from aioesphomeapi.model.BluetoothProxyFeature.
            const uint requiredFeatures = (1 << 1) | (1 << 5);
            if ((capabilities.BluetoothProxy?.FeatureFlags & requiredFeatures) != requiredFeatures)
                throw new ESPHomeConnectionException("The ESPHome device does not offer an active Bluetooth proxy. Enable bluetooth_proxy with active connections in its firmware.");

            _keepAliveLoop = Task.Run(KeepAliveLoopAsync);
        }
        catch (Exception ex)
        {
            // RequestAsync aborts the session on its own timeouts, so classify by the deadline, not the lifetime.
            var timedOut = !cancellationToken.IsCancellationRequested &&
                           (ex is TimeoutException || (ex is OperationCanceledException && deadline.IsCancellationRequested));
            Abort(new IOException("Could not establish the ESPHome proxy connection. Check its address, encryption key, and firmware."));
            if (timedOut)
                throw new ESPHomeConnectionException($"{host}:{settings.Port} did not finish connecting within {ConnectTimeout.TotalSeconds:0} seconds. Check that the relay is powered on and on this network.", ex);
            if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _closeReason) is ESPHomeConnectionException connectionError)
                throw connectionError;
            throw;
        }
    }

    private async Task OpenSocketAsync(string host, int port, CancellationToken cancellationToken)
    {
        try { await _tcp.ConnectAsync(host, port, cancellationToken); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            throw new ESPHomeConnectionException($"Could not find {host} on the network. Check the name, or use the relay's IP address.", ex);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            throw new ESPHomeConnectionException($"{host} refused port {port}. Check the port, and that the relay's firmware has the native API enabled.", ex);
        }
        catch (SocketException ex)
        {
            throw new ESPHomeConnectionException($"Could not reach {host}:{port} ({ex.SocketErrorCode}). Check the address and that the relay is on this network.", ex);
        }
    }

    public async Task<T> RequestAsync<T>(ApiMessageType requestType, IMessage request,
        ApiMessageType responseType, MessageParser<T> parser,
        Func<T, bool>? matches = null, Func<ESPHomePacket, Exception?>? failure = null,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null, bool abortOnTimeout = true) where T : IMessage<T>
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void HandlePacket(ESPHomePacket packet)
        {
            try
            {
                var error = failure?.Invoke(packet);
                if (error != null)
                    completion.TrySetException(error);
                else if (packet.Type == responseType)
                {
                    var response = parser.ParseFrom(packet.Payload);
                    if (matches == null || matches(response))
                        completion.TrySetResult(response);
                }
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        void HandleClose(Exception error) => completion.TrySetException(error);

        var wait = timeout ?? TimeSpan.FromSeconds(10);
        PacketReceived += HandlePacket;
        ConnectionClosed += HandleClose;
        try
        {
            await SendAsync(requestType, request, cancellationToken);
            return await completion.Task.WaitAsync(wait, cancellationToken);
        }
        // A late reply to a request that matches it by its own handle can't be mistaken for another's, so such a
        // request can time out without ending the session.
        catch (TimeoutException) when (abortOnTimeout)
        {
            Abort(new IOException(string.Create(CultureInfo.InvariantCulture,
                $"The relay did not answer {Describe(requestType)} within {wait.TotalSeconds:0} s")));
            throw;
        }
        catch (OperationCanceledException)
        {
            // The protocol has no request IDs. Discard this session so a late
            // response cannot be mistaken for the next operation's response.
            Abort(new IOException($"FitOSC cancelled {Describe(requestType)}"));
            throw;
        }
        finally
        {
            PacketReceived -= HandlePacket;
            ConnectionClosed -= HandleClose;
        }
    }

    /// <summary>What a request asks of the relay, for naming the one that stalled when a session closes.</summary>
    private static string Describe(ApiMessageType requestType) => requestType switch
    {
        ApiMessageType.BluetoothGattWriteRequest => "a Bluetooth write to the treadmill",
        ApiMessageType.BluetoothGattReadRequest => "a Bluetooth read from the treadmill",
        ApiMessageType.BluetoothGattNotifyRequest => "a request to follow the treadmill's notifications",
        ApiMessageType.BluetoothGattGetServicesRequest => "the treadmill's service discovery",
        ApiMessageType.BluetoothDeviceRequest => "a request to connect or disconnect the treadmill",
        ApiMessageType.PingRequest => "a keep-alive ping",
        ApiMessageType.HelloRequest or ApiMessageType.DeviceInfoRequest or ApiMessageType.DeviceCapabilitiesRequest =>
            "the connection handshake",
        _ => $"a {requestType} message"
    };

    public async Task SendAsync(ApiMessageType type, IMessage message, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await _writeLock.WaitAsync(timeout.Token);
        try
        {
            if (!IsConnected)
                throw Volatile.Read(ref _closeReason) ?? new IOException("The ESPHome proxy is disconnected. Reconnect before sending commands.");
            await _transport!.WritePacketAsync(type, message.ToByteArray(), timeout.Token);
        }
        catch (Exception ex)
        {
            Abort(new IOException("Sending to the ESPHome proxy failed. The command will not be retried.", ex));
            throw;
        }
        finally { _writeLock.Release(); }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var packet = await _transport!.ReadPacketAsync(_lifetime.Token);
                if (packet.Type == ApiMessageType.PingRequest)
                    await SendAsync(ApiMessageType.PingResponse, new PingResponse(), _lifetime.Token);
                else if (packet.Type == ApiMessageType.DisconnectRequest)
                {
                    var reason = DisconnectRequest.Parser.ParseFrom(packet.Payload).Reason;
                    await SendAsync(ApiMessageType.DisconnectResponse, new DisconnectResponse(), _lifetime.Token);
                    Abort(new IOException($"The ESPHome device closed the connection (reason {reason})."));
                    return;
                }
                else
                    PacketReceived?.Invoke(packet);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ESPHomeConnectionException ex) { Abort(ex); }
        catch (Exception ex) { Abort(new IOException("The ESPHome proxy connection was lost.", ex)); }
    }

    private async Task KeepAliveLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
                await RequestAsync(ApiMessageType.PingRequest, new PingRequest(), ApiMessageType.PingResponse,
                    PingResponse.Parser, cancellationToken: _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Abort(new IOException("The ESPHome proxy stopped responding.", ex)); }
    }

    public void Abort(Exception reason)
    {
        if (Interlocked.CompareExchange(ref _closeReason, reason, null) != null)
            return;
        _lifetime.Cancel();
        _tcp.Dispose();
        ConnectionClosed?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Abort(new IOException("The ESPHome proxy connection was closed."));
        if (_receiveLoop != null)
            await _receiveLoop;
        if (_keepAliveLoop != null)
            await _keepAliveLoop;
        await _writeLock.WaitAsync();
        try { _transport?.Dispose(); }
        finally { _writeLock.Release(); }
        _lifetime.Dispose();
        _writeLock.Dispose();
    }
}
