using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Weather;
using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace ScheduledWeatherPlugin;

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ScheduledWeatherConfiguration : IValidateConfiguration<ScheduledWeatherConfigurationValidator>
{
    [YamlMember(Description = "Weather changes, applied in order of AfterMinutes. The server starts with the weather of server_cfg.ini")]
    public List<ScheduledWeatherStep> Steps { get; init; } = [];
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ScheduledWeatherStep
{
    [YamlMember(Description = "Minutes since the server started when the transition begins")]
    public double AfterMinutes { get; set; }

    [YamlMember(Description = "Target weather (WeatherFX type, e.g. Clear, OvercastClouds, LightRain)")]
    public WeatherFxType Weather { get; set; } = WeatherFxType.None;

    [YamlMember(Description = "Duration of the transition in seconds, 0 changes the weather at once")]
    public int TransitionSeconds { get; set; }

    [YamlIgnore] public TimeSpan After => TimeSpan.FromMinutes(AfterMinutes);
    [YamlIgnore] public int TransitionMilliseconds => TransitionSeconds * 1_000;
}
