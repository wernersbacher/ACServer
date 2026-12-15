using System;
using System.Globalization;
using System.Threading;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;

namespace AssettoServer.Server;

/// <summary>
/// Feeds the accepted position updates and the collision reports of the connected cars into a
/// <see cref="StewardIncidentRecorder"/> while ACPitwall asks for incidents, and turns its clips into server events of
/// the kind incident (docs/acpitwall-bridge.md, "Incidents"). While incidents are not wanted an update costs one version
/// check and nothing is recorded or allocated.
/// </summary>
internal sealed class ServerStewardIncidentRecorder : IStewardIncidentSink, IDisposable
{
    /// <summary>How often open incidents are checked for their end (ms), also when no updates come.</summary>
    internal const int PollIntervalMs = 100;

    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly int _sendRateHz;
    private readonly Func<long> _wallClock;
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private StewardIncidentRecorder? _recorder;
    private bool[] _subscribed = [];
    private int _wantedVersion = -1;

    public ServerStewardIncidentRecorder(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager, ACServerConfiguration configuration)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _sendRateHz = configuration.Server.RefreshRateHz;
        _wallClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        entryCarManager.ClientConnected += (client, _) => Attach(client);
        entryCarManager.ClientDisconnected += (client, _) => _recorder?.ResetCar(client.SessionId, 0);
        sessionManager.SessionChanged += (_, _) => _recorder?.ResetSession();
        _timer = new Timer(_ => Poll(), null, PollIntervalMs, PollIntervalMs);
    }

    private void Attach(ACTcpClient client)
    {
        var car = client.EntryCar;
        lock (_lock)
        {
            if (_recorder == null)
            {
                // the entry cars exist once the server started, the first connection comes after that
                _recorder = new StewardIncidentRecorder(_entryCarManager.EntryCars.Length, _sendRateHz, () => _sessionManager.ServerTimeMilliseconds, this);
                _subscribed = new bool[_entryCarManager.EntryCars.Length];
            }

            if ((uint)car.SessionId < (uint)_subscribed.Length && !_subscribed[car.SessionId])
            {
                _subscribed[car.SessionId] = true;
                car.PositionUpdateApplied += OnPositionUpdate;
            }
        }

        _recorder.ResetCar(car.SessionId, client.Guid);
        client.Collision += (sender, args) =>
        {
            if (Wanted() is not { } recorder)
                return;
            var target = args.TargetCar;
            recorder.Collision(sender.SessionId, sender.Guid, target?.SessionId, target?.Client?.Guid ?? 0, args.Speed, args.Position,
                _sessionManager.StewardSession, _sessionManager.CurrentSessionIndex);
        };
    }

    /// <summary>The recorder, switched on or off when the wanted kinds changed; null when incidents are not wanted.</summary>
    private StewardIncidentRecorder? Wanted()
    {
        var recorder = _recorder;
        if (recorder == null)
            return null;
        var version = _queue.WantedVersion;
        if (version != Volatile.Read(ref _wantedVersion))
        {
            recorder.Enabled = _queue.IsWanted(StewardEventKinds.Incident);
            Volatile.Write(ref _wantedVersion, version);
        }
        return recorder.Enabled ? recorder : null;
    }

    private void OnPositionUpdate(EntryCar car)
    {
        if (Wanted() is not { } recorder || car.Client is not { Guid: not 0 })
            return;
        var status = car.Status;
        recorder.Update(car.SessionId, status.Position, status.Velocity, status.Rotation.X, status.NormalizedPosition, status.Timestamp);
    }

    private void Poll()
    {
        try
        {
            Wanted()?.Poll();
        }
        catch (Exception ex)
        {
            // a timer callback must never throw (it would end the process)
            Serilog.Log.Error(ex, "Closing the incidents for ACPitwall failed unexpectedly");
        }
    }

    public void Incident(StewardIncidentClip clip) => _queue.Add(ToEvent(clip, _wallClock() - Math.Max(0, _sessionManager.ServerTimeMilliseconds - clip.TimeMs)));

    /// <summary>The server event of a clip; wallTimeMs is the wall clock of the first collision.</summary>
    internal static StewardEvent ToEvent(StewardIncidentClip clip, long wallTimeMs)
    {
        var e = ServerStewardEventSource.Event(StewardEventKinds.Incident, clip.CarId, clip.Guid, clip.Session, clip.SessionIndex, clip.TimeMs, wallTimeMs);
        if (clip.Contacts.Length > 0)
        {
            var first = clip.Contacts[0];
            e = e.WithPosition(first.Position) with { OtherCarId = first.OtherCarId, SpeedKmh = first.SpeedKmh };
        }

        return e with
        {
            FromMs = clip.FromMs - clip.TimeMs,
            ToMs = clip.ToMs - clip.TimeMs,
            Contacts = new StewardIncidentContacts(clip.Contacts, clip.TimeMs),
            Cars = Cars(clip.Cars, clip.TimeMs),
            Nearby = Cars(clip.Nearby, clip.TimeMs),
        };
    }

    private static StewardIncidentCar[] Cars(StewardIncidentTrack[] tracks, long baseMs) =>
        Array.ConvertAll(tracks, track => new StewardIncidentCar(track.CarId, track.Guid.ToString(CultureInfo.InvariantCulture), new StewardClipSamples(track.Samples, baseMs))
        {
            Left = track.Left ? true : null,
        });

    public void Dispose() => _timer.Dispose();
}
