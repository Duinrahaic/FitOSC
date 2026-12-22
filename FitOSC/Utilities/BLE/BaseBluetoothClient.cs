using System.Globalization;

namespace FitOSC.Utilities.BLE
{
    /// <summary>
    /// Abstract base class for Bluetooth client implementations.
    /// Provides a common contract for platform-specific BLE backends. The owner disposes it.
    /// </summary>
    public abstract class BaseBluetoothClient : IAsyncDisposable
    {
        /// <summary>
        /// Whether the client is currently connected to a device.
        /// </summary>
        public abstract bool IsConnected { get; }

        /// <summary>
        /// Name reported by the connected device, or null when not connected.
        /// </summary>
        public abstract string? DeviceName { get; }

        /// <summary>
        /// The name to show people for a device name from <see cref="ScanAsync"/> or <see cref="DeviceName"/>.
        /// Clients that tell same-named devices apart append the address as " [AA:BB:…]"; this leaves it out.
        /// </summary>
        public static string Label(string deviceName)
        {
            var start = deviceName.LastIndexOf(" [", StringComparison.Ordinal);
            return start > 0 && deviceName.EndsWith(']') ? deviceName[..start] : deviceName;
        }

        /// <summary>A device name that carries its address, which <see cref="Label"/> leaves out again.</summary>
        protected static string WithAddress(string name, ulong address) => $"{name} [{FormatAddress(address)}]";

        /// <summary>Reads an address written as AA:BB:CC:DD:EE:FF, on its own or carried by a device name.</summary>
        internal static bool TryParseAddress(string? text, out ulong address)
        {
            address = 0;
            var start = text?.LastIndexOf(" [", StringComparison.Ordinal) ?? -1;
            if (start >= 0 && text!.EndsWith(']'))
                text = text[(start + 2)..^1];
            return text?.Split(':') is { Length: 6 } parts && parts.All(part => part.Length == 2) &&
                   ulong.TryParse(string.Concat(parts), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
        }

        /// <summary>
        /// Raised when an established connection drops without <see cref="DisconnectAsync"/> being called, with where
        /// and why it dropped as far as the client can tell.
        /// </summary>
        public event Action<string>? ConnectionLost;

        protected void RaiseConnectionLost(string reason) => ConnectionLost?.Invoke(reason);

        // Readings within this of the last raised one change nothing worth showing.
        private const int SignalChangeThreshold = 5;

        private int? _rssi;
        private int? _raisedRssi;
        private long _lastActivity;

        /// <summary>
        /// Strength in dBm of the connected device's latest advertisement, or null before one is heard. Neither backend
        /// measures a connected link, so this is the last reading heard rather than a live one.
        /// </summary>
        public int? Rssi => _rssi;

        /// <summary>Raised when <see cref="Rssi"/> changes level or moves noticeably.</summary>
        public event Action? SignalChanged;

        protected void ReportRssi(int dbm)
        {
            _rssi = dbm;
            var raised = _raisedRssi;
            if (raised is { } last && Math.Abs(last - dbm) < SignalChangeThreshold &&
                SignalStrength.Classify(SignalKind.Bluetooth, last) == SignalStrength.Classify(SignalKind.Bluetooth, dbm))
                return;

            _raisedRssi = dbm;
            SignalChanged?.Invoke();
        }

        /// <summary>Forgets the reading of a previous connection.</summary>
        protected void ClearRssi()
        {
            if (_rssi == null)
                return;
            _rssi = null;
            _raisedRssi = null;
            SignalChanged?.Invoke();
        }

        /// <summary>Records that the device just sent data, for <see cref="LinkSummary"/>.</summary>
        protected void NoteActivity() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);

        /// <summary>The last signal and data heard from the device, for logging a drop.</summary>
        protected string LinkSummary
        {
            get
            {
                var signal = _rssi is { } rssi ? $"last signal {rssi} dBm" : "no signal reading";
                var activity = Interlocked.Read(ref _lastActivity);
                var data = activity == 0 ? "no data received"
                    : string.Create(CultureInfo.InvariantCulture,
                        $"last data {(Environment.TickCount64 - activity) / 1000.0:F1} s ago");
                return $"{signal}, {data}";
            }
        }

        /// <summary>A Bluetooth address as people write it, AA:BB:CC:DD:EE:FF; log addresses this way so diagnostics can mask them.</summary>
        public static string FormatAddress(ulong address) =>
            string.Join(":", Enumerable.Range(0, 6).Reverse()
                .Select(index => ((address >> (index * 8)) & 255).ToString("X2", CultureInfo.InvariantCulture)));

        /// <summary>
        /// Connects to a BLE device providing the given service UUID.
        /// Optionally filters by device name.
        /// </summary>
        public abstract Task<bool> ConnectAsync(Guid serviceUuid, string? deviceName, CancellationToken cancellationToken);

        /// <summary>
        /// Lists nearby devices with their signal, for choosing one whose name to pass to <see cref="ConnectAsync"/>.
        /// </summary>
        /// <param name="duration">How long to listen for advertisements.</param>
        /// <param name="serviceUuidFilter">Optional service UUID; devices advertising other services are left out.</param>
        public abstract Task<IReadOnlyList<ScannedDevice>> ScanAsync(TimeSpan duration, Guid? serviceUuidFilter = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Subscribes to a given characteristic and invokes the callback on notifications.
        /// A null callback only resolves and caches the characteristic.
        /// </summary>
        public abstract Task<bool> SubscribeAsync(Guid characteristicUuid, Action<byte[]>? callback,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Unsubscribes from a characteristic.
        /// </summary>
        public abstract Task UnsubscribeAsync(Guid characteristicUuid);

        /// <summary>
        /// Queues a write command to a given characteristic.
        /// </summary>
        /// <param name="characteristicUuid">The characteristic UUID to write to.</param>
        /// <param name="command">The raw bytes to write.</param>
        /// <param name="withResponse">Whether to use an acknowledged GATT write instead of write-without-response.</param>
        /// <returns>Whether the write reached the device; false once <paramref name="cancellationToken"/> is cancelled.</returns>
        public abstract Task<bool> WriteAsync(Guid characteristicUuid, byte[] command, bool withResponse = false,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Reads the current value of a given characteristic. Drivers read optional values, so a device that doesn't
        /// answer within <see cref="ReadTimeout"/> keeps its connection.
        /// </summary>
        /// <param name="characteristicUuid">The characteristic UUID to read from.</param>
        /// <returns>The raw byte array read from the characteristic, or null when it could not be read.</returns>
        public abstract Task<byte[]?> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default);

        protected static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Disconnects from the current device and cleans up resources.
        /// </summary>
        public abstract Task DisconnectAsync();

        /// <summary>
        /// Describes the connected device and its GATT services, for debugging.
        /// </summary>
        public abstract Task<string> GetDeviceInfoAsync();

        /// <summary>
        /// Dispose logic for async cleanup.
        /// Calls DisconnectAsync and then calls OnDispose for subclass-specific cleanup.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync();
            await OnDispose();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Allows subclasses to implement additional cleanup.
        /// </summary>
        protected virtual Task OnDispose() => Task.CompletedTask;
    }
}
