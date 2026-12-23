# AssettoServer load test

## First run from another computer

From a checkout with the SDK from `global.json`, run the project and replace the example address and ports with those of your own AssettoServer instance.

```powershell
dotnet run --project AssettoServer.LoadTest -- --server 203.0.113.10 --http-port 8081 --tcp-port 9600 --udp-port 9600 --bots 3 --duration 60
```

`dotnet run` restores dependencies and builds locally. Run from a directory containing the matching `content` and `system` files or pass `--content <AC-root>`. Each bot needs an open entry-list slot and the same checksummed content as the server. `--car <model>` restricts the run to one model. For a server with a join password, set `ASSETTOSERVER_LOADTEST_PASSWORD` in the shell or pass `--password`.

An AssettoServer instance with `UseSteamAuth: false` accepts a regular join with a driver identifier and the server password, when set. The test uses distinct synthetic driver identifiers. A server that advertises `STEAM_TICKET` requires real Steam session tickets, which this test client does not provide.

The probe connects up to 63 drivers sequentially to the selected IP and runs them concurrently at the server's advertised send rate. By default each driver sends a stationary position and receives peer updates and WeatherFX packets. The output shows each driver's slot, send rate, received position packets and pongs. It measures the connection and position paths. Race laps, driving physics and rendering are outside this probe, so the default run may be removed by AFK moderation after a few minutes.

Pass `--drive` to move the drivers along the selected track's `ai/fast_lane.ai`. They follow its speed profile with interpolated position, velocity and rotation and send changing gas, steering, gear and brake-light state. This keeps the cars visible and active for longer runs and exercises the relay with moving cars, but it is still a kinematic path follower, not a physics simulation.

Freeroam tracks often have no `ai/fast_lane.ai` and instead ship a `fast_lane.aip` pack with many traffic splines. Pass `--spread` to place stationary drivers on those roads: the probe samples the splines, picks a few anchors far apart and puts a close group of cars around each anchor. The cars stand on the road with the spline's heading, which makes a 51-driver fill visible across the map without physics or junction handling.

Add `--roam` to keep that grouping but let the cars drive the same spline network. The route follows `ConnectEnd` links and probabilistic junctions like the server's traffic AI, chooses a target speed from each spline point's radius with a braking lookahead, and sends matching steering, gas, brake and gear values. Each driver gets a slightly different top speed so the groups spread out; at a dead end a driver turns around rather than stopping. `--drive`, `--spread` and `--roam` cannot be combined.

For running the server's real AI traffic on such a map, including where the `fast_lane.aip` must live on the server and how slot budgets work, see [freeroam-ai-traffic.md](freeroam-ai-traffic.md).

Servers can require a Steward client app (`ACPW-STEWARD` handshake). The probe answers the `ACPW-STEWARD 1 <url> <nonce>` chat handshake, posts the nonce, and keeps the returned token alive with heartbeats, so the drivers are not kicked for a missing app. Every run uses fresh driver IDs: the server shuts a driver out for the rest of the session after three missing-app kicks.

`--scenario <file>` makes the drivers do what a JSON file says and is only for a server on this machine: see [scripted-bots.md](scripted-bots.md).

## Forwarding latency

With at least 2 drivers the run ends with the time from sending a position update to its arrival at the other drivers (median, 95 % and 99 %) and the share that arrived. All drivers run in one process and share a clock. The server forwards updates at its next tick, so most of the time is the wait for that tick; when two updates of a car arrive within one tick, only the newer one is forwarded, which lowers the share. In Freeroam mode the share is low by design, since distant cars are sent less often.

Measured on Linux (loopback, 2 cores for server and drivers together, stationary cars):

| drivers | `CLIENT_SEND_INTERVAL_HZ` | `ServerTickRateHz` | median | 95 % | arrived | server CPU (of one core) |
| --- | --- | --- | --- | --- | --- | --- |
| 16 | 18 | 18 (default) | 27.6 ms | 52.4 ms | 96.9 % | 1 to 3 % |
| 16 | 18 | 120 | 4.5 ms | 8.2 ms | 99.9 % | 5 % |
| 40 | 30 | 30 (default) | 17.1 ms | 31.9 ms | 96 % | 10 % |
| 40 | 30 | 60 | 8.8 ms | 16.4 ms | 99.6 % | 11 % |
| 40 | 30 | 120 | 4.5 ms | 8.2 ms | 99.8 % | 6 % |
| 40 | 60 | 60 | 8.2 ms | 15.9 ms | 93 to 95 % | 7 to 8 % |
| 40 | 60 | 120 | 4.7 ms | 8.4 ms | 99.3 % | 7 % |
| 63 | 30 | 30 | 17.1 ms | 31.9 ms | 97 % | 7 % |
| 63 | 30 | 120 | 4.7 ms | 8.3 ms | 99.4 % | 9 to 10 % |

The CPU values vary by several percentage points between runs (the first run of a container is the highest), so they show that the tick rate hardly matters, not an order.

