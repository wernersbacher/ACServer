using AssettoServer.Server;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Weather;

namespace ScheduledWeatherPlugin;

/// <summary>
/// The server side of <see cref="ScheduledWeather"/>: the running session and the weather. A seam so the loop can be
/// tested without a server.
/// </summary>
internal interface IScheduledWeatherHost
{
    SessionState? CurrentSession { get; }

    /// <summary>The clock of <see cref="SessionState.StartTimeMilliseconds"/>.</summary>
    long ServerTimeMilliseconds { get; }

    /// <summary>The weather the server shows or is fading to.</summary>
    WeatherFxType UpcomingWeather { get; }

    void SetWeather(WeatherFxType weather, int transitionSeconds);

    /// <summary>Calls <paramref name="handler"/> on every session start until the result is disposed.</summary>
    IDisposable OnSessionChanged(Action handler);
}

internal sealed class ServerScheduledWeatherHost : IScheduledWeatherHost
{
    private readonly WeatherManager _weatherManager;
    private readonly IWeatherTypeProvider _weatherTypeProvider;
    private readonly SessionManager _sessionManager;

    public ServerScheduledWeatherHost(WeatherManager weatherManager, IWeatherTypeProvider weatherTypeProvider, SessionManager sessionManager)
    {
        _weatherManager = weatherManager;
        _weatherTypeProvider = weatherTypeProvider;
        _sessionManager = sessionManager;
    }

    public SessionState? CurrentSession => _sessionManager.CurrentSession;

    public long ServerTimeMilliseconds => _sessionManager.ServerTimeMilliseconds;

    public WeatherFxType UpcomingWeather => _weatherManager.CurrentWeather.UpcomingType.WeatherFxType;

    public void SetWeather(WeatherFxType weather, int transitionSeconds)
    {
        var last = _weatherManager.CurrentWeather;
        var next = _weatherTypeProvider.GetWeatherType(weather);

        _weatherManager.SetWeather(new WeatherData(last.Type, next)
        {
            TransitionDuration = transitionSeconds * 1_000,
            TemperatureAmbient = last.TemperatureAmbient,
            TemperatureRoad = (float)WeatherUtils.GetRoadTemperature(_weatherManager.CurrentDateTime.TimeOfDay.TickOfDay / 10_000_000.0, last.TemperatureAmbient,
                next.TemperatureCoefficient),
            Pressure = last.Pressure,
            Humidity = next.Humidity,
            WindSpeed = last.WindSpeed,
            WindDirection = last.WindDirection,
            RainIntensity = last.RainIntensity,
            RainWetness = last.RainWetness,
            RainWater = last.RainWater,
            TrackGrip = last.TrackGrip
        });
    }

    public IDisposable OnSessionChanged(Action handler)
    {
        EventHandler<SessionManager, SessionChangedEventArgs> forward = (_, _) => handler();
        _sessionManager.SessionChanged += forward;
        return new Unsubscribe(() => _sessionManager.SessionChanged -= forward);
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
