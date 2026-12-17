using FitOSC.Services.Configuration;
using FitOSC.Services.State;
using RtMidi.Net;

namespace FitOSC.Services.Midi;

// RtMidi exposes no persistent device ID. A port address distinguishes duplicates only for this selection.
public sealed record MidiOutput(string Name, string? SessionPort = null)
{
    public string? SavedName => SessionPort == null ? Name : null;
    public override string ToString() => SessionPort ?? Name;
}

/// <summary>Sends treadmill telemetry to the selected MIDI output.</summary>
public sealed class MidiService(
    ILogger<MidiService> logger,
    ConfigurationService configService,
    AppStateService appStateService) : IHostedService, IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    // State updates can arrive on a worker thread while Settings replaces the native port.
    private readonly object _outputLock = new();
    private MidiOutputClient? _output;
    private System.Threading.Timer? _refreshTimer;
    private (int Speed, int Incline, int HeartRate) _current;
    private MidiChannel _channel;
    private int _speedCC;
    private int _heartRateCC;
    private int _inclineCC;

    private int _lastSpeedValue = -1;
    private int _lastHeartRateValue = -1;
    private int _lastInclineValue = -1;

    public MidiOutput? ConnectedOutput { get; private set; }
    public MidiOutput? SelectedOutput => ConnectedOutput ??
        (configService.GetConfiguration().Midi.OutputDeviceName is { Length: > 0 } name ? new MidiOutput(name) : null);

    /// <summary>Returns null when the MIDI system itself is unavailable.</summary>
    public IReadOnlyList<MidiOutput>? GetOutputs() => EnumerateOutputs()?.Keys.ToList();

    private Dictionary<MidiOutput, MidiDeviceInfo>? EnumerateOutputs()
    {
        try
        {
            return IndexOutputs(MidiManager.GetAvailableDevices());
        }
        catch (Exception ex) when (ex is RtMidiException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            logger.LogWarning(ex, "Could not enumerate MIDI outputs");
            return null;
        }
    }

    private static Dictionary<MidiOutput, MidiDeviceInfo> IndexOutputs(IEnumerable<MidiDeviceInfo> devices)
    {
        var outputs = new Dictionary<MidiOutput, MidiDeviceInfo>();
        foreach (var group in devices.Where(device => device.Type == MidiDeviceType.Output).GroupBy(GetPortName))
        {
            // Never let the first of several identical names claim a previously unique saved name.
            var duplicate = group.Count() > 1;
            foreach (var device in group)
                outputs.Add(new MidiOutput(group.Key, duplicate ? device.Name : null), device);
        }
        return outputs;
    }

    // RtMidi appends a volatile WinMM index or ALSA client:port address to the device name.
    private static string GetPortName(MidiDeviceInfo device)
    {
        var name = device.Name;
        var separator = name.LastIndexOf(' ');
        if (separator <= 0)
            return name;

        var suffix = name[(separator + 1)..];
        return device.Api switch
        {
            MidiApi.WindowsMultimediaMidi when suffix == device.Port.ToString() => name[..separator],
            MidiApi.LinuxAlsa when suffix.Contains(':') => name[..separator],
            _ => name
        };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ApplySettings(SelectedOutput);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Disconnect();
        return Task.CompletedTask;
    }

    public void ApplySettings(MidiOutput? selection)
    {
        lock (_outputLock)
        {
            var settings = configService.GetConfiguration().Midi;
            if (!settings.Enabled || selection == null)
            {
                Disconnect();
                return;
            }

            _channel = (MidiChannel)(Math.Clamp(settings.Channel, 1, 16) - 1);
            _speedCC = settings.SpeedCC;
            _heartRateCC = settings.HeartRateCC;
            _inclineCC = settings.InclineCC;
            if (selection == ConnectedOutput)
            {
                SendTelemetry(refresh: true);
                return;
            }

            Disconnect();
            var outputs = EnumerateOutputs();
            if (outputs == null)
                return;
            if (!outputs.TryGetValue(selection, out var device))
            {
                logger.LogWarning("MIDI output {Device} is unavailable or ambiguous", selection);
                return;
            }

            try
            {
                _output = new MidiOutputClient(device);
                _output.Open();
            }
            catch (RtMidiException ex)
            {
                Disconnect();
                logger.LogWarning(ex, "Could not open MIDI output {Device}", device.Name);
                return;
            }

            ConnectedOutput = selection;
            appStateService.AppStateUpdated += OnAppStateUpdated;
            OnAppStateUpdated(appStateService.GetCurrentAppStateInfo());
            // ALSA can silently restore a USB subscription without replaying messages sent while unplugged.
            if (device.Api == MidiApi.LinuxAlsa)
                _refreshTimer = new System.Threading.Timer(RefreshTelemetry, _output, RefreshInterval, RefreshInterval);
            logger.LogInformation("Connected to MIDI output {Device}", device.Name);
        }
    }

    private void Disconnect()
    {
        lock (_outputLock)
        {
            appStateService.AppStateUpdated -= OnAppStateUpdated;
            _refreshTimer?.Dispose();
            _refreshTimer = null;
            _output?.Dispose();
            _output = null;
            ConnectedOutput = null;
            _lastSpeedValue = _lastHeartRateValue = _lastInclineValue = -1;
        }
    }

    public void SendCC(int controller, int value) => TrySend(MidiMessageType.ControlChange, controller, value);

    public void SendNoteOn(int note, int velocity = 127) => TrySend(MidiMessageType.NoteOn, note, velocity);

    public void SendNoteOff(int note) => TrySend(MidiMessageType.NoteOff, note, 0);

    private bool TrySend(MidiMessageType type, int number, int value)
    {
        lock (_outputLock)
        {
            if (_output == null)
                return false;

            try
            {
                var status = (byte)((byte)type | (byte)_channel);
                _output.SendMessage([status, (byte)Math.Clamp(number, 0, 127), (byte)Math.Clamp(value, 0, 127)]);
                return true;
            }
            catch (RtMidiException ex)
            {
                logger.LogWarning(ex, "Failed to send {Type} to MIDI output {Device}", type, ConnectedOutput);
                return false;
            }
        }
    }

    private void OnAppStateUpdated(AppStateInfo state)
    {
        lock (_outputLock)
        {
            if (_output == null)
                return;

            // Map 0–15 km/h, 0–15% incline and 40–200 bpm to the MIDI data range.
            _current = ((int)Math.Clamp(state.CurrentSpeed * 8.5m, 0, 127),
                (int)Math.Clamp(state.CurrentIncline * 8.5m, 0, 127),
                (int)Math.Clamp((state.CurrentHeartRate - 40) * 0.79375, 0, 127));
            SendTelemetry(refresh: false);
        }
    }

    private void RefreshTelemetry(object? output)
    {
        lock (_outputLock)
        {
            // A callback queued before disposal must not write to a replacement port.
            if (ReferenceEquals(output, _output))
                SendTelemetry(refresh: true);
        }
    }

    private void SendTelemetry(bool refresh)
    {
        SendValue(_speedCC, _current.Speed, ref _lastSpeedValue);
        SendValue(_inclineCC, _current.Incline, ref _lastInclineValue);
        SendValue(_heartRateCC, _current.HeartRate, ref _lastHeartRateValue);

        void SendValue(int controller, int value, ref int previous)
        {
            if (refresh || value != previous)
                previous = TrySend(MidiMessageType.ControlChange, controller, value) ? value : -1;
        }
    }

    public void Dispose() => Disconnect();
}
