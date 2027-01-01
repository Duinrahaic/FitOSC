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

    // Numbered packets go out one at a time, so they arrive in order.
    private readonly SemaphoreSlim _packetGate = new(1, 1);
    private byte _packetNumber;

    protected override IReadOnlyList<SerialChannel> Channels { get; } = [DirectChannel, PacketChannel];

    // The treadmill reports about twice a second and drops a connection that does not answer.
    protected override TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(500);

    protected override bool IsReady => _ready;

    private bool UsesPackets => ConnectedChannel == PacketChannel;

    protected override Task OnConnectedAsync()
    {
        PublishConfiguration();
        return WriteFrameAsync(Heartbeat);
    }

    protected override void OnDisconnected()
    {
        _ready = false;
        _model = null;
        _state = UnknownState;
        _error = 0;
        _lastRejection = null;
        _packetNumber = 0;
        _speed.Reset();
        _incline.Reset();
    }

    protected override Task PollAsync() => WriteFrameAsync(Heartbeat);

    // Starting sets the lowest speed, which would slow a belt that already runs.
    protected override bool CanStart => !IsActive(_state) || Halted;

    protected override Task<bool> SendStartAsync()
    {
        _speed.Command(MinSpeedTenths);
        return WriteFrameAsync(RunFrame(RunCommand, MinSpeedTenths, (byte)_incline.Value, StartRamp));
    }

    protected override Task<bool> SendPauseAsync() =>
        WriteFrameAsync(RunFrame(PauseCommand, (byte)_speed.Value, (byte)_incline.Value, Ramp));

    protected override Task<bool> SendStopAsync()
    {
        // Stop also lowers the incline, so the next start must not bring the old one back.
        _incline.Command(0);
        return WriteFrameAsync(RunFrame(StopCommand, 0, 0, Ramp));
    }

    protected override async Task<bool> SendTargetsAsync(decimal? speed, decimal? incline)
    {
        var (lastSpeed, lastIncline) = (_speed.Value, _incline.Value);
        var tenths = Math.Clamp(speed is { } kph ? ToByte(kph * 10) : (byte)lastSpeed, MinSpeedTenths, MaxSpeedTenths);
        var level = incline is { } target ? Math.Min(ToByte(target), MaxIncline) : (byte)lastIncline;
        _speed.Command(tenths);
        _incline.Command(level);
        Logger.LogInformation("Setting PitPat speed {Speed:F1} km/h, incline {Incline}", tenths / 10m, level);
        if (await WriteFrameAsync(RunFrame(RunCommand, tenths, level, Ramp)))
            return true;

        // The belt keeps what it had, so a start must not send these.
        _speed.Command(lastSpeed);
        _incline.Command(lastIncline);
        return false;
    }

    public override Task GetTreadmillConfigurationAsync()
    {
        PublishConfiguration();
        return Task.CompletedTask;
    }

    /// <summary>Writes a frame as the connected channel expects it.</summary>
    private async Task<bool> WriteFrameAsync(byte[] frame)
    {
        if (!UsesPackets)
            return await WriteAsync(frame);

        try
        {
            await _packetGate.WaitAsync(SessionToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (!await WriteAsync([PacketType, 0x00, _packetNumber, (byte)frame.Length, .. frame]))
                return false;
            _packetNumber++;
            return true;
        }
        finally
        {
            _packetGate.Release();
        }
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

        // The target, so an incline change while the belt is still speeding up keeps the speed that was asked for.
        _speed.Report(ToByte(BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(5)) / (decimal)FrameUnitsPerTenth));
        _incline.Report(frame[11]);
        RaiseData(TranslateData(frame));
        _ready = true;

        ReportBelt(active: IsActive(_state), running: _state == (int)BeltState.Running);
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
