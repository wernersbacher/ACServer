# AssettoServer load test

Run this from the repository root on the load-test computer. `dotnet run` builds the project locally.

```powershell
dotnet run --project AssettoServer.LoadTest -- --server 203.0.113.10 --http-port 8081 --tcp-port 9600 --udp-port 9600 --bots 3 --duration 60
```

Replace the example IP and ports with your own server's values. This run needs three open slots and matching Assetto Corsa files. Pass `--content <AC-root>` if those files are outside the current directory.

By default the drivers stand still. Add `--drive` to follow the track's `ai/fast_lane.ai` at its speed profile, so the bots move along the racing line, send realistic position/velocity/rotation updates and keep AFK moderation from kicking them. The track must ship an AI line in the local content.

For freeroam maps without `ai/fast_lane.ai`, add `--spread` instead: the drivers are placed on real roads in a few groups spread across the map, using the track's `fast_lane.aip` spline pack when present. Some groups are close together and some far apart, which makes the run visible on the live map while keeping the cars stationary.

Add `--roam` to let those freeroam drivers actually drive. The probe reads the `fast_lane.aip` pack and follows its spline network with the server's traffic rules: `ConnectEnd` links, probabilistic junctions, cornering speed from each point's radius and braking lookahead. Drivers start in the same spread-out groups but with different top speeds, so they fan out instead of forming a convoy. Dead ends turn the car around instead of stopping it, which keeps every driver moving for the whole run. `--drive`, `--spread` and `--roam` are mutually exclusive.

On a server that requires the Steward client app, every driver answers the `ACPW-STEWARD` chat handshake and keeps its token alive with heartbeats, so the steward does not kick it. Each run connects with fresh driver IDs, because the server shuts a driver out for the rest of the session after repeated missing-app kicks.

The probe uses a server with `UseSteamAuth: false`. If it has a join password, set `ASSETTOSERVER_LOADTEST_PASSWORD`.

`--scenario <file>` plays a JSON file with drivers and what they do (laps, cuts, collisions, pit stops, chat, joining and leaving) against a server on this machine and reports it as JSON lines, for end-to-end tests: [scripted bots](../docs/scripted-bots.md).

See the [load-test guide](../docs/offline-load-test.md) for the loopback fixture and more options.
