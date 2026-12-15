using Tmds.DBus;

namespace FitOSC.Utilities.BLE.BlueZ;

/// <summary>
/// One client's own connection to BlueZ over the system bus. BlueZ ties discovery and notifications to the connection
/// that asked for them, so clients do not disturb each other and closing it releases both. A link to a device is not
/// tied to it and has to be disconnected first.
/// </summary>
internal sealed class BlueZConnection : IDisposable
{
    private const string ServiceName = "org.bluez";

    // BlueZ answers these calls at once; the limit is for a service that hangs.
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(5);

    public const string BluetoothOff = "Bluetooth is turned off on this PC.";
    private const string NotRunning = "The Bluetooth service isn't running. Start it with: sudo systemctl enable --now bluetooth";
    private const string NotResponding = "The Bluetooth service isn't responding. Restart it with: sudo systemctl restart bluetooth";
    private const string NoSystemBus = "FitOSC can't reach the system D-Bus, which Bluetooth needs.";
    private const string NotAllowed = "Your account isn't allowed to use Bluetooth. Add it to the bluetooth group, then sign in again.";

    // Replies resume on the thread pool, so a driver never runs on the thread that reads the bus.
    private readonly Connection _connection =
        new(new ClientConnectionOptions(Address.System) { RunContinuationsAsynchronously = true });

    private BlueZConnection()
    {
    }

    /// <summary>Connects to a running BlueZ; throws <see cref="BluetoothUnavailableException"/> when there is none.</summary>
    public static async Task<BlueZConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var bluez = new BlueZConnection();
        try
        {
            await bluez.CallServiceAsync(bluez._connection.ConnectAsync(), cancellationToken);
            // Asked first because calling a stopped BlueZ has systemd try to start it, which takes 25 s to fail on a PC
            // without an adapter.
            if (!await bluez.CallServiceAsync(bluez._connection.IsServiceActiveAsync(ServiceName), cancellationToken))
                throw new BluetoothUnavailableException(NotRunning);
            return bluez;
        }
        catch
        {
            bluez.Dispose();
            throw;
        }
    }

    public T Proxy<T>(ObjectPath path) where T : IDBusObject => _connection.CreateProxy<T>(ServiceName, path);

    public async Task<BlueZObjects> GetObjectsAsync(CancellationToken cancellationToken) =>
        new(await CallServiceAsync(Proxy<IObjectManager>("/").GetManagedObjectsAsync(), cancellationToken));

    /// <summary>Reports once when BlueZ stops or restarts, or the bus goes away.</summary>
    public Task WatchServiceAsync(Action lost, CancellationToken cancellationToken) =>
        // The first report is the current owner, which replaces none.
        CallServiceAsync(_connection.ResolveServiceOwnerAsync(ServiceName, change =>
        {
            if (change.OldOwner != null)
                lost();
        }, _ => lost()), cancellationToken);

    /// <summary>
    /// Waits for a call to BlueZ itself rather than a device, throwing <see cref="BluetoothUnavailableException"/> when
    /// the answer is that Bluetooth cannot be used.
    /// </summary>
    public async Task<T> CallServiceAsync<T>(Task<T> call, CancellationToken cancellationToken)
    {
        await CallServiceAsync((Task)call, cancellationToken);
        return await call;
    }

    /// <inheritdoc cref="CallServiceAsync{T}"/>
    public async Task CallServiceAsync(Task call, CancellationToken cancellationToken)
    {
        try
        {
            await WaitAsync(call, ServiceTimeout, cancellationToken);
        }
        catch (Exception ex) when (DescribeUnavailable(ex) is { } message)
        {
            throw new BluetoothUnavailableException(message, ex);
        }
    }

    /// <summary>Waits for a call for a limited time. One left behind still runs, and its failure is ignored.</summary>
    public static async Task WaitAsync(Task call, TimeSpan timeout, CancellationToken cancellationToken)
    {
        _ = call.ContinueWith(failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        await call.WaitAsync(timeout, cancellationToken);
    }

    /// <summary>The user-facing reason when a failure means Bluetooth as a whole cannot be used, otherwise null.</summary>
    public static string? DescribeUnavailable(Exception failure) => failure switch
    {
        TimeoutException => NotResponding,
        ConnectException or DisconnectedException => NoSystemBus,
        DBusException { ErrorName: "org.bluez.Error.NotReady" } => BluetoothOff,
        DBusException { ErrorName: "org.freedesktop.DBus.Error.AccessDenied" } => NotAllowed,
        DBusException { ErrorName: "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner" }
            => NotRunning,
        _ => null
    };

    public void Dispose() => _connection.Dispose();
}
