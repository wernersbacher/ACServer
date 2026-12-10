# ScheduledWeatherPlugin

Changes the weather at fixed times, either per session ("qualifying dry, after 10 minutes overcast; the race starts
overcast and turns to light rain after 20 minutes") or on one timeline from the server start ("start dry, after 20
minutes fade to overcast, after 40 minutes to light rain"). Unlike `RandomWeatherPlugin` it does not pick anything at
random.

The server starts with the weather of `server_cfg.ini` (`[WEATHER_0]`; with WeatherFX `GRAPHICS=3_clear_type=<n>`).
Each step then starts a transition from the current weather to its target weather.

## Configuration

Enable the plugin in `extra_cfg.yml`:

```yaml
EnablePlugins:
- ScheduledWeatherPlugin
```

and configure it in `cfg/plugin_scheduled_weather_cfg.yml`.

### Weather per session

```yaml
Sessions:
  - Session: Qualifying          # Booking, Practice, Qualifying or Race
    StartWeather: Clear          # optional: weather at the session start; leave it out (or null) to keep the current weather
    StartTransitionSeconds: 60   # duration of the fade to StartWeather, 0 changes the weather at once
    Steps:                       # optional, may be empty
      - AfterMinutes: 10         # minutes since this session started, >= 0, decimals allowed
        Weather: OvercastClouds  # WeatherFX type (Clear, FewClouds, ScatteredClouds, BrokenClouds, OvercastClouds, LightRain, Rain, ...)
        TransitionSeconds: 300   # duration of the fade, 0 changes the weather at once
  - Session: Race
    StartWeather: OvercastClouds
    StartTransitionSeconds: 0
    Steps:
      - AfterMinutes: 20
        Weather: LightRain
        TransitionSeconds: 600
```

### One timeline from the server start

The format of the first version, still supported:

```yaml
Steps:
  - AfterMinutes: 20         # minutes since the server started, >= 0, decimals allowed
    Weather: OvercastClouds
    TransitionSeconds: 300
  - AfterMinutes: 40
    Weather: LightRain
    TransitionSeconds: 600
```

Both lists may be used in one file: the top-level `Steps` then run on their own timeline from the server start,
independently of the sessions (whichever changes the weather last wins, so this is rarely what you want).

### Rules

Checked at startup, the server refuses an invalid file:

- at least one step in `Steps` or one entry in `Sessions`,
- every session type at most once in `Sessions`, `Session` is required,
- `StartWeather`, if set, and `Weather` are WeatherFX types other than `None`,
- `StartTransitionSeconds` and `TransitionSeconds` >= 0,
- `AfterMinutes` >= 0 and not descending from one step to the next within a list (equal times are allowed, they run in
  the listed order).

## Behaviour

- Per session: at every session start (the first session at server start, the next session, a restart of the same
  session, the loop back to the first session) the steps of the previous session that have not run yet are dropped.
  If the new session's type has an entry, its `StartWeather` is faded in (skipped if it already is the current
  weather, e.g. the first session whose start weather is the one of `server_cfg.ini`) and its steps run from the start
  of this session. A session type without an entry keeps the weather as it is and has no steps.
- `AfterMinutes` of a session step counts on the session clock: a race counts from its start after the wait time (the
  grid), so the race steps do not run while the grid waits; `StartWeather` is faded in at once when the session is set.
- Times are measured with a monotonic clock; a step that runs late does not delay the following ones. Steps that are
  overdue at once run immediately in their order.
- A step whose target is already the current weather (or the weather a running transition fades to) is skipped.
- A step starts its transition from the weather the server had before the running transition (as
  `RandomWeatherPlugin` does), so give each transition time to finish before the next step.
- The fade keeps ambient temperature, pressure, wind, rain values and grip; road temperature and humidity follow the
  new weather type.
- After the last step the weather stays as it is (until the next session start). Every step is logged.
- Do not combine it with other weather plugins (`RandomWeatherPlugin`, `LiveWeatherPlugin`, `VotingWeatherPlugin`):
  they would overwrite each other.
