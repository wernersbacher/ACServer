# AI traffic on freeroam maps

Notes from the 51-driver `--roam` load test (see `offline-load-test.md`) for
running real server AI traffic (`EnableAi` in `extra_cfg.yml`) on a large
freeroam map. The code is the reference; this file records the decisions and
gotchas that are easy to miss.

## What is already proven

The `horizon_life_singapour_project` pack drives: 1,102 splines, 852,446 points
(~1,332 km), median point spacing 1.55 m, ~940 junctions (824 `ConnectEnd` links
+ 117 turn rules). 51 cars followed it for 5 minutes without getting stuck. The
server AI uses the same parser, junction evaluator and speed model, so the
network itself is not the risky part.

## Locate the AI spline correctly

This is the one thing that breaks AI traffic before it starts.

- The server loads `content/tracks/<track>/<layout>/ai/fast_lane.aip`, or
  `content/tracks/<track>/ai/fast_lane.aip` when the layout has no `ai` folder.
  Loose `fast_lane*.ai` + `config.yml` work too (`AiSplineLocator`,
  `FastLaneParser`).
- The layout path wins as soon as the directory exists, even when it is empty.
- The Singapore map ships its pack in
  `content/tracks/horizon_life_singapour_project/!! ASSETTO SERVER !!!/Ai Spline/`
  while `bedok_s_rd/ai/` exists but is empty. With that layout,
  `AiSplineLocator` throws `No ai folder found` and AI never starts.
- There is no config option for a custom spline folder; a human-readable folder
  such as `!! ASSETTO SERVER !!!/Ai Spline/` is never scanned. Move/rename it
  into the standard `ai/` folder.
- When uploading or packaging a freeroam map, put `fast_lane.aip` into
  `<track>/<layout>/ai/` (or `<track>/ai/`) in the **server** content as well.
  Shipping it only inside the client mod is not enough.
- The `.aip` must contain `config.yml` with `Track` matching the track folder
  name and with the `ConnectEnd`/junction records. Without the config the
  splines are isolated and AI despawns at every spline end.
- First start parses the points, runs adjacent-lane detection and builds the
  `.aic` cache; later starts memory-map it. Do not wipe the cache directory.
- The server reads `fast_lane.aip`, not `fast_lane.zip`.

## AI spline cache

The cache file is `<key>.aic`; the key hashes the spline files, `LaneWidthMeters`
and `TwoWayTraffic` (`AiSplineLocator.GenerateCacheKey`). Converting a large
network takes long and a lot of CPU, so a manager can do it ahead of the start.

- `AI_CACHE_DIRECTORY` (environment variable) is the directory of the `.aic`
  files, created if missing; unset or empty: the cache directory
  (`CACHE_DIRECTORY`, default `cache`). Only the AI cache moves, the replay
  cache stays. Point several servers sharing content at one directory.
- The cache is written to `<key>.aic.<random>.tmp` and renamed, so a stop
  mid-write or two servers writing the same key leave no broken file. A cache
  file with another version or shorter than its header says is regenerated.
- Each reuse sets the file's modification time to now, so a clean-up by age
  only removes caches no start has used for that long.
- `AssettoServer generate-ai-cache --track <track> [--layout <layout>]
  [--lane-width <meters>] [--two-way-traffic] [--content-path <dir>]` builds
  the cache (or touches an existing one) and exits; no configuration, ports or
  downloads. It looks up the ai folder like the server (layout first). Lane
  width and two way traffic must match the server's `AiParams` (defaults 3.0
  and off; the lane width is read invariant, `3.5`), otherwise the key
  differs. `--content-path` defaults to `content` (`content~tmp` if only that
  exists), relative paths resolve against the caller's directory; the
  defaults and `AI_CACHE_DIRECTORY` resolve like for the server (against
  `STATE_DIRECTORY` if set). On success it prints one line
  `AI_CACHE <absolute path>` on stdout (logs go to stderr) and exits 0; on an
  error (no ai folder, broken spline) it logs the reason and exits 1, invalid
  arguments exit 2. `SmoothCamber` is not part of the key: the command uses
  its default (on).

## Slots decide density

- Each AI-driven entry slot shows at most one AI state per viewer
  (`EntryCar.GetBestStateForPlayer`), so a player sees at most as many AI cars
  as there are AI slots.
- Overbooking (`AiPerPlayerTargetCount`, `MaxAiTargetCount`) spreads the states
  of those slots across the map for many players. It does not increase the
  number of cars in front of one player.
- Same-slot states spawn at least `StateSpawnDistanceMeters` (default 1000 m)
  apart and are removed below `MinStateDistanceMeters` (default 200 m). In a
  dense city area overbooking therefore adds little; use more AI slots instead.
- AI slots consume entry-list slots. A full 52-slot server has no room for AI.
  Reserve slots, e.g. 40 player slots + 12 `AI=Fixed` traffic entries with
  `AiParams.MaxPlayerCount: 40`.
- `AI=Fixed` is always AI and cannot be taken by a player; `AI=Auto` is AI only
  while the slot is empty.
- Traffic cars are normal entry-list models and must be installed on the
  clients.

## Spawn and despawn are player-centric

- Spawn: 100–400 spline points ahead of the player; with this map's 1.55 m
  median spacing that is ~155–620 m.
- Only when the player is within `MaxPlayerDistanceToAiSplineMeters` (default
  7 m) of a spline, is not AFK, and the session has started.
- Despawn: farther than `PlayerRadiusMeters` (200 m) from the player, offset by
  `PlayerPositionOffsetMeters` (100 m) in driving direction. Newly spawned AI is
  protected for 4–8 s.
