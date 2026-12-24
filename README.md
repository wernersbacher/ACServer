# AssettoServer

A custom game server for Assetto Corsa, built for freeroam and racing events. This is a fork of [compujuckel/AssettoServer](https://github.com/compujuckel/AssettoServer); for general documentation (configuration, admin commands, plugins) and the community, see upstream.

## What this fork adds

- Steward bridge for [ACPitwall](https://acpitwall.de) (race control): live commands, server events, adjudicated results
- Race fixes
- Solo sessions (e.g. qualifying without traffic)
- Spectator slots for cameras and commentators, whose cars stay where they are ([docs/spectator-slot.md](docs/spectator-slot.md))
- `ScheduledWeatherPlugin` (weather changes at fixed times)
- Opt-in batched car updates in the UDP plugin protocol
- Connection ghosting
- `AssettoServer.LoadTest`, a load-test tool (see [docs/offline-load-test.md](docs/offline-load-test.md)) whose drivers can also play a script for end-to-end tests ([docs/scripted-bots.md](docs/scripted-bots.md))
- Offline mode for local tests (`--offline` or `ASSETTOSERVER_OFFLINE=1`, see [docs/offline-load-test.md](docs/offline-load-test.md#offline-mode))

## Versions

SemVer tags `v1.x`, independent of upstream's tags. [CHANGELOG.md](CHANGELOG.md) lists the changes per version and the upstream commit each one is based on.

## Build and test

The solution needs the .NET 11 SDK (see `global.json`):

```
dotnet test AssettoServer.Tests
```

Without the SDK locally, run the same command in the container `mcr.microsoft.com/dotnet/sdk:11.0`.

## Racing with ACPitwall

AssettoServer saves completed sessions as Kunos-compatible JSON under `results/`. With the legacy UDP interface enabled, it sends the filename in `EndSession` after the results screen.

The Steward bridge is enabled by launching AssettoServer with `ACPITWALL_STEWARD_URL` (an HTTP loopback address) and `ACPITWALL_STEWARD_TOKEN`; `ACPITWALL_STEWARD_PROTOCOL` must match the bridge protocol this build supports, otherwise AssettoServer refuses to start. The bridge waits for race-control decisions before the final classification, polls for live commands and hands over the server events it asks for. The protocol is described in [docs/acpitwall-bridge.md](docs/acpitwall-bridge.md). If the bridge is unavailable at the finish, the driven result is published unreviewed; automatic reverse-grid races in this mode require an adjudicated result file.

For qualifying without traffic, `SoloSessions: [Qualifying]` in `extra_cfg.yml` lets every driver drive alone in those sessions; see [docs/solo-sessions.md](docs/solo-sessions.md).

For weather that changes during an event, `ScheduledWeatherPlugin` fades between configured weathers at fixed times after the server start; see [Plugins/ScheduledWeatherPlugin/README.md](Plugins/ScheduledWeatherPlugin/README.md).

A fatal error ends AssettoServer with a non-zero exit code: 78 (EX_CONFIG) for configuration errors, 1 for anything else, 2 for invalid command line arguments.

## Source of releases

Releases and container images are built from the tagged commit `v<x.y.z>` of this repository. Images name it in their OCI labels (`org.opencontainers.image.source`, `.revision`, `.version`). AssettoServer is licensed under the AGPL-3.0: whoever receives the binary, or plays on a server running it, is entitled to the corresponding source, which is that tagged commit.

## License
AssettoServer is licensed under the GNU Affero General Public License v3.0, see [LICENSE](LICENSE) for more info.  
Additionally, you must preserve the legal notices and author attributions present in the server.

```
Copyright (C)  2026 Niewiarowski, compujuckel

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published
by the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU Affero General Public License for more details.

You should have received a copy of the GNU Affero General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.


Additional permission under GNU AGPL version 3 section 7

If you modify this Program, or any covered work, by linking or combining it 
with the Steamworks SDK by Valve Corporation, containing parts covered by the
terms of the Steamworks SDK License, the licensors of this Program grant you
additional permission to convey the resulting work.

Additional permission under GNU AGPL version 3 section 7

If you modify this Program, or any covered work, by linking or combining it 
with plugins published on https://www.patreon.com/assettoserver, the licensors
of this Program grant you additional permission to convey the resulting work.
```
