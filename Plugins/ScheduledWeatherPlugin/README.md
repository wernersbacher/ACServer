# ScheduledWeatherPlugin

Changes the weather at fixed times after the server start, e.g. "start dry, after 20 minutes fade to overcast, after
40 minutes to light rain". Unlike `RandomWeatherPlugin` it does not touch the weather at startup and does not pick
anything at random.

The server starts with the weather of `server_cfg.ini` (`[WEATHER_0]`; with WeatherFX `GRAPHICS=3_clear_type=<n>`).
Each step then starts a transition from the current weather to its target weather.

## Configuration

Enable the plugin in `extra_cfg.yml`:

```yaml
EnablePlugins:
- ScheduledWeatherPlugin
```

and configure it in `cfg/plugin_scheduled_weather_cfg.yml`:

```yaml
Steps:
  - AfterMinutes: 20         # minutes since the server started, >= 0, decimals allowed
    Weather: OvercastClouds  # WeatherFX type (Clear, FewClouds, ScatteredClouds, BrokenClouds, OvercastClouds, LightRain, Rain, ...)
    TransitionSeconds: 300   # duration of the fade, 0 changes the weather at once
  - AfterMinutes: 40
    Weather: LightRain
    TransitionSeconds: 600
```

Rules (checked at startup, the server refuses an invalid file):

- at least one step,
- `AfterMinutes` >= 0 and not descending from one step to the next (equal times are allowed, they run in the listed order),
- `Weather` is a WeatherFX type other than `None`,
- `TransitionSeconds` >= 0.

## Behaviour

- Times are measured from the start of the plugin (the server start) with a monotonic clock; a step that runs late
  does not delay the following ones. Steps that are overdue at once run immediately in their order.
- A step whose target is already the current weather (or the weather a running transition fades to) is skipped.
- A step starts its transition from the weather the server had before the running transition (as
  `RandomWeatherPlugin` does), so give each transition time to finish before the next step.
- The fade keeps ambient temperature, pressure, wind, rain values and grip; road temperature and humidity follow the
  new weather type.
- After the last step the weather stays as it is. Every step is logged.
- Do not combine it with other weather plugins (`RandomWeatherPlugin`, `LiveWeatherPlugin`, `VotingWeatherPlugin`):
  they would overwrite each other.
