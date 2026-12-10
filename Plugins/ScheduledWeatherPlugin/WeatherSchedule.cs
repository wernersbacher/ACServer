namespace ScheduledWeatherPlugin;

/// <summary>
/// Which steps are due at a given time since the start. Pure: the caller passes the elapsed time of a monotonic clock,
/// so a slow step does not shift the following ones.
/// </summary>
public sealed class WeatherSchedule
{
    private readonly List<ScheduledWeatherStep> _steps;
    private int _next;

    public WeatherSchedule(IEnumerable<ScheduledWeatherStep> steps)
    {
        // OrderBy is stable: steps with the same time keep the order of the configuration
        _steps = steps.OrderBy(s => s.AfterMinutes).ToList();
    }

    public IReadOnlyList<ScheduledWeatherStep> Steps => _steps;

    public bool IsFinished => _next >= _steps.Count;

    /// <summary>Returns the steps that are due at <paramref name="elapsed"/> and not taken yet, in order.</summary>
    public IReadOnlyList<ScheduledWeatherStep> TakeDue(TimeSpan elapsed)
    {
        var start = _next;
        while (_next < _steps.Count && _steps[_next].After <= elapsed)
        {
            _next++;
        }

        return _steps.GetRange(start, _next - start);
    }

    /// <summary>Time until the next step is due (zero if it is due already), null once every step was taken.</summary>
    public TimeSpan? DelayUntilNext(TimeSpan elapsed)
    {
        if (IsFinished)
            return null;

        var delay = _steps[_next].After - elapsed;
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }
}
