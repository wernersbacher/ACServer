using System.Diagnostics;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Weather;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace ScheduledWeatherPlugin;

/// <summary>
/// Changes the weather at fixed times after the server start. The start weather is the one of server_cfg.ini, this
/// service does not touch it.
/// </summary>
public class ScheduledWeather : BackgroundService
{
    // Task.Delay accepts at most about 49 days; longer waits are split
    private static readonly TimeSpan MaxDelay = TimeSpan.FromDays(1);

    private readonly WeatherManager _weatherManager;
    private readonly IWeatherTypeProvider _weatherTypeProvider;
    private readonly WeatherSchedule _schedule;

    public ScheduledWeather(ScheduledWeatherConfiguration configuration, WeatherManager weatherManager, IWeatherTypeProvider weatherTypeProvider)
    {
        _weatherManager = weatherManager;
        _weatherTypeProvider = weatherTypeProvider;
        _schedule = new WeatherSchedule(configuration.Steps);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = Stopwatch.StartNew();

        foreach (var step in _schedule.Steps)
        {
            Log.Information("Scheduled weather: {WeatherType} after {AfterMinutes} minutes, transition {TransitionSeconds} seconds",
                step.Weather, step.AfterMinutes, step.TransitionSeconds);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = _schedule.DelayUntilNext(clock.Elapsed);
            if (delay == null)
                break;

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay.Value < MaxDelay ? delay.Value : MaxDelay, stoppingToken);
                continue;
            }

            foreach (var step in _schedule.TakeDue(clock.Elapsed))
            {
                try
                {
                    Apply(step);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error during scheduled weather update");
                }
            }
        }
    }

    private void Apply(ScheduledWeatherStep step)
    {
        var last = _weatherManager.CurrentWeather;

        // UpcomingType is the weather the server shows or is fading to
        if (last.UpcomingType.WeatherFxType == step.Weather)
        {
            Log.Information("Scheduled weather step after {AfterMinutes} minutes skipped, weather is already {WeatherType}",
                step.AfterMinutes, step.Weather);
            return;
        }

        var next = _weatherTypeProvider.GetWeatherType(step.Weather);

        Log.Information("Scheduled weather transitioning to {WeatherType} after {AfterMinutes} minutes, transition duration {TransitionDuration} seconds",
            next.WeatherFxType, step.AfterMinutes, step.TransitionSeconds);

        _weatherManager.SetWeather(new WeatherData(last.Type, next)
        {
            TransitionDuration = step.TransitionMilliseconds,
            TemperatureAmbient = last.TemperatureAmbient,
            TemperatureRoad = (float)WeatherUtils.GetRoadTemperature(_weatherManager.CurrentDateTime.TimeOfDay.TickOfDay / 10_000_000.0, last.TemperatureAmbient,
                next.TemperatureCoefficient),
            Pressure = last.Pressure,
            Humidity = next.Humidity,
            WindSpeed = last.WindSpeed,
            WindDirection = last.WindDirection,
            RainIntensity = last.RainIntensity,
            RainWetness = last.RainWetness,
            RainWater = last.RainWater,
            TrackGrip = last.TrackGrip
        });
    }
}
