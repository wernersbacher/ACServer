using System;
using System.Threading;

namespace AssettoServer.Server;

/// <summary>
/// Feeds what the server sees of the connections (ping samples, accepted and stale position updates, ghost phases) into a
/// <see cref="StewardConnectionQualityTracker"/> and turns its reports into connection_quality server events
/// (docs/acpitwall-bridge.md, "Connection quality"). Position updates and ping samples are only counted while ACPitwall
/// asks for connection_quality; the reports are made on the game loop every <see cref="TickIntervalMs"/>.
/// </summary>
internal sealed class ServerStewardConnectionQualityMonitor : IStewardConnectionQualitySink
{
    /// <summary>How often the game loop looks for due reports.</summary>
    internal const long TickIntervalMs = 250;

    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly bool _ghosting;
    private readonly Func<long> _wallClock;
    private StewardConnectionQualityTracker? _tracker;
    private bool[] _subscribed = [];
    private int _wantedVersion = -1;
    private readonly Lock _lock = new();
    private long _lastTick = long.MinValue / 2;

    public ServerStewardConnectionQualityMonitor(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager,
        ACServer server, ConnectionGhostService ghostService)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _ghosting = ghostService.IsEnabled;
        _wallClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        entryCarManager.ClientConnected += (client, _) => Attach(client.EntryCar, client.Guid);
        entryCarManager.ClientDisconnected += (client, _) => _tracker?.Disconnect(client.SessionId, _sessionManager.ServerTimeMilliseconds);
        sessionManager.SessionChanged += (_, _) => _tracker?.ResetSession(_sessionManager.ServerTimeMilliseconds);
        ghostService.GhostStarted += (_, args) => Tracker()?.GhostStarted(args.EntryCar.SessionId, args.Client.Guid, args.StartTimeMilliseconds);
        ghostService.GhostEnded += (_, args) => Tracker()?.GhostEnded(args.EntryCar.SessionId, args.Client.Guid, args.StartTimeMilliseconds + args.DurationMilliseconds);
        server.Update += (_, _) => OnUpdate();
    }

    /// <summary>The ghost phases of a driver in the current session (zero before the first connection).</summary>
    public StewardGhostTotals GhostTotals(ulong guid) => _tracker?.GhostTotals(guid, _sessionManager.ServerTimeMilliseconds) ?? default;

    private StewardConnectionQualityTracker? Tracker()
    {
        var tracker = Volatile.Read(ref _tracker);
        if (tracker != null || _entryCarManager.EntryCars.Length == 0)
            return tracker;

        // the entry cars exist once the server started, the first connection comes after that
        var created = new StewardConnectionQualityTracker(_entryCarManager.EntryCars.Length, _ghosting, this);
        return Interlocked.CompareExchange(ref _tracker, created, null) ?? created;
    }

    private void Attach(EntryCar car, ulong guid)
    {
        var tracker = Tracker();
        if (tracker == null || car.IsSpectator)
            return;

        lock (_lock)
        {
            if (_subscribed.Length == 0)
                _subscribed = new bool[_entryCarManager.EntryCars.Length];
            if ((uint)car.SessionId < (uint)_subscribed.Length && !_subscribed[car.SessionId])
            {
                _subscribed[car.SessionId] = true;
                car.PositionUpdateApplied += c => _tracker?.PositionUpdate(c.SessionId, c.LastPositionUpdateTime);
                car.PositionUpdateRejected += c => _tracker?.StaleUpdate(c.SessionId);
                car.PingSampled += (c, rtt) => _tracker?.PingSample(c.SessionId, rtt, c.Ping, c.TimeOffset);
            }
        }

        if (guid != 0)
            tracker.Connect(car.SessionId, guid, _sessionManager.ServerTimeMilliseconds);
    }

    private void OnUpdate()
    {
        var now = _sessionManager.ServerTimeMilliseconds;
        if (now - _lastTick < TickIntervalMs)
            return;
        _lastTick = now;

        var tracker = _tracker;
        if (tracker == null)
            return;

        var version = _queue.WantedVersion;
        if (version != _wantedVersion)
        {
            _wantedVersion = version;
            var wanted = _queue.IsWanted(StewardEventKinds.ConnectionQuality);
            if (wanted && !tracker.Enabled)
            {
                tracker.Enabled = true;
                // what is known of the connected drivers already; their intervals start now
                foreach (var car in _entryCarManager.EntryCars)
                {
                    if (car is { IsSpectator: false, Client: { Guid: not 0 } client })
                        tracker.Connect(car.SessionId, client.Guid, now, car.LastPositionUpdateTime,
                            car.ClockSync.HasEstimate ? car.Ping : null, car.ClockSync.HasEstimate ? car.TimeOffset : null);
                }
            }
            else if (!wanted)
            {
                tracker.Enabled = false;
            }
        }

        tracker.Tick(now);
    }

    public void ConnectionQuality(in StewardConnectionQualityReport r)
    {
        if ((uint)r.Car >= (uint)_entryCarManager.EntryCars.Length || _entryCarManager.EntryCars[r.Car].Client is not { } client || client.Guid != r.Guid)
            return;
        var now = _sessionManager.ServerTimeMilliseconds;
        var e = ServerStewardEventSource.Event(StewardEventKinds.ConnectionQuality, r.Car, r.Guid, _sessionManager.StewardSession,
            _sessionManager.CurrentSessionIndex, r.TimeMs, _wallClock() - Math.Max(0, now - r.TimeMs));
        _queue.Add(ToEvent(e, r));
    }

    /// <summary>The payload of a connection_quality event.</summary>
    internal static StewardEvent ToEvent(StewardEvent header, in StewardConnectionQualityReport r) => header with
    {
        Reason = r.Trigger, IntervalMs = r.IntervalMs,
        PingMs = r.PingMs, PingSamples = r.PingSamples, PingMaxMs = r.PingMaxMs, JitterMs = r.JitterMs,
        ClockOffsetMs = r.ClockOffsetMs, ClockOffsetChangeMs = r.ClockOffsetChangeMs,
        UpdatesPerSec = r.UpdatesPerSec, StaleUpdates = r.StaleUpdates, GapMaxMs = r.GapMaxMs,
        GhostPhases = r.GhostPhases, GhostMs = r.GhostMs, Ghosted = r.Ghosted,
    };
}
