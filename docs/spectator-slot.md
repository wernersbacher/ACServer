# Spectator slots

A slot of the entry list with `SPECTATOR_MODE=1` is for a camera, a commentator or race control: the player in it receives everything, but to the other players the slot looks like an empty one.

```ini
[CAR_24]
MODEL=my_camera_car
SKIN=default
SPECTATOR_MODE=1
GUID=76561198000000001
```

- Any value other than 0 switches it on. The mode belongs to the slot, it stays when the player leaves. Other slots are not affected.
- The game needs a car, so every client needs `MODEL` installed. A model that nobody races with is best.
- `GUID` (several separated by `;`) reserves the slot. **Without it anybody can take the slot.** An unreadable `GUID` of a spectator slot stops the server at the start. More in [reserved-slots.md](reserved-slots.md).
- The slot counts towards `MAX_CLIENTS`; a slot beyond that number does not exist.
- The slot never gets AI traffic, whatever `AI=` or `AutoAssignTrafficCars` say.

## How it works

The Assetto Corsa client always has a car and always sends its positions. The server accepts them and passes nothing on. The other clients are never told that somebody joined the slot, so they are in the state every client knows from an empty slot. How the game shows a car it is told to be a spectator (the `isSpectator` flag of the car list) is not documented, so the server never sets that flag.

| | from or for a spectator slot |
| --- | --- |
| Join, leave, name in the car list | not told to the others; the spectator finds its own name |
| Position updates | not sent to the others, to plugins (`PositionUpdateReceived`) or ACPitwall. The server keeps the position for itself |
| Updates of the others | every car at the full rate, no network bubble, also in Freeroam |
| Laps, sectors, collisions, damage, tyres, mandatory pit, P2P, jump start | dropped, no plugin or ACPitwall event |
| Votes | dropped; not counted for the quorum; a spectator cannot be voted out (admins can kick) |
| Results, leaderboard | like an empty slot; not in the results file. Laps the same player drove before in another slot stay |
| Grid | last place, behind the empty slots |
| Race start, end of the session | only drivers count: a race with fewer drivers than needed is skipped, and is over when the drivers have finished |
| Loading | nobody waits for it; if the session changed meanwhile, the spectator gets the new one when it has loaded |
| Closed session (`IS_OPEN`) | a slot reserved with `GUID` can be joined at any time |
| Slot choice | who asks for the model without a slot number gets a spectator slot only if it is reserved for them or nothing else is free |
| AI traffic | does not spawn for a spectator, brake for it or keep away from it. With only a spectator on the server there is no traffic |
| Solo sessions | the spectator sees all cars |
| Connection ghosting | does not apply |
| Chat | works. The others see the message as `Name: text` from the server, because the slot has no name for them. Commands work as usual |
| CSP client messages (online events of Lua scripts) | those the server handles work, others only come back to the sender |
| Player count (`/INFO`, `/api/details`, lobby), player list | without spectators, their slot is shown as free |

In a spectator slot the player gets a chat message that says so.

## Staying in the pit lane

A spectator who drives out of the pit lane gets a chat message and is sent back to the pits, like with `/pit`: the server sends that client the running session again. ACPitwall's Steward app does the same sooner (after 1 s) and more precisely, because the game tells it where the pit lane is; the server covers clients without the app or with the steward off.

The server only knows the pit lane from the AI line `ai/pit_lane.ai` of the track (of the layout, if that has an `ai` folder). The line also runs along the track before and after the real pit lane, so the check is wide on purpose:

- Outside is more than 30 m from the line for 5 s without a break. The pit boxes of the four tracks measured are at most 9 m from the line, but near the line the car can stand on the track unnoticed: on some layouts within 30 m lies half a lap, on a kart track all of it. Drivers never see the car anyway.
- Nothing is judged in the first 10 s after joining, after a session change and, for a car that may be on the grid, after the start of a race. A car on the grid is sent to the pits then, unless the grid is near the line.
- The next try follows 15 s later at the earliest. After three tries without effect the server leaves the car alone until it is back at the line.
- If the car is not near the line after joining, the line does not fit the pit boxes and the player is left alone (one try after a race started on the grid). The log says so.
- Without a readable `pit_lane.ai` the server does nothing and says so at the start. The dedicated server files of the game's own tracks may lack it; copy the `ai` folder of the game's track.
- Nobody is kicked.

### ACPitwall and other UDP plugins

`NewConnection`, `ClientLoaded`, `CarInfo`, `Chat` and `ClosedConnection` come as for every other car, so ACPitwall knows who is in the slot, and commands (chat, kick, app messages) reach it. There is no `CarUpdate`, `ClientEvent` or `LapCompleted` for it, and none of the [server events](acpitwall-bridge.md#server-events) except `app_message`: the spectator is no car on the live map and in no gap, incident or penalty.

### Plugins

`EntryCar.IsSpectator` marks the slot, `EntryCar.HasDriverOnTrack` is true for loaded drivers only, `EntryCarManager.DriverCount` counts players without spectators. `ConnectedCars` holds spectators too. ReplayPlugin does not record a spectator, AutoModerationPlugin leaves it alone, TagModePlugin and RaceChallengePlugin do not let it play. A `/replay` of the spectator's own car shows the players but no AI traffic. Votes in the chat (VotingWeatherPlugin, VotingPresetPlugin) accept spectators.

## Limits

- Not verified with the real game: that nothing of the slot is visible, that the client goes to its pit box (not the grid) when it gets a running race again, whether the game or Content Manager lets a player join while the session is closed, and how a track with fewer pit boxes than slots treats the last place.
- The mode cannot be switched while the server runs.
