using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using FitOSC.Utilities.BLE.BlueZ;
using Tmds.DBus;

namespace FitOSC.Utilities.BLE;

/// <summary>
/// BLE through this PC's own Bluetooth on Linux, using BlueZ. Throws <see cref="BluetoothUnavailableException"/> with a
/// reason for the user when Bluetooth is off or cannot be used.
/// </summary>
/// <remarks>
/// Devices are named with their address, so two of the same model stay apart, and are connected by that address.
/// </remarks>
public sealed class LinuxBluetoothClient(ILogger<LinuxBluetoothClient> logger) : BaseBluetoothClient
{
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(10);

    // BlueZ publishes what discovery hears as device properties; this is how often they are looked at.
    private static readonly TimeSpan DiscoveryPollInterval = TimeSpan.FromMilliseconds(400);

    // Bounds connecting without a scan, so a treadmill that is off still leaves time for the scan.
    private static readonly TimeSpan KnownDeviceTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeviceInformationReadTimeout = TimeSpan.FromSeconds(5);

    // Closing the app waits 3 s for the treadmill to be released.
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(2);

    // BlueZ's reason for a link that ended because the device no longer has the key from an earlier pairing.
    private const string KeyRejectedReason = "org.bluez.Reason.Authentication";

    private const int WriteAttempts = 3;
    private static readonly TimeSpan WriteRetryDelay = TimeSpan.FromMilliseconds(100);

    // Treadmills connected before with their last signal, by name, shared by every client so a reconnect skips the scan.
    private static readonly ConcurrentDictionary<string, (ObjectPath Path, int? Rssi)> KnownDevices =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _connectionLock = new(1, 1);

    // BlueZ refuses a write to a characteristic while another to it is unfinished.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly BluetoothTrace _trace = new(logger);
    private BlueZConnection? _bluez;
    private volatile Link? _link;

    public override bool IsConnected => _link?.IsUp == true;

    public override string? DeviceName => _link is { IsUp: true } link ? link.Name : null;

    public override async Task<IReadOnlyList<ScannedDevice>> ScanAsync(TimeSpan duration, Guid? serviceUuidFilter = null,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Starting BLE scan for {Duration} seconds{Filter}...", duration.TotalSeconds,
            serviceUuidFilter.HasValue ? $" (filtering by service {serviceUuidFilter.Value})" : "");

        using var bluez = await BlueZConnection.OpenAsync(cancellationToken);
        var heard = new Dictionary<ulong, BlueZDevice>();
        // A device usually stops advertising while something is connected to it, which hides it from the scan.
        var connected = new HashSet<string>();
        await DiscoverAsync(bluez, duration, devices =>
        {
            foreach (var device in devices)
            {
                if (device.Rssi == null)
                    connected.Add(DisplayName(device));
                // Many devices only show their services after connecting, so one that lists none is kept.
                else if (serviceUuidFilter is not { } service || device.Services.Count == 0 || device.Services.Contains(service))
                    heard[device.Address] = device;
            }
            return false;
        }, cancellationToken);

