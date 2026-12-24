# Scripted bots

`AssettoServer.LoadTest --scenario <file>` plays a JSON file with drivers and what they do: laps with given times and cuts, collisions, pit stops, chat, messages of ACPitwall's Steward app, leaving and joining again. It is meant for end-to-end tests of programs that work with AssettoServer, such as ACPitwall, against the real server in [offline mode](offline-load-test.md#offline-mode). It only connects to a server on the same machine; another address is refused.

```powershell
dotnet run --project AssettoServer.LoadTest -- --scenario race.json --http-port 8081 --content <AC-root>
```

The game ports come from `/INFO`, the join password from `--password` or `ASSETTOSERVER_LOADTEST_PASSWORD`. `--content` holds the same `content` and `system` files as the server; it may be left out when the server compares no checksums (no files, `IgnoreConfigurationErrors.MissingCarChecksums` for cars without `data.acd`).

## Scenario files

```json
{
  "drivers": [
    { "name": "Anna", "guid": "76561198000000001", "car": "my_car", "steps": [
      { "do": "wait", "for": "session", "session": "race" },
      { "do": "laps", "count": 1, "timeMs": 90000, "driveMs": 4000, "cuts": 2 },
      { "do": "laps", "count": 1, "timeMs": 110000, "driveMs": 6000, "pit": { "stopMs": 800, "tyre": "M" } },
      { "do": "laps", "until": "sessionEnd", "timeMs": 91000, "driveMs": 4000 }
    ] },
    { "name": "Ben", "guid": "76561198000000002", "car": "my_car", "steps": [
      { "do": "collision", "from": "green", "atMs": 500, "with": "Anna", "speedKmh": 45 },
      { "do": "leave", "afterLap": { "driver": "Anna", "lap": 1 } },
      { "do": "join", "atMs": 1000 }
    ] }
  ]
}
```

The file is checked before anything connects: unknown and duplicate properties, missing values and impossible steps are refused with the driver and the step. Comments and trailing commas are allowed. `circleRadiusM` (50 to 5000, default 300) next to `drivers` is the size of the lap on a track without an AI line.

A driver has a `name`, a `guid` (SteamID64, as a string), a `car` and `steps`; optional are `skin` (takes a free slot with that skin, otherwise the server chooses), `team`, `nation` and `stewardApp` (default `true`: answers the `ACPW-STEWARD` chat handshake and sends heartbeats like the client app). The drivers join one after the other in the order of the file, then all play their steps at the same time. A driver whose first step is `join` joins later.

### When a step starts

The steps of a driver run in order. Without anything else a step starts when the one before has ended.

| property | meaning |
| --- | --- |
| `atMs` | that many ms after the moment `from` names; a moment in the past means at once (`lateMs` in the output) |
| `from` | `previous` (default: the end of the step before), `join`, `session` (the running session began) or `green` (the race starts; in another session the step waits for the race) |
| `afterLap` | `{"driver": "Anna", "lap": 2}`: after Anna's second accepted lap of the session, plus `atMs`. Without `driver` the own lap |
| `timeoutMs` | how long `wait`, `join` and `afterLap` may take (default 60000) |

### Steps

| `do` | properties | what happens |
| --- | --- | --- |
| `laps` | `timeMs`, `count` or `"until": "sessionEnd"`; `sectorsMs`, `driveMs`, `cuts`, `pit`, `during` | Drives laps and reports them. See below |
| `collision` | `with` (a driver or `environment`), `speedKmh`; `stopMs` only in `during` | Reports a collision where the car is |
| `jumpStart` | | Reports a jump start penalty |
| `tyre` | `compound` | Reports a tyre compound (short name) |
| `chat` | `text` | Chat message; waits for the server's limit of one per second |
| `app` | `text` | Message of the Steward app to ACPitwall ([app messages](acpitwall-bridge.md)); needs the bridge and `EnableClientMessages` |
| `wait` | `for`: `session` (with `session`: `practice`, `qualifying`, `race`), `chat`, `app`, `results` (the server has written the results) or `disconnect`; `text` | Waits for it. `text` is contained in the message or the reason. What arrived since the join counts too, each message for one `wait` only |
| `leave`, `drop` | | Leaves like a player, or cuts the connection like a crashed game |
| `join` | | Joins again with the same identity |
| `outage` | `ms` | No position updates for a while |
| `jump` | `spline` (0 to below 1) | Puts the car somewhere else at once; without `spline` into its pit box |
| `wrongWay` | `ms` | Drives backwards at 60 km/h |

