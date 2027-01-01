using FitOSC.Services.State;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// Treadmills and walking pads with a FitShow controller, over a serial protocol on the <c>fff0</c> service.
/// </summary>
[TreadmillDriver(TreadmillType.FitShow, "FitShow", "Budget treadmills and walking pads with a FitShow controller",
    AdvertisedServices = ["0000fff0-0000-1000-8000-00805f9b34fb"])]
public class FitShowTreadmillService(ILogger<FitShowTreadmillService> logger, AppStateService appState,
    BaseBluetoothClient client) : SerialTreadmillService(logger, appState, client)
{
    private const byte Start = 0x02;
    private const byte End = 0x03;
    private const byte ParameterCommand = (byte)'P';
    private const byte StatusCommand = (byte)'Q';
    private const byte ControlCommand = (byte)'S';
    private const byte SpeedRangeParameter = 0x02;
    private const byte InclineRangeParameter = 0x03;
    private const byte StartControl = 0x01;
    private const byte SetSpeedAndIncline = 0x02;
    private const byte StopControl = 0x03;
    private const byte PauseControl = 0x0A;

    // Status payload ('Q' onwards) up to the heart rate byte; a two-byte speed adds one.
    private const int StatusDataLength = 13;

    private const decimal KphPerMph = 1.609344m;

    // Kinomap's default incline cap, used until the treadmill reports its range.
    private const decimal DefaultMaxIncline = 16m;

    // The range queries are repeated every few polls until the treadmill answers.
    private const int RangeQueryEveryTicks = 4;

    // Speed and incline are always set together, so each must resend what was last commanded.
    private readonly CommandedValue _speedRaw = new();
    private readonly CommandedValue _inclineRaw = new();

    // Held across the client's write retries, so a retried START can't land after a later STOP.
    private readonly SemaphoreSlim _controlGate = new(1, 1);

    // Speed and incline were in the last status, so an incline command can resend the belt's speed.
    private volatile bool _workoutActive;

    private bool _speedRangeKnown;
    private bool _inclineRangeKnown;
    private int _pollTicks;
    private int _minSpeedRaw;
    private int _maxSpeedRaw;
    private decimal _minIncline;
    private decimal _maxIncline = DefaultMaxIncline;

    // From the range replies: speed sent and reported as two bytes, speeds in 0.1 mph, and the pause command.
    private bool _wideSpeed;
    private bool _imperial;
    private bool _unitKnown;
    private bool _supportsPause;

    protected override IReadOnlyList<SerialChannel> Channels { get; } =
    [
        new(Guid.Parse("0000fff0-0000-1000-8000-00805f9b34fb"),
            Guid.Parse("0000fff1-0000-1000-8000-00805f9b34fb"),
            Guid.Parse("0000fff2-0000-1000-8000-00805f9b34fb"))
    ];

    protected override TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(500);

    protected override async Task OnConnectedAsync()
    {
        PublishConfiguration();
        await QueryRangesAsync();
    }

    protected override void OnDisconnected()
    {
        _speedRaw.Reset();
        _inclineRaw.Reset();
        _speedRangeKnown = false;
        _inclineRangeKnown = false;
        _pollTicks = 0;
        _minSpeedRaw = 0;
        _maxSpeedRaw = 0;
        _minIncline = 0;
        _maxIncline = DefaultMaxIncline;
        _wideSpeed = false;
        _imperial = false;
        _unitKnown = false;
        _supportsPause = false;
        _workoutActive = false;
    }

    protected override async Task PollAsync()
    {
        if (++_pollTicks % RangeQueryEveryTicks == 0)
            await QueryRangesAsync();
        await WriteAsync(Frame(StatusCommand));
    }

    // The incline range is asked for first, then the speed range.
    private async Task QueryRangesAsync()
    {
        if (!_inclineRangeKnown)
            await WriteAsync(Frame(ParameterCommand, InclineRangeParameter));
        if (!_speedRangeKnown)
            await WriteAsync(Frame(ParameterCommand, SpeedRangeParameter));
    }

    /// <summary>Starts the belt after the console's countdown, or resumes it from pause.</summary>
    public override Task StartAsync() =>
        WriteControlAsync(StartControl, 0, 0, 0, 0, 0, 0, 0, 0);

    public override Task PauseAsync()
    {
        if (!_supportsPause)
        {
            Logger.LogInformation("This FitShow treadmill reported no pause support");
            return Task.CompletedTask;
        }

        return WriteControlAsync(PauseControl);
    }

    public override Task StopAsync() => WriteControlAsync(StopControl);

    public override Task SetSpeedAsync(decimal speed)
    {
        _speedRaw.Command(ToSpeedRaw(speed));
        return WriteSpeedAndInclineAsync();
    }

    public override Task SetInclineAsync(decimal incline)
    {
        if (_maxIncline <= _minIncline)
        {
            Logger.LogInformation("This FitShow treadmill reported no incline range");
            return Task.CompletedTask;
        }

        // The frame also sets speed, which is only known while the belt runs or is paused.
        if (!_workoutActive)
        {
            Logger.LogInformation("Incline can only be set during a workout on a FitShow treadmill");
            return Task.CompletedTask;
        }

        // Whole percent, rounded half up as Kinomap's Math.round does.
        _inclineRaw.Command((int)Math.Floor(Math.Clamp(incline, _minIncline, _maxIncline) + 0.5m));
        return WriteSpeedAndInclineAsync();
    }

    private Task WriteSpeedAndInclineAsync()
    {
        var speed = _speedRaw.Value;
        var incline = (byte)(sbyte)_inclineRaw.Value;
        return _wideSpeed
            ? WriteControlAsync(SetSpeedAndIncline, (byte)speed, (byte)(speed >> 8), incline)
            : WriteControlAsync(SetSpeedAndIncline, (byte)speed, incline);
    }

    private async Task WriteControlAsync(params byte[] payload)
    {
        try
        {
            await _controlGate.WaitAsync(SessionToken);
        }
        catch (OperationCanceledException)
        {
            return; // The session ended first.
        }

        try
        {
            await WriteAsync(Frame([ControlCommand, .. payload]));
        }
        finally
        {
            _controlGate.Release();
        }
    }

    public override Task GetTreadmillConfigurationAsync()
    {
        PublishConfiguration();
        return Task.CompletedTask;
    }

    private void PublishConfiguration()
    {
        var commands = TreadmillCommands.Start | TreadmillCommands.Stop;
        // Before the unit and speed width are known, a target could be sent as mph instead of km/h.
        if (_speedRangeKnown && _unitKnown)
            commands |= TreadmillCommands.Speed | TreadmillCommands.Incline;
        if (_supportsPause)
            commands |= TreadmillCommands.Pause;

        RaiseConfiguration(new TreadmillConfiguration
        {
            MinSpeed = _speedRangeKnown ? FromSpeedRaw(_minSpeedRaw) : 0,
            MaxSpeed = _speedRangeKnown ? FromSpeedRaw(_maxSpeedRaw) : 0,
            SpeedIncrement = FromSpeedRaw(1),
            MinIncline = _minIncline,
            MaxIncline = _maxIncline,
            InclineIncrement = _maxIncline > _minIncline ? 1 : 0,
            Commands = commands
        });
    }

    public override TreadmillTelemetry TranslateData(byte[] data)
    {
        var body = StatusBody(data);
        if (body == null || !HasWorkoutData(body))
            return Telemetry((TreadmillTelemetryProperty.InstantaneousSpeed, 0), (TreadmillTelemetryProperty.InstantaneousPace, 0));

        var workout = ReadWorkout(body);
        var speed = FromSpeedRaw(workout.SpeedRaw);
        (TreadmillTelemetryProperty, decimal)[] values =
        [
            (TreadmillTelemetryProperty.InstantaneousSpeed, speed),
            (TreadmillTelemetryProperty.InstantaneousPace, PaceFromSpeed(speed)),
            (TreadmillTelemetryProperty.Incline, workout.Incline),
            (TreadmillTelemetryProperty.ElapsedTime, workout.Seconds),
            (TreadmillTelemetryProperty.TotalDistance, workout.Meters),
            (TreadmillTelemetryProperty.Calories, workout.CalorieTenths / 10m),
            (TreadmillTelemetryProperty.StepCount, workout.Steps)
        ];

        // 0 means no hand-grip pulse.
        return workout.HeartRate > 0
            ? Telemetry([.. values, (TreadmillTelemetryProperty.HeartRate, workout.HeartRate)])
            : Telemetry(values);
    }

    protected override void OnNotification(byte[] data)
    {
        switch (Body(data))
        {
            case [ParameterCommand, SpeedRangeParameter, ..]:
                HandleSpeedRange(data);
                return;
            case [ParameterCommand, InclineRangeParameter, ..]:
                HandleInclineRange(data);
                return;
            case [StatusCommand, var status, ..] body:
                HandleStatus((FitShowStatus)status, body, data);
                return;
        }
    }

    private void HandleStatus(FitShowStatus status, byte[] body, byte[] frame)
    {
        if (HasWorkoutData(body))
        {
            var workout = ReadWorkout(body);
            _speedRaw.Report(workout.SpeedRaw);
            _inclineRaw.Report(workout.Incline);
        }
        _workoutActive = status is FitShowStatus.Running or FitShowStatus.Paused && HasWorkoutData(body);

        RaiseData(TranslateData(frame));
        RaiseState(status switch
        {
            // START is the console's countdown before the belt moves.
            FitShowStatus.Start or FitShowStatus.Running => TreadmillState.Running,
            FitShowStatus.Paused => TreadmillState.Paused,
            FitShowStatus.Normal or FitShowStatus.End or FitShowStatus.Stopping => TreadmillState.Stopped,
            _ => TreadmillState.Unknown
        });
    }

    /// <summary>
    /// A 9-byte reply carries a two-byte maximum and minimum and switches speed to two
    /// bytes; otherwise they are one byte each, and an 8-byte reply adds a unit byte (non-zero for mph).
    /// </summary>
    private void HandleSpeedRange(byte[] frame)
    {
        if (frame.Length == 9)
        {
            _wideSpeed = true;
            _maxSpeedRaw = frame[3] | frame[4] << 8;
            _minSpeedRaw = frame[5] | frame[6] << 8;
        }
        else if (frame.Length >= 7)
        {
            _maxSpeedRaw = frame[3];
            _minSpeedRaw = frame[4];
            if (frame.Length == 8)
            {
                _imperial = frame[5] != 0;
                _unitKnown = true;
            }
        }
        else
        {
            return;
        }

        _speedRangeKnown = true;
        Logger.LogInformation("FitShow reported speed range {Min}-{Max} {Unit} ({Bytes}-byte speed)",
            _minSpeedRaw / 10m, _maxSpeedRaw / 10m, _imperial ? "mph" : "km/h", _wideSpeed ? 2 : 1);
        PublishConfiguration();
    }

    /// <summary>
    /// Signed maximum then minimum, and an 8-byte reply adds a flags byte (bit 0: speeds
    /// in mph, bit 1: the treadmill can pause).
    /// </summary>
    private void HandleInclineRange(byte[] frame)
    {
        if (frame.Length < 7)
            return;

        var max = (sbyte)frame[3];
        var min = (sbyte)frame[4];
        if (frame.Length > 7)
        {
            _imperial = (frame[5] & 0x01) != 0;
            _supportsPause = (frame[5] & 0x02) != 0;
        }

        // A reply without flags leaves the unit at km/h.
        _unitKnown = true;
        _inclineRangeKnown = true;
        _minIncline = min;
        _maxIncline = Math.Max(min, max);
        Logger.LogInformation("FitShow reported incline range {Min}-{Max}%, pause {Pause}", min, max,
            _supportsPause ? "supported" : "not reported");
        PublishConfiguration();
    }

    /// <summary>Returns the payload (command onwards) of a valid frame, or null.</summary>
    private static byte[]? Body(byte[] frame)
    {
        if (frame.Length < 5 || frame[0] != Start || frame[^1] != End)
            return null;

        var body = frame[1..^2];
        return Xor(body) == frame[^2] ? body : null;
    }

    /// <summary>Returns the status payload ('Q' onwards) of a valid status frame, or null.</summary>
    private static byte[]? StatusBody(byte[] frame) => Body(frame) is [StatusCommand, _, ..] body ? body : null;

    // Workout fields are sent while running, stopping, paused and at the end. Until the speed range is known, only a
    // body too short for a two-byte speed can be read.
    private bool HasWorkoutData(byte[] body) =>
        (_speedRangeKnown ? body.Length >= StatusDataLength + (_wideSpeed ? 1 : 0) : body.Length == StatusDataLength) &&
        (FitShowStatus)body[1] is FitShowStatus.End or FitShowStatus.Running or FitShowStatus.Stopping or FitShowStatus.Paused;

    /// <summary>
    /// Speed, signed incline, then little-endian seconds, distance, calories (0.1 kcal) and steps, then heart rate.
    /// </summary>
    private WorkoutData ReadWorkout(byte[] body)
    {
        var o = _wideSpeed ? 1 : 0;
        return new WorkoutData(
            SpeedRaw: _wideSpeed ? body[2] | body[3] << 8 : body[2],
            Incline: (sbyte)body[3 + o],
            Seconds: body[4 + o] | body[5 + o] << 8,
            Meters: body[6 + o] | body[7 + o] << 8,
            CalorieTenths: body[8 + o] | body[9 + o] << 8,
            Steps: body[10 + o] | body[11 + o] << 8,
            HeartRate: body[12 + o]);
    }

    private int ToSpeedRaw(decimal kph) =>
        (int)Math.Clamp(Math.Round(kph / (_imperial ? KphPerMph : 1) * 10), 0, _wideSpeed ? ushort.MaxValue : byte.MaxValue);

    private decimal FromSpeedRaw(int raw) => raw / 10m * (_imperial ? KphPerMph : 1);

    private static byte[] Frame(params byte[] payload)
    {
        var frame = new byte[payload.Length + 3];
        frame[0] = Start;
        payload.CopyTo(frame, 1);
        frame[^2] = Xor(payload);
        frame[^1] = End;
        return frame;
    }

    private static byte Xor(byte[] bytes)
    {
        byte value = 0;
        foreach (var b in bytes)
            value ^= b;
        return value;
    }

    private readonly record struct WorkoutData(
        int SpeedRaw, int Incline, int Seconds, int Meters, int CalorieTenths, int Steps, int HeartRate);

    private enum FitShowStatus : byte
    {
        Normal = 0,
        End = 1,
        Start = 2,
        Running = 3,
        Stopping = 4,
        Error = 5,
        Safety = 6,
        Paused = 10,
    }
}
