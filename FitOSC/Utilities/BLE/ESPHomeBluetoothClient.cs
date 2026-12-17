using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using FitOSC.Models;
using FitOSC.Utilities.BLE.ESPHome;
using FitOSC.Utilities.BLE.ESPHome.Protocol;
using Google.Protobuf;

namespace FitOSC.Utilities.BLE;

/// <summary>BLE operations forwarded directly to an ESPHome active Bluetooth proxy.</summary>
public sealed class ESPHomeBluetoothClient : BaseBluetoothClient
{
    private readonly BluetoothConnectionSettings _settings;
    private readonly ILogger<ESPHomeBluetoothClient> _logger;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly ConcurrentDictionary<ulong, DiscoveredDevice> _devices = new();
    private readonly ConcurrentDictionary<Guid, BluetoothGATTCharacteristic> _characteristics = new();
    private readonly ConcurrentDictionary<uint, Action<byte[]>> _subscriptions = new();
    private readonly ConcurrentDictionary<uint, Guid> _handleUuids = new();
    private readonly BluetoothTrace _trace;

    // The last few raw advertisements and scan responses per address while scanning, so the chosen device's are logged
    // when it connects. The relay delivers the two as separate payloads.
    private const int AdvertisementsKept = 2;
    private readonly ConcurrentDictionary<ulong, byte[][]> _advertisements = new();
    private ulong _tracedAddress;

    // Devices already described this run. Reading Device Information is skipped after the first try, since a read the
    // relay never answers closes its session.
    private readonly ConcurrentDictionary<ulong, bool> _described = new();
    private ESPHomeApiConnection? _session;
    private ulong _address;
    private string? _deviceName;
    private volatile bool _ready;
    private volatile bool _scanning;
    private TaskCompletionSource? _sought;
    private ulong _soughtAddress;
    private long _generation;

    // Notifications reach the driver through one ordered consumer, never on the API receive loop: a serial driver's
    // callback waits for its poll tick, which waits for a write result that only the receive loop can deliver.
    private const int NotificationBacklog = 256;
    private readonly Channel<Notification> _notifications =
        Channel.CreateBounded<Notification>(new BoundedChannelOptions(NotificationBacklog) { SingleReader = true });
    private readonly Task _notificationPump;

    private sealed record Notification(long Generation, uint Handle, Action<byte[]> Callback, byte[] Data);

    // The relay's Bluetooth connection slots, as it last reported them. A report follows the subscription at once and
    // every change after it.
    private volatile ConnectionSlots? _slots;
    private TaskCompletionSource _slotsReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan SlotReportTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StaleLinkReleaseTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeviceInformationReadTimeout = TimeSpan.FromSeconds(3);

    private sealed record ConnectionSlots(uint Free, uint Limit, IReadOnlyCollection<ulong> Allocated);

    private sealed record DiscoveredDevice(ulong Address, uint AddressType, string Name, int Rssi)
    {
        public string DisplayName => WithAddress(Name, Address);
    }

    public ESPHomeBluetoothClient(BluetoothConnectionSettings settings, ILogger<ESPHomeBluetoothClient> logger)
    {
        _settings = settings with { };
        _logger = logger;
        _trace = new BluetoothTrace(logger);
        _notificationPump = Task.Run(PumpNotificationsAsync);
    }

    public override bool IsConnected => _ready && _session?.IsConnected == true;

    public override string? DeviceName => IsConnected ? _deviceName : null;

    /// <summary>Whether the API session to the relay is open, with or without a treadmill.</summary>
    public bool IsRelayConnected => _session?.IsConnected == true;

    private ESPHomeWifiSignal? _wifiSignal;

    /// <summary>The relay's Wi-Fi signal in dBm, or null when its firmware reports none.</summary>
    public int? RelayWifiRssi => IsRelayConnected ? _wifiSignal?.Dbm : null;

