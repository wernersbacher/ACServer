using AssettoServer.Server;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Weather;
using ScheduledWeatherPlugin;

namespace AssettoServer.Tests;

/// <summary>
/// The loop of <see cref="ScheduledWeather"/> (one pass = <see cref="ScheduledWeather.RunOnce"/>) against a fake server:
/// session detection, the session clock and the server-start timeline.
/// </summary>
public class ScheduledWeatherLoopTests
{
    private sealed class FakeHost : IScheduledWeatherHost
    {
        private Action? _sessionChanged;

        public SessionState? CurrentSession { get; set; }
        public long ServerTimeMilliseconds { get; set; }
        public WeatherFxType UpcomingWeather { get; set; } = WeatherFxType.Clear;
        public List<(WeatherFxType Weather, int TransitionSeconds)> Applied { get; } = [];

        public void SetWeather(WeatherFxType weather, int transitionSeconds)
        {
            lock (Applied)
                Applied.Add((weather, transitionSeconds));
            UpcomingWeather = weather;
        }

        public IDisposable OnSessionChanged(Action handler)
        {
            _sessionChanged += handler;
            return new Subscription(() => _sessionChanged -= handler);
        }

        public bool HasSubscribers => _sessionChanged != null;

        public IReadOnlyList<WeatherFxType> AppliedWeathers()
        {
            lock (Applied)
                return Applied.Select(a => a.Weather).ToList();
        }

        /// <summary>Starts a session like SessionManager.SetSessionCore: a race starts after its wait time.</summary>
        public SessionState StartSession(SessionType type, uint waitTimeSeconds = 0, bool raiseEvent = true)
        {
            var session = new SessionState(new SessionConfiguration { Type = type, WaitTime = waitTimeSeconds }, () => ServerTimeMilliseconds)
            {
                StartTimeMilliseconds = ServerTimeMilliseconds + (type == SessionType.Race ? waitTimeSeconds * 1000L : 0)
            };
            CurrentSession = session;
            if (raiseEvent)
                _sessionChanged?.Invoke();
            return session;
        }

        public void Advance(TimeSpan time) => ServerTimeMilliseconds += (long)time.TotalMilliseconds;

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private static ScheduledWeatherStep Step(double afterMinutes, WeatherFxType weather, int transitionSeconds = 300) =>
        new() { AfterMinutes = afterMinutes, Weather = weather, TransitionSeconds = transitionSeconds };

    private static ScheduledWeatherSession Session(SessionType type, WeatherFxType? startWeather, int startTransitionSeconds = 60,
        params ScheduledWeatherStep[] steps) =>
        new() { Session = type, StartWeather = startWeather, StartTransitionSeconds = startTransitionSeconds, Steps = steps.ToList() };

    private static ScheduledWeather Create(FakeHost host, List<ScheduledWeatherStep>? steps = null, params ScheduledWeatherSession[] sessions) =>
        new(new ScheduledWeatherConfiguration { Steps = steps ?? [], Sessions = sessions.ToList() }, host);

