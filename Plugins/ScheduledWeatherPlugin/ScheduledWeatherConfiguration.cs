using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Weather;
using JetBrains.Annotations;
using YamlDotNet.Serialization;

namespace ScheduledWeatherPlugin;

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ScheduledWeatherConfiguration : IValidateConfiguration<ScheduledWeatherConfigurationValidator>
{
    [YamlMember(Description = "Weather changes on one timeline from the server start, applied in order of AfterMinutes. The server starts with the weather of server_cfg.ini")]
    public List<ScheduledWeatherStep> Steps { get; init; } = [];

    [YamlMember(Description = "Weather per session type: each session start (also a restart and the loop back to the first session) drops the pending steps of the previous session, fades to StartWeather and runs the steps of this session from its start")]
    public List<ScheduledWeatherSession> Sessions { get; init; } = [];
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ScheduledWeatherStep
{
    [YamlMember(Description = "Minutes when the transition begins: since the server started (top-level Steps) or since the session started (steps of a session)")]
    public double AfterMinutes { get; set; }

    [YamlMember(Description = "Target weather (WeatherFX type, e.g. Clear, OvercastClouds, LightRain)")]
    public WeatherFxType Weather { get; set; } = WeatherFxType.None;

    [YamlMember(Description = "Duration of the transition in seconds, 0 changes the weather at once")]
    public int TransitionSeconds { get; set; }

    [YamlIgnore] public TimeSpan After => TimeSpan.FromMinutes(AfterMinutes);
    [YamlIgnore] public int TransitionMilliseconds => TransitionSeconds * 1_000;
}

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class ScheduledWeatherSession
{
    [YamlMember(Description = "Session type: Booking, Practice, Qualifying or Race")]
    public SessionType? Session { get; set; }

    [YamlMember(Description = "Weather at the session start (WeatherFX type); leave it out to keep the current weather")]
    public WeatherFxType? StartWeather { get; set; }

    [YamlMember(Description = "Duration of the fade to StartWeather in seconds, 0 changes the weather at once")]
    public int StartTransitionSeconds { get; set; }

    [YamlMember(Description = "Weather changes of this session, AfterMinutes counted from the session start")]
    public List<ScheduledWeatherStep> Steps { get; init; } = [];
}
