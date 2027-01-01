using System.Buffers.Binary;
using FitOSC.Services.State;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// DeerRun, SupeRun and other treadmills that use the PitPat app, over a serial protocol on the <c>fba0</c> or
/// <c>ffff</c> service.
/// </summary>
[TreadmillDriver(TreadmillType.PitPat, "PitPat", "DeerRun, SupeRun and other treadmills that use the PitPat app",
    AdvertisedServices = ["0000fba0-0000-1000-8000-00805f9b34fb"])]
public class PitPatTreadmillService(ILogger<PitPatTreadmillService> logger, AppStateService appState,
    BaseBluetoothClient client) : SerialTreadmillService(logger, appState, client)
{
    // Newer treadmills exchange bare frames.
    private static readonly SerialChannel DirectChannel = new(
        Guid.Parse("0000fba0-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000fba2-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000fba1-0000-1000-8000-00805f9b34fb"));

    // Older ones wrap the same frames in numbered packets.
    private static readonly SerialChannel PacketChannel = new(
        Guid.Parse("0000ffff-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000ff02-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000ff01-0000-1000-8000-00805f9b34fb"));

    private const byte PacketType = 0x4D;
    private const int PacketHeaderLength = 4; // type, flags, sequence, length
    private const byte PacketEncrypted = 0x01;
    private const byte PacketFragment = 0x10;

    private static readonly byte[] Heartbeat = [0x6A, 0x05, 0xFD, 0xF8, 0x43];

    // Status frames start with one of these; the treadmill also echoes commands, which start with 6A.
    private const byte FirstStatusFrame = 0x66;
    private const byte StatusFrame = 0x67;
    private const byte OlderStatusFrame = 0x68;
    private const byte CommandFrame = 0x6A;
    private const int MinStatusLength = 31;

    private const byte StopCommand = 0;
    private const byte PauseCommand = 2;
    private const byte RunCommand = 4;

    private const int RunFrameLength = 23;
    private const byte StartRamp = 1;
    private const byte Ramp = 5;
    private const byte WeightKg = 80;
    private const ulong UserId = 58965456623;

    // Speeds are kept in tenths of km/h; frames carry thousandths.
    private const int FrameUnitsPerTenth = 100;
    private const byte MinSpeedTenths = 10;
    private const byte DefaultMaxSpeedTenths = 60;

    // A treadmill with a folding handrail is kept to walking speed while the handrail is down.
    private const int FoldingHandrailType = 6;
    private const int HandrailDownMode = 1;
    private const byte HandrailDownMaxSpeedTenths = 60;

    // From this firmware on, elapsed time is in milliseconds rather than seconds.
    private const int MillisecondFirmware = 20;

    private readonly CommandedValue _speed = new();
    private readonly CommandedValue _incline = new();

    private volatile bool _ready;
    private volatile Model? _model;
    private volatile int _state = UnknownState;
    private const int UnknownState = -1;
    private int _error;
    private string? _lastRejection;

    // Set by pause or stop until the belt is started again, so no queued speed or incline restarts it.
    private volatile bool _halted;

    // Counts pauses and stops, so a speed whose write failed is not kept past one, even when the belt was started since.
    private int _halts;

    // A start on the console lifts the halt: the belt reports itself halted after the pause or stop, then active in steady
    // reports for this long. Reports from before the pause or stop can arrive after it, however late, but then in a burst
    // that ends with it halted.
    private static readonly TimeSpan RestartConfirmTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SteadyReportGap = TimeSpan.FromSeconds(1.5);
    private bool _haltSent;
    private bool _haltReported;
    private long? _restartedAt;
    private long _reportedAt;

    // Speed (km/h) and incline waiting for the belt to run. The gate also guards the halt.
    private readonly object _heldGate = new();
    private decimal? _heldSpeed;
    private decimal? _heldIncline;

    // Frames go out one at a time, so a pause or stop lands after any run command in flight and packet numbers stay in
    // order.
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private byte _packetNumber;

    protected override IReadOnlyList<SerialChannel> Channels { get; } = [DirectChannel, PacketChannel];

    // The treadmill reports about twice a second and drops a connection that does not answer.
    protected override TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(500);

    protected override bool IsReady => _ready;

    private bool UsesPackets => ConnectedChannel == PacketChannel;

    protected override Task OnConnectedAsync()
    {
        PublishConfiguration();
        return SendAsync(Heartbeat);
    }

    protected override void OnDisconnected()
    {
        _ready = false;
        _model = null;
        _state = UnknownState;
        _error = 0;
        _lastRejection = null;
        lock (_heldGate)
        {
            (_halted, _restartedAt) = (false, null);
            (_heldSpeed, _heldIncline) = (null, null);
        }
        _packetNumber = 0;
        _speed.Reset();
        _incline.Reset();
    }

    protected override Task PollAsync() => SendAsync(Heartbeat);

    public override Task StartAsync()
    {
        int halts;
        lock (_heldGate)
            halts = _halts;
        return SendStartAsync(halts);
    }

    public override Task PauseAsync() => HaltAsync(PauseCommand);

    public override Task StopAsync() => HaltAsync(StopCommand);

    // Speed and incline travel together in the run command, which also starts the belt, so both wait until it runs.
    public override Task SetSpeedAsync(decimal speed)
    {
        lock (_heldGate)
            _heldSpeed = speed;
        return SendHeldAsync();
    }

    public override Task SetInclineAsync(decimal incline)
    {
        lock (_heldGate)
            _heldIncline = incline;
        return SendHeldAsync();
    }

    public override Task GetTreadmillConfigurationAsync()
    {
        PublishConfiguration();
        return Task.CompletedTask;
    }

    private async Task HaltAsync(byte command)
    {
        lock (_heldGate)
        {
            _halts++;
            (_halted, _haltSent, _haltReported, _restartedAt) = (true, false, false, null);
            (_heldSpeed, _heldIncline) = (null, null);
        }

        if (!await EnterWriteGateAsync())
            return;

        try
        {
            // Stop also lowers the incline, so the next start must not bring the old one back.
            if (command == StopCommand)
                _incline.Command(0);
            var frame = command == StopCommand
                ? RunFrame(StopCommand, 0, 0, Ramp)
                : RunFrame(PauseCommand, (byte)_speed.Value, (byte)_incline.Value, Ramp);

            // Sent again until it arrives, with no other write in between, so a belt that can't be halted ends the session.
            var failures = 0;
            while (!await WriteFrameAsync(frame))
            {
                if (++failures == FailedWritesBeforeLost)
                    return;
            }
        }
        finally
        {
            _writeGate.Release();
        }

        lock (_heldGate)
            _haltSent = true;
    }

    private async Task SendStartAsync(int halts)
    {
        if (!await EnterWriteGateAsync())
            return;

        try
        {
            lock (_heldGate)
            {
                // A pause or stop asked for while this start waited wins. Starting sets the lowest speed, which would slow
                // a belt that already runs.
                if (_halts != halts || (IsActive(_state) && !_halted))
                    return;
                _halted = false;
            }
            _speed.Command(MinSpeedTenths);
            await WriteFrameAsync(RunFrame(RunCommand, MinSpeedTenths, (byte)_incline.Value, StartRamp));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Sends the held speed and incline if the belt runs and no pause or stop was asked for since; otherwise they stay
    /// held for the next running report. The check and the frame wait for any write in flight, so both are current.
    /// </summary>
    private async Task SendHeldAsync()
    {
        if (!await EnterWriteGateAsync())
            return;

        try
        {
            decimal? speed, incline;
            int halts;
            lock (_heldGate)
            {
                (speed, incline) = (_heldSpeed, _heldIncline);
                if (speed == null && incline == null)
                    return;
                if (_halted || _state != (int)BeltState.Running)
                {
                    Logger.LogInformation("PitPat speed and incline will apply once the belt runs");
                    return;
                }
                (_heldSpeed, _heldIncline) = (null, null);
                halts = _halts;
            }

            var tenths = Math.Clamp(speed is { } kph ? ToByte(kph * 10) : (byte)_speed.Value, MinSpeedTenths, MaxSpeedTenths);
            var level = incline is { } target ? Math.Min(ToByte(target), MaxIncline) : (byte)_incline.Value;
            var (lastSpeed, lastIncline) = (_speed.Value, _incline.Value);
            _speed.Command(tenths);
            _incline.Command(level);
            Logger.LogInformation("Setting PitPat speed {Speed:F1} km/h, incline {Incline}", tenths / 10m, level);
            if (await WriteFrameAsync(RunFrame(RunCommand, tenths, level, Ramp)))
                return;

            lock (_heldGate)
            {
                if (_halts != halts)
                {
                    _speed.Command(lastSpeed);
                    _incline.Command(lastIncline);
                    return;
                }
                _heldSpeed ??= speed;
                _heldIncline ??= incline;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task SendAsync(byte[] frame)
    {
        if (!await EnterWriteGateAsync())
            return;

        try
        {
            await WriteFrameAsync(frame);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<bool> EnterWriteGateAsync()
    {
        try
        {
            await _writeGate.WaitAsync(SessionToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Writes a frame as the connected channel expects it. Runs inside the write gate.</summary>
    private async Task<bool> WriteFrameAsync(byte[] frame)
    {
        if (!UsesPackets)
            return await WriteAsync(frame);

        if (!await WriteAsync([PacketType, 0x00, _packetNumber, (byte)frame.Length, .. frame]))
            return false;
        _packetNumber++;
        return true;
    }

    protected override void OnNotification(byte[] data)
    {
        var frame = data;
        if (UsesPackets && !TryUnwrap(data, out frame))
            return;

        if (frame.Length > 0 && frame[0] == CommandFrame)
            return;

        if (frame.Length < MinStatusLength || frame[0] is not (FirstStatusFrame or StatusFrame or OlderStatusFrame))
        {
            Reject("not a status frame", data);
            return;
        }

        HandleStatus(frame);
    }

    private bool TryUnwrap(byte[] packet, out byte[] frame)
    {
        frame = [];
        if (packet.Length < PacketHeaderLength || packet[0] != PacketType)
        {
            Reject("not a data packet", packet);
            return false;
        }

        if ((packet[1] & (PacketEncrypted | PacketFragment)) != 0)
        {
            Reject($"encrypted or split packet, flags {packet[1]:X2}", packet);
            return false;
        }

        var end = PacketHeaderLength + packet[3];
        if (packet.Length < end)
        {
            Reject("packet cut short", packet);
            return false;
        }

        frame = packet[PacketHeaderLength..end];
        if (frame.Length > MinStatusLength && Checksum(frame.AsSpan(1, frame.Length - 3)) != frame[^2])
        {
            Reject("checksum mismatch", packet);
            return false;
        }
        return true;
    }

    /// <summary>Logs a dropped notification when the reason differs from the last one.</summary>
    private void Reject(string reason, byte[] data)
    {
        if (reason == _lastRejection)
            return;
        _lastRejection = reason;
        Logger.LogInformation("Rejected PitPat data ({Reason}): {Data}", reason, Convert.ToHexString(data));
    }

    private void HandleStatus(byte[] frame)
    {
        HandleModel(frame);

        if (frame[2] != _error)
        {
            _error = frame[2];
            Logger.LogWarning("PitPat treadmill error code {Error}", _error);
        }

        HandleState(StateOf(frame));
        LiftHaltAfterRestart();

        // The target, so an incline change while the belt is still speeding up keeps the speed that was asked for.
        _speed.Report(ToByte(BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(5)) / (decimal)FrameUnitsPerTenth));
        _incline.Report(frame[11]);
        RaiseData(TranslateData(frame));
        _ready = true;

        if (_state != (int)BeltState.Running)
            return;
        lock (_heldGate)
        {
            if (_heldSpeed == null && _heldIncline == null)
                return;
        }
        _ = SendHeldAsync();
    }

    private void HandleModel(byte[] frame)
    {
        var type = frame[30] & 0x1F;
        var model = new Model(type, frame[25], BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(27)), frame[29],
            ShowsMiles: (frame[26] & 0x80) != 0,
            HandrailDown: type == FoldingHandrailType && frame[12] >> 6 == HandrailDownMode);
        if (model == _model)
            return;

        _model = model;
        Logger.LogInformation(
            "PitPat treadmill type {Type}, firmware {Firmware}, maximum {MaxSpeed:F1} km/h, incline up to {MaxIncline}, console in {Unit}, handrail down: {HandrailDown}",
            model.Type, model.Firmware, model.MaxSpeed / 1000m, model.MaxIncline, model.ShowsMiles ? "miles" : "km", model.HandrailDown);
        PublishConfiguration();
    }

    private void HandleState(int state)
    {
        if (state == _state)
            return;

        _state = state;
        Logger.LogInformation("PitPat treadmill state {State}", (BeltState)state);

        RaiseState(state switch
        {
            _ when IsActive(state) => TreadmillState.Running,
            (int)BeltState.Paused => TreadmillState.Paused,
            _ => TreadmillState.Stopped
        });
    }

    /// <summary>Lets speed and incline through again once the belt was started on the console after a pause or stop.</summary>
    private void LiftHaltAfterRestart()
    {
        var now = Environment.TickCount64;
        var steady = now - _reportedAt <= SteadyReportGap.TotalMilliseconds;
        _reportedAt = now;

        lock (_heldGate)
        {
            if (!_halted || !_haltSent)
                return;

            if (!IsActive(_state))
                (_haltReported, _restartedAt) = (true, null);
            else if (_haltReported && (_restartedAt == null || !steady))
                _restartedAt = now;
            else if (now - _restartedAt >= RestartConfirmTime.TotalMilliseconds)
                _halted = false;
        }
    }

    public override TreadmillTelemetry TranslateData(byte[] data)
    {
        var moving = StateOf(data) is (int)BeltState.Running or (int)BeltState.Backward;
        var speed = moving ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(3)) / 1000m : 0;
        var elapsed = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20));

        // Some treadmills leave the first step counter at zero and count in a later one.
        var steps = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(14));
        if (steps == 0 && data[0] == StatusFrame && data.Length >= 45)
            steps = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(43));

        var telemetry = Telemetry(
            (TreadmillTelemetryProperty.InstantaneousSpeed, speed),
            (TreadmillTelemetryProperty.InstantaneousPace, PaceFromSpeed(speed)),
            (TreadmillTelemetryProperty.TotalDistance, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(7))),
            (TreadmillTelemetryProperty.Incline, data[11]),
            (TreadmillTelemetryProperty.Calories, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(18))),
            (TreadmillTelemetryProperty.ElapsedTime, data[25] >= MillisecondFirmware ? elapsed / 1000 : elapsed),
            (TreadmillTelemetryProperty.StepCount, steps));

        if (data[13] > 0)
        {
            telemetry.Values[TreadmillTelemetryProperty.HeartRate].Enabled = true;
            telemetry.Values[TreadmillTelemetryProperty.HeartRate].Value = data[13];
        }
        return telemetry;
    }

    private void PublishConfiguration() =>
        RaiseConfiguration(new TreadmillConfiguration
        {
            MinSpeed = MinSpeedTenths / 10m,
            MaxSpeed = MaxSpeedTenths / 10m,
            SpeedIncrement = 0.1m,
            MaxIncline = MaxIncline,
            InclineIncrement = MaxIncline > 0 ? 1 : 0,
            Commands = TreadmillCommands.All
        });

    private byte MaxSpeedTenths
    {
        get
        {
            var model = _model;
            var reported = (model?.MaxSpeed ?? 0) / FrameUnitsPerTenth;
            var max = reported >= MinSpeedTenths ? (byte)Math.Min(reported, byte.MaxValue) : DefaultMaxSpeedTenths;
            return model is { HandrailDown: true } ? Math.Min(max, HandrailDownMaxSpeedTenths) : max;
        }
    }

    private byte MaxIncline => _model?.MaxIncline ?? 0;

    private int StateOf(byte[] frame) => frame[26] & (UsesPackets ? 0x18 : 0x38);

    private static bool IsActive(int state) =>
        state is (int)BeltState.Running or (int)BeltState.Countdown or (int)BeltState.Backward;

    private static byte ToByte(decimal value) =>
        (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, byte.MaxValue);

    /// <summary>Builds a start, speed, pause or stop command. Speed is always sent as km/h, whatever the console shows.</summary>
    private static byte[] RunFrame(byte command, byte speedTenths, byte incline, byte ramp)
    {
        var frame = new byte[RunFrameLength];
        frame[0] = CommandFrame;
        frame[1] = RunFrameLength;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6), (ushort)(speedTenths * FrameUnitsPerTenth));
        frame[8] = ramp;
        frame[9] = incline;
        frame[10] = WeightKg;
        frame[12] = command;
        if (command != StopCommand)
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(13), UserId);
        frame[^2] = Checksum(frame.AsSpan(1, RunFrameLength - 3));
        frame[^1] = 0x43;
        return frame;
    }

    private static byte Checksum(ReadOnlySpan<byte> bytes)
    {
        byte checksum = 0;
        foreach (var b in bytes)
            checksum ^= b;
        return checksum;
    }

    /// <summary>
    /// What the treadmill reports about itself: type, firmware, limits, console unit and handrail position.
    /// </summary>
    private sealed record Model(int Type, int Firmware, int MaxSpeed, byte MaxIncline, bool ShowsMiles, bool HandrailDown);

    private enum BeltState
    {
        Stopped = 0x00,
        Running = 0x08,
        Paused = 0x10,
        Countdown = 0x18,
        Backward = 0x20,
        Vibration = 0x28
    }
}
