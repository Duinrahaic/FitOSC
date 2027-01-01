# Sole+ driver checklist

Treadmill Type: **Sole+**. Shared steps (build, connecting, evidence, reconnect) are in [README.md](README.md).

Status: tested by its owner on one F63 (firmware `221124V101`) with `315a7b3`; connecting, speed from 0.8 to 14.5 km/h,
incline, distance and time work, changes made on the console show in FitOSC, and FitOSC wrote nothing. Another F63, which
sends only speed, dropped its connection before any data arrived, so it has shown no speed yet. Still open: line 3,
stopping from the console (line 4), lines 6 and 7, and other models.

## What the driver does

Basis: the Sole+ app, which uses the standard Fitness Machine service `00001826-…`.

- Reads Treadmill Data (`2acd`) only. It never writes to the treadmill.
- One F63 alternates two 4-byte packets: `01-01-00-00` without speed, and `00-01-64-00` with speed (`64-00` is
  1.00 km/h). Both say they carry heart rate, but the one with speed leaves it out, so heart rate is ignored in packets
  under 10 bytes without elapsed time. **FTMS (Generic)** drops the speed packet as malformed and shows no speed.
- Another F63 (firmware `221124V101`) sends everything in one 24-byte packet, or 26 bytes with remaining time. In
  `BC-05-41-01-06-00-00-00-00-00-00-00-00-00-00-05-00-00-00-00-00-00-0A-00`, `41-01` is 3.21 km/h, `06-00-00` is 6 m and
  `0A-00` is 10 s. Its pace (`05`) is one byte instead of two, so FitOSC reads it by the packet's length and works pace
  out from speed.
- Offers no controls. Start, stop, speed and incline stay on the console.

| Value | Source | Shown as |
|---|---|---|
| Speed | Treadmill Data, 0.01 km/h | km/h (or mph) |
| Pace | derived from speed | min/km (or min/mile) |
| State | running while the speed is above 0 | Debug tab |

Incline, distance, elapsed time and calories appear only if the treadmill sends them; the second F63 does.

## Checklist

Use the console for every change, stand beside the belt, and keep the safety key attached. Close the Sole+ app and turn
Bluetooth off on any phone that has used it, because the treadmill accepts one connection.

1. **Connect.** With the belt stopped, connected within 30 s. Post `FitOSC.getDeviceInfo()`, and the log from this point.
2. **Console.** Start the belt from the console while FitOSC is connected, then change speed and incline and stop. Every
   button works as it does without FitOSC. If one does not, pull the safety key and disconnect FitOSC. Then start the belt first,
   connect second, and record whether the buttons work in that order.
3. **Speed.** At 2, 4 and 6 km/h (or 1, 2 and 4 mph) for 30 s each: speed is within 0.1 of the console. Record the
   console's unit.
4. **State.** Stop from the console: speed returns to 0 and the Debug tab shows Stopped.
5. **No commands.** START, PAUSE, STOP and the **+** / **-** controls are disabled, and the log has no `Wrote` line.
6. **Ten minutes.** Walk for 10 min: the connection holds and speed follows the console.
7. **Disconnect and reconnect.** As in [README.md](README.md), section 5.

Pass: every line passes. Post the log with the results.
