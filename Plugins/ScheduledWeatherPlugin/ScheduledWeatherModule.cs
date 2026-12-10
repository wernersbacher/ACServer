using AssettoServer.Server.Plugin;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Weather;
using Autofac;
using Microsoft.Extensions.Hosting;

namespace ScheduledWeatherPlugin;

public class ScheduledWeatherModule : AssettoServerModule<ScheduledWeatherConfiguration>
{
    public override ScheduledWeatherConfiguration ReferenceConfiguration => new()
    {
        Sessions =
        [
            new ScheduledWeatherSession
            {
                Session = SessionType.Qualifying,
                StartWeather = WeatherFxType.Clear,
                StartTransitionSeconds = 60,
                Steps = [new ScheduledWeatherStep { AfterMinutes = 10, Weather = WeatherFxType.OvercastClouds, TransitionSeconds = 300 }]
            },
            new ScheduledWeatherSession
            {
                Session = SessionType.Race,
                StartWeather = WeatherFxType.OvercastClouds,
                StartTransitionSeconds = 0,
                Steps =
                [
                    new ScheduledWeatherStep { AfterMinutes = 20, Weather = WeatherFxType.LightRain, TransitionSeconds = 600 },
                    new ScheduledWeatherStep { AfterMinutes = 40, Weather = WeatherFxType.Rain, TransitionSeconds = 600 },
                ]
            },
        ]
    };

    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<ScheduledWeather>().AsSelf().As<IHostedService>().SingleInstance();
    }
}
