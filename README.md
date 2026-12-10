# AssettoServer [![Build status](https://img.shields.io/github/actions/workflow/status/compujuckel/AssettoServer/dotnet.yml?logo=github&label=Build)](https://github.com/compujuckel/AssettoServer/actions/workflows/dotnet.yml) [![Discord](https://img.shields.io/discord/890676433746268231?logo=discord&label=Discord&color=7289da)](https://discord.gg/uXEXRcSkyz) ![GitHub Downloads)](https://img.shields.io/github/downloads/compujuckel/AssettoServer/total?color=gold&label=Downloads) [![Docker Hub](https://img.shields.io/docker/v/compujuckel/assettoserver?logo=docker&label=Docker)](https://hub.docker.com/r/compujuckel/assettoserver)

## About
AssettoServer is a custom game server for Assetto Corsa developed with freeroam in mind. It greatly improves upon the default game server by fixing various security issues and providing new features like AI traffic and dynamic weather.

Race and Qualification sessions are in an experimental state and might need more testing.

This is a fork of https://github.com/Niewiarowski/AssettoServer.

## Documentation
For more information on configuration, admin commands, etc. also check out our [website](https://assettoserver.org/).

## Racing with ACPitwall

AssettoServer saves completed sessions as Kunos-compatible JSON under `results/`. With the legacy UDP interface enabled, it sends the filename in `EndSession` after the results screen.

ACPitwall can opt in per server slot or Race Node and launch AssettoServer with `ACPITWALL_STEWARD_URL` and `ACPITWALL_STEWARD_TOKEN`. The URL must be an HTTP loopback address. ACPitwall also sets `ACPITWALL_STEWARD_PROTOCOL` to the bridge protocol it speaks (currently `2`): if it is missing or differs from the one this build supports, AssettoServer refuses to start. Every finalization request carries the header `X-ACPitwall-Steward-Protocol`; ACPitwall answers a mismatch with HTTP 409, and AssettoServer then publishes the result without Steward decisions and logs an error. The two variables enable the legacy UDP interface for that process. AssettoServer waits for ACPitwall's decisions before sending the final classification. Exported results keep driven times and penalties separate. Over the same bridge AssettoServer polls ACPitwall for live commands (send a car to the pits, live disqualification, ballast and restrictor, messages, collisions per car, kick and ban) and hands it the server events it asks for (tyre compound changes, mandatory pit stops, jump starts, resets and teleports to the pits, sector splits, collisions, and from the position updates at the full client rate DRS detection crossings with the gap to the car ahead, driving the wrong way and jumps), and it carries the messages of ACPitwall's Steward app as CSP online events (bound to the car by the server session, no handshake through the chat); the protocol is described in [docs/acpitwall-bridge.md](docs/acpitwall-bridge.md).

For qualifying without traffic, `SoloSessions: [Qualifying]` in `extra_cfg.yml` lets every driver drive alone in those sessions: the other players' cars are hidden and collisions are off, also for players joining mid-session (needs a minimum CSP version of 0.2.8 and `EnableClientMessages`); see [docs/solo-sessions.md](docs/solo-sessions.md).

For weather that changes during an event, `ScheduledWeatherPlugin` fades from the start weather of `server_cfg.ini` to configured weathers at fixed times after the server start (`EnablePlugins: [ScheduledWeatherPlugin]`, `cfg/plugin_scheduled_weather_cfg.yml`); see [Plugins/ScheduledWeatherPlugin/README.md](Plugins/ScheduledWeatherPlugin/README.md).

A fatal error ends AssettoServer with a non-zero exit code: 78 (EX_CONFIG) for configuration errors, 1 for anything else, 2 for invalid command line arguments.

If the Steward bridge is unavailable at the finish, AssettoServer publishes the driven result for ACPitwall to review. Automatic reverse-grid races in this mode require an adjudicated result file.

## Getting help
If you have trouble setting up a server feel free to visit the #server-troubleshooting channel on our [Discord](https://discord.gg/uXEXRcSkyz).

**Please don't use the Issue tracker for installation help or configuration questions. Also make sure to read the documentation first before asking questions that are already answered there!**

## License
AssettoServer is licensed under the GNU Affero General Public License v3.0, see [LICENSE](https://github.com/compujuckel/AssettoServer/blob/master/LICENSE) for more info.  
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
