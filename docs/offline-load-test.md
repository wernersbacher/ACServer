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

Servers run by ACPitwall can require its Steward client app. The probe answers the `ACPW-STEWARD 1 <url> <nonce>` chat handshake, posts the nonce, and keeps the returned token alive with heartbeats, so the drivers are not kicked for a missing app. Every run uses fresh driver IDs: ACPitwall shuts a driver out for the rest of the session after three missing-app kicks.

## Loopback fixture

Run this from the checkout in PowerShell 7 with the repository's .NET SDK and NuGet packages already installed locally.

```powershell
pwsh -NoProfile -File dev/offline-load-test.ps1
```

The runner builds from the local NuGet cache, starts AssettoServer in a temporary directory, runs one driver for 300 seconds at 18 Hz, and stops its server process. It prints the directory containing the configuration and server logs. `-DurationSeconds 10` runs a short smoke test. `-Bots 3` runs a three-driver probe. The ports used are TCP/UDP 19600, HTTP 19601, and UDP plugin 19602–19603, all on `127.0.0.1`. The fixture's car and track files are synthetic and exercise server-side checksum validation with no Assetto Corsa installation.

`--offline` binds the server to IPv4 loopback, skips the IP geolocation lookup and remote track-parameter download, and disables the Steward HTTP bridge. An offline config must use `REGISTER_TO_LOBBY=0`, `UseSteamAuth: false`, an empty plugin list, no Loki sink, and no explicitly enabled UPnP. A configured UDP plugin destination must also be on loopback.

The bot discovers the local TCP and UDP ports via `/INFO` and uses the server's advertised send rate. It checksums the fixture files, joins with protocol 202, negotiates the CSP custom position update path, answers the CSP handshake with version 4293 where requested, and responds to pings. The single-driver run also verifies the stationary test position independently on the UDP plugin feed used by the ACPitwall live map. An early disconnect or a missing observed position fails the corresponding run.

For a local test with installed Assetto Corsa content, start `AssettoServer --offline` from the directory with your `cfg`, `content` and `system` directories, then run `dotnet run --project AssettoServer.LoadTest -- --http-port <port> --content <local AC root>`. If the track has no local `cfg/data_track_params.ini` entry, supply the parameters locally or set `IgnoreConfigurationErrors.MissingTrackParams` for the test.