    private async Task<ESPHomeApiConnection> GetSessionAsync(CancellationToken cancellationToken)
    {
        if (_session?.IsConnected == true)
            return _session;
        if (_session != null)
            await CloseSessionAsync();

        _devices.Clear();
        _advertisements.Clear();
        _slots = null;
        var session = new ESPHomeApiConnection();
        _session = session;
        session.PacketReceived += HandlePacket;
        session.ConnectionClosed += HandleSessionClosed;
        try
        {
            await session.ConnectAsync(_settings, cancellationToken);
            // ESPHome routes BLE replies through the advertisements subscriber.
            // Keep that subscription for the whole API session, not just scans.
            await session.SendAsync(ApiMessageType.SubscribeBluetoothLeAdvertisementsRequest,
                new SubscribeBluetoothLEAdvertisementsRequest { Flags = 1 }, cancellationToken);
            await session.SendAsync(ApiMessageType.SubscribeBluetoothConnectionsFreeRequest,
                new SubscribeBluetoothConnectionsFreeRequest(), cancellationToken);
            _logger.LogInformation("Connected directly to ESPHome proxy {Host}:{Port}", _settings.Host, _settings.Port);
            _ = FollowWifiSignalAsync(session);
            return session;
        }
        catch
        {
            await CloseSessionAsync();
            throw;
        }
    }

    /// <summary>
    /// Follows the relay's Wi-Fi signal for this session, alongside the treadmill's traffic. A relay without a
    /// <c>wifi_signal</c> sensor just reports none.
    /// </summary>
    private async Task FollowWifiSignalAsync(ESPHomeApiConnection session)
    {
        try
        {
            var signal = await ESPHomeWifiSignal.StartAsync(session, CancellationToken.None);
            if (signal == null)
            {
                _logger.LogDebug("The ESPHome proxy has no Wi-Fi signal sensor");
                return;
            }
            if (_session != session)
            {
                signal.Dispose();
                return;
            }
            _wifiSignal = signal;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not follow the ESPHome proxy's Wi-Fi signal");
        }
    }

