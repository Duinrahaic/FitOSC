# Linux "This PC" Bluetooth checklist

Connection: **Settings** > **Treadmill** > **Connect via** > **This PC**, on Linux. Connecting, evidence and reconnect
are in [README.md](README.md). On Linux, settings and logs are in `~/.config/FitOSC`; the day's log is
`~/.config/FitOSC/logs/fitosc-<yyyyMMdd>.log`.

Status: not tested on hardware. It has only run against a simulated BlueZ.

Use a treadmill whose driver already works on Windows or through an ESPHome relay, so a failure points at Bluetooth.

## Build

With the .NET 8 SDK, from a checkout of the branch:

```
dotnet publish FitOSC/FitOSC.csproj --configuration Release --runtime linux-x64 --self-contained --output preview
./preview/FitOSC
```

Record the distribution, `bluetoothctl --version` and the Bluetooth adapter. BlueZ reports why a link dropped only in
5.83 and later; before that the log says `BlueZ gave no reason`.

## Checklist

Keep the belt stopped except in line 5, and stand beside it for line 5.

1. **Unavailable.** Press **Scan** in each state. The message appears within 6 s and FitOSC stays responsive.

   | State | Message |
   |---|---|
   | `bluetoothctl power off` | `Bluetooth is turned off on this PC.` |
   | `sudo systemctl stop bluetooth` | `The Bluetooth service isn't running. …` |
   | USB adapter unplugged, no other adapter | `No Bluetooth adapter was found on this PC.` |

   Restore each one and scan again without restarting FitOSC: the scan works.
2. **Permissions.** Only if your distribution limits Bluetooth to a group: from an account outside it, **Scan** shows
   `Your account isn't allowed to use Bluetooth. …`.
3. **Scan.** The treadmill is listed with signal bars. Rename `config.json` and start FitOSC: the first-run wizard
   finds it too, and keeps listing it while its scan repeats. Restore `config.json`.
4. **Connect.** Connected within 30 s without pairing. Save, close FitOSC, open it again and connect: the treadmill is
   found, which shows closing FitOSC released it.
   If the PC holds a pairing the treadmill no longer accepts, the first attempt fails with
   `… rejected its saved pairing` in the log and the next one connects. BlueZ reports this from 5.83.
5. **Control.** Start, set 3.0 km/h, stop. Each command takes effect once, and speed follows the console for 60 s
   without a gap.
6. **Signal.** Disconnect, scan next to the treadmill, then move the PC further away and scan again: the bars drop.
   While connected the bars show the signal from before connecting, because BlueZ does not measure a connected device.
7. **Treadmill off.** Switch it off for 10 s and back on. FitOSC shows it is reconnecting, then connects by itself.
   Record the `PC Bluetooth link to … dropped after …` line.
8. **Adapter off.** While connected, run `bluetoothctl power off`, wait 5 s, then `bluetoothctl power on`. FitOSC
   reconnects. Repeat by unplugging and replugging a USB adapter.
9. **Suspend.** Suspend the PC for a minute while connected, then wake it. FitOSC reconnects.
10. **Two of the same model.** Only if you have them: both are listed, and the one you pick is the one that connects.
11. **Relay kept.** With an ESPHome relay saved by an earlier version, start this build: **ESPHome relay** is still
    selected and connects. Switch to **This PC** and connect to the same treadmill.

Pass: every line passes; lines 2, 10 and 11 may be not applicable. Post the log with the results.
