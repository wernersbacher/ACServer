# ACPitwall bridge, protocol 2

The bridge connects AssettoServer to the ACPitwall instance that started it. Protocol 2 has four parts:

- `POST /finish`: at the end of a session AssettoServer asks for the Steward's decisions (penalties, lap decisions) before it writes the result. It retries the same session and lap count after temporary failures for up to 45 seconds, with an 8-second timeout per request. A `409` or an exhausted retry window triggers publication without Steward decisions.
- `POST /commands`: the command channel. AssettoServer polls ACPitwall for live commands and hands in their results.
- `POST /events`: server events (tyre compound changes, mandatory pit stops, jump starts, sector splits, car resets, teleports to the pits, collisions, and what AssettoServer finds in the position updates: DRS detection crossings, driving the wrong way, jumps, short clips of collisions), the connection quality of each driver, only the kinds ACPitwall asks for over the command channel.
- `POST /positions`: the movement of all cars as binary batches, about ten per second, for ACPitwall's 3D live view, only while ACPitwall asks for `car_states` ("Car states" below).

On top of the command channel and the server events it carries the messages of ACPitwall's Steward app (CSP online events, "App messages").

## Start-up and security

ACPitwall starts AssettoServer with three environment variables:

| Variable | Value |
| --- | --- |
| `ACPITWALL_STEWARD_URL` | `http://127.0.0.1:<port>/finish`, ACPitwall's listener for this run |
| `ACPITWALL_STEWARD_TOKEN` | a random token for this run (32 bytes, hex) |
| `ACPITWALL_STEWARD_PROTOCOL` | `2` |

AssettoServer refuses to start (exit code 78) if the URL is not an HTTP loopback address, the token is missing, or the protocol is not the one it speaks (`StewardAdjudicationBridge.Protocol`). The carrier image names the protocol in `/opt/assettoserver/ACPITWALL_PROTOCOL` (label `io.acpitwall.steward-protocol`); ACPitwall does not use a build whose file names another version.

AssettoServer opens every connection and listens on nothing for the bridge. The command channel is a long poll to ACPitwall's listener instead of a route on AssettoServer's own HTTP server, because that server listens on `HTTP_PORT` on all interfaces for the players: a command route there would be reachable from the internet and would need its own loopback check and authentication. This way the attack surface is the one protocol 1 already had: a loopback listener on ACPitwall's side, opened for one run, that refuses every request without the run's token. A command can only reach AssettoServer as the answer to a request AssettoServer sent, with the token it was given, to the loopback address it was given.

