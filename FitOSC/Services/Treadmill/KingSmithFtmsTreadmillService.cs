using FitOSC.Services.State;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// Experimental: Evaluating driver
/// </summary>
[TreadmillDriver(TreadmillType.KingSmithFtms, "KingSmith FTMS", "Newer KingSmith treadmills that require an unlock before control", Experimental = true)]
public class KingSmithFtmsTreadmillService(ILogger<KingSmithFtmsTreadmillService> logger, AppStateService appState,
    BaseBluetoothClient client) : FTMSTreadmillService(logger, appState, client)
{
    private static readonly Guid UnlockCharacteristic = Guid.Parse("d18d2c10-c44c-11e8-a355-529269fb1459");

    private static readonly TimeSpan UnlockDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RequestControlDelay = TimeSpan.FromMilliseconds(500);

    private const int UnlockCodeLength = 6;

    private readonly ILogger _logger = logger;
    private bool? _hasUnlockCharacteristic;

    public override async Task DisconnectAsync()
    {
        _hasUnlockCharacteristic = null;
        await base.DisconnectAsync();
    }

    public override async Task RequestControlAsync()
    {
        _hasUnlockCharacteristic ??= await Client.SubscribeAsync(UnlockCharacteristic, null);
        if (_hasUnlockCharacteristic != true)
        {
            await base.RequestControlAsync();
            return;
        }

        await UnlockAsync();
        await base.RequestControlAsync();
    }

    // A refused request fails the connection when connecting; here it only means the treadmill will not start.
    public override async Task StartAsync()
    {
        try
        {
            await RequestControlAsync();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Not starting the KingSmith treadmill: {Reason}", ex.Message);
            return;
        }

        await Task.Delay(RequestControlDelay);
        await base.StartAsync();
    }

    private async Task UnlockAsync()
    {
        // On Linux and through a relay the name carries the address, which is not part of the code.
        var name = Client.DeviceName is { } deviceName ? BaseBluetoothClient.Label(deviceName) : null;
        if (name == null || name.Length < UnlockCodeLength)
        {
            _logger.LogError("Cannot unlock KingSmith treadmill: device name {Name} is too short", name);
            return;
        }

        var code = name[^UnlockCodeLength..];
        var payload = new byte[2 + UnlockCodeLength];
        payload[0] = 0x01;
        for (var i = 0; i < UnlockCodeLength; i++)
            payload[2 + i] = Uri.IsHexDigit(code[i]) ? (byte)Convert.ToInt32(code[i].ToString(), 16) : (byte)0;

        _logger.LogInformation("Unlocking KingSmith treadmill {Name}", name);
        await Client.WriteAsync(UnlockCharacteristic, payload, withResponse: true);
        await Task.Delay(UnlockDelay);
    }
}
