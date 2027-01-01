using FitOSC.Services.State;
using FitOSC.Utilities.BLE;

namespace FitOSC.Services.Treadmill;

/// <summary>
/// Sole treadmills, read over the standard Fitness Machine service. Never writes to the treadmill.
/// </summary>
[TreadmillDriver(TreadmillType.SolePlus, "Sole+", "Sole F63, F65, F80, F85, S77 and TT8 treadmills; shows speed, controlled from the console")]
public class SolePlusTreadmillService(ILogger<SolePlusTreadmillService> logger, AppStateService appState, BaseBluetoothClient client)
    : FTMSTreadmillService(logger, appState, client)
{
    // Bits 8 and 10 of the flags, in their second byte.
    private const byte HeartRateFlag = 0x01;
    private const byte ElapsedTimeFlag = 0x04;

    // Sole consoles that send only speed keep their packets shorter than this.
    private const int SpeedOnlyLength = 10;

    // One F63 left FTMS commands unanswered and its speed unchanged; another obeyed start and pause.
    protected override TreadmillCommands Commands => TreadmillCommands.None;

    public override TreadmillTelemetry TranslateData(byte[] data)
    {
        // A speed-only console says every packet carries heart rate, but leaves the value out of the one with the speed.
        if (data.Length is < 2 or >= SpeedOnlyLength || (data[1] & ElapsedTimeFlag) != 0)
            return base.TranslateData(data);

        var packet = data.ToArray();
        packet[1] &= unchecked((byte)~HeartRateFlag);
        return base.TranslateData(packet);
    }
}
