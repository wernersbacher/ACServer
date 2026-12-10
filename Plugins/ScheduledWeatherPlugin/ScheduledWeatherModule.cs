using AssettoServer.Server.Plugin;
using AssettoServer.Shared.Weather;
using Autofac;
using Microsoft.Extensions.Hosting;

namespace ScheduledWeatherPlugin;

public class ScheduledWeatherModule : AssettoServerModule<ScheduledWeatherConfiguration>
{
    public override ScheduledWeatherConfiguration ReferenceConfiguration => new()
    {
        Steps =
        [
            new ScheduledWeatherStep { AfterMinutes = 20, Weather = WeatherFxType.OvercastClouds, TransitionSeconds = 300 },
            new ScheduledWeatherStep { AfterMinutes = 40, Weather = WeatherFxType.LightRain, TransitionSeconds = 600 },
        ]
    };

    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<ScheduledWeather>().AsSelf().As<IHostedService>().SingleInstance();
    }
}
