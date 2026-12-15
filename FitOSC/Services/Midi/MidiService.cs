using FitOSC.Services.Configuration;
using FitOSC.Services.State;
using RtMidi.Net;

namespace FitOSC.Services.Midi;

/// <summary>Sends treadmill telemetry to the selected MIDI output.</summary>
public sealed class MidiService(
    ILogger<MidiService> logger,
    ConfigurationService configService,
    AppStateService appStateService) : IHostedService, IDisposable
{
    // State updates can arrive on a worker thread while Settings replaces the native port.
    private readonly object _outputLock = new();
    private MidiOutputClient? _output;
    private MidiChannel _channel;
    private int _speedCC;
    private int _heartRateCC;
    private int _inclineCC;

    private int _lastSpeedValue = -1;
    private int _lastHeartRateValue = -1;
    private int _lastInclineValue = -1;

    public string? ConnectedOutput { get; private set; }

    /// <summary>Returns null when the MIDI system itself is unavailable.</summary>
    public IReadOnlyList<string>? GetOutputNames() => GetOutputs()?.Keys.ToList();

    private Dictionary<string, MidiDeviceInfo>? GetOutputs()
    {
        try
        {
            var outputs = new Dictionary<string, MidiDeviceInfo>();
            foreach (var device in MidiManager.GetAvailableDevices())
            {
                if (device.Type != MidiDeviceType.Output)
                    continue;

                var name = GetPortName(device);
                var label = name;
                var index = 2;
                while (outputs.ContainsKey(label))
                    label = $"{name} [{index++}]";
                outputs.Add(label, device);
            }
            return outputs;
        }
        catch (Exception ex) when (ex is RtMidiException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            logger.LogWarning(ex, "Could not enumerate MIDI outputs");
            return null;
        }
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
        Reconnect();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Disconnect();
        return Task.CompletedTask;
    }

    public void Reconnect()
    {
        lock (_outputLock)
        {
            Disconnect();
            var settings = configService.GetConfiguration().Midi;
            if (!settings.Enabled || string.IsNullOrEmpty(settings.OutputDeviceName))
                return;

            var outputs = GetOutputs();
            if (outputs == null)
                return;
            if (!outputs.TryGetValue(settings.OutputDeviceName, out var device))
            {
                logger.LogWarning("MIDI output {Device} is unavailable", settings.OutputDeviceName);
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

            _channel = (MidiChannel)(Math.Clamp(settings.Channel, 1, 16) - 1);
            _speedCC = settings.SpeedCC;
            _heartRateCC = settings.HeartRateCC;
            _inclineCC = settings.InclineCC;
            ConnectedOutput = settings.OutputDeviceName;
            appStateService.AppStateUpdated += OnAppStateUpdated;
            logger.LogInformation("Connected to MIDI output {Device}", device.Name);
        }
    }

    private void Disconnect()
    {
        lock (_outputLock)
        {
            appStateService.AppStateUpdated -= OnAppStateUpdated;
            _output?.Dispose();
            _output = null;
            ConnectedOutput = null;
            _lastSpeedValue = _lastHeartRateValue = _lastInclineValue = -1;
        }
    }

    public void SendCC(int controller, int value) => Send(MidiMessageType.ControlChange, controller, value);

    public void SendNoteOn(int note, int velocity = 127) => Send(MidiMessageType.NoteOn, note, velocity);

    public void SendNoteOff(int note) => Send(MidiMessageType.NoteOff, note, 0);

    private void Send(MidiMessageType type, int number, int value)
    {
        lock (_outputLock)
        {
            if (_output == null)
                return;

            try
            {
                var status = (byte)((byte)type | (byte)_channel);
                _output.SendMessage([status, (byte)Math.Clamp(number, 0, 127), (byte)Math.Clamp(value, 0, 127)]);
            }
            catch (RtMidiException ex)
            {
                logger.LogWarning(ex, "Failed to send {Type} to MIDI output {Device}", type, ConnectedOutput);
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
            SendChanged(_speedCC, (int)Math.Clamp(state.CurrentSpeed * 8.5m, 0, 127), ref _lastSpeedValue);
            SendChanged(_inclineCC, (int)Math.Clamp(state.CurrentIncline * 8.5m, 0, 127), ref _lastInclineValue);
            SendChanged(_heartRateCC, (int)Math.Clamp((state.CurrentHeartRate - 40) * 0.79375, 0, 127), ref _lastHeartRateValue);
        }
    }

    private void SendChanged(int controller, int value, ref int previous)
    {
        if (value == previous)
            return;

        SendCC(controller, value);
        previous = value;
    }

    public void Dispose() => Disconnect();
}
