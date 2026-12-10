using AssettoServer.Shared.Model;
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

    // --- weather per session ---

    private static ScheduledWeatherSession Session(SessionType type, WeatherFxType? startWeather = null, int startTransitionSeconds = 60,
        params ScheduledWeatherStep[] steps) =>
        new() { Session = type, StartWeather = startWeather, StartTransitionSeconds = startTransitionSeconds, Steps = steps.ToList() };

    private static List<string> ValidateSessions(params ScheduledWeatherSession[] sessions) =>
        new ScheduledWeatherConfigurationValidator()
            .Validate(new ScheduledWeatherConfiguration { Sessions = sessions.ToList() })
            .Errors.Select(e => e.PropertyName).ToList();

    private static ScheduledWeatherConfiguration Parse(string yaml) =>
        new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<ScheduledWeatherConfiguration>(yaml);

    [Test]
    public void SessionFileOfACPitwallIsParsedAndValid()
    {
        var cfg = Parse("""
            Sessions:
              - Session: Qualifying
                StartWeather: Clear
                StartTransitionSeconds: 60
                Steps:
                  - AfterMinutes: 10
                    Weather: OvercastClouds
                    TransitionSeconds: 300
              - Session: Race
                StartWeather: null
                StartTransitionSeconds: 0
                Steps: []
              - Session: Practice
            Steps: []
            """);

        Assert.That(new ScheduledWeatherConfigurationValidator().Validate(cfg).IsValid, Is.True);
        Assert.That(cfg.Steps, Is.Empty);
        Assert.That(cfg.Sessions.Select(s => s.Session), Is.EqualTo(new SessionType?[] { SessionType.Qualifying, SessionType.Race, SessionType.Practice }));
        Assert.That(cfg.Sessions[0].StartWeather, Is.EqualTo(WeatherFxType.Clear));
        Assert.That(cfg.Sessions[0].Steps.Single().Weather, Is.EqualTo(WeatherFxType.OvercastClouds));
        Assert.That(cfg.Sessions[1].StartWeather, Is.Null);
        Assert.That(cfg.Sessions[2].StartWeather, Is.Null);
        Assert.That(cfg.Sessions[2].Steps, Is.Empty);
    }

    [Test]
    public void LegacyFileIsStillValid()
    {
        var cfg = Parse("""
            Steps:
              - AfterMinutes: 20
                Weather: OvercastClouds
                TransitionSeconds: 300
            """);

        Assert.That(new ScheduledWeatherConfigurationValidator().Validate(cfg).IsValid, Is.True);
        Assert.That(cfg.Sessions, Is.Empty);
    }

    [Test]
    public void StepsAndSessionsTogetherAreValid()
    {
        var cfg = new ScheduledWeatherConfiguration { Steps = [Step(20)], Sessions = [Session(SessionType.Race, WeatherFxType.Rain)] };
        Assert.That(new ScheduledWeatherConfigurationValidator().Validate(cfg).IsValid, Is.True);
    }

    [Test]
    public void SessionsAloneAreEnough()
    {
        Assert.That(ValidateSessions(Session(SessionType.Practice)), Is.Empty);
    }

    [Test]
    public void SessionWithoutTypeIsRefused()
    {
        Assert.That(ValidateSessions(new ScheduledWeatherSession { StartWeather = WeatherFxType.Clear }), Has.Some.Contains("Session"));
    }

    [Test]
    public void DuplicateSessionIsRefused()
    {
        Assert.That(ValidateSessions(Session(SessionType.Race), Session(SessionType.Qualifying), Session(SessionType.Race)),
            Is.EqualTo(new[] { "Sessions" }));
    }

    [Test]
    public void StartWeatherNoneIsRefused()
    {
        Assert.That(ValidateSessions(Session(SessionType.Race, WeatherFxType.None)), Has.Some.Contains("StartWeather"));
    }

    [Test]
    public void NegativeStartTransitionIsRefused()
    {
        Assert.That(ValidateSessions(Session(SessionType.Race, WeatherFxType.Clear, -1)), Has.Some.Contains("StartTransitionSeconds"));
    }

    [Test]
    public void SessionStepsFollowTheStepRules()
    {
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: [Step(20), Step(10)])), Has.Some.Contains("Steps"));
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: Step(-1))), Has.Some.Contains("AfterMinutes"));
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: Step(double.NaN))), Has.Some.Contains("AfterMinutes"));
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: Step(5, WeatherFxType.None))), Has.Some.Contains("Weather"));
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: Step(5, transitionSeconds: -1))), Has.Some.Contains("TransitionSeconds"));
        Assert.That(ValidateSessions(Session(SessionType.Race, steps: [Step(0), Step(0, WeatherFxType.Rain), Step(12.5)])), Is.Empty);
    }

    [Test]
    public void SessionStartFadesToTheStartWeather()
    {
        var timeline = new SessionWeatherTimeline([Session(SessionType.Qualifying, WeatherFxType.Clear, 60)]);

        var start = timeline.Start(SessionType.Qualifying, WeatherFxType.Rain);

        Assert.That(start, Is.Not.Null);
        Assert.That(start!.Weather, Is.EqualTo(WeatherFxType.Clear));
        Assert.That(start.TransitionSeconds, Is.EqualTo(60));
    }

    [Test]
    public void StartWeatherThatIsAlreadyUpcomingIsNotApplied()
    {
        // the first session: the server applied [WEATHER_0], which ACPitwall sets to the same weather
        var timeline = new SessionWeatherTimeline([Session(SessionType.Qualifying, WeatherFxType.Clear, 60, Step(10))]);

        Assert.That(timeline.Start(SessionType.Qualifying, WeatherFxType.Clear), Is.Null);
        Assert.That(timeline.Schedule!.Steps, Has.Count.EqualTo(1));
    }

    [Test]
    public void SessionWithoutStartWeatherKeepsTheWeatherButRunsItsSteps()
    {
        var timeline = new SessionWeatherTimeline([Session(SessionType.Race, null, 0, Step(5, WeatherFxType.Rain))]);

        Assert.That(timeline.Start(SessionType.Race, WeatherFxType.Clear), Is.Null);
        Assert.That(timeline.Schedule!.TakeDue(TimeSpan.FromMinutes(5)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.Rain }));
    }

    [Test]
    public void SessionTypeWithoutEntryKeepsTheWeatherAndHasNoSteps()
    {
        var timeline = new SessionWeatherTimeline([Session(SessionType.Race, WeatherFxType.Rain, 0, Step(5))]);

        Assert.That(timeline.Start(SessionType.Practice, WeatherFxType.Clear), Is.Null);
        Assert.That(timeline.Schedule, Is.Null);
    }

    [Test]
    public void SessionChangeDropsThePendingStepsOfThePreviousSession()
    {
        var timeline = new SessionWeatherTimeline([
            Session(SessionType.Qualifying, WeatherFxType.Clear, 60, Step(10, WeatherFxType.OvercastClouds), Step(20, WeatherFxType.Fog)),
            Session(SessionType.Race, WeatherFxType.LightRain, 0, Step(15, WeatherFxType.Rain)),
        ]);

        timeline.Start(SessionType.Qualifying, WeatherFxType.Clear);
        Assert.That(timeline.Schedule!.TakeDue(TimeSpan.FromMinutes(12)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.OvercastClouds }));

        // the race starts before the 20 minute step of the qualifying was due: that step is gone, the race counts from zero
        var start = timeline.Start(SessionType.Race, WeatherFxType.OvercastClouds);
        Assert.That(start!.Weather, Is.EqualTo(WeatherFxType.LightRain));
        Assert.That(start.TransitionSeconds, Is.Zero);
        Assert.That(timeline.Schedule!.DelayUntilNext(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(15)));
        Assert.That(timeline.Schedule.TakeDue(TimeSpan.FromMinutes(20)).Select(s => s.Weather), Is.EqualTo(new[] { WeatherFxType.Rain }));
        Assert.That(timeline.Schedule.IsFinished, Is.True);

        // a session without an entry drops the race's steps too
        timeline.Start(SessionType.Booking, WeatherFxType.Rain);
        Assert.That(timeline.Schedule, Is.Null);
    }

    [Test]
    public void RestartOfTheSameSessionReappliesTheStartWeatherAndItsSteps()
    {
        var timeline = new SessionWeatherTimeline([Session(SessionType.Race, WeatherFxType.Clear, 30, Step(10, WeatherFxType.Rain))]);

        timeline.Start(SessionType.Race, WeatherFxType.Clear);
        timeline.Schedule!.TakeDue(TimeSpan.FromMinutes(11));
        Assert.That(timeline.Schedule.IsFinished, Is.True);

        // restarted after the rain step: back to clear, the rain comes again after 10 minutes of the new session
        var start = timeline.Start(SessionType.Race, WeatherFxType.Rain);
        Assert.That(start!.Weather, Is.EqualTo(WeatherFxType.Clear));
        Assert.That(start.TransitionSeconds, Is.EqualTo(30));
        Assert.That(timeline.Schedule!.IsFinished, Is.False);
        Assert.That(timeline.Schedule.DelayUntilNext(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(10)));
    }

    [Test]
    public void SessionStepsWaitWhileTheRaceGridWaits()
    {
        // the session clock is negative during the wait time of a race
        var timeline = new SessionWeatherTimeline([Session(SessionType.Race, steps: Step(0, WeatherFxType.Rain))]);
        timeline.Start(SessionType.Race, WeatherFxType.Clear);

        Assert.That(timeline.Schedule!.TakeDue(TimeSpan.FromSeconds(-30)), Is.Empty);
        Assert.That(timeline.Schedule.DelayUntilNext(TimeSpan.FromSeconds(-30)), Is.EqualTo(TimeSpan.FromSeconds(30)));
    }

    [Test]
    public void TimelineWithoutSessionsIsEmpty()
    {
        Assert.That(new SessionWeatherTimeline([]).IsEmpty, Is.True);
        Assert.That(new SessionWeatherTimeline([]).Start(SessionType.Race, WeatherFxType.Clear), Is.Null);
    }
}
