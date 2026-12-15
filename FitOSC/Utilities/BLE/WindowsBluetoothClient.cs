using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace FitOSC.Utilities.BLE
{
    public class WindowsBluetoothClient(ILogger logger) : BaseBluetoothClient
    {
        private BluetoothLEDevice? _device;
        private GattSession? _gattSession;
        private GattDeviceService? _service;
        private BluetoothLEAdvertisementWatcher? _watcher;
        private BluetoothLEAdvertisementWatcher? _signalWatcher;

        // The GATT session's latest status, reported with a drop.
        private GattSessionStatus? _gattStatus;
        private BluetoothError? _gattError;

        // Addresses of treadmills connected before, by name, shared by every client so a reconnect skips the scan.
        private static readonly ConcurrentDictionary<string, ulong> KnownAddresses = new(StringComparer.OrdinalIgnoreCase);

        // Bounds connecting by a known address, so a treadmill that is off still leaves time for the scan.
        private static readonly TimeSpan KnownAddressTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// A watcher that hears every treadmill Windows itself lists: active scanning for names in scan responses, and
        /// Bluetooth 5 extended advertisements, which some walking pads use and a default watcher never receives.
        /// </summary>
        public static BluetoothLEAdvertisementWatcher CreateAdvertisementWatcher() => new()
        {
            ScanningMode = BluetoothLEScanningMode.Active,
            AllowExtendedAdvertisements = true
        };

        // Commands and polling write from other threads while connect and teardown change these.
        private readonly ConcurrentDictionary<Guid, GattCharacteristic> _characteristics = new();
        private readonly ConcurrentDictionary<Guid, TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>> _subscriptions = new();

        // Services other than the connected one that own cached characteristics; released at teardown.
        private readonly List<GattDeviceService> _otherServices = new();

        private static readonly TimeSpan UnsubscribeTimeout = TimeSpan.FromSeconds(2);

        private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(10);

        // How long a service answered by the device may take to report its link as connected.
        private static readonly TimeSpan LinkUpTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan LinkUpPollInterval = TimeSpan.FromMilliseconds(100);

        private Guid _lastServiceUuid;

        // How long the current link has been usable, for diagnosing drops.
        private readonly Stopwatch _linkAge = new();
        private readonly SemaphoreSlim _connectionLock = new(1, 1);
        private readonly BluetoothTrace _trace = new(logger);

        // Devices already described this run; their services and Device Information do not change between connections.
        private readonly ConcurrentDictionary<ulong, bool> _described = new();
        private static readonly TimeSpan DeviceInformationReadTimeout = TimeSpan.FromSeconds(5);
        private bool _isDisconnecting;

        public override bool IsConnected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

        public override string? DeviceName => _device?.Name;

        /// <summary>
        /// Scans for all available Bluetooth LE devices and returns their names with their latest signal.
        /// </summary>
        /// <param name="scanDuration">How long to scan for devices</param>
        /// <param name="serviceUuidFilter">Optional service UUID to filter devices by</param>
        /// <returns>List of discovered devices</returns>
        public override async Task<IReadOnlyList<ScannedDevice>> ScanAsync(TimeSpan scanDuration, Guid? serviceUuidFilter = null,
            CancellationToken cancellationToken = default)
        {
            // Advertisements arrive on other threads; the latest signal per name is kept.
            var discoveredDevices = new ConcurrentDictionary<string, short>();
            // Devices heard without a name, by address, with the services they advertise; reported in the scan summary
            // so a treadmill heard without a name can be told apart from one not heard at all.
            var unnamedDevices = new ConcurrentDictionary<ulong, string>();
            var tcs = new TaskCompletionSource<bool>();

            BluetoothLEAdvertisementWatcher? scanWatcher = null;

            try
            {
                scanWatcher = CreateAdvertisementWatcher();

                scanWatcher.Received += (sender, args) =>
                {
                    try
                    {
                        string name = args.Advertisement.LocalName;

                        // If service filter is specified, prefer devices that advertise it
                        // but also include devices that don't advertise any services
                        // (many devices only expose services after connection)
                        if (serviceUuidFilter.HasValue)
                        {
                            bool hasServiceUuids = args.Advertisement.ServiceUuids.Count > 0;
                            bool matchesService = args.Advertisement.ServiceUuids.Contains(serviceUuidFilter.Value);

                            // Skip only if device advertises services but doesn't match our filter
                            if (hasServiceUuids && !matchesService)
                            {
                                return;
                            }
                        }

                        if (!string.IsNullOrEmpty(name))
                        {
                            if (discoveredDevices.TryAdd(name, args.RawSignalStrengthInDBm))
                                logger.LogDebug("Discovered device: {Name} ({Address}, {Type}, {Rssi} dBm)", name,
                                    FormatAddress(args.BluetoothAddress), args.AdvertisementType, args.RawSignalStrengthInDBm);
                            else
                                discoveredDevices[name] = args.RawSignalStrengthInDBm;
                        }
                        else if (string.IsNullOrEmpty(name) && args.Advertisement.ServiceUuids.Count > 0)
                        {
                            unnamedDevices[args.BluetoothAddress] =
                                $"{FormatAddress(args.BluetoothAddress)} {args.AdvertisementType} [{string.Join(", ", args.Advertisement.ServiceUuids)}]";
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Error processing BLE advertisement");
                    }
                };

                logger.LogInformation("Starting BLE scan for {Duration} seconds{Filter}...",
                    scanDuration.TotalSeconds,
                    serviceUuidFilter.HasValue ? $" (filtering by service {serviceUuidFilter.Value})" : "");
                scanWatcher.Start();

                // Wait for the scan duration
                await Task.Delay(scanDuration, cancellationToken);

                // Stop the watcher
                scanWatcher.Stop();
                var devices = discoveredDevices.Select(d => new ScannedDevice(d.Key, d.Value)).OrderBy(d => d.Name).ToList();
                logger.LogInformation("BLE scan completed. Found {Count} devices: {Names}. Unnamed with services: {Unnamed}",
                    devices.Count, string.Join(", ", devices.Select(d => $"{d.Name} ({d.Rssi} dBm)")),
                    unnamedDevices.IsEmpty ? "none" : string.Join("; ", unnamedDevices.Values.OrderBy(d => d)));

                return devices;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error during BLE scan");
                return [];
            }
            finally
            {
                if (scanWatcher != null)
                {
                    try
                    {
                        if (scanWatcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                        {
                            scanWatcher.Stop();
                        }
                    }
                    catch { }
                }
            }
        }

        public override async Task<bool> ConnectAsync(Guid serviceUuid, string? deviceName, CancellationToken cancellationToken)
        {
            await _connectionLock.WaitAsync(cancellationToken);
            try
            {
                // Release anything left from a previous session, including one that dropped on its own.
                await TearDownAsync();
                _trace.Reset();

                _lastServiceUuid = serviceUuid;
                var sw = Stopwatch.StartNew();

                // A treadmill connected before is opened by its address, skipping the scan: Windows links up as soon as
                // it advertises. The scan remains for a first connect, or when the address no longer answers.
                if (!string.IsNullOrEmpty(deviceName) && KnownAddresses.TryGetValue(deviceName.Trim(), out var known))
                {
                    if (await TryOpenKnownAsync(known, serviceUuid, cancellationToken))
                    {
                        logger.LogInformation("Connected to {Name} by its known address in {Elapsed} ms", deviceName,
                            sw.ElapsedMilliseconds);
                        return true;
                    }

                    logger.LogInformation("{Name} did not answer at its known address; scanning", deviceName);
                }

                try
                {
                    var (address, rssi) = await ScanForDeviceAsync(serviceUuid, deviceName, cancellationToken);
                    logger.LogInformation("Scan completed in {Elapsed} ms", sw.ElapsedMilliseconds);

                    if (!await OpenAsync(address, serviceUuid, cancellationToken))
                        return false;

                    ReportRssi(rssi);

                    if (!string.IsNullOrEmpty(deviceName))
                        KnownAddresses[deviceName.Trim()] = address;
                    return true;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("BLE scan timed out after {Elapsed} ms", sw.ElapsedMilliseconds);
                    await TearDownAsync();
                    return false;
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("BLE connection cancelled after {Elapsed} ms", sw.ElapsedMilliseconds);
                    await TearDownAsync();
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to connect after {Elapsed} ms", sw.ElapsedMilliseconds);
                    await TearDownAsync();
                    return false;
                }
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        /// <summary>
        /// Opens a remembered address within <see cref="KnownAddressTimeout"/>. Returns false, leaving nothing open,
        /// when it does not answer in time or fails; only the caller cancelling is thrown.
        /// </summary>
        private async Task<bool> TryOpenKnownAsync(ulong address, Guid serviceUuid, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(KnownAddressTimeout);
            try
            {
                return await OpenAsync(address, serviceUuid, timeout.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Opening known address {Addr} failed", FormatAddress(address));
                await TearDownAsync();
                return false;
            }
            catch (OperationCanceledException)
            {
                await TearDownAsync();
                throw;
            }
        }

        /// <summary>
        /// Logs every service the device exposes, with each characteristic and its properties, so a device that lacks
        /// the expected service shows what it offers instead.
        /// </summary>
        private async Task LogExposedServicesAsync(BluetoothLEDevice device, CancellationToken cancellationToken)
        {
            var services = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            if (services.Status != GattCommunicationStatus.Success)
            {
                logger.LogWarning("Could not list the services on {Name}: {Status}", device.Name, services.Status);
                return;
            }

            var table = new List<(Guid, IReadOnlyCollection<(Guid, uint)>?)>();
            try
            {
                foreach (var service in services.Services)
                {
                    var characteristics = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                        .AsTask(cancellationToken);
                    table.Add((service.Uuid, characteristics.Status != GattCommunicationStatus.Success ? null
                        : characteristics.Characteristics
                            .Select(characteristic => (characteristic.Uuid, (uint)characteristic.CharacteristicProperties)).ToList()));
                }
            }
            finally
            {
                foreach (var service in services.Services)
                    service.Dispose();
            }

            _trace.Services(Describe(device), table);
        }

        /// <summary>
        /// Logs the connected device's services and the Device Information fields it marks readable, from Windows' cache
        /// and without holding up the connection. The session's own service object is left open.
        /// </summary>
        private async Task DescribeConnectedDeviceAsync(BluetoothLEDevice device, Guid sessionService)
        {
            var label = Describe(device);
            GattDeviceServicesResult? services = null;
            try
            {
                services = await device.GetGattServicesAsync(BluetoothCacheMode.Cached);
                if (services.Status != GattCommunicationStatus.Success)
                {
                    logger.LogDebug("Could not list the services on {Name}: {Status}", label, services.Status);
                    return;
                }

                var table = new List<(Guid, IReadOnlyCollection<(Guid, uint)>?)>();
                var information = new List<(Guid, byte[])>();
                foreach (var service in services.Services)
                {
                    var characteristics = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached);
                    if (characteristics.Status != GattCommunicationStatus.Success)
                    {
                        table.Add((service.Uuid, null));
                        continue;
                    }
                    table.Add((service.Uuid, characteristics.Characteristics
                        .Select(characteristic => (characteristic.Uuid, (uint)characteristic.CharacteristicProperties)).ToList()));
                    if (service.Uuid != BluetoothTrace.DeviceInformationService)
                        continue;

                    foreach (var (uuid, _, _) in BluetoothTrace.DeviceInformationFields)
                    {
                        var characteristic = characteristics.Characteristics.FirstOrDefault(candidate =>
                            candidate.Uuid == uuid && candidate.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read));
                        if (characteristic == null)
                            continue;
                        // A field that fails or doesn't answer ends the reads; what was already read is still logged.
                        try
                        {
                            using var timeout = new CancellationTokenSource(DeviceInformationReadTimeout);
                            var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(timeout.Token);
                            if (read.Status == GattCommunicationStatus.Success)
                                information.Add((uuid, read.Value.ToArray()));
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(ex, "Stopped reading Device Information from {Name}", label);
                            break;
                        }
                    }
                }

                _trace.Services(label, table);
                _trace.DeviceInformation(label, information);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not describe {Name}", label);
            }
            finally
            {
                foreach (var service in services?.Services.Where(service => service.Uuid != sessionService) ?? [])
                    service.Dispose();
            }
        }

        private static string Describe(BluetoothLEDevice device) => $"{device.Name} [{FormatAddress(device.BluetoothAddress)}]";

        /// <summary>An advertisement's data as it went over the air: each section's length, type and bytes.</summary>
        private static byte[] RawAdvertisement(BluetoothLEAdvertisement advertisement)
        {
            var raw = new List<byte>();
            foreach (var section in advertisement.DataSections)
            {
                var data = section.Data.ToArray();
                raw.Add((byte)(data.Length + 1));
                raw.Add(section.DataType);
                raw.AddRange(data);
            }
            return raw.ToArray();
        }

        /// <summary>
        /// Scans until a matching device advertises and returns its address and signal; throws on timeout or cancellation.
        /// </summary>
        private async Task<(ulong Address, short Rssi)> ScanForDeviceAsync(Guid serviceUuid, string? deviceName,
            CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<(ulong, short)>(TaskCreationOptions.RunContinuationsAsynchronously);

            _watcher = CreateAdvertisementWatcher();

            _watcher.Received += (sender, args) =>
            {
                try
                {
                    string name = args.Advertisement.LocalName;

                    // A chosen device must match by name; any device offering the service is only taken when none
                    // was chosen, so a neighbouring treadmill with the same service is never connected instead.
                    bool nameMatch = !string.IsNullOrEmpty(deviceName) &&
                                     string.Equals(name?.Trim(), deviceName.Trim(), StringComparison.OrdinalIgnoreCase);

                    bool serviceMatch = string.IsNullOrEmpty(deviceName) &&
                                        args.Advertisement.ServiceUuids.Contains(serviceUuid);

                    if (nameMatch || serviceMatch)
                    {
                        logger.LogInformation(
                            "Discovered device {Name} ({Addr}), match={MatchType}, signal {Rssi} dBm",
                            string.IsNullOrEmpty(name) ? "<no name>" : name,
                            FormatAddress(args.BluetoothAddress),
                            nameMatch ? "Name" : "Service",
                            args.RawSignalStrengthInDBm);

                        _trace.Advertisement(FormatAddress(args.BluetoothAddress), RawAdvertisement(args.Advertisement));
                        tcs.TrySetResult((args.BluetoothAddress, args.RawSignalStrengthInDBm));
                        sender.Stop();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error in BLE advertisement received handler");
                }
            };

            logger.LogInformation("Starting BLE scan for service {ServiceUuid}, device name filter: {DeviceName}...",
                serviceUuid, deviceName ?? "<any>");
            _watcher.Start();

            try
            {
                using var scanTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                scanTimeout.CancelAfter(ScanTimeout);
                await using var registration = scanTimeout.Token.Register(() => tcs.TrySetCanceled(scanTimeout.Token));
                return await tcs.Task;
            }
            finally
            {
                StopWatcher();
            }
        }

        /// <summary>
        /// Opens the device at an address and its service. A session that keeps the link up is held for the connection,
        /// so Windows neither drops a quiet link nor lingers on one after teardown. Returns false, leaving nothing open,
        /// when the device or service is missing.
        /// </summary>
        private async Task<bool> OpenAsync(ulong address, Guid serviceUuid, CancellationToken cancellationToken)
        {
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancellationToken);
            if (_device == null)
            {
                logger.LogWarning("Could not connect to device.");
                return false;
            }

            _device.ConnectionStatusChanged += Device_ConnectionStatusChanged;

            _gattSession = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId).AsTask(cancellationToken);
            _gattSession.SessionStatusChanged += GattSession_SessionStatusChanged;
            _gattSession.MaxPduSizeChanged += GattSession_MaxPduSizeChanged;
            _gattSession.MaintainConnection = true;
            logger.LogInformation("GATT session for {Name} ({Addr}): status {Status}, keep-alive {Maintain}, can maintain {CanMaintain}",
                _device.Name, FormatAddress(address), _gattSession.SessionStatus, _gattSession.MaintainConnection, _gattSession.CanMaintainConnection);

            // Windows answers from its GATT cache first. That cache is empty for a device it has not discovered yet, and
            // a cached answer for one it has opens no link, so either case asks the device itself, which connects it.
            var result = await _device.GetGattServicesForUuidAsync(serviceUuid).AsTask(cancellationToken);
            if (result.Status != GattCommunicationStatus.Success || result.Services.Count == 0 ||
                _device.ConnectionStatus != BluetoothConnectionStatus.Connected)
                result = await _device.GetGattServicesForUuidAsync(serviceUuid, BluetoothCacheMode.Uncached)
                    .AsTask(cancellationToken);
            if (result.Status != GattCommunicationStatus.Success || result.Services.Count == 0)
            {
                logger.LogWarning("Service {ServiceUuid} not found on {Name} (status {Status})", serviceUuid, _device.Name,
                    result.Status);
                await LogExposedServicesAsync(_device, cancellationToken);
                await TearDownAsync();
                return false;
            }

            _service = result.Services[0];

            // The link can report connected a moment after the device answered; subscribing needs it up.
            var linkWait = Stopwatch.StartNew();
            while (_device.ConnectionStatus != BluetoothConnectionStatus.Connected && linkWait.Elapsed < LinkUpTimeout)
                await Task.Delay(LinkUpPollInterval, cancellationToken);
            if (_device.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                logger.LogWarning("{Name} answered with service {ServiceUuid} but its link did not come up within {Timeout} s",
                    _device.Name, serviceUuid, LinkUpTimeout.TotalSeconds);
                await TearDownAsync();
                return false;
            }

            _linkAge.Restart();
            logger.LogInformation("Connected to {Name} ({Addr}) with service {ServiceUuid}; link status {Status}",
                _device.Name, FormatAddress(address), serviceUuid, _device.ConnectionStatus);
            StartSignalWatcher(address);
            if (_described.TryAdd(address, true))
                _ = DescribeConnectedDeviceAsync(_device, _service.Uuid);
            return true;
        }

        /// <summary>
        /// Listens, without scanning actively, for the connected device's advertisements to keep the signal reading
        /// current. Most treadmills stop advertising once connected, so it often stays at the reading from connecting.
        /// </summary>
        private void StartSignalWatcher(ulong address)
        {
            StopSignalWatcher();
            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Passive,
                    AllowExtendedAdvertisements = true
                };
                watcher.Received += (_, args) =>
                {
                    if (args.BluetoothAddress != address)
                        return;
                    ReportRssi(args.RawSignalStrengthInDBm);
                    _trace.Advertisement(FormatAddress(address), RawAdvertisement(args.Advertisement));
                };
                watcher.Start();
                _signalWatcher = watcher;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not listen for the connected device's signal");
            }
        }

        private void StopSignalWatcher()
        {
            var watcher = _signalWatcher;
            _signalWatcher = null;
            try
            {
                if (watcher?.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                    watcher.Stop();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error stopping the signal watcher");
            }
        }

        private void StopWatcher()
        {
            if (_watcher == null)
                return;

            try
            {
                if (_watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                    _watcher.Stop();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error stopping BLE watcher");
            }
            _watcher = null;
        }

        private void Device_ConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            // Only a drop of the established session counts; teardown and half-made connections are not losses.
            var ignored = sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected ? null
                : sender.BluetoothAddress != _device?.BluetoothAddress ? "another device"
                : _isDisconnecting ? "teardown"
                : _service == null ? "still connecting"
                : null;

            logger.LogInformation("Link status {Status} for {Name} ({Addr}) after {Age:F1} s{Ignored}", sender.ConnectionStatus,
                sender.Name, FormatAddress(sender.BluetoothAddress), _linkAge.Elapsed.TotalSeconds, ignored == null ? "" : $"; ignored ({ignored})");

            if (sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected || ignored != null)
                return;

            // Windows reports no Bluetooth disconnect reason; the session's last status and error are the closest.
            var reason = string.Create(CultureInfo.InvariantCulture,
                             $"PC Bluetooth link to {sender.Name} dropped after {_linkAge.Elapsed.TotalSeconds:F1} s ") +
                         $"(GATT session {_gattStatus?.ToString() ?? "unknown"}, error {_gattError?.ToString() ?? "none"}; {LinkSummary})";
            logger.LogWarning("Device disconnected: {Reason}", reason);
            RaiseConnectionLost(reason);
        }

        private void GattSession_SessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
        {
            _gattStatus = args.Status;
            _gattError = args.Error;
            logger.LogInformation("GATT session status {Status} (error {Error}) after {Age:F1} s; {Link}", args.Status,
                args.Error, _linkAge.Elapsed.TotalSeconds, LinkSummary);
        }

        private void GattSession_MaxPduSizeChanged(GattSession sender, object args) =>
            logger.LogInformation("GATT max PDU size is now {Size}", sender.MaxPduSize);

        private async Task<bool> RefreshServiceAsync()
        {
            try
            {
                if (_device == null || _lastServiceUuid == Guid.Empty)
                {
                    logger.LogWarning("Cannot refresh service: device or service UUID not available.");
                    return false;
                }

                logger.LogInformation("Refreshing GATT service {ServiceUuid}...", _lastServiceUuid);

                // Dispose old service
                _service?.Dispose();
                _service = null;
                _characteristics.Clear();

                // Re-acquire service from device
                var result = await _device.GetGattServicesForUuidAsync(_lastServiceUuid);
                if (result.Status != GattCommunicationStatus.Success || result.Services.Count == 0)
                {
                    logger.LogWarning("Failed to refresh service {ServiceUuid}: {Status}", _lastServiceUuid, result.Status);
                    return false;
                }

                _service = result.Services[0];
                logger.LogInformation("Service refreshed successfully.");
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error refreshing service");
                return false;
            }
        }

        public override async Task<bool> SubscribeAsync(Guid characteristicUuid, Action<byte[]>? callback,
            CancellationToken cancellationToken = default)
        {
            if (_service == null)
            {
                logger.LogWarning("No active service.");
                return false;
            }

            // Validate device is still connected
            if (_device?.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                logger.LogWarning("Device not connected, cannot subscribe to characteristic {Uuid}", characteristicUuid);
                return false;
            }

            if (!_characteristics.TryGetValue(characteristicUuid, out var characteristic))
            {
                // Check if service is available
                if (_service == null)
                {
                    logger.LogError("Service is null, cannot get characteristic {Uuid}", characteristicUuid);
                    return false;
                }

                GattCharacteristicsResult result;
                try
                {
                    result = await _service.GetCharacteristicsForUuidAsync(characteristicUuid).AsTask(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to get characteristic {Uuid}. Service may be in invalid state. Attempting to refresh service...", characteristicUuid);

                    // Try to re-acquire the service
                    if (_device != null && await RefreshServiceAsync())
                    {
                        try
                        {
                            result = await _service!.GetCharacteristicsForUuidAsync(characteristicUuid).AsTask(cancellationToken);
                        }
                        catch (Exception ex2)
                        {
                            logger.LogError(ex2, "Failed to get characteristic {Uuid} after service refresh. Connection may be unstable.", characteristicUuid);
                            return false;
                        }
                    }
                    else
                    {
                        logger.LogError("Failed to refresh service for characteristic {Uuid}", characteristicUuid);
                        return false;
                    }
                }

                if (result.Status == GattCommunicationStatus.Success && result.Characteristics.Count > 0)
                {
                    characteristic = result.Characteristics[0];
                }
                else
                {
                    // Some vendor characteristics live outside the service used to connect.
                    var other = await FindCharacteristicInOtherServicesAsync(characteristicUuid, cancellationToken);
                    if (other == null)
                    {
                        logger.LogWarning("Characteristic {Uuid} not found. Status: {Status}", characteristicUuid, result.Status);
                        return false;
                    }

                    characteristic = other;
                }

                _characteristics[characteristicUuid] = characteristic;
            }

            // Only subscribe if callback is provided
            if (callback != null)
            {
                TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler =
                    (ch, args) =>
                    {
                        if (args.CharacteristicValue == null) return;
                        NoteActivity();
                        var reader = DataReader.FromBuffer(args.CharacteristicValue);
                        var data = new byte[args.CharacteristicValue.Length];
                        reader.ReadBytes(data);
                        _trace.Received(characteristicUuid, data);
                        try
                        {
                            callback(data);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Error handling notification from {Uuid}: {Data}", characteristicUuid, Convert.ToHexString(data));
                        }
                    };

                characteristic.ValueChanged += handler;
                _subscriptions[characteristicUuid] = handler;

                // Check if characteristic supports Notify or Indicate using HasFlag
                if (characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                {
                    var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(cancellationToken);

                    if (status != GattCommunicationStatus.Success)
                    {
                        logger.LogWarning("Failed to subscribe to {Uuid}: {Status}", characteristicUuid, status);
                        characteristic.ValueChanged -= handler;
                        _subscriptions.TryRemove(characteristicUuid, out _);
                        return false;
                    }

                    logger.LogDebug("Subscribed to {Uuid} (Notify)", characteristicUuid);
                }
                else if (characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate))
                {
                    var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Indicate).AsTask(cancellationToken);

                    if (status != GattCommunicationStatus.Success)
                    {
                        logger.LogWarning("Failed to subscribe to {Uuid}: {Status}", characteristicUuid, status);
                        characteristic.ValueChanged -= handler;
                        _subscriptions.TryRemove(characteristicUuid, out _);
                        return false;
                    }

                    logger.LogDebug("Subscribed to {Uuid} (Indicate)", characteristicUuid);
                }
                else
                {
                    logger.LogWarning("Characteristic {Uuid} does not support notifications or indications.", characteristicUuid);
                    characteristic.ValueChanged -= handler;
                    _subscriptions.TryRemove(characteristicUuid, out _);
                    return false;
                }
            }
            else
            {
                logger.LogDebug("Characteristic {Uuid} cached without callback", characteristicUuid);
            }

            return true;
        }

        /// <summary>
        /// Searches the connected device's services, other than the one used to connect, for a characteristic.
        /// The service that owns it is kept until teardown; every other enumerated service is released.
        /// </summary>
        private async Task<GattCharacteristic?> FindCharacteristicInOtherServicesAsync(Guid characteristicUuid,
            CancellationToken cancellationToken)
        {
            if (_device == null)
                return null;

            var services = await _device.GetGattServicesAsync().AsTask(cancellationToken);
            if (services.Status != GattCommunicationStatus.Success)
            {
                logger.LogWarning("Failed to enumerate GATT services: {Status}", services.Status);
                return null;
            }

            GattCharacteristic? found = null;
            GattDeviceService? owner = null;
            try
            {
                foreach (var service in services.Services)
                {
                    if (service.Uuid == _lastServiceUuid)
                        continue;

                    var result = await service.GetCharacteristicsForUuidAsync(characteristicUuid).AsTask(cancellationToken);
                    if (result.Status == GattCommunicationStatus.Success && result.Characteristics.Count > 0)
                    {
                        logger.LogDebug("Found characteristic {Uuid} in service {ServiceUuid}", characteristicUuid, service.Uuid);
                        found = result.Characteristics[0];
                        owner = service;
                        lock (_otherServices)
                            _otherServices.Add(service);
                        break;
                    }
                }
            }
            finally
            {
                // Released even when the search fails part-way.
                foreach (var service in services.Services)
                {
                    if (service != owner)
                        service.Dispose();
                }
            }

            return found;
        }

        public override async Task UnsubscribeAsync(Guid characteristicUuid)
        {
            if (_characteristics.TryGetValue(characteristicUuid, out var characteristic) &&
                _subscriptions.TryGetValue(characteristicUuid, out var handler))
            {
                characteristic.ValueChanged -= handler;
                await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.None);

                _subscriptions.TryRemove(characteristicUuid, out _);
                logger.LogInformation("Unsubscribed from {Uuid}", characteristicUuid);
            }
        }

        public bool IsCharacteristicConnected(Guid characteristicUuid)
        {
            return _characteristics.ContainsKey(characteristicUuid);
        }

        public override async Task<string> GetDeviceInfoAsync()
        {
            if (_device == null || _service == null)
            {
                return "No device connected";
            }

            var output = new System.Text.StringBuilder();
            output.AppendLine($"\n🔍 Connected Device Information");
            output.AppendLine("═══════════════════════════════════════════════");
            output.AppendLine($"Device Name: {_device.Name}");
            output.AppendLine($"Address: {FormatAddress(_device.BluetoothAddress)}");
            output.AppendLine($"Connection Status: {_device.ConnectionStatus}");
            output.AppendLine();

            // Get all services
            var servicesResult = await _device.GetGattServicesAsync();
            if (servicesResult.Status != GattCommunicationStatus.Success)
            {
                return output.ToString() + "Error: Could not retrieve services";
            }

            output.AppendLine($"Services Found: {servicesResult.Services.Count}");
            output.AppendLine("─────────────────────────────────────────────");

            // Windows hands back the session's own service object among these, so disposing it would close the session's
            // characteristics; only the others are released once described.
            var sessionService = _service.Uuid;
            try
            {
                foreach (var service in servicesResult.Services)
                {
                    output.AppendLine($"\n📦 Service UUID: {service.Uuid}");

                    // Get characteristics for this service
                    var charResult = await service.GetCharacteristicsAsync();
                    if (charResult.Status == GattCommunicationStatus.Success)
                    {
                        output.AppendLine($"   Characteristics: {charResult.Characteristics.Count}");

                        foreach (var characteristic in charResult.Characteristics)
                        {
                            output.AppendLine($"   ├─ {characteristic.Uuid}");
                            output.AppendLine($"   │  Properties: {characteristic.CharacteristicProperties}");
                        }
                    }
                }
            }
            finally
            {
                foreach (var service in servicesResult.Services.Where(service => service.Uuid != sessionService))
                    service.Dispose();
            }

            return output.ToString();
        }

        public override async Task<bool> WriteAsync(Guid characteristicUuid, byte[] command, bool withResponse = false,
            CancellationToken cancellationToken = default)
        {
            const int maxRetries = 3;
            var retryDelay = TimeSpan.FromMilliseconds(100);

            try
            {
                for (var attempt = 1; attempt <= maxRetries; attempt++)
                {
                    try
                    {
                        var service = _service;
                        if (service == null)
                            throw new InvalidOperationException("Not connected to a service.");

                        if (!_characteristics.TryGetValue(characteristicUuid, out var characteristic))
                        {
                            var result = await service.GetCharacteristicsForUuidAsync(characteristicUuid).AsTask(cancellationToken);
                            if (result.Status != GattCommunicationStatus.Success || result.Characteristics.Count == 0)
                                throw new InvalidOperationException($"Characteristic {characteristicUuid} not found.");

                            characteristic = result.Characteristics[0];
                            _characteristics[characteristicUuid] = characteristic;
                        }

                        // A characteristic that only accepts acknowledged writes gets one even when the caller didn't ask.
                        var acknowledged = withResponse ||
                            !characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse);
                        var writeOption = acknowledged ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
                        _trace.Sent(characteristicUuid, command);
                        var status = await characteristic.WriteValueAsync(command.AsBuffer(), writeOption).AsTask(cancellationToken);
                        if (status == GattCommunicationStatus.Success)
                            return true;

                        logger.LogWarning("Failed to write to {Uuid}: {Status} (attempt {Attempt}/{Max})",
                            characteristicUuid, status, attempt, maxRetries);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Error writing to {Uuid} (attempt {Attempt}/{Max})", characteristicUuid, attempt, maxRetries);
                    }

                    if (attempt < maxRetries)
                        await Task.Delay(retryDelay, cancellationToken);
                }

                logger.LogError("Failed to write to {Uuid} after {Attempts} attempts", characteristicUuid, maxRetries);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        public override async Task<byte[]?> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
        {
            if (!_characteristics.TryGetValue(characteristicUuid, out var characteristic))
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReadTimeout);
            GattReadResult result;
            try
            {
                result = await characteristic.ReadValueAsync().AsTask(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("{Uuid} did not answer a read within {Timeout} s", characteristicUuid, ReadTimeout.TotalSeconds);
                return null;
            }
            if (result.Status != GattCommunicationStatus.Success)
                return null;

            var reader = DataReader.FromBuffer(result.Value);
            var buffer = new byte[result.Value.Length];
            reader.ReadBytes(buffer);
            _trace.Read(characteristicUuid, buffer);
            return buffer;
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

        /// <summary>
        /// Releases the watcher, subscriptions, service and device. Callers must hold the connection lock.
        /// </summary>
        private async Task TearDownAsync()
        {
            StopWatcher();
            StopSignalWatcher();

            if (_device == null)
                return;

            _isDisconnecting = true;
            try
            {
                logger.LogInformation("Disconnecting from device after {Age:F1} s (link status {Status})...",
                    _linkAge.Elapsed.TotalSeconds, _device.ConnectionStatus);

                _device.ConnectionStatusChanged -= Device_ConnectionStatusChanged;

                // Clearing notifications needs a live link; after a drop only the handlers are detached.
                var linkUp = IsConnected;
                var unsubscribeTasks = new List<Task>();
                foreach (var kvp in _subscriptions)
                {
                    if (!_characteristics.TryGetValue(kvp.Key, out var characteristic))
                        continue;

                    try
                    {
                        characteristic.ValueChanged -= kvp.Value;
                        if (linkUp)
                            unsubscribeTasks.Add(characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                                GattClientCharacteristicConfigurationDescriptorValue.None).AsTask());
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Error unsubscribing from characteristic {Uuid}", kvp.Key);
                    }
                }

                if (unsubscribeTasks.Count > 0)
                {
                    try
                    {
                        // A link that stalls must not hold teardown, and with it the next connection, indefinitely.
                        await Task.WhenAll(unsubscribeTasks).WaitAsync(UnsubscribeTimeout).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Error during bulk unsubscribe");
                    }
                }

                _subscriptions.Clear();
                _characteristics.Clear();

                lock (_otherServices)
                {
                    foreach (var service in _otherServices)
                        service.Dispose();
                    _otherServices.Clear();
                }

                try
                {
                    _service?.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error disposing GATT service");
                }
                _service = null;

                // Releasing the session lets Windows close the link now rather than when it next collects garbage.
                try
                {
                    if (_gattSession != null)
                    {
                        _gattSession.SessionStatusChanged -= GattSession_SessionStatusChanged;
                        _gattSession.MaxPduSizeChanged -= GattSession_MaxPduSizeChanged;
                        _gattSession.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error disposing GATT session");
                }
                _gattSession = null;

                try
                {
                    _device.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error disposing BLE device");
                }
                _device = null;
                _linkAge.Reset();
                _gattStatus = null;
                _gattError = null;

                logger.LogInformation("Disconnected successfully.");
            }
            finally
            {
                _isDisconnecting = false;
            }
        }

        protected override async Task OnDispose()
        {
            await DisconnectAsync();
            _connectionLock.Dispose();
        }
    }
}
