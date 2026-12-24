# Changelog

This fork has its own version numbers (`v1.0.0` onwards), independent of upstream AssettoServer. Each version names
the upstream commit it is based on.

## v1.13.0 (2026-12-24)

- ACPitwall can ask for the movement of all cars (`car_states`, up to 20 samples per second and car) for a 3D live view. Nothing is recorded or sent while it does not ask ([docs/acpitwall-bridge.md](docs/acpitwall-bridge.md#car-states)).
- `AssettoServer.LoadTest`: the cars of a scenario look where they drive on the way into and out of the pits, steer to the right side, and send valid wheel speeds and the reverse gear when they drive backwards.

## v1.12.0 (2026-12-24)

- **`GUID` in the entry list reserves a slot again**, for the listed drivers only (`a;b` for several), also against admins. Since `v1.1.0` it was ignored and anybody could take the slot. Unreadable GUIDs are logged; a slot without a readable one stays closed ([docs/reserved-slots.md](docs/reserved-slots.md)).
- Spectator slots: the player in an entry list slot with `SPECTATOR_MODE=1` receives everything, while the slot looks empty to the other players and counts nowhere; reserved with `GUID` it can also be joined while the session is closed. A spectator who drives is sent back to the pits ([docs/spectator-slot.md](docs/spectator-slot.md)).
- `--offline` keeps the Steward bridge to ACPitwall, which only ever connects to loopback. Before, offline mode switched it off.
- The environment variable `ASSETTOSERVER_OFFLINE=1` starts the server in offline mode without a command line argument, for a server started by ACPitwall. The log says at the start that the server is offline.
- Offline mode allows `AutoModerationPlugin`, `ReplayPlugin` and `ScheduledWeatherPlugin`, which open no connections. All other plugins are still refused.
- `AssettoServer.LoadTest`: `--scenario <file>` plays a JSON file with drivers and what they do (laps with times, sectors and cuts, collisions, pit stops, chat, Steward app messages, leaving and joining again) against a server on the same machine. It reports JSON lines and exits with 1 when a step fails, for end-to-end tests with the real server ([docs/scripted-bots.md](docs/scripted-bots.md)).

## v1.11.0 (2026-12-23)

- AI traffic has its own rate, `AiParams.UpdateRateHz` (default 30), independent of `CLIENT_SEND_INTERVAL_HZ` and limited by the server tick rate. Before, every tick moved and sent all AI cars again, so a fast `ServerTickRateHz` multiplied the CPU time and bandwidth of the traffic. With a tick rate above 30 Hz, traffic now runs at 30 Hz unless configured otherwise.
- When the server ticks faster than the AI traffic runs, the AI cars are spread evenly over the ticks instead of all being moved and sent on the same one.
- Connection ghosting reacts to a high ping after about 5 s instead of 12 s, and switches collisions back on just as much sooner: it uses the median of the last 3 ping samples instead of the last 16. A single spike still never makes a ghost. Such a phase counts towards `MaxGhostEventsPerSession` only once the high ping lasts (the median of the last 16 samples is above the limit as well), so a jittery ping does not disconnect anybody sooner than before.
- When more than half of the players (at least 3 on the server) have a bad connection at the same moment, their ghost phases do not count (players who have been ghosts for more than 10 s are left out of this) towards `MaxGhostEventsPerSession`: an outage of the server's own line no longer disconnects the whole field.
- The steward warning about the distance a ghost covered uses the highest speed during the phase and leaves out session changes, car resets and pit teleports by the server, so normal driving during a long phase no longer triggers it.
- Players are told about the start and the end of every ghost phase, not only once in 30 s, and are warned after rejoining when the next phase will disconnect them.
- Connection ghosting is disabled with a warning when `EnableClientMessages` is off, since the clients cannot switch collisions off then.
- `/noclip` and the collision grace of a car reset end when the driver leaves instead of applying to the next driver of the slot; a delayed reset teleport no longer hits that driver either.
- A player who is still loading no longer misses that collisions of another car were switched off or on (ghosting, `/noclip`, car reset): the switches since their Lua script started are sent when they have finished loading. Before, the wrong state stayed until the next switch of that car.
- `AssettoServer.LoadTest` reports how long position updates take from one driver through the server to the others, and how many arrive.
- `AssettoServer.LoadTest`: `--ghost <scenario>` gives the first driver a connection problem (timeout, packet loss, low update rate, high ping, repeated dropouts up to the disconnect, a car standing too close, an outage of all drivers at once) and checks when the other drivers see its collisions switched off and on. `dev/offline-load-test.ps1` has `-Ghost`, `-SendRateHz`, `-BasePort` and `-NoBuild`, so several runs can go in parallel.

## v1.10.3 (2026-12-23)

- A failed request to the Kunos lobby is logged as one line with the reason instead of a stack trace (details at debug level). It stays a warning; only from the third failed lobby update in a row on is it an error. Lobby requests time out after 15 seconds (before 100); timeouts count as failures and use the second lobby server too.
- YamlDotNet 18.1.2 fixes a known vulnerability (GHSA-r5w3-c3gf-w53h: a crafted YAML file could crash the process).

## v1.10.2 (2026-12-22)

- Cars drive evenly in saved replays: `ReplayPlugin` places every car where it was at the time of the frame, calculated from the timestamps of its position updates, instead of repeating the last position while a packet is late and then jumping. All cars are shown at the same server time.
- Saved replays play at the right speed with `ServerTickRateHz` set, and a moment of the requested window is at its exact place in the file even if the server skipped ticks.

## v1.10.1 (2026-12-22)

- Ballast and restrictor of a car are sent to all players when its driver joins and when they are changed live. Before, players already on the track saw 0 for a driver who joined later.
- AI traffic no longer stops on a short closed track where every point is within the spawn safety distance of a player: the search for a spawn point in front of a player gives up after 1000 steps (5000 spline points), like the one behind already did, and is tried again on the next AI update. Before, it walked around the loop forever, kept a core at 100 % and froze all AI cars.

## v1.10.0 (2026-12-15)

- The `incident` clips for ACPitwall show the aftermath of a contact: they run until 8 s after the latest collision (at most 10 s after the first), and a collision more than 5 s after the first gets a clip of its own that runs in parallel. Up to 64 incidents with 16 involved cars each are recorded at once.
- The `incident` clips also hold the cars within 300 m of the collision (new field `nearby`, up to 40 cars at about 10 Hz).

## v1.9.0 (2026-12-14)

- ACPitwall can save replays: the Steward bridge command `save_replay` saves a window of the replay buffer around an event (also a moment that is still ahead) and the server event `replay_saved` reports the file; both are offered only with ReplayPlugin loaded.
- Replays name their drivers: the replay header holds the names ACPitwall gives, else the shortened client name of the driver in the slot (`Markus W.`), an empty slot `-`, instead of `AssettoServer App Missing (n)`.
- New `ReplayPlugin` option `DefaultSaveSeconds` (default 30) sets the length of `/replay` without arguments.
- `MaxSavedReplays` leaves the replays that ACPitwall saved (a replay id at the end of the file name) alone.

## v1.8.0 (2026-12-14)

- `AI_CACHE_DIRECTORY` sets the directory of the AI spline cache; the cache is written atomically, a broken one is rebuilt, and each reuse refreshes its modification time.
- New command `generate-ai-cache` builds the AI spline cache of a track without starting the server.
- `/replay` without arguments saves a 30 second replay of the admin's own car.
- `ReplayPlugin` is built with the solution again, so it is part of the build.
- A replay whose end falls exactly on a frame is no longer written corrupt, and a second `/replay` for the same car in the same second gets its own file instead of failing.

## v1.7.0 (2026-12-14)

- Fix AI cars turning around for a moment on straight roads where spline points are unevenly spaced or duplicated (spline tangents scaled to the segment length, duplicate points skipped).
- AI cars no longer reverse and turn where a spline ends past the point it is connected to; they continue on the connected spline at their position.
- A spline with `ConnectEnd` is no longer treated as a loop at its start when its ends are less than 50 m apart (the AI spline cache is rebuilt once).
- AI spawns, speed changes and position updates no longer race between threads (an AI car could be sent with the position of one spot and the rotation of another, or briefly drive backwards).
- AI cars send their heading in (-π, π] like players' cars instead of down to -3π/2.
- Speed dependent AI spawning, on by default (`AiParams.SpeedDependentSpawning`): slow players get AI cars spawned closer, some of them behind them, and the spawn safety distance and despawn offset scale with the player's speed.
- AI traffic no longer costs CPU on an idle server: the 2 Hz spawn update looks up the AI spline only for active players instead of for every slot (empty and AI slots too), which took tens of milliseconds per update on a large freeroam network.

## v1.6.0 (2026-12-13)

- The carrier image is built on an empty `scratch` base and only holds `/opt/assettoserver/`: the seed command and `/target` are gone; other image builds copy the build with `COPY --from`.
- UDP plugin protocol: a plugin can opt into batched car updates (`EnableCarUpdateBatch` 0xE0, `CarUpdateBatch` 0x5A, up to 31 cars per datagram); one `CarUpdate` per car stays the default.

## v1.5.1 (2026-12-10)

- Fix an intermittent HTTP entry list error during server stop or restart by keeping file-based user groups available until the web server stops.
- Log the server's CSP requirements at startup and the missing features, client build and feature-list status when a join is rejected.
- UDP plugin position interval updates are logged at debug level.

## v1.5.0 (2026-12-10)

- Releases also tag the image with its major version (`:v1`): within a major version every release stays
  compatible, a change of the Steward bridge protocol needs a new major version (`release.ps1` refuses it otherwise)
- `ScheduledWeatherPlugin` supports weather per session (`Sessions`: start weather and steps from each session start)
- `--offline` runs a loopback-only server for local testing. `dev/offline-load-test.ps1` runs a five-minute single-driver smoke test with local checksums and UDP position verification.
- `AssettoServer.LoadTest` runs a position-load probe with up to 40 drivers against an explicit server IP and game ports, including password joins and WeatherFX packet reception.
- The ACPitwall command and event channels retry HTTP 401, 404 and 405 with exponential backoff so they can recover after a restart. HTTP 409 still stops the affected channel for the run.
- Session finalization retries transient ACPitwall failures for up to 45 seconds before publishing unadjusted results.
- `ReplayPlugin` can save archives in a configurable `OutputDirectory` and optionally keep only the newest `MaxSavedReplays` archives. Existing installations still save to the working directory by default.
- `ReportPlugin` removes expired report clips and audit logs at startup and hourly. `ReportRetentionDays` defaults to 30 days and can be set to zero to keep all reports.
- `ReplayPlugin` reclaims abandoned replay buffers at startup while keeping buffers owned by live processes. Legacy buffers without a lease are eligible after an hour of inactivity.

## v1.4.0 (2026-12-10)

- Faster startup: the server no longer writes the JSON schemas (`cfg/schemas`) and reference configurations
  (`cfg/reference`) of `extra_cfg.yml` and the plugins at every start, which took about 10 s. `generate-config` writes
  them on demand, now including `extra_cfg.reference.yml`
- Release builds are published ReadyToRun (precompiled), so less code has to be compiled at startup; the binary grows
- The startup log shows how long loading the configuration and the plugins took (debug) and the whole startup
  (`Server startup completed in … s`)
- New `ScheduledWeatherPlugin`: fades from the start weather of `server_cfg.ini` to configured weathers at fixed times
  after the server start (`cfg/plugin_scheduled_weather_cfg.yml`)

## v1.3.2 (2026-12-09)

- Checksum diagnostics: at startup the server logs its working directory, where `content`, the track folder and
  `system/data` really are (following symbolic links), and for every checksummed file its absolute path, size and MD5,
  or that it is missing and therefore not checked
- A failed checksum logs every mismatching file, not only the first, with the client's and the server's MD5 and the
  file the server read; a mismatching car `data.acd` and a checksum packet of the wrong length, both silent so far, are
  logged too

## v1.3.1 (2026-12-09)

- Fix: v1.3.0 did not start (`NullReferenceException` in `SetupFluentValidation` while validating the configuration):
  the display name resolver now copes with validation rules on the whole configuration object

## v1.3.0 (2026-12-09)

- Connection ghosting also catches bursty packet loss that never reaches the 1 s update timeout and that the ping does
  not show: a player becomes a ghost (causes `PacketLoss` and `LowUpdateRate`) when more than `MaxPacketLossPercent`
  (20) of the position updates were lost (gaps in the sequence ids), or fewer than `MinUpdateRatePercent` (50) of
  `CLIENT_SEND_INTERVAL_HZ` arrived, in the last `PacketLossWindowMs` (2000), for `PacketLossGraceMs` (2000, at least the
  window, so a single dropout below 1 s never makes a ghost, only repeated or lasting loss does). 0 disables either check. Collisions only come back once the loss is at most half the limit and the rate at least
  halfway between the limit and 100 %
- The packet loss measurement cannot be fooled or misled: replayed or duplicated old sequence ids neither hide loss nor
  count as received, a late update only takes back its own loss, a client that never advances its sequence id is no
  low update rate, gaps above 64 ids at high send rates are estimated from time, loss stays visible after a long outage,
  and memory and CPU stay bounded under a flood. The validator requires at least 10 expected updates per
  `PacketLossWindowMs`
- Fix: a burst of late, reordered position updates could make a car jump back and replay its last metres for the other
  players; such a catching-up burst is no longer accepted by the resync after 4 rejected updates (the 1 s resync still
  guarantees that a car never freezes)
- Fix: the first position updates of a player, before the first ping response, were forwarded with a timestamp up to
  24 days old; they now carry their arrival time
- Fix: clock sync could take minutes to follow a real client clock jump when slow ping samples were interleaved with
  fast ones
- Fix: position updates with an infinite rotation passed validation and were forwarded, which can break the physics of
  the other players
- Fix: truncated UDP datagrams were zero-padded and applied, a short position update could teleport a car to the
  origin; datagrams too short for their packet type are dropped (logged once). Datagrams larger than 1500 bytes no
  longer log an error with stack trace each

## v1.2.0 (2026-12-09)

- Fix: connection ghosting (v1.1.0) never ran, its evaluation was skipped from the start by an overflow; it now works as
  described, including the disconnect after more than 5 ghost phases per session
- ACPitwall bridge: session commands `next_session`, `restart_session` and `set_session` (field `sessionIndex`) on the
  command channel, so race control can drive the sessions from ACPitwall
- New server event `connection_quality` for ACPitwall's Steward: every 10 s per driver (and when a ghost phase starts
  or ends) the ping, its maximum and jitter, the clock offset, the position update rate, stale updates, the longest gap
  between updates and the ghost phases of the session
- New server event `incident` for ACPitwall's Steward: a clip of the movement of the cars involved in a collision, from
  5 s before to 2 s after it (pile-ups and the reports of both clients merge into one incident), from a fixed-size ring
  buffer of the last 5 s of position updates per car that only records while ACPitwall asks for incidents
- New option `SoloSessions` (empty by default, e.g. `[Qualifying]`): in sessions of these types every driver drives
  alone, the other players' cars are hidden (CSP car visibility) and collisions are off, also for players joining
  mid-session; a session of another type restores both. Needs a minimum CSP version of 0.2.8 and
  `EnableClientMessages`, see [docs/solo-sessions.md](docs/solo-sessions.md)

## v1.1.0 (2026-12-08)

- New option `Mode` (`Race` by default, or `Freeroam`): in Race mode every car on track is sent at the full update rate,
  the network bubble only applies in Freeroam mode. Freeroam servers with AI traffic need `Mode: Freeroam`
- New options under `Network`: server tick rate (`ServerTickRateHz`), ping intervals, clock sync, packet ordering and
  ghosting
- Clock sync: each player's clock offset is estimated from the ping samples with the lowest round trip time and
  smoothed, so other cars jump less and start lights are in sync; faster pings around a session start
- Position updates that arrive after a newer one are dropped, and timestamps passed on never lie in the future or run
  backwards, against rubber-banding
- The server tick no longer drifts against the clients' send rate
- Ghosting: collisions are switched off for a player with no updates for 1 s or a ping above 350 ms for 3 s, and only
  back on after 3 s of stable connection with no car within 5 m plus 0.5 s per m/s of speed difference; more than 5
  ghost phases per session disconnect the player, and ghost phases that gain positions are logged as a warning for the
  stewards
- Default `CLIENT_SEND_INTERVAL_HZ` is 30 instead of 20 (when missing from `server_cfg.ini` and in the bundled
  `server_cfg.ini`)
- The chat log no longer shows the admin password: `/admin <password>` is logged as `/admin ***`
- Merge upstream changes up to `2160fd3` (command line moved to System.CommandLine with `generate-config`, `new-preset`
  and `fast-lane` subcommands, systemd support, `#` comments in ini files, UDP association only from the TCP address)

## v1.0.0 (2026-12-08)

- First release of the ACPitwall distribution, based on upstream AssettoServer `801b122` ("update dependencies",
  2026-10-16, after `v0.0.55-pre44`)
- ACPitwall Steward bridge: race results are published with the Steward's penalties and cut decisions (bridge protocol 1)
- Race sessions and reverse-grid standings fixed
- Fatal startup errors exit with a non-zero code (78 for configuration errors, else 1)