- On a 1,332 km network traffic is a bubble around each player, not a persistent
  population. Players away from the spline network get no traffic.
- At an open spline end the AI despawns and respawns elsewhere
  (`AiState.Update`). The load test's `--roam` turns around instead; do not
  expect that from the server AI.

## Speed dependent spawning (on by default)

With the fixed rules above a slow player sees cars appear far ahead and few
close by. `SpeedDependentSpawning` (on by default) makes the distances follow the
player's speed `v` relative to the AI speed (`MaxSpeedKph`). All options sit in
`AiParams`; with `SpeedDependentSpawning: false` they have no effect and the fixed rules apply
(`AiSpawnPlacement`, `AiSpawnPointFinder`).

| Option | Default | Meaning |
|---|---|---|
| `SpeedDependentSpawning` | `true` | Turns the rules below on |
| `SpawnTimeAheadSeconds` | 12 | Spawn `v` × this ahead (± 25 %), measured in metres along the spline (real point spacing, not points) |
| `MinSpeedSpawnDistanceMeters` | 80 | Lower clamp of that distance |
| `MaxSpeedSpawnDistanceMeters` | 500 | Upper clamp of that distance |
| `MinSpawnSafetyDistanceToPlayerMeters` | 60 | Spawn safety distance to a slow player; grows linearly to `SpawnSafetyDistanceToPlayerMeters` at `MaxSpeedKph`. Each player's own speed counts |
| `BehindSpawnShare` | 0.25 | Share of a slow player's spawns tried behind them |
| `BehindSpawnSpeedFactor` | 0.7 | "Slow" = below this × `MaxSpeedKph` |
| `BehindSpawnMinDistanceMeters` | 100 | Minimum distance of a spawn behind the player |

- `PlayerPositionOffsetMeters` is scaled by `v / MaxSpeedKph` (capped at 1), so
  a slow player no longer despawns the cars just behind them.
- Behind spawns go only onto a lane that drives in the player's direction (they
  catch up and overtake), at least `BehindSpawnMinDistanceMeters` and the
  safety distance away and at most `PlayerRadiusMeters` from the offset
  position, so they are not removed before they arrive. Without such a lane
  (wrong-way driver on a one-way road), at the spline start or when the window
  is empty, the car spawns in front instead.
- Stationary players (below 3.6 km/h) keep the fixed rules; AFK players get no
  spawns at all, as before. The checks for AI conflicts (`IsPositionSafe`,
  `CanSpawn`) are unchanged.

## Behaviour and limits

- Kinematic spline followers: no physics, no lane changes, no overtaking, no
  real collision response.
- They brake for players/AI ahead (8–13 m, 10 Hz). If stopped for
  `IgnoreObstaclesAfterSeconds` (10 s) they ignore obstacles for 10 s and drive
  through.
- Client-reported collisions stop them for 1–3 s.
- Front wheels stay visually straight (`SteerAngle = 127`); the body
  orientation is correct.

## Configuration starting point

```yaml
# extra_cfg.yml (root level, no Extra: wrapper)
EnableAi: true
Mode: Freeroam
AiParams:
  AiPerPlayerTargetCount: 3
  MaxAiTargetCount: 48
  MaxSpeedKph: 60
  PlayerRadiusMeters: 250
  MaxPlayerDistanceToAiSplineMeters: 10
  MinAiSafetyDistanceMeters: 20
  MaxAiSafetyDistanceMeters: 70
  HideAiCars: true
```

Set `MaxAiTargetCount` explicitly. The auto value can become players × AI slots
and produce hundreds of states on a full server. Keep `MaxSpeedKph` around
50–70 for a city, and only enable `TwoWayTraffic` after checking that
adjacent-lane detection finds the opposite lanes (it looks within 2.0 m;
`LaneWidthMeters` must be at least 2.1).

## Cost

- AI adds one position update per AI slot per player (the viewer's nearest state
  of that slot) at `AiParams.UpdateRateHz` (default 30), whatever
  `CLIENT_SEND_INTERVAL_HZ` is. The rate cannot exceed the server tick rate
  (`ServerTickRateHz`, empty = `CLIENT_SEND_INTERVAL_HZ`). With a faster tick
  rate the AI slots are spread evenly over the ticks; the freeroam network bubble drops far cars to
  `OutsideNetworkBubbleRefreshRateHz` (4 Hz).
- Spawn (2 Hz) and obstacle detection (10 Hz) are O(players × AI states). Start
  with 10–20 AI slots and `MaxAiTargetCount` 40–80, watch
  `assettoserver_aistatecount`, `assettoserver_acserver_updateasync` and
  `..._late`, then raise.

## Testing with the load test

- Use `--spread` with a few bots (they sit exactly on splines) to verify that AI
  spawns, then `--roam` with 20–30 bots for a realistic distribution. Leave AI
  slots free; the load test fills every slot it is given.
- `Debug: true` shows the AI debug overlay; the server log shows spline loading,
  lane detection and spawn errors.

## Code references

- `AssettoServer/Server/Ai/AiBehavior.cs` — spawn/despawn decisions
- `AssettoServer/Server/EntryCarAi.cs` — overbooking and per-viewer state
- `AssettoServer/Server/Ai/AiState.cs` — driving, speed, obstacles, lights
- `AssettoServer/Server/Ai/Splines/AiSplineLocator.cs` — spline lookup and cache
- `AssettoServer/Server/Ai/Splines/FastLaneParser.cs` — `.aip`/`.ai` parsing
