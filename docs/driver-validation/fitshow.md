# FitShow driver checklist

Treadmill Type: **FitShow**. Shared steps (build, connecting, evidence, reconnect) are in
[README.md](README.md).

Status: tested by its owner on a Walkpad Pro (FS-BT-C1 module, no incline) with `f054918` on 2026-12-31; connecting,
readings, start, speed, pause, resume, stop and reconnecting work. Later commits have only run against a simulated
treadmill. While paused, this treadmill does not report the paused status, so FitOSC still reads it as running at the
last speed. Readings have not been compared with the console, and incline, two-byte speed, mph and heart rate are not
tested on hardware.

## What the driver does

There is no public specification. Frames are `02`, payload, XOR of the payload, `03`, over service `0000fff0-…`
(notify `fff1`, write `fff2`).

- Polls status every 500 ms: `Wrote 02-51-51-03`.
- Asks for the incline range, then the speed range, at connect and every 2 s until each is answered:
  `Wrote 02-50-03-53-03` and `Wrote 02-50-02-52-03`.
  - Incline: until answered it is 0-16 %; the log shows `FitShow reported incline range <min>-<max>%, pause <…>`. An
    8-byte reply carries flags: bit 0 means speeds are in mph, bit 1 means the treadmill can pause. A reported range
    of 0-0 disables incline control.
  - Speed: the log shows `FitShow reported speed range <min>-<max> <unit> (<n>-byte speed)`. A 9-byte reply switches
    speed to two bytes (little-endian, still 0.1 units) in commands and status; an 8-byte reply adds a unit byte,
    non-zero for mph.
  - Speed and incline controls stay disabled until the speed range and the unit are known, so a km/h target is never
    sent as mph. Before that, workout values are read only from statuses too short to hold a two-byte speed.
- START sends `02-53-01-00-00-00-00-00-00-00-00-52-03`: the console counts down, then the belt runs. It also resumes
  from pause.
- PAUSE sends `02-53-0A-59-03`, and is only offered when the incline reply's pause flag is set.
- STOP sends `02-53-03-50-03`.
- Speed and incline always go together: `02-53-02-<speed>-<incline>-<xor>-03`, speed in 0.1 of the treadmill's unit,
  incline in whole signed percent rounded half up as Kinomap does (2.5 % is 3 %, -2.5 % is -2 %). 4.0 km/h at 0 % is
  `02-53-02-28-00-79-03`; 4.0 km/h at 2 % is `02-53-02-28-02-7B-03`. With two-byte speed, 4.0 km/h at 0 % is
  `02-53-02-28-00-00-79-03`.

| Value | Source | Shown as |
|---|---|---|
| Speed | status, 0.1 km/h or 0.1 mph | km/h (or mph) |
| Pace | derived from speed | min/km (or min/mile) |
| Incline | status byte, signed whole percent | % |
| Elapsed time | status, seconds | time |
| Distance | status, read as meters | km (or miles) |
| Calories | status, 0.1 kcal | kcal |
| Steps | status | steps |
| Heart rate | status, hand grips; 0 is not shown | bpm |
| State | status: countdown and running, paused, stopped | Debug tab |

Workout values are only read while the status is running, stopping, paused or end; otherwise speed shows 0.

Controls offered: START, STOP, speed **+** / **-** within the reported range, incline **+** / **-** within the range,
and PAUSE when the treadmill reports it.

A treadmill that keeps reporting running while paused takes speed and incline again only after START in FitOSC, even if it
was resumed on the console.

## Checklist

Stand beside the belt for every first command. Use speeds up to 4 km/h and inclines up to 3 %.

1. **Connect.** Connected within 30 s. The log shows `Wrote 02-51-51-03` every 500 ms, then `FitShow reported incline
   range` and `FitShow reported speed range` lines. Record both lines, including pause support, unit and byte count;
   if either is missing after 10 s, record that too.
2. **Start.** Belt stopped: START counts down on the console, then the belt runs. FitOSC shows running from the
   countdown.
3. **Readings.** Run 2.0 and 4.0 km/h for 30 s each. FitOSC speed matches the console within 0.1 km/h; incline
   matches the console. Elapsed time, distance, calories and steps match the console after 60 s; record any that do
   not, with both values (distance is the least certain: it is read as meters). On a mph console, speed shows the
   console value converted.
4. **Speed.** `FitOSC.setSpeed(3.0)`: `Wrote 02-53-02-1E-<incline>-…` in km/h or `Wrote 02-53-02-13-<incline>-…` in
   mph (two-byte speed adds `00` before the incline), belt settles at 3.0 km/h within 0.1 km/h, incline unchanged.
   Speed **+** once: the belt rises about 0.3 km/h. Speed cannot go outside the reported range.
5. **Incline.** Only on a model with incline: incline **+** once from 0 %: the bytes carry the current speed and
   incline 1 (`02-53-02-<speed>-01-…`), the treadmill reaches 1 % and the speed does not change. Incline **-** returns
   to 0 %. Incline **+** during the START countdown sends nothing. If line 1 reported a negative minimum,
   `FitOSC.setIncline(-1)` must reach -1 % and FitOSC must show -1 %.
6. **Pause.** If line 1 reported pause support: PAUSE (`Wrote 02-53-0A-59-03`) pauses the belt and FitOSC shows
   paused; START resumes it. Otherwise PAUSE is disabled.
7. **Stop.** Belt running: STOP stops the belt (`Wrote 02-53-03-50-03`).
8. **Disconnect and reconnect.** README section 5; the range queries run again after reconnecting.

Pass: every line passes; line 5 is not applicable on a model without incline, line 6 on a model without pause.
