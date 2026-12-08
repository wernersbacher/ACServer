# ACPitwall bridge, protocol 2

The bridge connects AssettoServer to the ACPitwall instance that started it. Protocol 2 has three parts:

- `POST /finish`: at the end of a session AssettoServer asks for the Steward's decisions (penalties, lap decisions) before it writes the result (unchanged from protocol 1).
- `POST /commands`: the command channel. AssettoServer polls ACPitwall for live commands and hands in their results.
- `POST /events`: server events (tyre compound changes, mandatory pit stops, jump starts, sector splits, car resets, teleports to the pits, collisions, and what AssettoServer finds in the position updates: DRS detection crossings, driving the wrong way, jumps), only the kinds ACPitwall asks for over the command channel.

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

Every request carries `Authorization: Bearer <token>` and `X-ACPitwall-Steward-Protocol: 2`. ACPitwall answers a wrong token with 401 and another protocol with 409 (`{"error":"steward protocol mismatch","protocol":2}`).

## Command channel

AssettoServer sends

```json
POST /commands
{
  "results": [{"id": "6f1c...", "ok": true, "detail": "sent to the pits, collisions off"},
              {"id": "a2e0...", "ok": false, "error": "stale_car", "detail": "car 3 is driven by someone else"}],
  "capabilities": ["pit", "disqualify", "ballast", "message", "broadcast", "collisions", "kick", "ban"]
}
```

`results` are the results of the commands it ran since the last poll (empty at first), `capabilities` the command types this build runs. ACPitwall holds the request open for up to 20 seconds. As soon as it has commands it answers `200` with

```json
{"commands": [{"id": "6f1c...", "type": "pit", "carId": 3, "guid": "76561198000000001"}], "events": ["tyre_compound"]}
```

or `204` when the wait ended without one. AssettoServer runs the commands one after another and polls again at once with their results. It times a poll out after 35 seconds. On a network error or a 5xx answer it polls again after a pause (0.5 s, doubling up to 10 s) and hands the same results in again. On 409 it logs the protocol mismatch, on 401, 404 or 405 the refusal, and stops the channel for the run (`/finish` stays as it is).

Unknown JSON fields are ignored on both sides.

### Delivery and idempotency

Every command has an `id` (at most 64 characters, ACPitwall uses UUIDs). ACPitwall keeps a command until it has its result and delivers it again if the result does not come within a few seconds (a poll answer that got lost). AssettoServer remembers the results of the last 512 ids and answers a repeated id with the first result instead of running it again. ACPitwall ignores results for ids it does not know (any more). A command whose caller gave up (ACPitwall's timeout) is not delivered any more, but may still run if it was delivered already.

### Addressing

Every command but `broadcast` names the car by its session car id (`carId`, the index in the entry list, as in the UDP plugin protocol) and the SteamID64 of the driver ACPitwall means (`guid`, a string). AssettoServer refuses the command if the car does not exist (`invalid_car`), nobody drives it (`not_connected`) or someone else drives it (`stale_car`), also when the driver changes while the command runs.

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
 "eventCapabilities": ["tyre_compound", "mandatory_pit", "jump_start", "sector_split", "car_reset", "pit_teleport", "collision", "drs_crossing", "wrong_way", "jump"],
 "events": ["tyre_compound", "jump_start"]}
