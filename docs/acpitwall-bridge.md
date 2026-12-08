# ACPitwall bridge, protocol 2

The bridge connects AssettoServer to the ACPitwall instance that started it. Protocol 2 has two parts:

- `POST /finish`: at the end of a session AssettoServer asks for the Steward's decisions (penalties, lap decisions) before it writes the result (unchanged from protocol 1).
- `POST /commands`: the command channel. AssettoServer polls ACPitwall for live commands and hands in their results.

`POST /events` is reserved for server events (AssettoServer to ACPitwall: tyre compound changes, mandatory pit stops, jump starts, sector splits, car resets). Protocol 2 does not use it yet; see "Extending" below.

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
{"commands": [{"id": "6f1c...", "type": "pit", "carId": 3, "guid": "76561198000000001"}], "events": []}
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

## Extending

New features of protocol 2 must not break either side:

- A new command type: AssettoServer lists it in `capabilities`; ACPitwall only sends types the build lists. An older build answers an unlisted type with `unknown_type`.
- New fields: optional, ignored by the older side.
- Server events (AssettoServer to ACPitwall): ACPitwall names the event kinds it wants in `events` of the poll answer; AssettoServer posts them to `POST /events` (same headers, a JSON body `{"events": [{"kind": ..., ...}]}`) only for the kinds named, so neither an older ACPitwall (no `events`) nor an older AssettoServer (ignores `events`) sees anything new.

Only an incompatible change (a changed meaning of an existing field or answer) needs protocol 3, and with it a new `Protocol` constant, carrier image and ACPitwall release.
