using FitOSC.Services.State;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// Sperax, Mahrole and other walking pads that use the SPX Fitness app, over a serial protocol on the <c>fff0</c> service.
/// </summary>
[TreadmillDriver(TreadmillType.Sperax, "Sperax / SPX Fitness", "Sperax, Mahrole and other walking pads that use the SPX Fitness app",
    AdvertisedServices = ["0000fff0-0000-1000-8000-00805f9b34fb"])]
public class SperaxTreadmillService(ILogger<SperaxTreadmillService> logger, AppStateService appState,
    BaseBluetoothClient client) : SerialTreadmillService(logger, appState, client)
{
    private static readonly SerialChannel Channel = new(
        Guid.Parse("0000fff0-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000fff1-0000-1000-8000-00805f9b34fb"),
        Guid.Parse("0000fff2-0000-1000-8000-00805f9b34fb"));

    private const byte FrameStart = 0xF5;
    private const byte FrameEnd = 0xFA;
    private const byte EscapeByte = 0xF0;
    private const ushort CrcPolynomial = 0xA327;
    private const int FrameOverhead = 6; // start, length, zero, CRC (2), end
    private const int MaxFrameLength = 64;

    private const byte DeviceInfoCommand = 0x01;
    private const byte RunControlCommand = 0x15;
    private const byte LiveDataCommand = 0x19;

    // Seen from a Mahrole pad: 0E with one code byte in answer to a frame it did not accept, and D0 echoing each run
    // command.
    private const byte StatusReply = 0x0E;
    private const byte AckReply = 0xD0;

    // Shortest replies that hold every byte read from them: payload end + CRC + end byte.
    private const int DeviceInfoLength = 21 + 3;
    private const int LiveDataLength = 19 + 3;

    private const byte RunControlStop = 0x00;
    private const byte RunControlRun = 0x01;
    private const byte RunControlPause = 0x02;
    private const byte RunControlReverse = 0x03;

    // The app starts the belt with this speed byte and lets the pad pick its starting speed.
    private const byte StartSpeedRaw = 0x02;

    // The pad limits the belt to 4.9 km/h (3.0 mph) while the handrail is folded down.
    private const byte HandrailDown = 0x01;
    private const byte HandrailMaxSpeedMetricRaw = 49;
    private const byte HandrailMaxSpeedImperialRaw = 30;

    // Used until the pad reports its ranges, in tenths of km/h.
    private const byte DefaultMinSpeedRaw = 10;
    private const byte DefaultMaxSpeedRaw = 60;

    private const decimal KilometresPerMile = 1.609344m;

    // The pad counts calories in tenths of a kcal.
    private const decimal CaloriesPerKcal = 10m;

    // The app polls live data every 300 ms and asks for device info until the pad answers.
    private const int DeviceInfoEveryTicks = 10;

    private const int UnknownState = -1;

    // Diagnostics: rejected frames logged in full (the first few, then whenever the reason changes), and one warning
    // after 3 s without a valid reply.
    private const int LoggedRejections = 8;
    private const int MaxLoggedRejections = 40;
    private const int NoReplyWarningPolls = 10;
    private int _notificationsReceived;
    private int _rejectedFrames;
    private int _loggedRejections;
    private string? _lastRejection;
    private int _pollsWithoutReply;
    private int _lastStatus = -1;

    // Diagnostics: live data logged in full when its safety key, state, handrail, unit, speed or incline byte changes,
    // and every few seconds while anything else in it does, so a tester's log shows each field at work without a line
    // per poll.
    private static readonly int[] LiveDataStatusBytes = [5, 6, 7, 8, 17, 18];
    private static readonly TimeSpan LiveDataSampleInterval = TimeSpan.FromSeconds(5);
    private const int MaxLoggedLiveData = 500;
    private byte[]? _loggedLiveData;
    private long _liveDataLoggedAt;
    private int _loggedLiveDataCount;

    private readonly List<byte> _receiveBuffer = [];
    private readonly CommandedValue _speed = new();
    private readonly CommandedValue _incline = new();

    private volatile bool _ready;
    private volatile bool _deviceInfoKnown;

    // Set by pause or stop until the belt is started again, so no queued speed or incline restarts it.
    private volatile bool _halted;
    private volatile bool _imperial;
    private volatile bool _handrailDown;
    private volatile int _state = UnknownState;

    // Speed (km/h) and incline asked for before the belt runs, sent once it does; converted against the limits and
    // unit current at that moment.
    private readonly object _heldGate = new();
    private decimal? _heldSpeed;
    private decimal? _heldIncline;

    // Bumped by every speed, incline, pause and stop request, so a held write that fails after a newer request is not
    // restored over it.
    private int _commandGeneration;

    // Run commands go out one at a time, including the client's write retries, so a pause or stop always lands after
    // any run command already in flight.
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private int _pollTicks;

    // Speed ranges in tenths of each unit; zero imperial values mean the pad did not report them.
    private byte _minSpeedMetricRaw = DefaultMinSpeedRaw;
    private byte _maxSpeedMetricRaw = DefaultMaxSpeedRaw;
    private byte _minSpeedImperialRaw;
    private byte _maxSpeedImperialRaw;
    private byte _minIncline;
    private byte _maxIncline;

    private byte _speedRaw;
    private byte _inclineRaw;
    private readonly SessionCounter _calories = new();
    private readonly SessionCounter _steps = new();

    // Counted here from speed while the belt moves, as the app's workout screens do. The pad's live data also carries
    // its own time and distance, in units not confirmed on hardware yet.
    private decimal _distanceMeters;
    private decimal _elapsedSeconds;
    private long _lastDataAt;
    private bool _wasMoving;

    protected override IReadOnlyList<SerialChannel> Channels { get; } = [Channel];

    protected override TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(300);

    protected override bool IsReady => _ready;

    // A tester's log is the only view of what an untested pad answers.
    protected override bool TracesFrames => true;

    private SperaxState? State => _state == UnknownState ? null : (SperaxState)_state;

    protected override async Task OnConnectedAsync()
    {
        PublishConfiguration();
        await WriteAsync(Frame(DeviceInfoCommand));
    }

    protected override void OnDisconnected()
    {
        _receiveBuffer.Clear();
        _ready = false;
        _deviceInfoKnown = false;
        _state = UnknownState;
        _imperial = false;
        _handrailDown = false;
        ClearHeld();
        _halted = false;
        _pollTicks = 0;
        _notificationsReceived = 0;
        _rejectedFrames = 0;
        _loggedRejections = 0;
        _lastRejection = null;
        _pollsWithoutReply = 0;
        _lastStatus = -1;
        _loggedLiveData = null;
        _liveDataLoggedAt = 0;
        _loggedLiveDataCount = 0;
        _minSpeedMetricRaw = DefaultMinSpeedRaw;
        _maxSpeedMetricRaw = DefaultMaxSpeedRaw;
        _minSpeedImperialRaw = 0;
        _maxSpeedImperialRaw = 0;
        _minIncline = 0;
        _maxIncline = 0;
        _speedRaw = 0;
        _inclineRaw = 0;
        _speed.Reset();
        _incline.Reset();
        _calories.Clear();
        _steps.Clear();
        _distanceMeters = 0;
        _elapsedSeconds = 0;
        _lastDataAt = 0;
        _wasMoving = false;
    }

    protected override Task PollAsync()
    {
        if (!_ready && ++_pollsWithoutReply == NoReplyWarningPolls)
        {
            Logger.LogWarning(
                "No valid Sperax reply after {Seconds:F1} s: {Notifications} notifications, {Rejected} frames rejected",
                NoReplyWarningPolls * PollInterval.TotalSeconds, _notificationsReceived, _rejectedFrames);
        }

        if (!_deviceInfoKnown && _pollTicks++ % DeviceInfoEveryTicks == 0)
            return WriteAsync(Frame(DeviceInfoCommand));
        return WriteAsync(Frame(LiveDataCommand));
    }

    public override Task StartAsync()
    {
        _halted = false;
        return WriteControlAsync(RunControlFrame(RunControlRun, StartSpeedRaw, 0));
    }

    public override Task PauseAsync() => HaltAsync(RunControlPause);

    public override Task StopAsync() => HaltAsync(RunControlStop);

    // Speed and incline travel together in the run command, which also starts the belt. Each request records a target;
    // the frame is built when the control gate is free, from the unit and limits current then, and only while the belt
    // runs and no pause or stop was asked for since.
    public override Task SetSpeedAsync(decimal speed)
    {
        lock (_heldGate)
        {
            _commandGeneration++;
            _heldSpeed = speed;
        }
        return SendHeldRunControlAsync();
    }

    public override Task SetInclineAsync(decimal incline)
    {
        if (_maxIncline <= _minIncline)
        {
            Logger.LogInformation("This Sperax pad has no incline control");
            return Task.CompletedTask;
        }

        lock (_heldGate)
        {
            _commandGeneration++;
            _heldIncline = incline;
        }
        return SendHeldRunControlAsync();
    }

    public override Task GetTreadmillConfigurationAsync()
    {
        PublishConfiguration();
        return Task.CompletedTask;
    }

    public override TreadmillTelemetry TranslateData(byte[] data) => Telemetry();

    private bool CanSendRunControl => !_halted && State is { } state && AcceptsRunControl(state);

    /// <summary>
    /// Blocks run commands, drops any held speed or incline, and sends the pause or stop after any run command already
    /// in flight.
    /// </summary>
    private Task HaltAsync(byte control)
    {
        _halted = true;
        lock (_heldGate)
        {
            _commandGeneration++;
            (_heldSpeed, _heldIncline) = (null, null);
        }
        return WriteControlAsync(RunControlFrame(control, 0, 0));
    }

    /// <summary>
    /// Sends the held speed and incline once the control gate is free and the belt accepts them; otherwise they stay
    /// held for the next running live data. One that fails to send is held again unless a newer request replaced it.
    /// </summary>
    private async Task SendHeldRunControlAsync()
    {
        if (!await EnterControlGateAsync())
            return;

        try
        {
            decimal? speed, incline;
            int generation;
            lock (_heldGate)
            {
                if (!CanSendRunControl || (_heldSpeed == null && _heldIncline == null))
                {
                    if (_heldSpeed != null || _heldIncline != null)
                        Logger.LogInformation("Sperax speed and incline will apply once the belt runs");
                    return;
                }

                (speed, incline) = (_heldSpeed, _heldIncline);
                (_heldSpeed, _heldIncline) = (null, null);
                generation = _commandGeneration;
            }

            var raw = speed is { } kph ? SpeedToRaw(kph) : CurrentSpeedRaw;
            var level = incline is { } target && _maxIncline > _minIncline ? InclineToLevel(target) : (byte)_incline.Value;
            _speed.Command(raw);
            _incline.Command(level);
            Logger.LogInformation("Setting Sperax speed {Speed:F1} km/h, incline {Incline}", FromRawSpeed(raw), level);
            if (await WriteAsync(RunControlFrame(DirectionControl, raw, level)))
                return;

            lock (_heldGate)
            {
                if (generation == _commandGeneration)
                    (_heldSpeed, _heldIncline) = (speed, incline);
            }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>Writes a start, pause or stop after any run command in flight, including the client's retries.</summary>
    private async Task WriteControlAsync(byte[] frame)
    {
        if (!await EnterControlGateAsync())
            return;

        try
        {
            await WriteAsync(frame);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private async Task<bool> EnterControlGateAsync()
    {
        try
        {
            await _controlGate.WaitAsync(SessionToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void ClearHeld()
    {
        lock (_heldGate)
        {
            _commandGeneration++;
            (_heldSpeed, _heldIncline) = (null, null);
        }
    }

    // A run command names the belt's direction, so one sent while it runs backwards keeps it running backwards.
    private byte DirectionControl => State == SperaxState.Reverse ? RunControlReverse : RunControlRun;

    // The last speed, kept within the current limits for a run command that only changes incline.
    private byte CurrentSpeedRaw => Math.Clamp((byte)_speed.Value, MinSpeedRaw, MaxSpeedRaw);

    protected override void OnNotification(byte[] data)
    {
        _notificationsReceived++;

        // A frame runs from its start byte to its end byte and may span several notifications.
        if (data.Length > 0 && data[0] == FrameStart)
            _receiveBuffer.Clear();
        else if (_receiveBuffer.Count == 0)
        {
            Reject("data outside a frame", data);
            return;
        }

        _receiveBuffer.AddRange(data);
        if (_receiveBuffer.Count > MaxFrameLength)
        {
            Reject("oversized frame", _receiveBuffer.ToArray());
            _receiveBuffer.Clear();
            return;
        }

        if (_receiveBuffer[^1] != FrameEnd)
            return;

        var frame = Unescape(_receiveBuffer);
        _receiveBuffer.Clear();
        if (frame.Length < FrameOverhead + 1)
        {
            Reject("frame too short", frame);
            return;
        }

        if (!HasValidCrc(frame))
        {
            Reject(DescribeCrcMismatch(frame), frame);
            return;
        }

        if (!_ready)
            Logger.LogInformation("First valid Sperax reply: command {Command:X2}, {Length} bytes", frame[3], frame.Length);
        _ready = true;

        // A refusal is logged once per run of them: any other reply in between makes the next one news again.
        if (frame[3] != StatusReply)
            _lastStatus = -1;

        switch (frame[3])
        {
            case DeviceInfoCommand when frame.Length >= DeviceInfoLength:
                HandleDeviceInfo(frame);
                break;
            case LiveDataCommand when frame.Length >= LiveDataLength:
                HandleLiveData(frame);
                break;
            case StatusReply when frame.Length == FrameOverhead + 2:
                if (frame[4] != _lastStatus)
                {
                    _lastStatus = frame[4];
                    Logger.LogWarning("Sperax pad did not accept a frame (code {Status:X2})", frame[4]);
                }
                break;
            case AckReply:
                Logger.LogInformation("Sperax pad acknowledged {Command}", Convert.ToHexString(frame, 4, frame.Length - 7));
                break;
            default:
                Reject($"unrecognised command {frame[3]:X2} or short reply ({frame.Length} bytes)", frame);
                break;
        }
    }

    /// <summary>
    /// Logs why a frame was dropped at Information, so it reaches a tester's log: the first few, then each time the
    /// reason changes, up to a cap per session.
    /// </summary>
    private void Reject(string reason, byte[] frame)
    {
        _rejectedFrames++;
        var newReason = reason != _lastRejection;
        _lastRejection = reason;
        var level = _loggedRejections < MaxLoggedRejections && (_rejectedFrames <= LoggedRejections || newReason)
            ? LogLevel.Information
            : LogLevel.Debug;
        if (level == LogLevel.Information)
            _loggedRejections++;
        Logger.Log(level, "Rejected Sperax frame ({Reason}): {Frame}", reason, Convert.ToHexString(frame));
    }

    /// <summary>
    /// Names the expected and received CRC, and which other common CRC placement would have matched, so a log shows
    /// whether the checksum or its byte order differs from this driver's.
    /// </summary>
    private static string DescribeCrcMismatch(byte[] frame)
    {
        var littleEndian = (ushort)(frame[^3] | (frame[^2] << 8));
        var bigEndian = (ushort)((frame[^3] << 8) | frame[^2]);
        var expected = ExpectedCrc(frame);

        (string Range, ushort Crc)[] ranges =
        [
            ("from start byte", expected),
            ("without start byte", Crc(frame.AsSpan(1, frame.Length - 4))),
            ("payload only", Crc(frame.AsSpan(3, frame.Length - 6)))
        ];
        var match = ranges
            .SelectMany(r => new[] { (r.Range, Order: "little-endian", Ok: r.Crc == littleEndian), (r.Range, Order: "big-endian", Ok: r.Crc == bigEndian) })
            .FirstOrDefault(m => m.Ok);

        return $"CRC mismatch: received {littleEndian:X4}, expected {expected:X4}" +
               (match.Ok ? $"; matches CRC {match.Range}, {match.Order}" : "; no common variant matches");
    }

    private void HandleDeviceInfo(byte[] frame)
    {
        _deviceInfoKnown = true;
        SetUnit(frame[20] != 0);

        if (IsUsableRange(frame[12], frame[13]))
            (_minSpeedMetricRaw, _maxSpeedMetricRaw) = (frame[12], frame[13]);
        else
            Logger.LogWarning("Ignoring Sperax km/h speed range {Min}-{Max}", frame[12], frame[13]);

        (_minSpeedImperialRaw, _maxSpeedImperialRaw) = IsUsableRange(frame[14], frame[15])
            ? (frame[14], frame[15])
            : ((byte)0, (byte)0);
        (_minIncline, _maxIncline) = frame[17] > frame[16] ? (frame[16], frame[17]) : ((byte)0, (byte)0);

        Logger.LogInformation(
            "Sperax pad reported speed range {Min:F1}-{Max:F1} km/h, incline {MinIncline}-{MaxIncline}, {Unit}",
            FromRawSpeed(MinSpeedRaw), FromRawSpeed(MaxSpeedRaw), _minIncline, _maxIncline, _imperial ? "mph" : "km/h");
        PublishConfiguration();
    }

    /// <summary>
    /// Switches the pad's unit. A raw speed only means something in the unit it was set in, so the stored speed is
    /// converted, keeping an incline-only run command at the same belt speed until the pad reports one.
    /// </summary>
    private void SetUnit(bool imperial)
    {
        if (imperial == _imperial)
            return;

        var kph = FromRawSpeed((byte)_speed.Value);
        _imperial = imperial;
        _speed.Reset();
        _speed.Report(ToRawSpeed(kph));
    }

    private void HandleLiveData(byte[] frame)
    {
        TraceLiveData(frame);

        var imperial = frame[8] != 0;
        var handrailDown = frame[7] == HandrailDown;
        if (imperial != _imperial || handrailDown != _handrailDown)
        {
            SetUnit(imperial);
            _handrailDown = handrailDown;
            PublishConfiguration();
        }

        var state = (SperaxState)frame[6];
        HandleState(state);

        var moving = IsBeltMoving(state);
        _speedRaw = moving ? frame[17] : (byte)0;
        _inclineRaw = frame[18];
        _speed.Report(frame[17]);
        _incline.Report(_inclineRaw);
        _calories.Update((frame[13] << 8) | frame[14]);
        _steps.Update((frame[15] << 8) | frame[16]);

        // Only an interval that was moving at both ends counts, so a gap after a stopped report is not added.
        var now = Environment.TickCount64;
        if (_wasMoving && moving)
        {
            var seconds = (now - _lastDataAt) / 1000m;
            _elapsedSeconds += seconds;
            _distanceMeters += FromRawSpeed(_speedRaw) / 3.6m * seconds;
        }
        _lastDataAt = now;
        _wasMoving = moving;

        RaiseData(Telemetry());

        if (state is SperaxState.Running or SperaxState.Reverse)
            _ = SendHeldRunControlAsync();
    }

    private void TraceLiveData(byte[] frame)
    {
        if (_loggedLiveDataCount >= MaxLoggedLiveData)
            return;

        var now = Environment.TickCount64;
        if (_loggedLiveData is { } last)
        {
            var statusChanged = LiveDataStatusBytes.Any(i => frame[i] != last[i]);
            var sampleDue = now - _liveDataLoggedAt >= LiveDataSampleInterval.TotalMilliseconds
                && !frame.AsSpan().SequenceEqual(last);
            if (!statusChanged && !sampleDue)
                return;
        }

        _loggedLiveData = frame;
        _liveDataLoggedAt = now;
        _loggedLiveDataCount++;
        Logger.LogInformation("Sperax live data {Frame}", Convert.ToHexString(frame));
    }

    private void HandleState(SperaxState state)
    {
        var previous = State;
        if (state == previous)
            return;

        _state = (int)state;
        Logger.LogInformation("Sperax pad state {State}", state);

        // A new workout starts from a cleared console; a resumed one keeps its counters.
        if (previous is { } last && AcceptsRunControl(state) && !AcceptsRunControl(last) && !IsHeld(last))
        {
            _calories.Restart();
            _steps.Restart();
            _distanceMeters = 0;
            _elapsedSeconds = 0;
        }

        // A belt that starts again, from FitOSC or the console, takes speed and incline again.
        if (AcceptsRunControl(state) && (previous is not { } was || !AcceptsRunControl(was)))
            _halted = false;

        if (state == SperaxState.StandbyError)
            Logger.LogWarning("Sperax pad reported an error");
        else if (state == SperaxState.StandbyUnlocked)
            Logger.LogWarning("Sperax pad safety key is out");

        // Slowing down leads into a pause or a stop; the state that follows decides.
        if (state == SperaxState.Decelerating && previous != null)
            return;

        RaiseState(state switch
        {
            _ when AcceptsRunControl(state) => TreadmillState.Running,
            SperaxState.StandbyPause or SperaxState.StandbyPauseDelayedClear => TreadmillState.Paused,
            _ => TreadmillState.Stopped
        });
    }

    private TreadmillTelemetry Telemetry()
    {
        var speed = FromRawSpeed(_speedRaw);
        return SerialTreadmillService.Telemetry(
            (TreadmillTelemetryProperty.InstantaneousSpeed, speed),
            (TreadmillTelemetryProperty.InstantaneousPace, PaceFromSpeed(speed)),
            (TreadmillTelemetryProperty.Incline, _inclineRaw),
            (TreadmillTelemetryProperty.ElapsedTime, Math.Floor(_elapsedSeconds)),
            (TreadmillTelemetryProperty.TotalDistance, Math.Floor(_distanceMeters)),
            (TreadmillTelemetryProperty.Calories, _calories.Value / CaloriesPerKcal),
            (TreadmillTelemetryProperty.StepCount, _steps.Value));
    }

    private void PublishConfiguration() =>
        RaiseConfiguration(new TreadmillConfiguration
        {
            MinSpeed = FromRawSpeed(MinSpeedRaw),
            MaxSpeed = FromRawSpeed(MaxSpeedRaw),
            SpeedIncrement = FromRawSpeed(1),
            MinIncline = _minIncline,
            MaxIncline = _maxIncline,
            InclineIncrement = _maxIncline > _minIncline ? 1 : 0,
            Commands = TreadmillCommands.All
        });

    private byte MinSpeedRaw => _imperial
        ? _maxSpeedImperialRaw > 0 ? _minSpeedImperialRaw : MetricToImperialRaw(_minSpeedMetricRaw)
        : _minSpeedMetricRaw;

    private byte MaxSpeedRaw
    {
        get
        {
            var max = _imperial
                ? _maxSpeedImperialRaw > 0 ? _maxSpeedImperialRaw : MetricToImperialRaw(_maxSpeedMetricRaw)
                : _maxSpeedMetricRaw;
            if (_handrailDown)
                max = Math.Min(max, _imperial ? HandrailMaxSpeedImperialRaw : HandrailMaxSpeedMetricRaw);
            return Math.Max(max, MinSpeedRaw);
        }
    }

    // One raw step is 0.1 of the pad's unit: 0.1 km/h, or 0.1 mph in imperial mode.
    private decimal FromRawSpeed(byte raw) => _imperial ? raw / 10m * KilometresPerMile : raw / 10m;

    private byte ToRawSpeed(decimal kph)
    {
        var tenths = Math.Round((_imperial ? kph / KilometresPerMile : kph) * 10, MidpointRounding.AwayFromZero);
        return (byte)Math.Clamp(tenths, 0, 255);
    }

    private byte SpeedToRaw(decimal kph) => Math.Clamp(ToRawSpeed(kph), MinSpeedRaw, MaxSpeedRaw);

    private byte InclineToLevel(decimal incline) =>
        (byte)Math.Clamp(Math.Round(incline, MidpointRounding.AwayFromZero), _minIncline, _maxIncline);

    private static byte MetricToImperialRaw(byte metricRaw) =>
        (byte)Math.Round(metricRaw / KilometresPerMile, MidpointRounding.AwayFromZero);

    private static bool IsUsableRange(byte min, byte max) => max > 0 && min <= max;

    private static bool AcceptsRunControl(SperaxState state) =>
        state is SperaxState.Running or SperaxState.Reverse or SperaxState.Countdown1 or SperaxState.Countdown2
            or SperaxState.Countdown3;

    private static bool IsBeltMoving(SperaxState state) =>
        state is SperaxState.Running or SperaxState.Reverse or SperaxState.Decelerating;

    // Paused, or slowing towards a pause or stop: the workout is not over yet.
    private static bool IsHeld(SperaxState state) =>
        state is SperaxState.StandbyPause or SperaxState.StandbyPauseDelayedClear or SperaxState.Decelerating;

    private static byte[] RunControlFrame(byte control, byte speedRaw, byte incline) =>
        Frame(RunControlCommand, control, speedRaw, incline);

    /// <summary>
    /// Builds <c>F5 length 00 payload CRC FA</c>, escaping every inner byte from F0 up. As the pad does in its own
    /// frames, the CRC covers the unescaped length and the length byte sent is the escaped one; the two only differ
    /// for a frame that needed escaping.
    /// </summary>
    private static byte[] Frame(params byte[] payload)
    {
        byte[] body = [FrameStart, (byte)(payload.Length + FrameOverhead), 0x00, .. payload];
        var crc = Crc(body);

        var frame = new List<byte>(body.Length * 2 + 3) { FrameStart };
        foreach (var b in body.AsSpan(1))
            AddEscaped(frame, b);
        AddEscaped(frame, (byte)crc);
        AddEscaped(frame, (byte)(crc >> 8));
        frame.Add(FrameEnd);
        frame[1] = (byte)frame.Count;
        return frame.ToArray();
    }

    private static void AddEscaped(List<byte> frame, byte b)
    {
        if (b >= EscapeByte)
        {
            frame.Add(EscapeByte);
            frame.Add((byte)(b & 0x0F));
        }
        else
        {
            frame.Add(b);
        }
    }

    private static byte[] Unescape(List<byte> received)
    {
        var frame = new List<byte>(received.Count) { received[0] };
        for (var i = 1; i < received.Count - 1; i++)
        {
            if (received[i] == EscapeByte && i + 1 < received.Count - 1)
                frame.Add((byte)(EscapeByte | received[++i]));
            else
                frame.Add(received[i]);
        }
        frame.Add(received[^1]);
        return frame.ToArray();
    }

    private static bool HasValidCrc(byte[] frame)
    {
        var crc = ExpectedCrc(frame);
        return frame[^3] == (byte)crc && frame[^2] == (byte)(crc >> 8);
    }

    /// <summary>
    /// The CRC of an unescaped frame. The pad computes it with the length byte set to the unescaped length, then sends
    /// the escaped length in that byte, so the received length byte is replaced before checking.
    /// </summary>
    private static ushort ExpectedCrc(byte[] frame)
    {
        var body = frame[..^3];
        body[1] = (byte)frame.Length;
        return Crc(body);
    }

    private static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xFFFF;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ CrcPolynomial) : (ushort)(crc >> 1);
        }
        return crc;
    }

    /// <summary>
    /// Experimental: Evaluating driver
    /// </summary>
    private sealed class SessionCounter
    {
        private int? _baseline;
        private int _value;

        public int Value => _value;

        public void Update(int raw)
        {
            _baseline ??= raw;
            if (raw < _baseline)
                _baseline = 0;
            _value = raw - _baseline.Value;
        }

        /// <summary>Counts from zero, for a console that has just cleared its counters.</summary>
        public void Restart()
        {
            _baseline = 0;
            _value = 0;
        }

        /// <summary>Forgets the baseline, so the next value seen becomes zero.</summary>
        public void Clear()
        {
            _baseline = null;
            _value = 0;
        }
    }

    private enum SperaxState : byte
    {
        StandbyStop = 0x00,
        StandbyPause = 0x01,
        StandbyPauseDelayedClear = 0x02,
        StandbyError = 0x03,
        StandbyUnlocked = 0x04,
        Decelerating = 0x0F,
        Running = 0x10,
        Countdown1 = 0x11,
        Countdown2 = 0x12,
        Countdown3 = 0x13,
        Reverse = 0x20,
        Vibration = 0x50,
        Sleep = 0xF0,
    }
}