        var named = heard.Values.Where(device => !string.IsNullOrWhiteSpace(device.Name))
            .Select(device => new ScannedDevice(DisplayName(device), device.Rssi!.Value)).OrderBy(device => device.Name).ToList();
        var unnamed = heard.Values.Where(device => string.IsNullOrWhiteSpace(device.Name) && device.Services.Count > 0)
            .Select(device => $"{FormatAddress(device.Address)} [{string.Join(", ", device.Services)}]").ToList();
        logger.LogInformation(
            "BLE scan completed. Found {Count} devices: {Names}. Unnamed with services: {Unnamed}. Already connected: {Connected}",
            named.Count, string.Join(", ", named.Select(device => $"{device.Name} ({device.Rssi} dBm)")),
            unnamed.Count == 0 ? "none" : string.Join("; ", unnamed), connected.Count == 0 ? "none" : string.Join(", ", connected));
        return named;
    }

    public override async Task<bool> ConnectAsync(Guid serviceUuid, string? deviceName, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            // Release anything left from a previous session, including one that dropped on its own.
            await TearDownAsync();
            _trace.Reset();
            var elapsed = Stopwatch.StartNew();
            try
            {
                return await FindAndOpenAsync(serviceUuid, deviceName?.Trim(), elapsed, cancellationToken);
            }
            catch (Exception ex)
            {
                await TearDownAsync();
                if (cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("BLE connection cancelled after {Elapsed} ms", elapsed.ElapsedMilliseconds);
                    throw new OperationCanceledException(ex.Message, ex, cancellationToken);
                }
                if (ex is BluetoothUnavailableException)
                    throw;
                if (BlueZConnection.DescribeUnavailable(ex) is { } unavailable)
                    throw new BluetoothUnavailableException(unavailable, ex);
                logger.LogError(ex, "Failed to connect after {Elapsed} ms", elapsed.ElapsedMilliseconds);
                return false;
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<bool> FindAndOpenAsync(Guid serviceUuid, string? name, Stopwatch elapsed,
        CancellationToken cancellationToken)
    {
        var bluez = _bluez = await BlueZConnection.OpenAsync(cancellationToken);

        // A treadmill connected before is opened directly: BlueZ links up as soon as it advertises. The scan remains for
        // a first connect, when BlueZ has forgotten the device, or when it does not answer.
        if (!string.IsNullOrEmpty(name) && KnownDevices.TryGetValue(name, out var known))
        {
            var objects = await bluez.GetObjectsAsync(cancellationToken);
            if (objects.PoweredAdapter() is var adapter && objects.Devices(adapter).FirstOrDefault(item => item.Path == known.Path) is { } device)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(KnownDeviceTimeout);
                try
                {
                    var opened = await OpenAsync(bluez, device with { Rssi = device.Rssi ?? known.Rssi }, serviceUuid, timeout.Token);
                    logger.LogInformation("{Name} answered at its known address in {Elapsed} ms", name, elapsed.ElapsedMilliseconds);
                    return opened;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Opening {Name} at its known address failed", name);
                    await CloseLinkAsync();
                }
            }
            logger.LogInformation("{Name} did not answer at its known address; scanning", name);
        }

        var found = await FindDeviceAsync(bluez, serviceUuid, name, cancellationToken);
        if (found == null)
        {
            logger.LogWarning("BLE scan timed out after {Elapsed} ms", elapsed.ElapsedMilliseconds);
            await TearDownAsync();
            return false;
        }

        logger.LogInformation("Scan completed in {Elapsed} ms", elapsed.ElapsedMilliseconds);
        if (!await OpenAsync(bluez, found, serviceUuid, cancellationToken))
            return false;
        if (!string.IsNullOrEmpty(name))
            KnownDevices[name] = (found.Path, found.Rssi);
        return true;
    }

    /// <summary>Scans until the wanted device is heard, or null when it is not within <see cref="ScanTimeout"/>.</summary>
    private async Task<BlueZDevice?> FindDeviceAsync(BlueZConnection bluez, Guid serviceUuid, string? name,
        CancellationToken cancellationToken)
    {
        // A chosen device must match by address, or by name when it was saved without one; any device offering the service
        // is only taken when none was chosen, so a neighbouring treadmill with the same service is never connected instead.
        Func<BlueZDevice, bool> wanted = string.IsNullOrEmpty(name) ? device => device.Services.Contains(serviceUuid)
            : TryParseAddress(name, out var address) ? device => device.Address == address
            : device => string.Equals(device.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase);

        logger.LogInformation("Starting BLE scan for service {ServiceUuid}, device name filter: {DeviceName}...", serviceUuid,
            name ?? "<any>");
        BlueZDevice? found = null;
        await DiscoverAsync(bluez, ScanTimeout, devices =>
        {
            found = devices.Where(wanted).MaxBy(device => device.Rssi ?? int.MinValue);
            return found != null;
        }, cancellationToken);
        if (found == null)
            return null;

        logger.LogInformation("Discovered device {Name}, signal {Rssi}", DisplayName(found),
            found.Rssi is { } rssi ? $"{rssi} dBm" : "unknown because it is already connected");
        logger.LogInformation("Advertisement from {Address}: {Data}", FormatAddress(found.Address), found.Advertisement);
        return found;
    }

    /// <summary>
    /// Runs LE discovery for a while, passing every device heard or already connected to <paramref name="inspect"/> until
    /// it returns true. Discovery has stopped when this returns, since some adapters cannot connect while scanning.
    /// </summary>
    private async Task DiscoverAsync(BlueZConnection bluez, TimeSpan duration, Func<IReadOnlyList<BlueZDevice>, bool> inspect,
        CancellationToken cancellationToken)
    {
        var path = (await bluez.GetObjectsAsync(cancellationToken)).PoweredAdapter();
        var adapter = bluez.Proxy<IAdapter>(path);
        await bluez.CallServiceAsync(adapter.SetDiscoveryFilterAsync(new Dictionary<string, object> { ["Transport"] = "le" }),
            cancellationToken);
        await bluez.CallServiceAsync(adapter.StartDiscoveryAsync(), cancellationToken);
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                var objects = await bluez.GetObjectsAsync(cancellationToken);
                // Turning Bluetooth off or unplugging the adapter ends discovery without an error.
                objects.PoweredAdapter();
                // BlueZ remembers devices it no longer hears; only a signal or a link shows one is there.
                var devices = objects.Devices(path).Where(device => device.Rssi != null || device.Connected).ToList();
                var remaining = duration - elapsed.Elapsed;
                if (inspect(devices) || remaining <= TimeSpan.Zero)
                    return;
                await Task.Delay(remaining < DiscoveryPollInterval ? remaining : DiscoveryPollInterval, cancellationToken);
            }
        }
        finally
        {
            try
            {
                await BlueZConnection.WaitAsync(adapter.StopDiscoveryAsync(), DisconnectTimeout, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not stop discovery");
            }
        }
    }

    /// <summary>
    /// Connects a device and waits for its services. Returns false, leaving nothing open, when it lacks
    /// <paramref name="serviceUuid"/>; throws when it cannot be connected.
    /// </summary>
    private async Task<bool> OpenAsync(BlueZConnection bluez, BlueZDevice device, Guid serviceUuid,
        CancellationToken cancellationToken)
    {
        var proxy = bluez.Proxy<IDevice>(device.Path);
        var link = new Link(DisplayName(device), proxy);
        _link = link;

        // Watched before connecting, so nothing that happens from then on is missed.
        await bluez.CallServiceAsync(proxy.WatchDisconnectedAsync(ended =>
        {
            link.KeyRejected = ended.reason == KeyRejectedReason;
            link.DisconnectReason = ended.message;
        }), cancellationToken);
        await bluez.CallServiceAsync(proxy.WatchPropertiesAsync(changes => OnDeviceChanged(link, changes)), cancellationToken);
        await bluez.CallServiceAsync(bluez.Proxy<IObjectManager>("/").WatchInterfacesRemovedAsync(removed =>
        {
            if (removed.path == device.Path && removed.interfaces.Contains(BlueZObjects.DeviceInterface))
                Drop(link, "the Bluetooth adapter or device was removed");
        }), cancellationToken);
        await bluez.WatchServiceAsync(() => Drop(link, "the Bluetooth service stopped"), cancellationToken);

        logger.LogInformation("Connecting to {Name} ({Pairing})", link.Name, device.Paired ? "paired" : "not paired");
        try
        {
            // Not limited here: BlueZ gives up on a device that does not answer, and the caller has its own limit.
            await BlueZConnection.WaitAsync(proxy.ConnectAsync(), Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (DBusException ex) when (ex.ErrorName == "org.bluez.Error.AlreadyConnected")
        {
            logger.LogDebug("{Name} was already connected", link.Name);
        }

        var objects = await bluez.GetObjectsAsync(cancellationToken);
        if (objects.Device(device.Path)?.ServicesResolved != true)
        {
            try
            {
                await link.ServicesResolved.WaitAsync(cancellationToken);
            }
            catch (IOException) when (device.Paired && link.KeyRejected)
            {
                // BlueZ encrypts every link to a paired device, so it fails the same way until the pairing is forgotten.
                logger.LogWarning("{Name} rejected its saved pairing; removing it so the next attempt starts without one", link.Name);
                await bluez.CallServiceAsync(bluez.Proxy<IAdapter>(objects.PoweredAdapter()).RemoveDeviceAsync(device.Path), cancellationToken);
                throw;
            }
            objects = await bluez.GetObjectsAsync(cancellationToken);
        }

        var services = objects.Services(device.Path);
        _trace.Services(link.Name, services.Select(service => (service.Uuid,
            (IReadOnlyCollection<(Guid, uint)>?)service.Characteristics
                .Select(characteristic => (characteristic.Uuid, characteristic.Properties)).ToList())).ToList());
        if (services.All(service => service.Uuid != serviceUuid))
        {
            logger.LogWarning("Service {ServiceUuid} not found on {Name}", serviceUuid, link.Name);
            await TearDownAsync();
            return false;
        }

        // The service used to connect comes first; some vendor characteristics live outside it.
        foreach (var characteristic in services.OrderByDescending(service => service.Uuid == serviceUuid)
                     .SelectMany(service => service.Characteristics))
            link.Characteristics.TryAdd(characteristic.Uuid, characteristic);

        if (!link.TryGoUp())
            throw new IOException("The device disconnected while connecting.");
        logger.LogInformation("Connected to {Name} with service {ServiceUuid}", link.Name, serviceUuid);
        if (device.Rssi is { } rssi)
            ReportRssi(rssi);
        _ = DeliverNotificationsAsync(link);
        _ = LogDeviceInformationAsync(bluez, link, services);
        return true;
    }

    private void OnDeviceChanged(Link link, PropertyChanges changes)
    {
        foreach (var (property, value) in changes.Changed)
        {
            switch (property, value)
            {
                case ("RSSI", short rssi) when rssi != 0 && link.IsUp:
                    ReportRssi(rssi);
                    break;
                case ("ServicesResolved", true):
                    link.ResolveServices();
                    break;
                case ("Connected", bool connected):
                    logger.LogInformation("Link {Status} for {Name} after {Age:F1} s", connected ? "connected" : "disconnected",
                        link.Name, link.Age.TotalSeconds);
                    if (!connected)
                        Drop(link, link.DisconnectReason ?? "BlueZ gave no reason");
                    break;
            }
        }
    }

    /// <summary>Ends a link that dropped on its own, reporting the loss if it had been established.</summary>
    private void Drop(Link link, string cause)
    {
        var age = link.Age;
        if (!link.End(new IOException($"The device disconnected: {cause}."), out var wasUp))
            return;
        if (!wasUp)
        {
            logger.LogInformation("{Name} disconnected while connecting: {Cause}", link.Name, cause);
            return;
        }

        var reason = string.Create(CultureInfo.InvariantCulture,
            $"PC Bluetooth link to {Label(link.Name)} dropped after {age.TotalSeconds:F1} s ({cause}; {LinkSummary})");
        logger.LogWarning("Device disconnected: {Reason}", reason);
        // Handlers reconnect, which needs the bus thread this runs on.
        _ = Task.Run(() => RaiseConnectionLost(reason));
    }

    public override async Task<bool> SubscribeAsync(Guid characteristicUuid, Action<byte[]>? callback,
        CancellationToken cancellationToken = default)
    {
        if (_link is not { IsUp: true } link || _bluez is not { } bluez)
        {
            logger.LogWarning("Device not connected, cannot subscribe to characteristic {Uuid}", characteristicUuid);
            return false;
        }
        if (!link.Characteristics.TryGetValue(characteristicUuid, out var characteristic))
        {
            logger.LogWarning("Characteristic {Uuid} not found", characteristicUuid);
            return false;
        }
        if (callback == null)
            return true;
        if (!characteristic.CanNotify)
        {
            logger.LogWarning("Characteristic {Uuid} does not support notifications or indications.", characteristicUuid);
            return false;
        }

        var proxy = bluez.Proxy<IGattCharacteristic>(characteristic.Path);
        link.Subscriptions[characteristicUuid] = callback;
        try
        {
            // One watch per characteristic serves every later callback; it ends with the connection.
            if (!link.Watched.ContainsKey(characteristicUuid))
            {
                await bluez.CallServiceAsync(proxy.WatchPropertiesAsync(changes => OnValueChanged(link, characteristicUuid, changes)),
                    cancellationToken);
                link.Watched[characteristicUuid] = true;
            }
            await BlueZConnection.WaitAsync(proxy.StartNotifyAsync(), OperationTimeout, cancellationToken);
            logger.LogDebug("Subscribed to {Uuid}", characteristicUuid);
            return true;
        }
        catch (Exception ex)
        {
            link.Subscriptions.TryRemove(characteristicUuid, out _);
            if (ex is OperationCanceledException)
                throw;
            logger.LogWarning(ex, "Failed to subscribe to {Uuid}", characteristicUuid);
            return false;
        }
    }

    private void OnValueChanged(Link link, Guid characteristic, PropertyChanges changes)
    {
        if (!link.Subscriptions.TryGetValue(characteristic, out var callback) || changes.Get<object>("Value") is not byte[] data)
            return;
        NoteActivity();
        _trace.Received(characteristic, data);
        // Dropping a frame could lose a command reply, so the link ends instead and reconnects.
        if (!link.Notifications.Writer.TryWrite((characteristic, callback, data)) && link.IsUp)
            Drop(link, "the treadmill driver stopped keeping up with notifications");
    }

    /// <summary>
    /// Hands notifications to the driver one at a time, off the bus thread: a serial driver's callback waits for its poll
    /// tick, which waits for a write only the bus thread can complete.
    /// </summary>
    private async Task DeliverNotificationsAsync(Link link)
    {
        await foreach (var (characteristic, callback, data) in link.Notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (!link.IsUp || !link.Subscriptions.TryGetValue(characteristic, out var current) || current != callback)
                continue;
            try
            {
                callback(data);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error handling notification from {Uuid}: {Data}", characteristic, Convert.ToHexString(data));
            }
        }
    }

    public override async Task UnsubscribeAsync(Guid characteristicUuid)
    {
        if (_link is not { IsUp: true } link || _bluez is not { } bluez ||
            !link.Subscriptions.TryRemove(characteristicUuid, out _))
            return;
        await BlueZConnection.WaitAsync(
            bluez.Proxy<IGattCharacteristic>(link.Characteristics[characteristicUuid].Path).StopNotifyAsync(), OperationTimeout,
            CancellationToken.None);
        logger.LogInformation("Unsubscribed from {Uuid}", characteristicUuid);
    }

    public override async Task<bool> WriteAsync(Guid characteristicUuid, byte[] command, bool withResponse = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                for (var attempt = 1; attempt <= WriteAttempts; attempt++)
                {
                    if (_link is not { IsUp: true } link || _bluez is not { } bluez ||
                        !link.Characteristics.TryGetValue(characteristicUuid, out var characteristic))
                    {
                        logger.LogWarning("Cannot write to {Uuid}: not connected, or the device does not have it", characteristicUuid);
                        return false;
                    }

                    // A characteristic that only accepts acknowledged writes gets one even when the caller didn't ask.
                    var options = new Dictionary<string, object>
                    {
                        ["type"] = withResponse || !characteristic.CanWriteWithoutResponse ? "request" : "command"
                    };
                    _trace.Sent(characteristicUuid, command);
                    try
                    {
                        await BlueZConnection.WaitAsync(
                            bluez.Proxy<IGattCharacteristic>(characteristic.Path).WriteValueAsync(command, options),
                            OperationTimeout, cancellationToken);
                        return true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Error writing to {Uuid} (attempt {Attempt}/{Max})", characteristicUuid, attempt,
                            WriteAttempts);
                    }

                    if (attempt < WriteAttempts)
                        await Task.Delay(WriteRetryDelay, cancellationToken);
                }
            }
            finally
            {
                _writeLock.Release();
            }

            logger.LogError("Failed to write to {Uuid} after {Attempts} attempts", characteristicUuid, WriteAttempts);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public override async Task<byte[]?> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        if (_link is not { IsUp: true } link || _bluez is not { } bluez ||
            !link.Characteristics.TryGetValue(characteristicUuid, out var characteristic))
            return null;
        try
        {
            var value = await ReadValueAsync(bluez, characteristic, ReadTimeout, cancellationToken);
            _trace.Read(characteristicUuid, value);
            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to read {Uuid}", characteristicUuid);
            return null;
        }
    }

    private static async Task<byte[]> ReadValueAsync(BlueZConnection bluez, BlueZCharacteristic characteristic, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var read = bluez.Proxy<IGattCharacteristic>(characteristic.Path).ReadValueAsync(new Dictionary<string, object>());
        await BlueZConnection.WaitAsync(read, timeout, cancellationToken);
        return await read;
    }

    /// <summary>Logs what the device reports about itself, without holding up the connection.</summary>
    private async Task LogDeviceInformationAsync(BlueZConnection bluez, Link link, IReadOnlyList<BlueZService> services)
    {
        var characteristics = services.FirstOrDefault(service => service.Uuid == BluetoothTrace.DeviceInformationService)?.Characteristics;
        var values = new List<(Guid, byte[])>();
        foreach (var (uuid, _, _) in BluetoothTrace.DeviceInformationFields)
        {
            if (characteristics?.FirstOrDefault(candidate => candidate.Uuid == uuid && candidate.CanRead) is not { } characteristic)
                continue;
            // A field that fails or doesn't answer ends the reads; what was already read is still logged.
            try
            {
                values.Add((uuid, await ReadValueAsync(bluez, characteristic, DeviceInformationReadTimeout, CancellationToken.None)));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Stopped reading Device Information from {Name}", link.Name);
                break;
            }
        }
        _trace.DeviceInformation(link.Name, values);
    }

    public override async Task<string> GetDeviceInfoAsync()
    {
        if (_link is not { IsUp: true } link || _bluez is not { } bluez)
            return "No device connected";

        var services = (await bluez.GetObjectsAsync(CancellationToken.None)).Services(link.Device.ObjectPath);
        var output = new StringBuilder().AppendLine($"Device: {link.Name}").AppendLine($"Services found: {services.Count}");
        foreach (var service in services)
        {
            output.AppendLine($"Service {service.Uuid}");
            foreach (var characteristic in service.Characteristics)
                output.AppendLine($"  {characteristic.Uuid} [{BluetoothTrace.DescribeProperties(characteristic.Properties)}]");
        }
        return output.ToString();
    }

    public override async Task DisconnectAsync()
    {
        await _connectionLock.WaitAsync();
        try
        {
            await TearDownAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>Releases the device and the connection to BlueZ. Callers hold the connection lock.</summary>
    private async Task TearDownAsync()
    {
        await CloseLinkAsync();
        _bluez?.Dispose();
        _bluez = null;
    }

    /// <summary>
    /// Disconnects the device, which also cancels a connect still in progress. BlueZ keeps a link until told to close it,
    /// even after the app exits, and the treadmill would stay hidden from scans.
    /// </summary>
    private async Task CloseLinkAsync()
    {
        if (_link is not { } link)
            return;
        _link = null;
        logger.LogInformation("Disconnecting from {Name} after {Age:F1} s", link.Name, link.Age.TotalSeconds);
        link.End(new IOException("Disconnected by FitOSC."), out _);
        ClearRssi();
        try
        {
            await BlueZConnection.WaitAsync(link.Device.DisconnectAsync(), DisconnectTimeout, CancellationToken.None);
        }
        catch (DBusException ex) when (ex.ErrorName is "org.bluez.Error.NotConnected" or "org.freedesktop.DBus.Error.UnknownObject")
        {
            logger.LogDebug("{Name} was already disconnected", link.Name);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not confirm that {Name} was disconnected", link.Name);
        }
    }

    private static string DisplayName(BlueZDevice device) => WithAddress(device.Name ?? "<no name>", device.Address);

    /// <summary>One connection to one device, from asking BlueZ for it until it ends.</summary>
    private sealed class Link(string name, IDevice device)
    {
        private const int NotificationBacklog = 256;

        private enum State { Connecting, Up, Ended }

        private readonly object _gate = new();
        private readonly TaskCompletionSource _servicesResolved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _age = new();
        private State _state;

        public string Name => name;
        public IDevice Device => device;
        public string? DisconnectReason { get; set; }
        public bool KeyRejected { get; set; }
        public ConcurrentDictionary<Guid, BlueZCharacteristic> Characteristics { get; } = new();
        public ConcurrentDictionary<Guid, Action<byte[]>> Subscriptions { get; } = new();
        public ConcurrentDictionary<Guid, bool> Watched { get; } = new();

        public Channel<(Guid Characteristic, Action<byte[]> Callback, byte[] Data)> Notifications { get; } =
            Channel.CreateBounded<(Guid, Action<byte[]>, byte[])>(
                new BoundedChannelOptions(NotificationBacklog) { SingleReader = true });

        /// <summary>Completes once the device's services are known; fails if the link ends first.</summary>
        public Task ServicesResolved => _servicesResolved.Task;

        /// <summary>How long the link has been usable, for diagnosing drops.</summary>
        public TimeSpan Age => _age.Elapsed;

        public bool IsUp
        {
            get { lock (_gate) return _state == State.Up; }
        }

        public void ResolveServices() => _servicesResolved.TrySetResult();

        /// <summary>Marks the link usable, unless it already ended.</summary>
        public bool TryGoUp()
        {
            lock (_gate)
            {
                if (_state != State.Connecting)
                    return false;
                _state = State.Up;
                _age.Start();
                return true;
            }
        }

        /// <summary>Ends the link for good. Returns false when it had already ended.</summary>
        public bool End(Exception reason, out bool wasUp)
        {
            lock (_gate)
            {
                wasUp = _state == State.Up;
                if (_state == State.Ended)
                    return false;
                _state = State.Ended;
                _age.Stop();
            }
            // Read so that a failure nobody is waiting for is not reported as unobserved.
            if (_servicesResolved.TrySetException(reason))
                _ = _servicesResolved.Task.Exception;
            Notifications.Writer.TryComplete();
            return true;
        }
    }
}
