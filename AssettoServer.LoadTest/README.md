# AssettoServer load test

Run this from the repository root on the load-test computer. `dotnet run` builds the project locally.

```powershell
dotnet run --project AssettoServer.LoadTest -- --server 203.0.113.10 --http-port 8081 --tcp-port 9600 --udp-port 9600 --bots 3 --duration 60
```

Replace the example IP and ports with your own server's values. This run needs three open slots and matching Assetto Corsa files. Pass `--content <AC-root>` if those files are outside the current directory.

By default the drivers stand still. Add `--drive` to follow the track's `ai/fast_lane.ai` at its speed profile, so the bots move along the racing line, send realistic position/velocity/rotation updates and keep AFK moderation from kicking them. The track must ship an AI line in the local content.

On a server that requires the ACPitwall Steward app, every driver answers the `ACPW-STEWARD` chat handshake and keeps its token alive with heartbeats, so the steward does not kick it. Each run connects with fresh driver IDs, because ACPitwall shuts a driver out for the rest of the session after repeated missing-app kicks.

The probe uses a server with `UseSteamAuth: false`. If it has a join password, set `ASSETTOSERVER_LOADTEST_PASSWORD`.

See the [load-test guide](../docs/offline-load-test.md) for the loopback fixture and more options.