    [Test]
    public void RestartOfTheSameSessionTypeIsDetectedByReference()
    {
        var host = new FakeHost();
        using var weather = Create(host, null, Session(SessionType.Qualifying, WeatherFxType.Clear, 30, Step(10, WeatherFxType.Rain)));

        host.StartSession(SessionType.Qualifying);
        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(host.Applied, Is.Empty, "the start weather is already upcoming");

        host.Advance(TimeSpan.FromMinutes(12));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(12)), Is.Null);
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Rain }));

        // same session object again: nothing new
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(12)), Is.Null);
        Assert.That(host.Applied, Has.Count.EqualTo(1));

        // a restart is a new SessionState of the same type: start weather again, steps from zero
        host.StartSession(SessionType.Qualifying);
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(12)), Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(host.Applied, Is.EqualTo(new[] { (WeatherFxType.Rain, 300), (WeatherFxType.Clear, 30) }));

        host.Advance(TimeSpan.FromMinutes(9));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(21)), Is.EqualTo(TimeSpan.FromMinutes(1)));
        host.Advance(TimeSpan.FromMinutes(1));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(22)), Is.Null);
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Rain, WeatherFxType.Clear, WeatherFxType.Rain }));
    }

    [Test]
    public void RaceStepsAreHeldDuringTheWaitTimeAndAStepAtZeroFiresAtTheGreenLight()
    {
        var host = new FakeHost { ServerTimeMilliseconds = 100_000 };
        using var weather = Create(host, null,
            Session(SessionType.Race, WeatherFxType.OvercastClouds, 0, Step(0, WeatherFxType.LightRain), Step(5, WeatherFxType.Rain)));

        host.StartSession(SessionType.Race, waitTimeSeconds: 60);

        // the start weather comes at once, the steps wait for the green light 60 seconds later
        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(host.Applied, Is.EqualTo(new[] { (WeatherFxType.OvercastClouds, 0) }));

        host.Advance(TimeSpan.FromSeconds(59.9));
        Assert.That(weather.RunOnce(TimeSpan.FromSeconds(59.9)), Is.EqualTo(TimeSpan.FromMilliseconds(100)));
        Assert.That(host.Applied, Has.Count.EqualTo(1));

        host.Advance(TimeSpan.FromMilliseconds(100));
        Assert.That(weather.RunOnce(TimeSpan.FromSeconds(60)), Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.OvercastClouds, WeatherFxType.LightRain }));

        host.Advance(TimeSpan.FromMinutes(5));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(6)), Is.Null);
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.OvercastClouds, WeatherFxType.LightRain, WeatherFxType.Rain }));
    }

    [Test]
    public void ABurstOfSessionChangesEndsInTheLatestSession()
    {
        var host = new FakeHost();
        using var weather = Create(host, null,
            Session(SessionType.Practice, WeatherFxType.Fog, 10, Step(1, WeatherFxType.Fog)),
            Session(SessionType.Qualifying, WeatherFxType.OvercastClouds, 20, Step(2, WeatherFxType.LightRain)),
            Session(SessionType.Race, WeatherFxType.Rain, 30, Step(3, WeatherFxType.HeavyRain)));

        host.StartSession(SessionType.Practice);
        host.StartSession(SessionType.Qualifying);
        host.StartSession(SessionType.Race);

        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(3)));
        Assert.That(host.Applied, Is.EqualTo(new[] { (WeatherFxType.Rain, 30) }));
        Assert.That(weather.SessionStartPending, Is.False, "the burst leaves no signal behind");

        host.Advance(TimeSpan.FromMinutes(3));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(3)), Is.Null);
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Rain, WeatherFxType.HeavyRain }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TheFirstSessionIsHandledExactlyOnce(bool eventSeen)
    {
        var host = new FakeHost { UpcomingWeather = WeatherFxType.Rain };
        var sessions = new[] { Session(SessionType.Practice, WeatherFxType.Clear, 60, Step(10, WeatherFxType.Fog)) };

        // the first session started before the service existed (event never seen) or after its constructor subscribed
        if (!eventSeen)
            host.StartSession(SessionType.Practice);
        using var weather = Create(host, null, sessions);
        if (eventSeen)
            host.StartSession(SessionType.Practice);
        Assert.That(weather.SessionStartPending, Is.EqualTo(eventSeen));

        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(weather.SessionStartPending, Is.False);
        Assert.That(host.Applied, Is.EqualTo(new[] { (WeatherFxType.Clear, 60) }));

        // further passes (a wake-up by a stale signal or the timeout) do not start it again
        host.Advance(TimeSpan.FromMinutes(5));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(5)), Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(host.Applied, Has.Count.EqualTo(1));
    }

    [Test]
    public void StartWeatherOfTheFirstSessionIsNotReappliedWhenItIsAlreadyUpcoming()
    {
        // the server applied [WEATHER_0] of server_cfg.ini, which is the start weather of the first session
        var host = new FakeHost { UpcomingWeather = WeatherFxType.Clear };
        host.StartSession(SessionType.Practice);
        using var weather = Create(host, null, Session(SessionType.Practice, WeatherFxType.Clear, 60, Step(10, WeatherFxType.Fog)));

        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(10)));
        Assert.That(host.Applied, Is.Empty);

        host.Advance(TimeSpan.FromMinutes(10));
        weather.RunOnce(TimeSpan.FromMinutes(10));
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Fog }));
    }

    [Test]
    public void NoSessionYetRunsNothing()
    {
        var host = new FakeHost();
        using var weather = Create(host, null, Session(SessionType.Practice, WeatherFxType.Fog));

        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.Null);
        Assert.That(host.Applied, Is.Empty);
    }

    [Test]
    public void LegacyStepsRunOnTheServerStartTimeline()
    {
        var host = new FakeHost();
        using var weather = Create(host, [Step(10, WeatherFxType.OvercastClouds), Step(30, WeatherFxType.Rain)]);
        Assert.That(host.HasSubscribers, Is.False, "without sessions the service does not listen to session changes");

        // sessions come and go (and the session clock restarts), the steps follow the server start only
        host.StartSession(SessionType.Practice);
        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(10)));

        host.Advance(TimeSpan.FromMinutes(8));
        host.StartSession(SessionType.Qualifying);
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(8)), Is.EqualTo(TimeSpan.FromMinutes(2)));
        Assert.That(host.Applied, Is.Empty);

        host.Advance(TimeSpan.FromMinutes(2));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(10)), Is.EqualTo(TimeSpan.FromMinutes(20)));
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.OvercastClouds }));

        host.Advance(TimeSpan.FromMinutes(25));
        host.StartSession(SessionType.Race);
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(35)), Is.Null, "null ends the loop of a legacy schedule");
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.OvercastClouds, WeatherFxType.Rain }));
    }

    [Test]
    public void LegacyStepsKeepTheirTimelineNextToSessionSteps()
    {
        var host = new FakeHost();
        using var weather = Create(host, [Step(10, WeatherFxType.Fog, 0)],
            Session(SessionType.Practice, null, 0, Step(8, WeatherFxType.LightRain, 0)));

        host.StartSession(SessionType.Practice);
        Assert.That(weather.RunOnce(TimeSpan.Zero), Is.EqualTo(TimeSpan.FromMinutes(8)));

        // a restart at 5 minutes moves the session step to 13 minutes, the server-start step stays at 10
        host.Advance(TimeSpan.FromMinutes(5));
        host.StartSession(SessionType.Practice);
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(5)), Is.EqualTo(TimeSpan.FromMinutes(5)));

        host.Advance(TimeSpan.FromMinutes(5));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(10)), Is.EqualTo(TimeSpan.FromMinutes(3)));
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Fog }));

        host.Advance(TimeSpan.FromMinutes(3));
        Assert.That(weather.RunOnce(TimeSpan.FromMinutes(13)), Is.Null);
        Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Fog, WeatherFxType.LightRain }));
    }

    [Test]
    public void DisposeStopsListeningToSessionChanges()
    {
        var host = new FakeHost();
        var weather = Create(host, null, Session(SessionType.Race, WeatherFxType.Rain));
        Assert.That(host.HasSubscribers, Is.True);

        weather.Dispose();
        Assert.That(host.HasSubscribers, Is.False);
    }

    [Test]
    public async Task TheRunningServiceWakesUpForANewSession()
    {
        var host = new FakeHost();
        using var weather = Create(host, null, Session(SessionType.Race, WeatherFxType.Rain, 0));
        host.StartSession(SessionType.Practice);

        await weather.StartAsync(CancellationToken.None);
        try
        {
            // nothing is pending: the loop waits for a session start (its timeout would be a day)
            await Task.Delay(100);
            Assert.That(host.Applied, Is.Empty);

            host.StartSession(SessionType.Race);
            await WaitUntil(() => host.AppliedWeathers().Count > 0);
            Assert.That(host.AppliedWeathers(), Is.EqualTo(new[] { WeatherFxType.Rain }));
        }
        finally
        {
            await weather.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("condition not met within 5 seconds");
            await Task.Delay(10);
        }
    }
}
