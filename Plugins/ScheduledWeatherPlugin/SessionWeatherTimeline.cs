using AssettoServer.Shared.Model;
using AssettoServer.Shared.Weather;

namespace ScheduledWeatherPlugin;

/// <summary>
/// The weather of the running session (<see cref="ScheduledWeatherConfiguration.Sessions"/>). Pure: the caller tells it
/// when a session starts and passes the elapsed session time of a monotonic clock to <see cref="Schedule"/>.
/// </summary>
public sealed class SessionWeatherTimeline
{
    private readonly Dictionary<SessionType, ScheduledWeatherSession> _sessions = new();

    public SessionWeatherTimeline(IEnumerable<ScheduledWeatherSession> sessions)
    {
        foreach (var session in sessions)
        {
            // the validator refuses duplicates; the first entry would win
            if (session.Session is { } type)
                _sessions.TryAdd(type, session);
        }
    }

    public bool IsEmpty => _sessions.Count == 0;

    public IReadOnlyCollection<ScheduledWeatherSession> Sessions => _sessions.Values;

    /// <summary>The steps of the running session, null when it has no entry (or no session started yet).</summary>
    public WeatherSchedule? Schedule { get; private set; }

    /// <summary>
    /// Starts a session (also a restart of the same one): drops the steps of the previous session that are still
    /// pending and schedules the steps of <paramref name="type"/> from zero. Returns the start weather to fade to, null
    /// when the session keeps the weather (no entry, no StartWeather or it is already the upcoming weather).
    /// </summary>
    public ScheduledWeatherStep? Start(SessionType type, WeatherFxType upcomingWeather)
    {
        if (!_sessions.TryGetValue(type, out var session))
        {
            Schedule = null;
            return null;
        }

        Schedule = new WeatherSchedule(session.Steps);

        if (session.StartWeather is not { } start || start == upcomingWeather)
            return null;

        return new ScheduledWeatherStep { AfterMinutes = 0, Weather = start, TransitionSeconds = session.StartTransitionSeconds };
    }
}