The default Windows timer is coarser: with 16 drivers at 30 Hz the median falls from 16.2 to 3.5 ms with a tick rate of 120 Hz, but the 95 % value only to 16.2 ms. `dev/offline-load-test.ps1 -ServerTickRateHz 120` runs the test with that rate.

AI traffic keeps the send rate: 8 drivers and 10 AI slots at 18 Hz moved 1.33 MB in 8 s at a tick rate of 18 Hz and 1.38 MB at 120 Hz (v1.10.3: 5.08 MB).

## Ghost scenarios

`--ghost <scenario>` gives the first driver a connection problem 5 s after the start; the others stay healthy and record the `AS_CollisionUpdate` events they receive. The run fails when a driver sees the switches at another time than expected. The expectations hold for the default `ConnectionGhosting` settings and need a minimum CSP version of 0.2.8. Each scenario has a fixed duration (18 to 53 s), so `--duration` is not allowed; at least 2 drivers are needed.

| scenario | problem of the first driver | expected (measured at 30 Hz) |
| --- | --- | --- |
| `Timeout` | no position update for 2 s | ghost after 1 s, collisions back about 5 s after the end |
| `PacketLoss` | 30 % of the updates lost for 10 s | ghost after about 3.5 s, back about 4.5 s after the end |
| `LowRate` | only every third update sent for 10 s | ghost after about 3.6 s, back about 4.4 s after the end |
| `HighPing` | pings answered 500 ms late for 20 s | ghost after about 5.5 s, back about 5.5 s after the end (the median of the last 3 ping samples, one per second, plus 3 s) |
| `BelowLimits` | dropouts of 0.9 s, 10 % loss, ping 250 ms | never a ghost |
| `Clearance` | like `Timeout`, with a car 3 m away until 18 s | collisions stay off until that car is gone |
| `Kick` | six dropouts of 1.3 s | five ghost phases, the sixth one disconnects |
| `ServerOutage` | six dropouts of 1.3 s of every driver at once (at least 3 drivers) | six ghost phases that are not counted, nobody is disconnected |

```powershell
pwsh -NoProfile -File dev/offline-load-test.ps1 -Bots 6 -SendRateHz 30 -Ghost PacketLoss
```

For several runs in parallel build once, then start each with `-NoBuild` and its own `-BasePort` (it uses that port and the next three).

## Offline mode

`--offline` or the environment variable `ASSETTOSERVER_OFFLINE=1` starts a server for local tests that connects to nothing on the Internet. The variable is for a server that is started without arguments: ACPitwall hands its own environment on to AssettoServer, so setting it for ACPitwall is enough. `0`, `false` or empty leave offline mode off; any other value than `1` or `true` stops the start.

- TCP, UDP, HTTP, RCON and the UDP plugin interface listen on `127.0.0.1` only, so nobody can join from another computer.
- The IP geolocation lookup and the download of the track parameters are skipped.
- The [Steward bridge](acpitwall-bridge.md) works as usual if ACPitwall passes its address. It is the only connection the server opens, and as always it refuses every address but loopback.
- The configuration must not ask for Internet services, otherwise the server refuses to start (exit code 78): `REGISTER_TO_LOBBY=0`, `UseSteamAuth: false`, no Loki sink, no explicitly enabled UPnP, a loopback UDP plugin destination and no other plugins than `AutoModerationPlugin`, `ReplayPlugin` and `ScheduledWeatherPlugin`. `--plugins-from-workdir` is not allowed.

The log shows a warning that starts with `OFFLINE MODE` at every such start. Builds up to v1.11.0 do not know the variable and start online, so a test should check for that line.

## Loopback fixture

Run this from the checkout in PowerShell 7 with the repository's .NET SDK and NuGet packages already installed locally.

```powershell
pwsh -NoProfile -File dev/offline-load-test.ps1
```

The runner builds from the local NuGet cache, starts AssettoServer in a temporary directory, runs one driver for 300 seconds at 18 Hz, and stops its server process. It prints the directory containing the configuration and server logs. `-DurationSeconds 10` runs a short smoke test. `-Bots 3` runs a three-driver probe. The ports used are TCP/UDP 19600, HTTP 19601, and UDP plugin 19602–19603, all on `127.0.0.1`. The fixture's car and track files are synthetic and exercise server-side checksum validation with no Assetto Corsa installation.

The bot discovers the local TCP and UDP ports via `/INFO` and uses the server's advertised send rate. It checksums the fixture files, joins with protocol 202, negotiates the CSP custom position update path, answers the CSP handshake with version 4293 where requested, and responds to pings. The single-driver run also verifies the stationary test position independently on the UDP plugin feed used by a live map. An early disconnect or a missing observed position fails the corresponding run.

For a local test with installed Assetto Corsa content, start `AssettoServer --offline` from the directory with your `cfg`, `content` and `system` directories, then run `dotnet run --project AssettoServer.LoadTest -- --http-port <port> --content <local AC root>`. If the track has no local `cfg/data_track_params.ini` entry, supply the parameters locally or set `IgnoreConfigurationErrors.MissingTrackParams` for the test.
