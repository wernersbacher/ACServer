using System.Diagnostics;
using System.Threading.Channels;
using AssettoServer.Server;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Weather;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace ScheduledWeatherPlugin;

/// <summary>
/// Changes the weather at fixed times: <see cref="ScheduledWeatherConfiguration.Steps"/> on one timeline from the server
/// start, <see cref="ScheduledWeatherConfiguration.Sessions"/> from the start of each session. The weather at the server
/// start is the one of server_cfg.ini.
/// </summary>
public class ScheduledWeather : BackgroundService
{
    // Task.Delay accepts at most about 49 days; longer waits are split
    private static readonly TimeSpan MaxDelay = TimeSpan.FromDays(1);

    private readonly IScheduledWeatherHost _host;
    private readonly WeatherSchedule _schedule;
    private readonly SessionWeatherTimeline _timeline;
    private readonly IDisposable? _sessionChangedSubscription;

    // The session whose steps run, compared by reference: a restart of the same session type is a new SessionState
    private SessionState? _session;

    // Wakes the loop when a session starts. Only a signal: the loop reads the current session itself, so a burst of
    // session changes ends in the latest session, and the first session (started before the loop runs, with or without
    // this service having seen its event) is handled exactly once.
    private readonly Channel<bool> _sessionStarted = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public ScheduledWeather(ScheduledWeatherConfiguration configuration, WeatherManager weatherManager, IWeatherTypeProvider weatherTypeProvider,
        SessionManager sessionManager)
        : this(configuration, new ServerScheduledWeatherHost(weatherManager, weatherTypeProvider, sessionManager)) { }

    internal ScheduledWeather(ScheduledWeatherConfiguration configuration, IScheduledWeatherHost host)
    {
        _host = host;
        _schedule = new WeatherSchedule(configuration.Steps);
        _timeline = new SessionWeatherTimeline(configuration.Sessions);

        // Runs under the session lock of the SessionManager: only signal the loop
        if (!_timeline.IsEmpty)
            _sessionChangedSubscription = _host.OnSessionChanged(() => _sessionStarted.Writer.TryWrite(true));
    }

    public override void Dispose()
    {
        _sessionChangedSubscription?.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = Stopwatch.StartNew();
        LogConfiguration();

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = RunOnce(clock.Elapsed);

            if (_timeline.IsEmpty)
            {
                // only the timeline from the server start: done after its last step
                if (delay == null)
                    break;

                await Task.Delay(delay.Value < MaxDelay ? delay.Value : MaxDelay, stoppingToken);
                continue;
            }

            await WaitForStepOrSessionAsync(delay, stoppingToken);
        }
    }

    /// <summary>
    /// One pass of the loop: starts the current session if it is a new one, applies the due steps of both timelines and
    /// returns the time until the next step (null when no step is pending).
    /// </summary>
    /// <param name="sinceServerStart">Elapsed time of the timeline of the top-level steps.</param>
    internal TimeSpan? RunOnce(TimeSpan sinceServerStart)
    {
        _sessionStarted.Reader.TryRead(out _);
        if (!_timeline.IsEmpty && _host.CurrentSession is { } current && !ReferenceEquals(current, _session))
        {
            _session = current;
            StartSession(current);
        }

        foreach (var step in _schedule.TakeDue(sinceServerStart))
            Apply(step.Weather, step.TransitionSeconds, $"after {step.AfterMinutes} minutes since the server start");

        if (_session != null && _timeline.Schedule is { } sessionSchedule)
        {
            foreach (var step in sessionSchedule.TakeDue(SessionElapsed(_session)))
                Apply(step.Weather, step.TransitionSeconds, $"after {step.AfterMinutes} minutes of the {_session.Configuration.Type} session");
        }

        return Earliest(_schedule.DelayUntilNext(sinceServerStart),
            _session != null ? _timeline.Schedule?.DelayUntilNext(SessionElapsed(_session)) : null);
    }

    /// <summary>True while a session start is signalled and not yet taken by <see cref="RunOnce"/>.</summary>
    internal bool SessionStartPending => _sessionStarted.Reader.Count > 0;

    private async Task WaitForStepOrSessionAsync(TimeSpan? delay, CancellationToken stoppingToken)
    {
        if (delay == TimeSpan.Zero)
            return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var sessionStarted = _sessionStarted.Reader.WaitToReadAsync(cts.Token).AsTask();
        var timeout = Task.Delay(delay is { } d && d < MaxDelay ? d : MaxDelay, cts.Token);
        await Task.WhenAny(sessionStarted, timeout);
        await cts.CancelAsync();
    }

    private static TimeSpan? Earliest(TimeSpan? a, TimeSpan? b) =>
        a == null ? b : b == null ? a : a < b ? a : b;

    // The session clock the drivers see: a race starts after its wait time, so a negative time while the grid waits
    private TimeSpan SessionElapsed(SessionState session) =>
        TimeSpan.FromMilliseconds(_host.ServerTimeMilliseconds - session.StartTimeMilliseconds);

    private void StartSession(SessionState session)
    {
        var type = session.Configuration.Type;
        ScheduledWeatherStep? start;
        try
        {
            start = _timeline.Start(type, _host.UpcomingWeather);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error starting the scheduled weather of the {SessionType} session", type);
            return;
        }

        if (_timeline.Schedule == null)
        {
            Log.Information("Scheduled weather: no entry for the {SessionType} session, the weather stays", type);
            return;
        }

        Log.Information("Scheduled weather: {SessionType} session started, {Steps} weather steps scheduled", type, _timeline.Schedule.Steps.Count);
        if (start != null)
            Apply(start.Weather, start.TransitionSeconds, $"at the start of the {type} session");
    }

    private void LogConfiguration()
    {
        foreach (var step in _schedule.Steps)
        {
            Log.Information("Scheduled weather: {WeatherType} after {AfterMinutes} minutes, transition {TransitionSeconds} seconds",
                step.Weather, step.AfterMinutes, step.TransitionSeconds);
        }

        foreach (var session in _timeline.Sessions)
        {
            Log.Information("Scheduled weather of the {SessionType} session: start weather {StartWeather}, transition {TransitionSeconds} seconds",
                session.Session, session.StartWeather?.ToString() ?? "unchanged", session.StartTransitionSeconds);
            foreach (var step in session.Steps)
            {
                Log.Information("Scheduled weather of the {SessionType} session: {WeatherType} after {AfterMinutes} minutes, transition {TransitionSeconds} seconds",
                    session.Session, step.Weather, step.AfterMinutes, step.TransitionSeconds);
            }
        }
    }

    private void Apply(WeatherFxType weather, int transitionSeconds, string when)
    {
        try
        {
            // the upcoming weather is the one the server shows or is fading to
            if (_host.UpcomingWeather == weather)
            {
                Log.Information("Scheduled weather step {When} skipped, weather is already {WeatherType}", when, weather);
                return;
            }

            Log.Information("Scheduled weather transitioning to {WeatherType} {When}, transition duration {TransitionDuration} seconds",
                weather, when, transitionSeconds);

            _host.SetWeather(weather, transitionSeconds);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during scheduled weather update");
        }
    }
}
