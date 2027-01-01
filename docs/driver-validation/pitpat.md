# PitPat driver checklist

Treadmill Type: **PitPat**. Shared steps (build, connecting, evidence, reconnect) are in
[README.md](README.md).

Status: tested once on a DeerRun CT05 2-in-1 (`PitPat-T01`, service `ffff`, type 6, firmware 24, console in miles) with
`08ac86b` on 2026-12-31. Connect, START, speeds from 1.2 to 4.2 km/h, PAUSE, resume and STOP worked from FitOSC, and the
connection held for about 10 minutes. Later commits have only run against a simulated treadmill. Still open: line 3 (the
console's speed has not been compared with FitOSC's), a speed set while paused or stopped, starting and stopping on the
console, and line 7.

## What the driver does

For DeerRun, SupeRun and other treadmills that use the PitPat app. There is no public specification. Newer treadmills
exchange frames over service `0000fba0-…` (notify `fba2`, write `fba1`). Older ones wrap the same frames in numbered
packets, `4D-00-<number>-<length>-<frame>`, over service `0000ffff-…` (notify `ff02`, write `ff01`). FitOSC tries them
in that order. The commands below are shown without the packet header.

- Sends `6A-05-FD-F8-43` every 500 ms; the treadmill drops a connection that stays silent.
- START sends 1.0 km/h: `6A-17-00-00-00-00-03-E8-01-<incline>-50-00-04-…`. It does nothing while the belt runs.
- Speed and incline always go together: `6A-17-00-00-00-00-<speed, 2 bytes>-05-<incline>-50-00-04-…`, speed in
  0.001 km/h, whatever unit the console shows. Because this command also starts the belt, a speed or incline set while
  the belt is not running is held until it runs (log: `PitPat speed and incline will apply once the belt runs`). None is
  sent after PAUSE or STOP until the belt is started again.
- PAUSE sends the same frame with `02` in place of `04`. STOP sends
  `6A-17-00-00-00-00-00-00-05-00-50-00-00-00-00-00-00-00-00-00-00-42-43`.
- Logs `PitPat treadmill type …` with the reported type, firmware, maximum speed, incline, console unit and handrail
  position, at connect and whenever one changes.
- On a treadmill with a folding handrail, limits speed to 6.0 km/h while the handrail is reported down.
- Speed, distance and maximum speed are read as km/h and metres. Whether a console set to miles reports them in miles
  is not known; checklist line 3 settles it.

| Value | Source | Shown as |
|---|---|---|
| Speed | treadmill | km/h (or mph) |
| Pace | derived from speed | min/km (or min/mile) |
| Distance, time, calories | treadmill | as on the console |
| Incline | treadmill, whole steps | % |
| Heart rate | treadmill, when it measures one | bpm |
| Steps | treadmill | `FitOSC.getAppState()` only |
| State | treadmill: running, paused, stopped | Debug tab |

Controls offered: START, PAUSE, STOP, speed **+** / **-** from 1.0 km/h to the reported maximum, and incline **+** / **-**
when the treadmill reports one. Vibration and walking backwards are not controlled.

## Checklist

Stand beside the belt, not on it, for lines 1 to 7. Close the PitPat app first. Do not go above 4 km/h. The log may
contain the treadmill's serial number.

1. **Connect.** Connected within 30 s, and the log shows a `PitPat treadmill type` line. Record it, and whether the
   console shows km/h or mph. If it does not connect, send the log.
2. **Start.** START: the console counts down and the belt runs at 1.0 km/h (about 0.6 mph). If it runs faster than
   1.2 km/h (0.7 mph), stop it at the console and stop testing.
3. **Units.** Before any other speed, compare the speed FitOSC shows with the console. They match within 0.1 km/h. If
   they do not, record both numbers and stop testing: lines 4 to 8 need the right unit.
4. **Speed.** `FitOSC.setSpeed(2.0)`: the belt settles at 2.0 km/h (1.2 mph). Then `FitOSC.setSpeed(3.0)`: 3.0 km/h
   (1.9 mph). Speed **+** and **-** each change it by one step.
5. **Pause and start again.** PAUSE stops the belt and FitOSC shows Paused. `FitOSC.setSpeed(2.0)` while paused does not
   move it. START runs it again at 1.0 km/h, then 2.0 km/h.
6. **Stop.** STOP stops the belt and FitOSC shows Stopped and zero speed. `FitOSC.setSpeed(2.0)` does not move it.
7. **Handrail.** Only with a folding handrail, belt stopped: record the `PitPat treadmill type` log line with the
   handrail up and with it down. FitOSC's maximum in `FitOSC.getAppState()` is at most 6.0 km/h while it is down.
8. **Readings.** Walk at 3.0 km/h for two minutes. Distance, time, calories and steps rise with the console's.
9. **Connection.** Leave it connected for five minutes. The log shows no `Lost` line. Treadmills on the
   older service (`ffff`) may drop every 10-20 s; record how often, and whether FitOSC reconnects each time.
10. **Disconnect and reconnect.** README section 5.

Pass: every line passes; line 7 is not applicable without a folding handrail.
