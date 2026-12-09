# Solo sessions

In a solo session every driver drives alone: the cars of the other players are hidden and collisions between cars are
off. This is meant for qualifying (or practice) on busy servers, where traffic and incidents would otherwise spoil laps.

## Configuration

In `extra_cfg.yml`, list the session types that are solo sessions (`Practice`, `Qualifying` or `Race`):

```yaml
SoloSessions: [Qualifying]
```

The list is empty by default, which switches the feature off.

## Behaviour

- While a session of a listed type runs, every client is told that the cars of all other players are invisible (CSP car
  visibility, the same mechanism `HideAiCars` uses), and every car has collisions off. A player always sees their own car.
- When a session of a type that is not listed starts, the cars become visible again and collisions are back on, unless
  something else switched them off (an admin, ACPitwall's Steward, connection ghosting). Two solo sessions in a row (for
  example a restarted qualifying) keep the state.
- Players who join or finish loading during a solo session get the same state: they see nobody, and nobody sees them.
- The solo state belongs to the session, not to a driver: it is not cleared when a driver leaves, so whoever takes the
  slot next also drives alone.
- AI traffic follows `HideAiCars` only. Hidden AI cars stay hidden when a solo session ends.
- Position updates are sent as usual; only visibility and collisions change.

## Requirements and limitations

- Collisions are switched off by the server's Lua script through a CSP online event, so solo sessions need CSP 0.2.8
  (3424) and client messages: set `MinimumCSPVersion` to at least `3424` and keep `EnableClientMessages: true` (the
  default). Otherwise `SoloSessions` is ignored and the server logs a warning at startup.
- "Hidden" is CSP's car visibility flag, the one `HideAiCars` uses for AI traffic, which is documented to hide nametags and
  minimap markers. Whether CSP also stops drawing the car model depends on the CSP version; without collisions the cars
  pass through each other either way.
- Visibility and collisions are CSP features. A client without CSP (which a minimum CSP version already keeps out) would
  see and hit every car.