In offline mode (`--offline` or `ASSETTOSERVER_OFFLINE=1`, see [offline-load-test.md](offline-load-test.md#offline-mode)) the bridge works the same, with the same checks. It is then the only connection AssettoServer opens.

Every request carries `Authorization: Bearer <token>` and `X-ACPitwall-Steward-Protocol: 2`. ACPitwall answers a wrong token with 401 and another protocol with 409 (`{"error":"steward protocol mismatch","protocol":2}`).

## Command channel

AssettoServer sends

```json
POST /commands
{
  "results": [{"id": "6f1c...", "ok": true, "detail": "sent to the pits, collisions off"},
              {"id": "a2e0...", "ok": false, "error": "stale_car", "detail": "car 3 is driven by someone else"}],
  "capabilities": ["pit", "disqualify", "ballast", "message", "broadcast", "collisions", "kick", "ban",
                   "next_session", "restart_session", "set_session"]
}
```

`results` are the results of the commands it ran since the last poll (empty at first), `capabilities` the command types this build runs. ACPitwall holds the request open for up to 20 seconds. As soon as it has commands it answers `200` with

```json
{"commands": [{"id": "6f1c...", "type": "pit", "carId": 3, "guid": "76561198000000001"}], "events": ["tyre_compound"]}
```

or `204` when the wait ended without one. AssettoServer runs the commands one after another and polls again at once with their results. It times a poll out after 35 seconds. On a network error or an HTTP error such as `401`, `404`, `405` or `5xx`, it polls again after a pause (0.5 s, doubling up to 10 s) and hands the same results in again. On `409` it logs the protocol mismatch and stops the channel for the run.

Unknown JSON fields are ignored on both sides.

### Delivery and idempotency

Every command has an `id` (at most 64 characters, ACPitwall uses UUIDs). ACPitwall keeps a command until it has its result and delivers it again if the result does not come within a few seconds (a poll answer that got lost). AssettoServer remembers the results of the last 512 ids and answers a repeated id with the first result instead of running it again. ACPitwall ignores results for ids it does not know (any more). A command whose caller gave up (ACPitwall's timeout) is not delivered any more, but may still run if it was delivered already.

### Addressing

Every command but `broadcast` and the session commands (`next_session`, `restart_session`, `set_session`; they ignore `carId` and `guid`) names the car by its session car id (`carId`, the index in the entry list, as in the UDP plugin protocol) and the SteamID64 of the driver ACPitwall means (`guid`, a string). AssettoServer refuses the command if the car does not exist (`invalid_car`), nobody drives it (`not_connected`) or someone else drives it (`stale_car`), also when the driver changes while the command runs.

### Commands

| type | fields | effect |
| --- | --- | --- |
| `pit` | `message` (optional) | Teleports the car to the pits (the session is sent to the client again, as the admin command `/pit`) and tells the driver (`message`, default "You have been sent to the pits."). |
| `disqualify` | `reason`, `message` (both optional), `kick` | Disqualification without the client app: the driver is told (`message`, default "You are disqualified: <reason>"); with `kick` the driver is then kicked; otherwise the car is sent to the pits and its collisions are switched off (only with a minimum CSP version of 0.2.8 or newer, else they stay on and `detail` says so). The result file gets the disqualification from ACPitwall's `/finish` answer, not from this command. |
| `ballast` | `ballastKg` (0 to 1000), `restrictor` (0 to 400), at least one | Sets ballast and/or restrictor live (as `/ballast` and `/restrictor`). |
| `message` | `message` (1 to 255 characters) | Chat message to the driver. |
| `broadcast` | `message` (1 to 255 characters), no car | Chat message to everybody. |
| `collisions` | `collisions` (`true` on, `false` off) | Switches the car's collisions for the reason `Steward` (independent of `/noclip`, car resets and connection ghosting; collisions are on only while no reason is active). Needs a minimum CSP version of 0.2.8 (`unsupported` otherwise). The reason is cleared when the driver leaves. |
| `kick` | `reason` (optional) | Kicks the driver. |
| `ban` | `reason` (optional) | Bans the driver (blacklist, as `/ban`). |
| `app_message` | `payload` | Message to the Steward app of the car, only while the app messages are on ("App messages" below). |
| `save_replay` | `replayId`, `carId`, `beforeMs`, `afterMs`, `atMs`, `names`; no `guid` | Saves a replay of the window [`atMs` - `beforeMs`, `atMs` + `afterMs`) to `<OutputDirectory>/replay_<yyyyMMddTHHmmss>_<carId>_<replayId>.acreplay.zip`, only with the ReplayPlugin loaded (otherwise it is not in `capabilities` and answers `unsupported`). See "Replays" below. |
| `next_session` | no car | Moves on to the next session (as the admin command `/next_session`). On the last session without `LOOP_MODE` no session follows: unlike `/next_session` the command changes nothing and the server keeps running (`failed`, `detail` says so). |
| `restart_session` | no car | Restarts the session (as `/restart_session`). |
| `set_session` | `sessionIndex` (index of the session in the configuration), no car | Switches to that session. |

The session commands are refused with `failed` (nothing changed) while a client is still loading or the result of the session is being finalized. A repeated id is answered with the first result, so a `next_session` delivered again never skips a session.

### Results

`{"id": ..., "ok": true|false, "error": ..., "detail": ...}`; `detail` is English text for logs. Errors:

| error | meaning |
| --- | --- |
| `invalid` | malformed command (no id, missing or out of range values, a guid that is no SteamID64) |
| `unknown_type` | this build does not know the type |
| `invalid_car` | no car with that id |
| `not_connected` | nobody drives the car |
| `stale_car` | someone else drives the car |
| `unsupported` | the server cannot do it (collisions need CSP 0.2.8) |
| `failed` | the command failed while it ran |
| `busy` | `app_message` only: the client's outgoing queue has no room for the frames now (a slow connection); nothing was sent, the client stays connected. Treat it like a failed send. |

## Server events

AssettoServer sees things acServer's UDP plugin protocol does not report. It hands them to ACPitwall's Steward with `POST /events`, but only the kinds ACPitwall asks for, so neither side needs a new protocol version.

### Negotiation

Every poll of the command channel carries two more lists:

```json
POST /commands
{"results": [], "capabilities": [...],
 "eventCapabilities": ["tyre_compound", "mandatory_pit", "jump_start", "sector_split", "car_reset", "pit_teleport", "collision", "drs_crossing", "wrong_way", "jump", "connection_quality", "incident", "car_states"],
 "events": ["tyre_compound", "jump_start"]}
```

`eventCapabilities` are the kinds this build reports, `events` the kinds it reports now (the last `events` ACPitwall named, empty at first). A `200` answer whose `events` field is present sets the kinds (only those in `eventCapabilities` count; an empty list stops them); a `204` or an answer without `events` keeps them. ACPitwall answers at once (`200`, maybe without commands) when the kinds it wants, narrowed to `eventCapabilities`, differ from `events`, so the first poll of a run sets them. An older ACPitwall never names any kind; an older AssettoServer sends neither list and is never asked for events. If ACPitwall answers `POST /events` with a protocol mismatch (`409`), the events are off for the run: `eventCapabilities` and `events` are empty from then on and an answer naming kinds changes nothing.

### POST /events

```json
POST /events
{"events": [{"kind": "tyre_compound", "carId": 3, "guid": "76561198000000001", "session": 2, "sessionIndex": 1,
             "serverTimeMs": 912345, "wallTimeMs": 1733670000000, "compound": "SM"}],
 "dropped": 0}
```

Same headers as the other requests. ACPitwall answers `204` (also for events it ignores: unknown kinds, other sessions, cars without that driver), `400`/`413` for a body it cannot read, `401` and `409` as above.

Every event has `kind`, `carId` (session car id), `guid` (SteamID64 of the driver, a string), `session` (the session number of `POST /finish`: ACPitwall drops events of another session), `sessionIndex` (index of the session in the configuration), `serverTimeMs` (milliseconds since the server started, monotonic) and `wallTimeMs` (Unix milliseconds). Events of cars without a connected driver are not sent. A number field the client sent as NaN or infinity (JSON has neither) is left out, as if unknown.

| kind | payload | when |
| --- | --- | --- |
| `tyre_compound` | `compound` (the tyre's short name as the game sends it) | the client changed its compound (also the first report after loading in). Fresh tyres of the same compound are not visible to the server. |
| `mandatory_pit` | `mandatoryPit` (`true`: still to do, `false`: done) | the client reports the state of the game's mandatory pit stop (`PIT_WINDOW_START`/`END`) |
| `jump_start` | none | the client reports a jump start penalty |
| `sector_split` | `splitIndex`, `splitTimeMs`, `cuts` | the client completed a sector |
| `car_reset` | `reason` (`reset`), `x`/`y`/`z` (where the car was) | the car was reset on track (CSP reset request or `/reset`) |
| `pit_teleport` | `reason` (`admin`, `steward`, `fall`, `session_request`, `plugin`), `x`/`y`/`z` (where the car was) | the server sent the car the session again, which puts it into its pit box (`/pit`, ACPitwall's `pit`/`disqualify`, a fall through the world, a client in another session type, a plugin) |
| `collision` | `otherCarId` (absent: the environment), `speedKmh`, `x`/`y`/`z` | a collision the client reported |
| `drs_crossing` | `zone` (index of the zone in `drs_zones.ini`), `detection` (its detection point), `aheadCarId` and `gapMs` (both absent: no car crossed it within 60 s before) | the car crossed the detection point of a DRS zone; `serverTimeMs` is the moment of the crossing (see Positions) |
| `wrong_way` | `durationMs`, `speedKmh`, `spline`, `x`/`y`/`z` | the car drove backwards along the track for some seconds (once per episode) |
| `jump` | `x`/`y`/`z` (where it was), `toX`/`toY`/`toZ` (where it landed), `speedKmh` (before), `speedAfterKmh`, `stepMs`, `landing` (`pits`, `track`, `unknown`) | the car moved between two position updates far more than it can have driven |
| `incident` | `otherCarId`, `speedKmh`, `x`/`y`/`z` (of the first collision), `fromMs`, `toMs`, `contacts`, `cars`, `nearby` (see Incidents) | a clip of the movement of the cars involved in a collision and of those within 300 m, 5 s before the first collision to 8 s after the latest (at most 10 s after the first); `carId`/`guid` are the car that reported the first collision, `serverTimeMs` when the server received that report |
| `app_message` | `payload` (the app's message) | a message of the driver's Steward app, only while the app messages are on ("App messages" below) |
| `replay_saved` | `replayId`, `ok`, `file`, `size`, `error`, `startMs`, `endMs` | a replay requested with `save_replay` was written or failed, only with the ReplayPlugin loaded ("Replays" below) |
| `connection_quality` | `reason` (`period`, `ghost_started`, `ghost_ended`), `intervalMs`, `pingMs`, `pingSamples`, `pingMaxMs`, `jitterMs`, `clockOffsetMs`, `clockOffsetChangeMs`, `updatesPerSec`, `staleUpdates`, `gapMaxMs`, `ghostPhases`, `ghostMs`, `ghosted` | every 10 s per driver, and when a ghost phase of the driver starts or ends (see Connection quality) |

`car_states` is negotiated like these kinds but is no event: it never comes in `POST /events` ("Car states" below).

### Replays

`save_replay` (with the ReplayPlugin; the plugin registers an `IStewardReplaySaver`, the core never references it) names the car the camera follows in `carId` (0 to the number of cars; the car need not be driven, `guid` is not used), `replayId` (32 lowercase hexadecimal characters, `invalid` otherwise), the window with `beforeMs` and `afterMs` (both above 0, together at most `ReplayDurationSeconds` of the plugin) around `atMs` (server time in ms as in the events, `null`: now; at most 10 s in the future; a start before server time 0 is clamped to 0) and `names`, an object car id (string) -> short name (at most 32 printable characters, at most one entry per car, `invalid` otherwise; an empty name is ignored).

```json
{"id": "...", "type": "save_replay", "replayId": "0123456789abcdef0123456789abcdef", "carId": 3,
 "beforeMs": 15000, "afterMs": 10000, "atMs": 912345, "names": {"0": "Markus W.", "3": "Max M."}}
```

AssettoServer answers at once and never holds the command channel: `ok` means queued. Errors: `invalid` (also: the `replayId` is in use by a queued replay or a file), `unsupported` (no replay plugin), `failed` (the start of the window is no longer in the replay buffer), `busy` (10 replays already wait). The replay is written once server time reached `atMs` + `afterMs` and the last position updates had 250 ms to arrive; the segments of the buffer are kept until then. Frame n of the file is the server time `startMs` + n × the interval of the header, every car at its place at that time (calculated from the sample times of its position updates, see Positions); only where the buffer begins more than 1 s after `startMs` (a window clamped at the server start) the file begins with the buffer. The file name has the `replayId` as suffix; the plugin's `MaxSavedReplays` ignores such files, ACPitwall manages them. In the header the driver name of car i is `names[i]` if given, else the client's name shortened to "Markus W." (the last word cut to its initial, as ACPitwall does; one word stays) of the driver in the slot at the end of the window, `-` for an empty slot; all names are folded to ASCII (the writer counts characters, not bytes). `/replay` of an admin uses the fallback names, with `DefaultSaveSeconds` (default 30) as its default length.

The event `replay_saved` (only while asked for, offered in `eventCapabilities` only with the plugin) follows when the file is written or the save failed: `{"kind": "replay_saved", "carId": 3, "guid": "7656...", "session": 2, "sessionIndex": 1, "serverTimeMs": ..., "wallTimeMs": ..., "replayId": "...", "ok": true, "file": "replay_20261214T120000_3_<replayId>.acreplay.zip", "size": 1234567, "startMs": 897345, "endMs": 922345}`, on failure `ok: false`, `error` (English text) and no `file`/`size`. `carId` is the camera car, `guid` its driver at that moment (`"0"` if nobody drives it), `session`/`sessionIndex` those at that moment: the event belongs to the `replayId`, not to the session, and is sent even if the driver left. `startMs`/`endMs` are the saved window in server time.

### Positions

`drs_crossing`, `wrong_way` and `jump` come from the position updates of the cars at the full client rate (`StewardPositionTracker`), which acServer's UDP plugin protocol only hands out throttled to its real time position interval. They are evaluated only while ACPitwall asks for at least one of them, with per car state in arrays sized at the start (an update allocates nothing; about 150 ns per update with every check on, `StewardPositionTrackerTests.BenchmarkAnUpdateAllocatesNothingAndIsCheap`). Times are the sample times of the client mapped to the server clock (the position update's timestamp plus the car's clock offset), so network jitter does not distort them.

- **DRS crossings**: the detection points of the zones AssettoServer loaded from the track's `drs_zones.ini` (none with `EnableGlobalDrs`). ACPitwall replaces that file for events without DRS by one with a tiny zone (shorter than 0.001 of a lap), which is skipped, so such a run reports no crossings. The time of a crossing is interpolated linearly between the two updates around it; the gap is the time since the latest earlier crossing of the same point by any other car (lapped cars included) within 60 s. A crossing is sent 300 ms after it happened, so a car ahead whose update about the same moment arrived a little later still counts. No crossing is taken from a step that cannot be trusted: one longer than 3 s, a spline step of more than 0.1 laps, a step backwards in time, and a jump.
- **Wrong way**: the spline position going down while the car is faster than 20 km/h, for 3 s in total; one event per episode, a new one after 3 s of driving forwards. A spin (a moment backwards) or reversing slowly is no wrong way.
- **Jumps**: a step whose horizontal distance is longer than 1.5 times what the car can have driven at the faster of both speeds plus 15 m (steps over 3 s are not judged). `landing` says where it ended: the server learns the pit box of each car where it stands still within 10 s after it was put there (joining outside a race, a new practice or qualifying session, every teleport to the pits); within 12 m of the car's own box it is `pits`, elsewhere `track`; with its own box unknown, within 25 m of another car's box `pits`, else `unknown`. A reset or a teleport to the pits AssettoServer did itself is also reported as `car_reset` or `pit_teleport`; both describe the same move.

The pit lane is not evaluated: the server does not know where it is. The game knows it from the track's 3D model (the pit lane surfaces), which AssettoServer does not load, and the AI line `pit_lane.ai` only describes a line through the pit lane, not where it starts and ends next to the track; pit lane speeding stays a matter of the client app.

### Connection quality

`connection_quality` tells the stewards how good a driver's connection was, so they can see why a car ghosted or warped (`StewardConnectionQualityTracker`). It reuses what the server measures anyway: the ping samples of the clock sync, the position updates and the ones dropped as stale (out of order), and the ghost phases of connection ghosting. Position updates and ping samples are only counted while ACPitwall asks for the kind (per car counters in arrays sized at the start: an update allocates nothing).

A driver is reported from its first position update on (not while loading), every 10 s counted from then, so the reports of the cars are spread out; also when it sends nothing any more, which is the interesting case. A ghost phase that starts or ends reports at once (`reason`), but never sooner than 2 s after the car's previous report; `intervalMs` is then shorter. A new driver, a new session and ACPitwall asking for the kind start a new interval. When the driver leaves, its last interval is not reported. `serverTimeMs` is the end of the interval.

| field | meaning |
| --- | --- |
| `intervalMs` | length of the interval (10000, shorter for a ghost report) |
| `pingMs` | the ping now: median round trip time of the last ping samples (16 by default), as the server uses it; absent before the first sample |
| `pingSamples` | ping samples in the interval (one every ping interval, 1 s by default; none: the client answered no ping) |
| `pingMaxMs`, `jitterMs` | the highest round trip time of a sample in the interval and the mean change between consecutive samples (the first against the last sample of the previous interval); absent without samples |
| `clockOffsetMs` | the clock offset now (server time minus client time, ms; arbitrary in itself, it depends on when the client started) |
| `clockOffsetChangeMs` | how much the clock offset changed since the previous report (a jump of the client's clock); absent in the first report of a driver and of a session |
| `updatesPerSec` | position updates the server accepted per second in the interval (one decimal; the client sends at most `CLIENT_SEND_INTERVAL_HZ`) |
| `staleUpdates` | position updates dropped in the interval because a newer one had arrived (reordered UDP packets) |
| `gapMaxMs` | the longest time without an accepted position update that ended in the interval or still runs at its end, measured from the update before it (which may lie in an earlier interval or session) |
| `ghostPhases`, `ghostMs` | the ghost phases of the driver (SteamID) in the session and their total length up to now, also over a reconnect; includes phases connection ghosting does not count towards `MaxGhostEventsPerSession` because most players had a bad connection at the same time; a phase running at a session change goes on, counted from the session start, not as a new phase |
| `ghosted` | whether the car is a ghost now |

Per interval: `pingSamples`, `pingMaxMs`, `jitterMs`, `updatesPerSec`, `staleUpdates`, `gapMaxMs`, `clockOffsetChangeMs`. Now: `pingMs`, `clockOffsetMs`, `ghosted`. Cumulative in the session: `ghostPhases`, `ghostMs`. The three ghost fields are absent while connection ghosting is off.

### Incidents

`incident` gives the Steward the movement of the cars around a collision, so it can replay it in 2D and judge who caused it and who had to avoid it (`StewardIncidentRecorder`). Only while ACPitwall asks for `incident` AssettoServer keeps the last 16 s of the accepted position updates (the ones the server applies, never a stale or reordered one) of every car with a connected driver in a ring buffer per car; otherwise nothing is recorded and an update costs one check. Sample times are those of the position updates mapped to the server clock (see Positions).

- **Opening**: a `collision` report of a client opens an incident with the reporting car and the other car (none for the environment; a car without a connected driver is listed in `contacts`, but not recorded). The clip begins 5 s before that first collision and ends 8 s after the latest one, at most 10 s after the first: it spans at most 15 s. The event is sent 0.5 s after that end, when the last updates have arrived, so 8.5 to 10.5 s after the first collision (at once when the session changes); a `save_replay` for it needs a `ReplayDurationSeconds` that covers this delay too.
- **Joining**: a collision at most 5 s after the first one of an open incident in which one of its two cars is involved (repeated contacts, a pile-up) goes into that incident and moves its end; one connecting two such incidents merges them into the older one. So every collision has at least 5 s of aftermath, one within 2 s of the first (or the only one) 8 s.
- **Parallel incidents**: any later collision opens an incident of its own, and the older ones of its cars run on unchanged: a car can be in several open incidents, and they never affect each other. Clips of a car can therefore overlap. A collision is listed only in the incident it belongs to. The report of the other client of the same contact goes where the first report went, also when it comes after the 5 s: it is the first one the other way round (`carId` and `otherCarId` swapped) within 500 ms, and each report has one counterpart.
- **Surrounding cars**: every collision of an incident adds the cars with a connected driver whose latest position is within 300 m (horizontally) of an involved car at that moment, with their movement over the whole window. They are in `nearby`, not in `cars`, the nearest first (by their least distance at a collision). One that collides with an involved car in time to join the incident becomes an involved one; one that hits something else has an incident of its own. A driver is never in both fields of a clip.
- **Drivers**: `cars` and `nearby` name the driver at the time of the collision. A driver who leaves (or a car that changes hands) before the clip ends has `left: true` and samples up to then, in every open incident; the next driver's samples are never mixed in. A new driver of the car who collides again within the incident is another entry with the same `carId`. Unlike other events an incident is sent when a driver of it is gone.
- **Sessions**: a new session closes the open incidents at once (their clip ends there) and they are sent with the `session` and `sessionIndex` of the first collision; the histories are dropped (the game places the cars again).
- **Limits**: at most 64 open incidents, per incident 16 entries in `cars` (a car without room is in `nearby`), 40 in `nearby` (the nearest) and 64 in `contacts`; a car opens at most 3 incidents at once and one more every 5 s (a token bucket of its own per car that a reconnect does not refill, separate from the one of the client-caused kinds; joining an open incident is free). A driver opens at most one per 5 s anyway, so the bucket only stops a client that reconnects. What is over a limit is not recorded. An incident no longer wanted is dropped.
- **Rate**: samples closer together than 0.75 of the configured send interval (`CLIENT_SEND_INTERVAL_HZ`, taken as at most 60 Hz) are skipped, so a client that sends faster than configured cannot shorten its history; a sample more than 2 s older than the car's latest is a clock jump: the car's history starts again (its part of the open incidents ends there, `left: true`). Teleports and resets inside a clip stay as they came (`jump`, `car_reset` and `pit_teleport` report them).
- **Memory**: fixed, allocated when `incident` is first asked for, an update allocates nothing (about 100 ns, `StewardIncidentRecorderTests.BenchmarkAnUpdateAllocatesNothingAndIsCheap`). Samples are only kept in one ring per car, of ceil(16000 ms / spacing) + 1 samples of 40 bytes (641 at 30 Hz, 26 KB; 1281 at 60 Hz, 51 KB); an incident is 5.3 KB of metadata (64: 0.34 MB) and its samples are copied from the rings when it closes. In all 1.0 MB for 24 cars at 30 Hz, 2.0 MB for 64 cars at 30 Hz, at worst 13.4 MB for 255 cars at 60 Hz.

Payload (times in ms relative to `serverTimeMs`, the first collision):

```json
{"kind": "incident", "carId": 3, "guid": "76561198000000003", "session": 2, "sessionIndex": 1,
 "serverTimeMs": 912345, "wallTimeMs": 1733670000000, "otherCarId": 5, "speedKmh": 42.3, "x": 101.5, "y": 2.1, "z": -340.2,
 "fromMs": -5000, "toMs": 8400,
 "contacts": [[0, 3, 5, 42.3, 101.5, 2.1, -340.2], [400, 5, 3, 40.1, 101.9, 2.1, -341.0]],
 "cars": [{"carId": 3, "guid": "76561198000000003", "samples": [[-5000, 80.12, 2.1, -250.3, 0.4, 0, -18.1, -1.571, 0.41234], ...]},
          {"carId": 5, "guid": "76561198000000005", "samples": [...], "left": true}],
 "nearby": [{"carId": 8, "guid": "76561198000000008", "samples": [[-5000, 60.4, 2.1, -201.7, 0.2, 0, -18.4, -1.57, 0.40127], [-4900, ...], ...]}]}
```

| field | meaning |
| --- | --- |
| `fromMs`, `toMs` | the clip window: `fromMs` is -5000, `toMs` the end (8 s after the latest collision, at most 10000; earlier at a session change) |
| `contacts` | the collisions in time order, each `[t, carId, otherCarId, speedKmh, x, y, z]`: when the server received the report, the reporting car, the other car (`null`: the environment), the relative speed, where |
| `cars` | the involved cars: `carId`, `guid` (the driver at the time of the collision), `samples`, `left` (only when `true`) |
| `nearby` | the surrounding cars, nearest first (empty: none), entries like those of `cars` with samples at about 10 Hz |
| `samples` | oldest first, each `[t, x, y, z, vx, vy, vz, heading, spline]`: sample time, world position (m, 0.01), velocity (m/s, 0.1), heading (the yaw of the update's rotation in radians, wrapped into -pi..pi, 0.001), normalised spline position (0.00001). A car's history may be shorter than 5 s (it joined or the incidents were asked for later). |

A value that is not finite or out of range (a position beyond 100 km, a speed beyond 1000 m/s, a spline position outside 0..1) is `null`. A car in `cars` has at most 400 samples (more are thinned evenly, keeping the first and the last: a clip of 13 s from a send rate above 30 Hz, the longest one of 15 s from above 26 Hz; the samples of a steady sender stay at most 75 ms apart), one in `nearby` one per 100 ms.

A clip has at most 6800 samples in all, so the largest event fits into one batch of 512 KiB whatever the numbers are (74 bytes is the longest sample): with more, first the cars in `nearby` are thinned further, down to 75 samples (5 Hz over 15 s), then those in `cars`. No car is left out. Two or three involved cars always keep 400 samples each, with 40 cars around them at 10 Hz (with a 15 s clip of 3 involved cars 9 Hz); the extreme of 16 involved and 40 surrounding cars has 237 samples (16 Hz) and 75 (5 Hz) and is 504 KB of JSON (`StewardIncidentRecorderTests.TheWorstCaseIncidentFitsIntoABatch`). A 2-car incident at 30 Hz is about 47 KB plus about 8 KB per surrounding car, so about 360 KB with 40.

### Delivery

The events are queued without ever blocking the game loop: at most 1024 wait, of them at most 64 `incident` (as many as can be open when a session changes); when the queue is full (or with a 65th incident) the oldest (incident) is dropped and counted, and `dropped` of the next batch tells ACPitwall how many it missed. The sender waits for an event, collects for 100 ms and sends up to 64 at once, in a body of at most 512 KiB (more events wait for the next batch). The JSON escapes only what JSON requires (quote, backslash, control characters), not `&`, `+`, `<`, `>`, `'` or `` ` ``. A batch that fails (network error, `401`, `404`, `405`, `5xx`) is sent again after a pause (0.5 s, doubling up to 10 s) while new events keep queueing; a `413` sends the same events again in batches of half the size (a single event that is still too large is dropped); a `400` drops the batch; `409` stops the events for the run. `dropped` counts every event lost since the last batch ACPitwall took: dropped by the full queue, in a batch answered `400` or `413`, or one that could not be written as JSON.

The kinds a client causes by what it sends (`tyre_compound`, `mandatory_pit`, `jump_start`, `sector_split`, `collision` and the `pit_teleport` with `session_request`) are limited per car, so one client cannot push the events of other cars out of the queue: a token bucket of 32 events, refilled by 4 per second; `tyre_compound` and `mandatory_pit` only when the value changes within the bridge session (the first report of a driver and of a new session always goes); a `pit_teleport` with `session_request` at most every 5 s; `incident` has its own limit (see Incidents). What is over the limit is not sent and not counted in `dropped` (debug log only). `connection_quality` is limited by its timing: one event per driver every 10 s (64 drivers: 6.4 per second), at most one every 2 s while its ghost phases come and go. Delivery is at least once in order; ACPitwall treats a repeated event like a new one only where that is harmless (a compound change to the same compound is no change).

## Car states

For the 3D live view AssettoServer sends the position updates of the cars themselves. ACPitwall asks for them with `car_states` in `events` like for a server event (see Negotiation) and should do so only while somebody watches. While it does not ask, an update costs one check, nothing is kept and the sender sleeps.

```
POST /positions
Content-Type: application/octet-stream
```

Same address and headers as the other requests; one body is one batch. A batch goes out about every 100 ms, none without a sample, one request at a time. ACPitwall answers `204`, `400`/`413` for a body it cannot read, `401` and `409` as above. Nothing is sent twice, since old positions are worthless: a batch that fails or gets no answer within 2 s is lost, and the pause before the next one doubles up to 5 s until one gets through. Meanwhile at most 1024 samples wait (the oldest go first), and those older than 1 s are not sent any more. After a `409` the car states are off for the run (`car_states` is no longer in `eventCapabilities`); the server events are not affected.

### Batch, version 1

Little endian, no padding: a header of 24 bytes, then `count` entries of 44 bytes. f16 is an IEEE 754 half.

| offset | type | header |
| --- | --- | --- |
| 0 | u8 | version, 1 |
| 1 | u8 | reserved, 0 |
| 2 | u16 | `count`, 1 to 1024 |
| 4 | u32 | session number (that of `POST /finish`); a batch holds samples of one session only |
| 8 | i64 | server time (ms) when the batch was made |
| 16 | i64 | wall time (Unix ms) of the same moment |

| offset | type | entry |
| --- | --- | --- |
| 0 | u8 | session car id |
| 1 | u8 | flags: bit 0 brake lights, bit 1 headlights (also when the server forces them on); the rest 0 |
| 2 | u16 | motion id (see below) |
| 4 | i16 | sample time minus the server time of the header (ms), so normally negative |
| 6 | f32 x3 | world position (m) |
| 18 | f16 x3 | rotation as the client sends it (rad): heading, pitch, roll. With heading h the car looks along (-sin h, cos h) in x and z. The range is not normalised |
| 24 | f16 x3 | world velocity (m/s) |
| 30 | u8 x4 | angular speed of the wheels front left, front right, rear left, rear right, as in the protocol: with v = value - 100 it is sign(v) × (10^(abs(v) / 20) - 1) rad/s |
| 34 | u8 | steering wheel, degrees + 127, right positive |
| 35 | u8 | gear: 0 reverse, 1 neutral, 2 first |
| 36 | u8 | gas, 0 to 255 |
| 37 | u8 | reserved, 0 |
| 38 | u16 | engine rpm |
| 40 | f32 | normalised spline position |

- **Samples** are accepted position updates of a client, never calculated ones, in rising order of time per car (samples of different cars are not in order). A car that stops sending has no samples. The sample time is that of the client mapped to the server clock (see Positions); one more than 2 s old counts for its arrival, as in the replays.
- **Rate**: on average at most 20 per second and car. The next sample is due 50 ms after the last one was due, so of a client at 25 Hz four of five go out and the steps are uneven (at 30 Hz about 33 and 67 ms). After a pause one extra sample can follow, so a second can hold 21. A client that sends slower than 20 Hz has all its updates in it.
- **Cars**: those with a connected driver. No AI traffic, no spectator slot (the server passes nothing of it on).
- **Motion id**: two samples of a car with the same id belong to one uninterrupted drive; never interpolate between different ids. It changes when the car moved farther than it can have driven (a teleport, a reset; the same rule as in the replays), when the driver leaves, at a new session, when the client's clock jumps back and when ACPitwall asks for the states again. It does not change for a mere gap in the samples. Ids are unique per run (until they wrap after 65536), not per car.
- **Session change**: right after it a sample can still show the old place with the new session number, until the client has loaded the session; its motion id changes when the car is put to its new place. Samples of the old session that still wait are dropped.
- A sample with a value that is not finite (also only as f16) is left out, and so is a car at x = z = 0, which has not sent a real position yet.

20 cars take about 17.8 KB per second. A sample costs about 100 ns and allocates nothing (`StewardCarStateTests.BenchmarkAnUpdateAllocatesNothingAndIsCheap`).

## App messages

ACPitwall's Steward app (a CSP online script) normally talks to ACPitwall over HTTP and proves which car it runs in with a nonce ACPitwall sends through the private chat. AssettoServer knows which connection sends a CSP online event, so it can carry the app's messages instead: ACPitwall gets every message with the car and the SteamID of the session, never with anything the app claims, and the app needs no nonce.

The app messages are on only while the bridge is enabled and `EnableClientMessages` is on (CSP sends online events directly only then). Only then AssettoServer registers the online event and lists `app_message` in `capabilities` and `eventCapabilities`, so ACPitwall may use it; an older build lists neither and the app stays on HTTP.

### The online event

```lua
ac.OnlineEvent({ ac.StructItem.key('ACPitwall_steward'), frame = ac.StructItem.string(1000) }, callback)
```

One string field (structure `char frame[1000];//ACPitwall_steward`, packet type `0x34C2128F`), the same in both directions; a message from AssettoServer has no sender car. A message is printable ASCII (0x20 to 0x7E) and is split into frames `<msg>.<part>.<parts>:<data>` (decimal; `msg` the sender's message number 0 to 65535, `part` 0 to `parts` - 1, `parts` 1 to 255, at most 960 characters of the message per frame). The app sends without `target` (a registered online event never reaches other clients). AssettoServer does not read the messages: their content is ACPitwall's and the app's (`internal/steward/appchannel.go` of ACPitwall).

### App to ACPitwall: server event `app_message`

AssettoServer puts the frames of a car together (one message at a time per car, in order; a frame that does not continue the message drops it) and hands a complete message to ACPitwall as a server event of the kind `app_message` (only while ACPitwall asks for it, like every server event) with the field `payload`. `carId` and `guid` are those of the connection that sent it. Limits per car: messages up to 16384 characters, at most 64 frames at once and 16 more per second (a token bucket); refused frames are dropped and only counted (debug log). The state of a car is forgotten when its driver leaves.

### ACPitwall to app: command `app_message`

`{"id": "...", "type": "app_message", "carId": 3, "guid": "76561198000000001", "payload": "..."}` sends `payload` (1 to 65536 printable ASCII characters, else `invalid`) to the app of the car, addressed and checked like every command (`not_connected`, `stale_car`). The frames go in order over TCP; the result says that they were queued, not that an app read them. The client's outgoing TCP queue holds 256 packets and a client whose queue overflows is disconnected, so the frames of a message are queued only while the queue then holds at most 128 packets (the largest message, 69 frames, always fits into an idle queue); otherwise nothing is sent and the result is `busy`.

## UDP plugin protocol: batched car updates

Besides the bridge, the fork extends acServer's UDP plugin protocol (`UdpPluginServer`) by one opt-in packet pair, so the per-car `CarUpdate` (0x35) datagrams of each real time position interval can go out as a few datagrams. The original protocol stays the default; a plugin that never asks keeps getting one `CarUpdate` per car.

- Plugin to server `EnableCarUpdateBatch` (0xE0): `u8 version`. `1` sends batches, `0` goes back to one `CarUpdate` per car; other versions (and a packet without version) are ignored (debug log). The setting belongs to the plugin target of the server and holds until the plugin changes it or the server restarts; a change is logged at Information. A build without the extension ignores 0xE0 and keeps sending `CarUpdate`.
- Server to plugin `CarUpdateBatch` (0x5A): `u8 type, u8 count`, then `count` entries, each exactly the body of a `CarUpdate` without its type byte, same encoding (little-endian): `u8 carId, f32 posX, posY, posZ, f32 velX, velY, velZ, u8 gear, u16 engineRpm, f32 normalizedSplinePosition` (32 bytes). At most 31 entries per datagram (2 + 31 × 32 = 994 bytes, below the 1024 bytes a receiver reads), so 50 cars give two datagrams. Same cars (those that sent their first update) and the same interval as `CarUpdate`; with no such car nothing is sent.

## Extending

New features of protocol 2 must not break either side:

- A new command type: AssettoServer lists it in `capabilities`; ACPitwall only sends types the build lists. An older build answers an unlisted type with `unknown_type`.
- New fields: optional, ignored by the older side.
- A new server event kind: AssettoServer lists it in `eventCapabilities`; ACPitwall asks for it only if the build lists it.

Only an incompatible change (a changed meaning of an existing field or answer) needs protocol 3, and with it a new `Protocol` constant, carrier image and ACPitwall release.