`laps` reports `timeMs` with three equal sectors or the `sectorsMs` (they must add up). `driveMs` is how long the lap really takes, so a 90 s lap can be driven in 4 s; the server does not compare the two. `cuts` belong to every lap of the step. `pit` (`stopMs`, `tyre`) drives through the pit lane at the end of the lap and stops in the own box. `during` is a list of `collision`, `chat`, `app`, `tyre`, `outage`, `leave` and `drop` with `atMs` from the start of the step; after a collision with `stopMs` the car stands for that long and still finishes its lap in time. In a race `laps` waits for the green light. A lap the server does not accept is a failed step; so is a session that ends before `count` laps are driven. When the server sends the car to its pit box, the lap starts again there.

The car follows `ai/fast_lane.ai` of the track, or a circle around the origin if there is none, starts on its grid slot in a race and otherwise in its pit box, and crosses the finish line when it reports the lap. Rotation, velocity, wheel speeds, steering, gear and brake lights fit the way it takes; between sectors and at a stop the speed changes at once. The pit lane is a line 12 m beside the last 12 % of the lap, not the one of the 3D model.

## Output

One JSON object per line on the standard output, with `t` (ms since the start), `event` and, except for the run as a whole, `driver`:

```json
{"t":100,"event":"joined","driver":"Anna","carId":1,"car":"my_car","skin":"blue","guid":"76561198000000001"}
{"t":2690,"event":"lap","driver":"Anna","lap":1,"timeMs":90000,"cuts":2}
{"t":2701,"event":"step","driver":"Anna","step":2,"do":"laps","ok":true}
{"t":9000,"event":"failed","driver":"Ben","step":2,"do":"wait","reason":"No chat with 'hello' within 5000 ms."}
{"t":9010,"event":"result","ok":false,"stopped":false,"durationMs":9010}
```

| event | when |
| --- | --- |
| `server`, `track` | the server answered; the track and its line (`ai` or `circle`) are known |
| `joined`, `left`, `dropped`, `disconnected` | the connection; `disconnected` comes from the server's side (`kicked`, `reason`) |
| `session`, `sentToPits`, `results` | a session began (`gridPosition` in a race), the server moved the car, the results are written |
| `lap` | the server accepted a lap; `lap` counts in the session |
| `chat`, `app` | a message arrived (`from`: slot or `server`) |
| `pit` | `entry`, `stop` and `exit` of a pit stop |
| `step`, `finished`, `failed`, `result` | a step is done, all steps of a driver are done, a step failed, the run is over (always the last line) |
| `warning`, `log` | for people |

The first failed step ends the run. The exit code is 0 if no step failed, 1 if one did (or the command line is wrong) and 2 for an invalid scenario file. Ctrl+C, or closing the standard input with `--stop-with-stdin`, ends the run early: the drivers leave and the exit code is 0 (`stopped`). If the server stops, laps `until` the end of the session end with it and every other open step fails.

## Limits of short tests

What the real server requires cannot be shortened by the bots:

- A lap has no minimum time, but a car reports at most 490 m/s (the server disconnects above 500 m/s). A lap driven faster than that looks like jumps (`jump` server events); the output has a `warning`. On a 1.9 km lap this means about 4 s, on a circle of 60 m radius less than 1 s. `driveMs` is at least 500.
- A practice or qualifying session needs a `TIME` of at least one minute to end with results; going to the next session early writes none. A race by laps needs no minutes. Start it with the next session command as soon as the drivers are there instead of waiting for a practice to end.
- `WAIT_TIME` counts in seconds, `RESULT_SCREEN_TIME` is at least 1 s and comes before the plugin's `EndSession`, `RACE_OVER_TIME` ends early once all connected drivers have finished.
- A race needs two loaded drivers at the green light, or one with `IS_OPEN=1`.
- A new practice or qualifying teaches the server the pit boxes in the first 10 s. The clip of a collision (`incident`) comes 8.5 to 10.5 s after it or when the session changes. Driving the wrong way is reported after 3 s, the connection quality every 10 s.

`AssettoServer.Tests/ScenarioServerTests.cs` starts the server offline with a UDP plugin and a Steward bridge and plays such scenarios (`dotnet test AssettoServer.Tests --filter ScenarioServerTests`, about 25 s).

## A build without the SDK

```powershell
dotnet publish AssettoServer.LoadTest -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o <folder>
```

gives one executable of about 80 MB that needs no .NET (`-r linux-x64` for Linux). The release image does not contain it: it only serves tests.
