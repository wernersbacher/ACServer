using AssettoServer.Shared.Weather;
using ScheduledWeatherPlugin;

namespace AssettoServer.Tests;

public class ScheduledWeatherTests
{
    private static ScheduledWeatherStep Step(double afterMinutes, WeatherFxType weather = WeatherFxType.OvercastClouds, int transitionSeconds = 300) =>
        new() { AfterMinutes = afterMinutes, Weather = weather, TransitionSeconds = transitionSeconds };

    private static List<string> Validate(params ScheduledWeatherStep[] steps) =>
        new ScheduledWeatherConfigurationValidator()
            .Validate(new ScheduledWeatherConfiguration { Steps = steps.ToList() })
            .Errors.Select(e => e.PropertyName).ToList();

    [Test]
    public void ValidScheduleHasNoErrors()
    {
        Assert.That(Validate(Step(0, WeatherFxType.Clear, 0), Step(20), Step(20, WeatherFxType.LightRain), Step(45.5, WeatherFxType.Rain, 600)), Is.Empty);
    }

    [Test]
    public void ReferenceConfigurationIsValid()
    {
        var reference = new ScheduledWeatherModule().ReferenceConfiguration;
        Assert.That(new ScheduledWeatherConfigurationValidator().Validate(reference).IsValid, Is.True);
    }

    [Test]
    public void ValidationWorksWithTheServersDisplayNameResolver()
    {
        var previous = FluentValidation.ValidatorOptions.Global.DisplayNameResolver;
        FluentValidation.ValidatorOptions.Global.DisplayNameResolver = Program.ResolveDisplayName;
        try
        {
            Assert.That(Validate(Step(20), Step(10, WeatherFxType.None, -1)), Is.Not.Empty);
        }
        finally
        {
            FluentValidation.ValidatorOptions.Global.DisplayNameResolver = previous;
        }
    }

    [Test]
    public void EmptyScheduleIsRefused()
    {
        Assert.That(Validate(), Is.Not.Empty);
    }

    [Test]
    public void NegativeAfterMinutesIsRefused()
    {
        Assert.That(Validate(Step(-1)), Has.Some.Contains("AfterMinutes"));
    }

    [Test]
    public void NonFiniteAfterMinutesIsRefused()
    {
        Assert.That(Validate(Step(double.NaN)), Has.Some.Contains("AfterMinutes"));
        Assert.That(Validate(Step(double.PositiveInfinity)), Has.Some.Contains("AfterMinutes"));
    }

    [Test]
    public void DescendingAfterMinutesIsRefused()
    {
        Assert.That(Validate(Step(20), Step(10)), Is.EqualTo(new[] { "Steps" }));
    }

    [Test]
    public void WeatherNoneIsRefused()
    {
        Assert.That(Validate(Step(10, WeatherFxType.None)), Has.Some.Contains("Weather"));
    }

    [Test]
    public void NegativeTransitionIsRefused()
    {
        Assert.That(Validate(Step(10, transitionSeconds: -1)), Has.Some.Contains("TransitionSeconds"));
    }

    [Test]
    public void ConfigurationFileName()
    {
        // ACPluginLoader: "Configuration" -> "Cfg", snake case, "plugin_" prefix
        var name = nameof(ScheduledWeatherConfiguration).Replace("Configuration", "Cfg");
        Assert.That($"plugin_{System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name)}.yml",
            Is.EqualTo("plugin_scheduled_weather_cfg.yml"));
    }

    [Test]
    public void StepsAreTakenInOrderWhenDue()
    {
        var schedule = new WeatherSchedule([Step(20, WeatherFxType.OvercastClouds), Step(40, WeatherFxType.LightRain)]);

        Assert.That(schedule.DelayUntilNext(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(20)));
        Assert.That(schedule.TakeDue(TimeSpan.FromMinutes(19.9)), Is.Empty);
        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(5)), Is.EqualTo(TimeSpan.FromMinutes(15)));

        Assert.That(schedule.TakeDue(TimeSpan.FromMinutes(20)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.OvercastClouds }));
        Assert.That(schedule.TakeDue(TimeSpan.FromMinutes(20)), Is.Empty);
        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(21)), Is.EqualTo(TimeSpan.FromMinutes(19)));

        Assert.That(schedule.TakeDue(TimeSpan.FromMinutes(40)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.LightRain }));
        Assert.That(schedule.IsFinished, Is.True);
        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(41)), Is.Null);
    }

    [Test]
    public void ASlowStepDoesNotShiftTheNextOne()
    {
        var schedule = new WeatherSchedule([Step(10), Step(20, WeatherFxType.Rain)]);

        // The first step was applied late (at 13 minutes); the second is still due at 20 minutes, not 23
        schedule.TakeDue(TimeSpan.FromMinutes(13));
        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(13)), Is.EqualTo(TimeSpan.FromMinutes(7)));
    }

    [Test]
    public void OverdueStepsAreAllTakenAtOnceInOrder()
    {
        var schedule = new WeatherSchedule([Step(5, WeatherFxType.Clear), Step(10, WeatherFxType.Fog), Step(30, WeatherFxType.Rain)]);

        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(12)), Is.EqualTo(TimeSpan.Zero));
        Assert.That(schedule.TakeDue(TimeSpan.FromMinutes(12)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.Clear, WeatherFxType.Fog }));
        Assert.That(schedule.DelayUntilNext(TimeSpan.FromMinutes(12)), Is.EqualTo(TimeSpan.FromMinutes(18)));
    }

    [Test]
    public void StepAtZeroIsDueImmediately()
    {
        var schedule = new WeatherSchedule([Step(0, WeatherFxType.Clear)]);

        Assert.That(schedule.DelayUntilNext(TimeSpan.Zero), Is.EqualTo(TimeSpan.Zero));
        Assert.That(schedule.TakeDue(TimeSpan.Zero), Has.Count.EqualTo(1));
    }

    [Test]
    public void StepsAreSortedStablyByTime()
    {
        var schedule = new WeatherSchedule([Step(30, WeatherFxType.Rain), Step(10, WeatherFxType.Fog), Step(10, WeatherFxType.Clear)]);

        Assert.That(schedule.Steps.Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.Fog, WeatherFxType.Clear, WeatherFxType.Rain }));
    }
}
