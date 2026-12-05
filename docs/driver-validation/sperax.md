# Sperax / SPX Fitness driver checklist

Treadmill Type: **Sperax / SPX Fitness**. Shared steps (build, connecting, evidence, reconnect) are in
[README.md](README.md).

Status: tested by its owner on a Mahrole_PT1 (manual incline) on 2026-11-29; connecting, readings, start, pause, stop and
speed work. Incline control needs a pad with motorised incline and is not tested.

## What the driver does

Basis: the SPX Fitness app, which controls Sperax walking pads and rebrands of them such as Mahrole. There is no public
specification. Frames are `F5`, length, `00`, payload, CRC-16 (little-endian), `FA`, over service `0000fff0-…`
(notify `fff1`, write `fff2`). Inner bytes from `F0` up are sent as `F0` plus their low nibble, so a frame may show
`F0-0A` where the CRC holds `FA`. The CRC is computed with the length before escaping; the length byte sent is the
length after escaping, so the live-data poll carries `08`.

Some Sperax pads speak standard FTMS instead. If this driver does not connect within 30 s, try **FTMS (Generic)**.

- Asks for device information at connect and every 3 s until answered: `Wrote F5-07-00-01-26-D8-FA`. The log then shows
  `Sperax pad reported speed range <min>-<max> km/h, incline <min>-<max>, <unit>`. Until then speed is 1.0-6.0 km/h
  and incline control is off.
- Polls live data every 300 ms: `Wrote F5-08-00-19-F0-0A-59-FA`.
- START sends `F5-0A-00-15-01-02-00-BE-98-FA`; the pad counts down 3-2-1 and picks its starting speed.
- PAUSE sends `F5-0A-00-15-02-00-00-C3-19-FA`. STOP sends `F5-0A-00-15-00-00-00-D3-01-FA`.
- Speed and incline always go together: `F5-0A-00-15-01-<speed>-<incline>-<crc>-FA`, speed in 0.1 of the pad's unit,
  incline in whole steps. While the pad reports the belt running backwards, the byte after `15` is `03`, which keeps
  that direction. On a pad set to km/h, 3.0 km/h at incline 0 is `F5-0A-00-15-01-1E-00-6A-D9-FA` and 3.0 km/h at
  incline 1 is `F5-0A-00-15-01-1E-01-9E-B7-FA`; on a pad set to mph the same bytes mean 3.0 mph. Because this command
  also starts the belt, a speed or incline set while the belt is not running is held and sent once the pad reports
  running (log: `Sperax speed and incline will apply once the belt runs`, then `Setting Sperax speed …`). After PAUSE or
  STOP, speed and incline requests are held until the belt is started again, so none of them restarts it.
- While the handrail is folded down the speed limit drops to 4.9 km/h (3.0 mph), as on the console.
- State changes are logged as `Sperax pad state <state>`. A removed safety key logs `Sperax pad safety key is out`.
- Live data is logged in full as `Sperax live data <frame>` when its safety key, state, handrail, unit, speed or
  incline byte changes, and every 5 s while its counters run.

| Value | Source | Shown as |
|---|---|---|
| Speed | live data, 0.1 km/h or 0.1 mph | km/h (or mph) |
| Pace | derived from speed | min/km (or min/mile) |
| Incline | live data, whole steps | % |
| Steps | live data, counted from connect or workout start | `FitOSC.getAppState()` only |
| Calories | live data, 0.1 kcal, counted from connect or workout start | kcal |
| Distance | counted by FitOSC from speed while the belt moves | km (or miles) |
| Elapsed time | counted by FitOSC while the belt moves | duration |
| State | live data: running, paused, stopped | Debug tab |

Controls offered: START, PAUSE, STOP, speed **+** / **-** within the reported range, and incline **+** / **-** when the
pad reports an incline range. Vibration modes are not controlled.

## Checklist

Stand beside the belt for every first command. Use speeds up to 4 km/h and inclines up to 3.

1. **Connect.** Connected within 30 s. The log shows `Wrote F5-08-00-19-F0-0A-59-FA` every 300 ms and a
   `Sperax pad reported speed range` line. Record the reported ranges and unit. If it does not connect, send the log
   from `%APPDATA%\FitOSC\logs`: it holds the first frames sent and received (`Sent #n`, `Received #n`), why replies
   were rejected (`Rejected Sperax frame`) and, after 3 s without a valid reply, `No valid Sperax reply`. Then try
   FTMS (Generic).
2. **Start.** START: the console counts down and the belt starts (`Wrote F5-0A-00-15-01-02-00-BE-98-FA`). Record the
   starting speed. FitOSC shows Running.
3. **Readings.** Run 2.0 and 4.0 km/h for 30 s each. FitOSC speed matches the console within 0.1 km/h; steps and
   calories rise with the console's.
4. **Speed.** `FitOSC.setSpeed(3.0)`: on a km/h pad `Wrote F5-0A-00-15-01-1E-<incline>-…` (on an mph pad the speed
   byte is `13`, 1.9 mph), the belt settles at 3.0 km/h within 0.1 km/h and incline does not change.
5. **Incline.** Only on a model with incline: incline **+** once from 0: the bytes carry the current speed and incline 1,
   the pad reaches incline 1 and the speed does not change. Incline **-** returns to 0.
6. **Handrail.** Only on a model with a folding handrail, belt stopped: with the handrail folded down,
   `FitOSC.getAppState()` shows a maximum speed of 4.9 km/h; raised, it shows the pad's reported maximum. Do not run
   the belt above 4 km/h to check this.
7. **Pause and start again.** PAUSE stops the belt and FitOSC shows Paused; START runs it again and steps and calories
   continue from where they were.
8. **Stop.** STOP stops the belt and FitOSC shows Stopped and zero speed.
9. **Disconnect and reconnect.** README section 5; the device information request runs again after reconnecting.

Pass: every line passes; lines 5 and 6 are not applicable on models without incline or a folding handrail.