```

`eventCapabilities` are the kinds this build reports, `events` the kinds it reports now (the last `events` ACPitwall named, empty at first). A `200` answer whose `events` field is present sets the kinds (only those in `eventCapabilities` count; an empty list stops them); a `204` or an answer without `events` keeps them. ACPitwall answers at once (`200`, maybe without commands) when the kinds it wants, narrowed to `eventCapabilities`, differ from `events`, so the first poll of a run sets them. An older ACPitwall never names any kind; an older AssettoServer sends neither list and is never asked for events. Once ACPitwall refused `POST /events` (`401`, `404`, `405`, `409`), the events are off for the run: `eventCapabilities` and `events` are empty from then on and an answer naming kinds changes nothing.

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
| `app_message` | `payload` (the app's message) | a message of the driver's Steward app, only while the app messages are on ("App messages" below) |

### Positions

`drs_crossing`, `wrong_way` and `jump` come from the position updates of the cars at the full client rate (`StewardPositionTracker`), which acServer's UDP plugin protocol only hands out throttled to its real time position interval. They are evaluated only while ACPitwall asks for at least one of them, with per car state in arrays sized at the start (an update allocates nothing; about 150 ns per update with every check on, `StewardPositionTrackerTests.BenchmarkAnUpdateAllocatesNothingAndIsCheap`). Times are the sample times of the client mapped to the server clock (the position update's timestamp plus the car's clock offset), so network jitter does not distort them.

- **DRS crossings**: the detection points of the zones AssettoServer loaded from the track's `drs_zones.ini` (none with `EnableGlobalDrs`). ACPitwall replaces that file for events without DRS by one with a tiny zone (shorter than 0.001 of a lap), which is skipped, so such a run reports no crossings. The time of a crossing is interpolated linearly between the two updates around it; the gap is the time since the latest earlier crossing of the same point by any other car (lapped cars included) within 60 s. A crossing is sent 300 ms after it happened, so a car ahead whose update about the same moment arrived a little later still counts. No crossing is taken from a step that cannot be trusted: one longer than 3 s, a spline step of more than 0.1 laps, a step backwards in time, and a jump.
- **Wrong way**: the spline position going down while the car is faster than 20 km/h, for 3 s in total; one event per episode, a new one after 3 s of driving forwards. A spin (a moment backwards) or reversing slowly is no wrong way.
- **Jumps**: a step whose horizontal distance is longer than 1.5 times what the car can have driven at the faster of both speeds plus 15 m (steps over 3 s are not judged). `landing` says where it ended: the server learns the pit box of each car where it stands still within 10 s after it was put there (joining outside a race, a new practice or qualifying session, every teleport to the pits); within 12 m of the car's own box it is `pits`, elsewhere `track`; with its own box unknown, within 25 m of another car's box `pits`, else `unknown`. A reset or a teleport to the pits AssettoServer did itself is also reported as `car_reset` or `pit_teleport`; both describe the same move.

The pit lane is not evaluated: the server does not know where it is. The game knows it from the track's 3D model (the pit lane surfaces), which AssettoServer does not load, and the AI line `pit_lane.ai` only describes a line through the pit lane, not where it starts and ends next to the track; pit lane speeding stays a matter of the client app.

### Delivery

The events are queued without ever blocking the game loop: at most 1024 wait; when the queue is full the oldest is dropped and counted, and `dropped` of the next batch tells ACPitwall how many it missed. The sender waits for an event, collects for 100 ms and sends up to 64 at once, in a body of at most 512 KiB (more events wait for the next batch). The JSON escapes only what JSON requires (quote, backslash, control characters), not `&`, `+`, `<`, `>`, `'` or `` ` ``. A batch that fails (network error, 5xx) is sent again after a pause (0.5 s, doubling up to 10 s) while new events keep queueing; a `413` sends the same events again in batches of half the size (a single event that is still too large is dropped); a `400` drops the batch; `401`, `404`, `405` or `409` stop the events for the run. `dropped` counts every event lost since the last batch ACPitwall took: dropped by the full queue, in a batch answered `400` or `413`, or one that could not be written as JSON.

The kinds a client causes by what it sends (`tyre_compound`, `mandatory_pit`, `jump_start`, `sector_split`, `collision` and the `pit_teleport` with `session_request`) are limited per car, so one client cannot push the events of other cars out of the queue: a token bucket of 32 events, refilled by 4 per second; `tyre_compound` and `mandatory_pit` only when the value changes within the bridge session (the first report of a driver and of a new session always goes); a `pit_teleport` with `session_request` at most every 5 s. What is over the limit is not sent and not counted in `dropped` (debug log only). Delivery is at least once in order; ACPitwall treats a repeated event like a new one only where that is harmless (a compound change to the same compound is no change).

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

## Extending

New features of protocol 2 must not break either side:

- A new command type: AssettoServer lists it in `capabilities`; ACPitwall only sends types the build lists. An older build answers an unlisted type with `unknown_type`.
- New fields: optional, ignored by the older side.
- A new server event kind: AssettoServer lists it in `eventCapabilities`; ACPitwall asks for it only if the build lists it.

Only an incompatible change (a changed meaning of an existing field or answer) needs protocol 3, and with it a new `Protocol` constant, carrier image and ACPitwall release.