    public override async Task<IReadOnlyList<ScannedDevice>> ScanAsync(TimeSpan duration, Guid? serviceUuidFilter = null,
        CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken);
        try
        {
            var session = await GetSessionAsync(cancellationToken);
            await ScanDevicesAsync(session, duration, null, cancellationToken);
            // Like local discovery, include named devices even if their service
            // UUID is only available after connecting.
            return _devices.Values.Select(device => new ScannedDevice(device.DisplayName, device.Rssi))
                .OrderBy(device => device.Name).ToList();
        }
        finally { _operations.Release(); }
    }

    /// <summary>Collects advertisements for <paramref name="duration"/>, or until <paramref name="sought"/> advertises.</summary>
    private async Task ScanDevicesAsync(ESPHomeApiConnection session, TimeSpan duration, ulong? sought,
        CancellationToken cancellationToken)
    {
        _devices.Clear();
        _advertisements.Clear();
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _soughtAddress = sought ?? 0;
        _sought = sought.HasValue ? found : null;
        _scanning = true;
        try
        {
            await Task.WhenAny(found.Task, Task.Delay(duration, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.IsConnected)
                throw new IOException("The ESPHome proxy disconnected during discovery.");
        }
        finally
        {
            _scanning = false;
            _sought = null;
        }
    }

    /// <summary>
    /// Connects through the relay to a device chosen from <see cref="ScanAsync"/>. Returns false, releasing the device
    /// but keeping the relay session, when it lacks <paramref name="serviceUuid"/>; throws with a reason the user can
    /// act on when the relay or the device cannot be reached.
    /// </summary>
    public override async Task<bool> ConnectAsync(Guid serviceUuid, string? deviceName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            throw new ArgumentException("Select a treadmill discovered by the ESPHome proxy.");
        var selectedAddress = ParseSelectedAddress(deviceName);
        await _operations.WaitAsync(cancellationToken);
        try
        {
            await DisconnectDeviceAsync();
            _trace.Reset();
            _tracedAddress = selectedAddress;
            if (_advertisements.TryGetValue(selectedAddress, out var heard))
                foreach (var payload in heard)
                    _trace.Advertisement(FormatAddress(selectedAddress), payload);
            var session = await GetSessionAsync(cancellationToken);
            await ReleaseStaleLinkAsync(session, selectedAddress, cancellationToken);
            _devices.TryGetValue(selectedAddress, out var device);
            if (device == null)
            {
                await ScanDevicesAsync(session, TimeSpan.FromSeconds(10), selectedAddress, cancellationToken);
                _devices.TryGetValue(selectedAddress, out device);
            }
            if (device == null)
                throw new InvalidOperationException("The selected treadmill was not found near the proxy. Check that it is on and not connected to another app; if this keeps happening, power-cycle the relay.");

            // A previous PC/API session can leave this BLE link alive on the
            // proxy. Reset it before discovering a fresh service database.
            await session.RequestAsync(ApiMessageType.BluetoothDeviceRequest,
                new BluetoothDeviceRequest { Address = device.Address, RequestType = BluetoothDeviceRequestType.Disconnect },
                ApiMessageType.BluetoothDeviceConnectionResponse, BluetoothDeviceConnectionResponse.Parser,
                response => response.Address == device.Address && !response.Connected,
                cancellationToken: cancellationToken, timeout: TimeSpan.FromSeconds(5));
            _address = device.Address;
            _deviceName = device.DisplayName;
            var connected = await session.RequestAsync(ApiMessageType.BluetoothDeviceRequest,
                new BluetoothDeviceRequest
                {
                    Address = device.Address,
                    RequestType = BluetoothDeviceRequestType.ConnectV3WithoutCache,
                    HasAddressType = true,
                    AddressType = device.AddressType
                }, ApiMessageType.BluetoothDeviceConnectionResponse, BluetoothDeviceConnectionResponse.Parser,
                response => response.Address == device.Address, cancellationToken: cancellationToken,
                timeout: TimeSpan.FromSeconds(20));
            if (!connected.Connected || connected.Error != 0)
                throw new IOException($"ESPHome could not connect to the treadmill (BLE error {connected.Error}). Check that another app is not connected and that a proxy connection slot is available.");

            var services = new List<BluetoothGATTService>();
            void CollectServices(ESPHomePacket packet)
            {
                if (packet.Type != ApiMessageType.BluetoothGattGetServicesResponse)
                    return;
                var response = BluetoothGATTGetServicesResponse.Parser.ParseFrom(packet.Payload);
                if (response.Address == device.Address)
                    services.AddRange(response.Services);
            }
            session.PacketReceived += CollectServices;
            try
            {
                await session.RequestAsync(ApiMessageType.BluetoothGattGetServicesRequest,
                    new BluetoothGATTGetServicesRequest { Address = device.Address },
                    ApiMessageType.BluetoothGattGetServicesDoneResponse, BluetoothGATTGetServicesDoneResponse.Parser,
                    response => response.Address == device.Address, packet => GetGattFailure(packet, device.Address),
                    cancellationToken, TimeSpan.FromSeconds(20));
            }
            finally { session.PacketReceived -= CollectServices; }

            var service = services.SingleOrDefault(candidate => DecodeUuid(candidate.Uuid, candidate.ShortUuid) == serviceUuid);
            if (service == null)
            {
                _logger.LogWarning("Service {ServiceUuid} not found on {Name}", serviceUuid, device.DisplayName);
                await DisconnectDeviceAsync();
                return false;
            }
            // Some characteristics a driver uses live outside the service used to connect, whose own come first.
            foreach (var characteristic in services.OrderByDescending(candidate => candidate == service)
                         .SelectMany(candidate => candidate.Characteristics))
            {
                var uuid = DecodeUuid(characteristic.Uuid, characteristic.ShortUuid);
                _characteristics.TryAdd(uuid, characteristic);
                _handleUuids[characteristic.Handle] = uuid;
            }
            if (!session.IsConnected || _address != device.Address)
                throw new IOException("The treadmill disconnected during service discovery.");
            _ready = true;
            ReportRssi(device.Rssi);
            if (_described.TryAdd(device.Address, true))
            {
                _trace.Services(device.DisplayName, services.Select(candidate => (DecodeUuid(candidate.Uuid, candidate.ShortUuid),
                    (IReadOnlyCollection<(Guid, uint)>?)candidate.Characteristics
                        .Select(characteristic => (DecodeUuid(characteristic.Uuid, characteristic.ShortUuid), characteristic.Properties))
                        .ToList())).ToList());
                _ = ReadDeviceInformationAsync(device.DisplayName,
                    services.FirstOrDefault(candidate => DecodeUuid(candidate.Uuid, candidate.ShortUuid) == BluetoothTrace.DeviceInformationService));
            }
            return true;
        }
        catch
        {
            // Release the BLE link when the API is still reachable, then discard
            // the API session. A later connect also resets any surviving link.
            await CloseSessionAsync();
            throw;
        }
        finally { _operations.Release(); }
    }

    /// <summary>
    /// Releases a link the relay still holds to <paramref name="address"/> from an earlier session. A treadmill stops
    /// advertising while it thinks it is connected, so a link the relay never finished tearing down hides it from scans.
    /// Throws when the relay does not release it.
    /// </summary>
    private async Task ReleaseStaleLinkAsync(ESPHomeApiConnection session, ulong address, CancellationToken cancellationToken)
    {
        var slots = await WaitForSlotsAsync(_ => true, SlotReportTimeout, cancellationToken);
        if (slots == null || !slots.Allocated.Contains(address))
            return;

        _logger.LogWarning("Relay {Host} still holds a Bluetooth connection to {Address} ({Free} of {Limit} slots free); releasing it",
            _settings.Host, FormatAddress(address), slots.Free, slots.Limit);
        await session.SendAsync(ApiMessageType.BluetoothDeviceRequest,
            new BluetoothDeviceRequest { Address = address, RequestType = BluetoothDeviceRequestType.Disconnect },
            cancellationToken);
        slots = await WaitForSlotsAsync(current => !current.Allocated.Contains(address), StaleLinkReleaseTimeout,
            cancellationToken);
        if (!session.IsConnected)
            throw new ESPHomeConnectionException(
                $"Relay {_settings.Host} closed its session while releasing its earlier Bluetooth connection to {FormatAddress(address)}. Power-cycle the relay if this repeats.");
        if (slots!.Allocated.Contains(address))
            throw new ESPHomeConnectionException(
                $"Relay {_settings.Host} is still holding a stalled Bluetooth connection to {FormatAddress(address)}. Power-cycle the relay if this repeats.");
        _logger.LogInformation("Relay {Host} released its connection to {Address}", _settings.Host, FormatAddress(address));
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the relay's slot report to satisfy <paramref name="done"/>, and returns
    /// the latest report, if any.
    /// </summary>
    private async Task<ConnectionSlots?> WaitForSlotsAsync(Func<ConnectionSlots, bool> done, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            // Take the signal before the report, so a report landing in between still wakes this wait.
            var reported = Volatile.Read(ref _slotsReported);
            var slots = _slots;
            var remaining = timeout - waited.Elapsed;
            if ((slots != null && done(slots)) || remaining <= TimeSpan.Zero)
                return slots;
            try { await reported.Task.WaitAsync(remaining, cancellationToken); }
            catch (TimeoutException) { return _slots; }
        }
    }

    public override async Task<bool> SubscribeAsync(Guid characteristicUuid, Action<byte[]>? callback,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await RunGattAsync(async (session, address) =>
            {
                if (!_characteristics.TryGetValue(characteristicUuid, out var characteristic))
                    return false;
                if (callback == null)
                    return true;
                if ((characteristic.Properties & (16 | 32)) == 0)
                    return false;

                _subscriptions[characteristic.Handle] = callback;
                try
                {
                    await SetNotifyAsync(session, address, characteristic, true, cancellationToken);
                    return true;
                }
                catch
                {
                    _subscriptions.TryRemove(characteristic.Handle, out _);
                    throw;
                }
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsOperationFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to subscribe to {Uuid}", characteristicUuid);
            return false;
        }
    }

    public override async Task UnsubscribeAsync(Guid characteristicUuid) =>
        await RunGattAsync(async (session, address) =>
        {
            if (_characteristics.TryGetValue(characteristicUuid, out var characteristic) &&
                _subscriptions.ContainsKey(characteristic.Handle))
            {
                await SetNotifyAsync(session, address, characteristic, false, CancellationToken.None);
                _subscriptions.TryRemove(characteristic.Handle, out _);
            }
            return true;
        }, CancellationToken.None);

    private static async Task SetNotifyAsync(ESPHomeApiConnection session, ulong address,
        BluetoothGATTCharacteristic characteristic, bool enable, CancellationToken cancellationToken)
    {
        var descriptor = characteristic.Descriptors.SingleOrDefault(candidate =>
            DecodeUuid(candidate.Uuid, candidate.ShortUuid) == Guid.Parse("00002902-0000-1000-8000-00805f9b34fb"))
            ?? throw new InvalidOperationException("The treadmill characteristic has no notification configuration descriptor.");
        Task<BluetoothGATTNotifyResponse> RegisterAsync() => session.RequestAsync(ApiMessageType.BluetoothGattNotifyRequest,
            new BluetoothGATTNotifyRequest { Address = address, Handle = characteristic.Handle, Enable = enable },
            ApiMessageType.BluetoothGattNotifyResponse, BluetoothGATTNotifyResponse.Parser,
            response => response.Address == address && response.Handle == characteristic.Handle,
            packet => GetGattFailure(packet, address, characteristic.Handle), cancellationToken);

        if (enable)
            await RegisterAsync();
        // ESPHome registers the local notification handler only. The API client
        // must enable Notify (0x0001) or Indicate (0x0002) on the peripheral CCCD.
        var value = enable ? ((characteristic.Properties & 16) != 0 ? (byte)1 : (byte)2) : (byte)0;
        await session.RequestAsync(ApiMessageType.BluetoothGattWriteDescriptorRequest,
            new BluetoothGATTWriteDescriptorRequest
            {
                Address = address,
                Handle = descriptor.Handle,
                Data = ByteString.CopyFrom(new byte[] { value, 0 })
            }, ApiMessageType.BluetoothGattWriteResponse, BluetoothGATTWriteResponse.Parser,
            response => response.Address == address && response.Handle == descriptor.Handle,
            packet => GetGattFailure(packet, address, descriptor.Handle), cancellationToken);
        if (!enable)
            await RegisterAsync();
    }

    /// <summary>
    /// Sends one write and waits for the relay's result. A write that fails or times out is never sent again; a
    /// timeout also closes the relay session. ESPHome reports a result for writes without response too, once sent.
    /// </summary>
    public override async Task<bool> WriteAsync(Guid characteristicUuid, byte[] command, bool withResponse = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await RunGattAsync(async (session, address) =>
            {
                var characteristic = GetCharacteristic(characteristicUuid);
                if ((characteristic.Properties & (4 | 8)) == 0)
                    throw new InvalidOperationException("The Bluetooth characteristic is not writable.");
                _trace.Sent(characteristicUuid, command);
                // A characteristic without write-without-response only takes acknowledged writes. A GATT write
                // result does not mean the treadmill accepted the application-level command.
                await session.RequestAsync(ApiMessageType.BluetoothGattWriteRequest,
                    new BluetoothGATTWriteRequest
                    {
                        Address = address,
                        Handle = characteristic.Handle,
                        Response = withResponse || (characteristic.Properties & 4) == 0,
                        Data = ByteString.CopyFrom(command)
                    }, ApiMessageType.BluetoothGattWriteResponse, BluetoothGATTWriteResponse.Parser,
                    response => response.Address == address && response.Handle == characteristic.Handle,
                    packet => GetGattFailure(packet, address, characteristic.Handle), cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsOperationFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to write {Command} to {Uuid}", Convert.ToHexString(command), characteristicUuid);
            return false;
        }
    }

    public override async Task<byte[]?> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        try
        {
            return await RunGattAsync<byte[]?>(async (session, address) =>
            {
                // Drivers may read optional range characteristics.
                if (!_characteristics.TryGetValue(characteristicUuid, out var characteristic))
                    return null;
                var response = await session.RequestAsync(ApiMessageType.BluetoothGattReadRequest,
                    new BluetoothGATTReadRequest { Address = address, Handle = characteristic.Handle },
                    ApiMessageType.BluetoothGattReadResponse, BluetoothGATTReadResponse.Parser,
                    response => response.Address == address && response.Handle == characteristic.Handle,
                    packet => GetGattFailure(packet, address, characteristic.Handle), cancellationToken,
                    ReadTimeout, abortOnTimeout: false);
                var value = response.Data.ToByteArray();
                _trace.Read(characteristicUuid, value);
                return value;
            }, cancellationToken);
        }
        catch (Exception ex) when (IsOperationFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to read {Uuid}", characteristicUuid);
            return null;
        }
    }

    /// <summary>
    /// Whether a GATT operation failed in the relay or the link: an error reply, a lost session, or a timeout, which
    /// has already closed the session unless the operation was a read. Only the caller's own cancellation is not a failure.
    /// </summary>
    private static bool IsOperationFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is IOException or TimeoutException ||
        (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private async Task<T> RunGattAsync<T>(Func<ESPHomeApiConnection, ulong, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _generation);
        await _operations.WaitAsync(cancellationToken);
        try
        {
            if (!IsConnected || generation != Volatile.Read(ref _generation))
                throw new IOException("The treadmill is disconnected. Reconnect before sending commands.");
            return await operation(_session!, _address);
        }
        finally { _operations.Release(); }
    }

    private BluetoothGATTCharacteristic GetCharacteristic(Guid uuid) =>
        _characteristics.TryGetValue(uuid, out var characteristic) ? characteristic :
            throw new InvalidOperationException($"Bluetooth characteristic {uuid} was not found.");

    private static Exception? GetGattFailure(ESPHomePacket packet, ulong address, uint? handle = null)
    {
        if (packet.Type == ApiMessageType.BluetoothGattErrorResponse)
        {
            var error = BluetoothGATTErrorResponse.Parser.ParseFrom(packet.Payload);
            if (error.Address == address && (!handle.HasValue || error.Handle == handle.Value))
                return new IOException($"ESPHome BLE operation failed (handle {error.Handle}, error {error.Error}).");
        }
        if (packet.Type == ApiMessageType.BluetoothDeviceConnectionResponse)
        {
            var state = BluetoothDeviceConnectionResponse.Parser.ParseFrom(packet.Payload);
            if (state.Address == address && !state.Connected)
                return new IOException($"The treadmill's Bluetooth connection was lost (error {state.Error}).");
        }
        return null;
    }

    private void HandlePacket(ESPHomePacket packet)
    {
        switch (packet.Type)
        {
            case ApiMessageType.BluetoothLeRawAdvertisementsResponse:
                // The stream stays open all session, so a connected treadmill that keeps advertising keeps its signal current.
                var connected = _address;
                foreach (var advertisement in BluetoothLERawAdvertisementsResponse.Parser.ParseFrom(packet.Payload).Advertisements)
                {
                    if (connected != 0 && advertisement.Address == connected)
                        ReportRssi(advertisement.Rssi);
                    if (advertisement.Address == _tracedAddress)
                        _trace.Advertisement(FormatAddress(advertisement.Address), advertisement.Data.Span);
                    if (!_scanning)
                        continue;
                    KeepAdvertisement(advertisement.Address, advertisement.Data.ToByteArray());
                    var name = ReadAdvertisedName(advertisement.Data.Span);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    _devices[advertisement.Address] =
                        new DiscoveredDevice(advertisement.Address, advertisement.AddressType, name, advertisement.Rssi);
                    if (advertisement.Address == _soughtAddress)
                        _sought?.TrySetResult();
                }
                break;
            case ApiMessageType.BluetoothGattNotifyDataResponse:
                var data = BluetoothGATTNotifyDataResponse.Parser.ParseFrom(packet.Payload);
                if (data.Address == _address)
                {
                    NoteActivity();
                    if (_handleUuids.TryGetValue(data.Handle, out var source))
                        _trace.Received(source, data.Data.ToByteArray());
                    else
                        _trace.Received(data.Handle, data.Data.ToByteArray());
                }
                // Read the generation first, so a frame racing a disconnect is tagged with the link it came from.
                var generation = Volatile.Read(ref _generation);
                if (data.Address == _address && _subscriptions.TryGetValue(data.Handle, out var callback) &&
                    !_notifications.Writer.TryWrite(new Notification(generation, data.Handle, callback, data.Data.ToByteArray())))
                {
                    // Dropping a frame could lose a command reply, so end the session instead and let it reconnect.
                    _logger.LogError("The treadmill driver fell {Backlog} notifications behind; closing the ESPHome proxy session",
                        NotificationBacklog);
                    _session?.Abort(new IOException("The treadmill driver stopped keeping up with notifications."));
                }
                break;
            case ApiMessageType.BluetoothConnectionsFreeResponse:
                var free = BluetoothConnectionsFreeResponse.Parser.ParseFrom(packet.Payload);
                _slots = new ConnectionSlots(free.Free, free.Limit, free.Allocated.Where(address => address != 0).ToArray());
                Interlocked.Exchange(ref _slotsReported, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult();
                _logger.LogDebug("Relay {Host} has {Free} of {Limit} Bluetooth connection slots free", _settings.Host,
                    free.Free, free.Limit);
                break;
            case ApiMessageType.BluetoothDeviceConnectionResponse:
                var state = BluetoothDeviceConnectionResponse.Parser.ParseFrom(packet.Payload);
                if (state.Address == _address && !state.Connected)
                {
                    var reason = $"Relay {_settings.Host} reported {Label(_deviceName ?? FormatAddress(state.Address))} " +
                                 $"disconnected ({DescribeDisconnectCode(state.Error)}; {LinkSummary})";
                    _logger.LogWarning("{Reason}", reason);
                    ClearDevice(reason);
                }
                break;
        }
    }

    /// <summary>
    /// The relay's disconnect code, raw, with the Bluetooth specification's name for the common ones.
    /// </summary>
    private static string DescribeDisconnectCode(int code)
    {
        var name = code switch
        {
            0 => "no error",
            0x08 => "connection timeout: the signal was lost",
            0x13 => "the treadmill ended the connection",
            0x16 => "the relay ended the connection",
            0x22 => "link layer response timeout",
            0x3E => "connection failed to be established",
            _ => null
        };
        return name == null ? $"code 0x{code:X2} ({code})" : $"code 0x{code:X2}, {name}";
    }

    private async Task PumpNotificationsAsync()
    {
        await foreach (var notification in _notifications.Reader.ReadAllAsync())
        {
            // Skip frames queued for a link or subscription that has since ended.
            if (notification.Generation != Volatile.Read(ref _generation) ||
                !_subscriptions.TryGetValue(notification.Handle, out var current) ||
                !ReferenceEquals(current, notification.Callback))
                continue;
            try { notification.Callback(notification.Data); }
            catch (Exception ex) { _logger.LogError(ex, "Error handling treadmill telemetry from ESPHome"); }
        }
    }

    private void KeepAdvertisement(ulong address, byte[] payload) =>
        _advertisements.AddOrUpdate(address, [payload], (_, kept) =>
            kept.Any(existing => existing.AsSpan().SequenceEqual(payload)) ? kept
                : [.. kept.TakeLast(AdvertisementsKept - 1), payload]);

    /// <summary>
    /// Reads and logs the device's Device Information fields that it marks readable, after the connection is ready and
    /// between the driver's own operations. Stops at the first failure, or once the link changes. A field that doesn't
    /// answer keeps the session open and holds up the driver for at most <see cref="DeviceInformationReadTimeout"/>.
    /// </summary>
    private async Task ReadDeviceInformationAsync(string device, BluetoothGATTService? service)
    {
        if (service == null)
            return;
        var generation = Volatile.Read(ref _generation);
        var values = new List<(Guid, byte[])>();
        foreach (var (uuid, _, _) in BluetoothTrace.DeviceInformationFields)
        {
            var characteristic = service.Characteristics.FirstOrDefault(candidate =>
                DecodeUuid(candidate.Uuid, candidate.ShortUuid) == uuid && (candidate.Properties & 2) != 0);
            if (characteristic == null)
                continue;
            try
            {
                var value = await RunGattAsync(async (session, address) =>
                {
                    if (generation != Volatile.Read(ref _generation))
                        throw new IOException("The treadmill reconnected.");
                    var response = await session.RequestAsync(ApiMessageType.BluetoothGattReadRequest,
                        new BluetoothGATTReadRequest { Address = address, Handle = characteristic.Handle },
                        ApiMessageType.BluetoothGattReadResponse, BluetoothGATTReadResponse.Parser,
                        response => response.Address == address && response.Handle == characteristic.Handle,
                        packet => GetGattFailure(packet, address, characteristic.Handle),
                        timeout: DeviceInformationReadTimeout, abortOnTimeout: false);
                    return response.Data.ToByteArray();
                }, CancellationToken.None);
                values.Add((uuid, value));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "Stopped reading Device Information from {Device}", device);
                break;
            }
        }
        _trace.DeviceInformation(device, values);
    }

    private static string? ReadAdvertisedName(ReadOnlySpan<byte> data)
    {
        string? shortName = null;
        for (var offset = 0; offset < data.Length;)
        {
            var length = data[offset++];
            if (length == 0 || offset + length > data.Length)
                break;
            var type = data[offset];
            if (type == 9)
                return Encoding.UTF8.GetString(data.Slice(offset + 1, length - 1)).TrimEnd('\0');
            if (type == 8)
                shortName = Encoding.UTF8.GetString(data.Slice(offset + 1, length - 1)).TrimEnd('\0');
            offset += length;
        }
        return shortName;
    }

    private static Guid DecodeUuid(IList<ulong> words, uint shortUuid)
    {
        if (shortUuid != 0)
            return Guid.Parse($"{shortUuid:x8}-0000-1000-8000-00805f9b34fb");
        var hex = $"{words.ElementAtOrDefault(0):x16}{words.ElementAtOrDefault(1):x16}";
        return Guid.ParseExact(hex, "N");
    }

    private static ulong ParseSelectedAddress(string deviceName)
    {
        if (TryParseAddress(deviceName, out var address))
            return address;
        throw new ArgumentException("Scan with the ESPHome proxy and select a device that includes its Bluetooth address.");
    }

    private void HandleSessionClosed(Exception error)
    {
        var cause = error.InnerException is { } inner ? $"{error.Message} ({inner.GetType().Name}: {inner.Message})" : error.Message;
        var reason = $"Relay session to {_settings.Host}:{_settings.Port} closed: {cause}; {LinkSummary}";
        _logger.LogWarning(error.InnerException, "ESPHome proxy connection closed: {Reason}", reason);
        ClearDevice(reason);
    }

    private void ClearDevice(string reason)
    {
        var wasReady = _ready;
        _ready = false;
        Interlocked.Increment(ref _generation);
        _address = 0;
        _tracedAddress = 0;
        _characteristics.Clear();
        _handleUuids.Clear();
        _subscriptions.Clear();
        ClearRssi();
        if (wasReady)
            RaiseConnectionLost(reason);
    }

    private async Task DisconnectDeviceAsync()
    {
        var address = _address;
        ClearDevice("Disconnected by FitOSC");
        if (address != 0 && _session?.IsConnected == true)
        {
            await _session.RequestAsync(ApiMessageType.BluetoothDeviceRequest,
                new BluetoothDeviceRequest { Address = address, RequestType = BluetoothDeviceRequestType.Disconnect },
                ApiMessageType.BluetoothDeviceConnectionResponse, BluetoothDeviceConnectionResponse.Parser,
                response => response.Address == address && !response.Connected,
                timeout: TimeSpan.FromSeconds(5));
        }
    }

    private async Task CloseSessionAsync()
    {
        var session = _session;
        if (session == null)
            return;
        session.PacketReceived -= HandlePacket;
        session.ConnectionClosed -= HandleSessionClosed;
        _wifiSignal?.Dispose();
        _wifiSignal = null;
        try { await DisconnectDeviceAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not release the proxy's Bluetooth link before closing"); }
        finally
        {
            _session = null;
            ClearDevice("Relay session closed by FitOSC");
            await session.DisposeAsync();
        }
    }

    public override async Task DisconnectAsync()
    {
        await _operations.WaitAsync();
        try
        {
            try { await DisconnectDeviceAsync(); }
            finally { await CloseSessionAsync(); }
        }
        finally { _operations.Release(); }
    }

    public override Task<string> GetDeviceInfoAsync() => Task.FromResult(
        $"ESPHome proxy: {_settings.Host}:{_settings.Port}\nFirmware: {_session?.DeviceInfo?.EsphomeVersion ?? "not connected"}\n" +
        $"Treadmill: {(IsConnected ? _deviceName : "not connected")}\nCharacteristics: {_characteristics.Count}");

    /// <summary>
    /// Waits for the notification consumer after disconnecting, which already stopped new frames from being delivered.
    /// </summary>
    protected override async Task OnDispose()
    {
        _notifications.Writer.TryComplete();
        await _notificationPump;
    }

    // _operations is not disposed: a driver's late command after disposal then reports a disconnect instead of throwing
    // ObjectDisposedException. Disconnecting already closed the relay session.
}
