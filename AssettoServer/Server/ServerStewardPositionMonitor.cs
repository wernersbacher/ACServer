using System;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Feeds the position updates of the connected cars into a <see cref="StewardPositionTracker"/> while ACPitwall asks for
/// one of its kinds (drs_crossing, wrong_way, jump) and turns what it finds into server events
/// (docs/acpitwall-bridge.md). The DRS zones are those AssettoServer loaded from the track's drs_zones.ini (ACPitwall
/// switches that file for events without DRS, so a disabled track has only the tiny zone of the disable file, which is
/// skipped like ACPitwall does); with EnableGlobalDrs there are no detection points to report.
/// </summary>
internal sealed class ServerStewardPositionMonitor : IStewardPositionSink
{
    /// <summary>A zone shorter than this (laps) is not usable (the zone of ACPitwall's disable file is 0.0001).</summary>
    internal const float MinZoneLength = 0.001f;

    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly Func<long> _wallClock;
    private readonly IReadOnlyList<StewardDrsDetection> _zones;
    private StewardPositionTracker? _tracker;
    private bool[] _subscribed = [];
    private int _wantedVersion = -1;
    private bool _anyWanted;

    public ServerStewardPositionMonitor(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager, ACServerConfiguration configuration)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _wallClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _zones = configuration.Extra.EnableGlobalDrs ? [] : UsableZones(configuration.DrsZones.Zones);

        entryCarManager.ClientConnected += (client, _) => Attach(client.EntryCar);
        entryCarManager.ClientDisconnected += (client, _) => _tracker?.ResetCar(client.SessionId, false);
        sessionManager.SessionChanged += (_, _) => _tracker?.ResetSession(!IsRace());
        sessionManager.CarSentToPits += (client, _) => _tracker?.ExpectBox(client.SessionId);
    }

    /// <summary>The usable zones of drs_zones.ini with their index in the file.</summary>
    internal static IReadOnlyList<StewardDrsDetection> UsableZones(IReadOnlyList<Configuration.Kunos.DrsZones.DrsZone> zones)
    {
        var usable = new List<StewardDrsDetection>();
        for (var i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (z.Detection is < 0 or > 1 || z.Start is < 0 or > 1 || z.End is < 0 or > 1)
                continue;
            var length = z.End - z.Start;
            if (length < 0)
                length += 1;
            if (length < MinZoneLength)
                continue;
            usable.Add(new StewardDrsDetection(i, z.Detection));
        }
        return usable;
    }

    private bool IsRace() => _sessionManager.CurrentSession?.Configuration.Type == SessionType.Race;

    private void Attach(EntryCar car)
    {
        if (_tracker == null)
        {
            // the entry cars exist once the server started, the first connection comes after that
            _tracker = new StewardPositionTracker(_entryCarManager.EntryCars.Length, _zones, this);
            _subscribed = new bool[_entryCarManager.EntryCars.Length];
            if (_zones.Count > 0)
                Log.Information("ACPitwall position checks: {Count} DRS detection point(s)", _zones.Count);
        }

        _tracker.ResetCar(car.SessionId, !IsRace());
        if ((uint)car.SessionId < (uint)_subscribed.Length && !_subscribed[car.SessionId])
        {
            _subscribed[car.SessionId] = true;
            car.PositionUpdateApplied += OnPositionUpdate;
        }
    }

    private void OnPositionUpdate(EntryCar car)
    {
        var tracker = _tracker;
        if (tracker == null)
            return;

        var version = _queue.WantedVersion;
        if (version != _wantedVersion)
        {
            tracker.TrackCrossings = _zones.Count > 0 && _queue.IsWanted(StewardEventKinds.DrsCrossing);
            tracker.TrackWrongWay = _queue.IsWanted(StewardEventKinds.WrongWay);
            tracker.TrackJumps = _queue.IsWanted(StewardEventKinds.Jump);
            _anyWanted = tracker.TrackCrossings || tracker.TrackWrongWay || tracker.TrackJumps;
            _wantedVersion = version;
        }

        if (!_anyWanted || car.Client is not { Guid: not 0 })
            return;

        var status = car.Status;
        tracker.Update(car.SessionId, status.NormalizedPosition, status.Position, status.Velocity, status.Timestamp);
    }

    private StewardEvent? Event(string kind, int car, long timeMs)
    {
        if ((uint)car >= (uint)_entryCarManager.EntryCars.Length || _entryCarManager.EntryCars[car].Client is not { Guid: not 0 } client)
            return null;
        var now = _sessionManager.ServerTimeMilliseconds;
        return ServerStewardEventSource.Event(kind, car, client.Guid, _sessionManager.StewardSession, _sessionManager.CurrentSessionIndex,
            timeMs, _wallClock() - Math.Max(0, now - timeMs));
    }

    public void DrsCrossing(int car, StewardDrsDetection zone, double timeMs, int? aheadCar, double? gapMs)
    {
        if (Event(StewardEventKinds.DrsCrossing, car, (long)Math.Round(timeMs)) is { } e)
            _queue.Add(e with { Zone = zone.Zone, Detection = zone.Detection, AheadCarId = aheadCar, GapMs = gapMs.HasValue ? Math.Round(gapMs.Value, 1) : null });
    }

    public void WrongWay(int car, long timeMs, long durationMs, float speedKmh, Vector3 position, float spline)
    {
        if (Event(StewardEventKinds.WrongWay, car, timeMs) is { } e)
            _queue.Add(e.WithPosition(position) with { DurationMs = durationMs, SpeedKmh = speedKmh, Spline = spline });
    }

    public void Jump(int car, long timeMs, Vector3 from, Vector3 to, float speedBeforeKmh, float speedAfterKmh, long stepMs, string landing)
    {
        if (Event(StewardEventKinds.Jump, car, timeMs) is { } e)
            _queue.Add(e.WithPosition(from) with { ToX = to.X, ToY = to.Y, ToZ = to.Z, SpeedKmh = speedBeforeKmh, SpeedAfterKmh = speedAfterKmh, StepMs = stepMs, Landing = landing });
    }
}
