using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace AssettoServer.Server;

/// <summary>
/// A server event for ACPitwall's Steward (docs/acpitwall-bridge.md, "Server events"): something AssettoServer saw that
/// acServer's UDP plugin protocol does not report. Every event names the car (session car id), the SteamID of its driver,
/// the bridge session (the session number of POST /finish), the index of the session in the configuration and when it
/// happened (server time since the start, monotonic, and the wall clock). The payload fields depend on the kind.
/// </summary>
internal sealed record StewardEvent(string Kind, int CarId, string Guid, int Session, int SessionIndex, long ServerTimeMs, long WallTimeMs)
{
    /// <summary>tyre_compound: the compound the car changed to (the tyre's short name, as the game sends it).</summary>
    public string? Compound { get; init; }
    /// <summary>mandatory_pit: true while the mandatory pit stop is still to do, false once the game reports it done.</summary>
    public bool? MandatoryPit { get; init; }
    /// <summary>sector_split: index of the split, its time and the cuts in it.</summary>
    public int? SplitIndex { get; init; }
    public long? SplitTimeMs { get; init; }
    public int? Cuts { get; init; }
    /// <summary>car_reset and pit_teleport: why (<see cref="StewardEventReasons"/>); connection_quality: what caused the report (period, ghost_started, ghost_ended).</summary>
    public string? Reason { get; init; }
    /// <summary>collision: the other car (null: the environment) and the relative speed.</summary>
    public int? OtherCarId { get; init; }
    public float? SpeedKmh { get; init; }
    /// <summary>World position of the car: where it was before a reset or teleport, where a collision happened.</summary>
    public float? X { get; init; }
    public float? Y { get; init; }
    public float? Z { get; init; }
    /// <summary>drs_crossing: the zone (index in drs_zones.ini) and its detection point (normalised spline position).</summary>
    public int? Zone { get; init; }
    public float? Detection { get; init; }
    /// <summary>drs_crossing: the car that crossed the detection point last before and how much earlier (both absent: no car within 60 s).</summary>
    public int? AheadCarId { get; init; }
    public double? GapMs { get; init; }
    /// <summary>wrong_way: how long the car had driven backwards when it was reported.</summary>
    public long? DurationMs { get; init; }
    /// <summary>wrong_way: the car's normalised spline position.</summary>
    public float? Spline { get; init; }
    /// <summary>jump: where the car landed (X, Y, Z are where it was), its speed after, the time between both updates and the kind of landing (pits, track, unknown).</summary>
    public float? ToX { get; init; }
    public float? ToY { get; init; }
    public float? ToZ { get; init; }
    public float? SpeedAfterKmh { get; init; }
    public long? StepMs { get; init; }
    public string? Landing { get; init; }
    /// <summary>app_message: the message of the driver's Steward app (printable ASCII, opaque to AssettoServer).</summary>
    public string? Payload { get; init; }
    /// <summary>connection_quality (<see cref="StewardConnectionQualityTracker"/>, Reason says why it was sent): the length of the interval.</summary>
    public long? IntervalMs { get; init; }
    /// <summary>connection_quality: the smoothed ping now (median of the recent samples), the ping samples in the interval, their highest round trip time and the mean change between consecutive samples.</summary>
    public int? PingMs { get; init; }
    public int? PingSamples { get; init; }
    public int? PingMaxMs { get; init; }
    public double? JitterMs { get; init; }
    /// <summary>connection_quality: the clock offset now (server minus client time) and how much it changed since the previous report.</summary>
    public int? ClockOffsetMs { get; init; }
    public int? ClockOffsetChangeMs { get; init; }
    /// <summary>connection_quality: accepted position updates per second, updates dropped as stale and the longest time without an update in the interval.</summary>
    public double? UpdatesPerSec { get; init; }
    public int? StaleUpdates { get; init; }
    public long? GapMaxMs { get; init; }
    /// <summary>connection_quality: the ghost phases of the driver in the session, their total length and whether one runs now (absent: connection ghosting is off).</summary>
    public int? GhostPhases { get; init; }
    public long? GhostMs { get; init; }
    public bool? Ghosted { get; init; }
    /// <summary>incident: the clip window (ms relative to <see cref="ServerTimeMs"/>, the first collision).</summary>
    public long? FromMs { get; init; }
    public long? ToMs { get; init; }
    /// <summary>incident: the collisions (<see cref="StewardIncidentContacts"/>).</summary>
    public StewardIncidentContacts? Contacts { get; init; }
    /// <summary>incident: the involved cars and their movement (<see cref="StewardIncidentCar"/>).</summary>
    public IReadOnlyList<StewardIncidentCar>? Cars { get; init; }
    /// <summary>incident: the cars around the involved ones and their movement, nearest first (empty: none).</summary>
    public IReadOnlyList<StewardIncidentCar>? Nearby { get; init; }
    /// <summary>replay_saved: the replayId of the save_replay command, whether the file was written, its name (no directory) and size, or why not.</summary>
    public string? ReplayId { get; init; }
    public bool? Ok { get; init; }
    public string? File { get; init; }
    public long? Size { get; init; }
    public string? Error { get; init; }
    /// <summary>replay_saved: the saved window [StartMs, EndMs) in server time.</summary>
    public long? StartMs { get; init; }
    public long? EndMs { get; init; }

    public StewardEvent WithPosition(Vector3 position) => this with { X = position.X, Y = position.Y, Z = position.Z };

    /// <summary>
    /// The event without non-finite numbers: positions and speeds come from the clients, which may send NaN or infinity,
    /// and JSON has no such numbers (System.Text.Json refuses to write them). Such a field is left out, as if unknown.
    /// </summary>
    public StewardEvent Sanitized()
    {
        if (Finite(SpeedKmh) && Finite(X) && Finite(Y) && Finite(Z) && Finite(Detection) && Finite(GapMs) && Finite(Spline) &&
            Finite(ToX) && Finite(ToY) && Finite(ToZ) && Finite(SpeedAfterKmh) && Finite(JitterMs) && Finite(UpdatesPerSec))
            return this;

        return this with
        {
            SpeedKmh = OrNull(SpeedKmh), X = OrNull(X), Y = OrNull(Y), Z = OrNull(Z), Detection = OrNull(Detection), GapMs = OrNull(GapMs),
            Spline = OrNull(Spline), ToX = OrNull(ToX), ToY = OrNull(ToY), ToZ = OrNull(ToZ), SpeedAfterKmh = OrNull(SpeedAfterKmh),
            JitterMs = OrNull(JitterMs), UpdatesPerSec = OrNull(UpdatesPerSec)
        };
    }

    private static bool Finite(float? value) => value is not { } v || float.IsFinite(v);
    private static bool Finite(double? value) => value is not { } v || double.IsFinite(v);
    private static float? OrNull(float? value) => Finite(value) ? value : null;
    private static double? OrNull(double? value) => Finite(value) ? value : null;
}

internal static class StewardEventKinds
{
    public const string TyreCompound = "tyre_compound";
    public const string MandatoryPit = "mandatory_pit";
    public const string JumpStart = "jump_start";
    public const string SectorSplit = "sector_split";
    public const string CarReset = "car_reset";
    public const string PitTeleport = "pit_teleport";
    public const string Collision = "collision";
    /// <summary>A car crossed the detection point of a DRS zone (<see cref="StewardPositionTracker"/>).</summary>
    public const string DrsCrossing = "drs_crossing";
    /// <summary>A car drove the wrong way for some seconds.</summary>
    public const string WrongWay = "wrong_way";
    /// <summary>A car moved between two position updates far more than it can have driven.</summary>
    public const string Jump = "jump";
    /// <summary>The connection quality of a driver, periodically (<see cref="StewardConnectionQualityTracker"/>).</summary>
    public const string ConnectionQuality = "connection_quality";
    /// <summary>A short clip of the movement of the cars involved in a collision (<see cref="StewardIncidentRecorder"/>).</summary>
    public const string Incident = "incident";

    /// <summary>The movement of the cars (<see cref="ServerStewardCarStates"/>): negotiated like an event, but sent with POST /positions, never queued.</summary>
    public const string CarStates = "car_states";

    /// <summary>What this build reports, sent with every poll (eventCapabilities) so ACPitwall asks only for these.</summary>
    public static readonly IReadOnlyList<string> All = [TyreCompound, MandatoryPit, JumpStart, SectorSplit, CarReset, PitTeleport, Collision, DrsCrossing, WrongWay, Jump, ConnectionQuality, Incident, CarStates];

    /// <summary>
    /// app_message: a message of the driver's Steward app (StewardAppMessages). Offered only while the app messages are
    /// on (bridge enabled and client messages on), so it is not in <see cref="All"/>.
    /// </summary>
    public const string AppMessage = "app_message";

    /// <summary>
    /// replay_saved: a replay requested with save_replay was written or failed (IStewardReplaySaver). Offered only with a
    /// replay plugin loaded, so it is not in <see cref="All"/>.
    /// </summary>
    public const string ReplaySaved = "replay_saved";

    /// <summary>Every kind this build knows, in the order of the poll lists.</summary>
    public static readonly IReadOnlyList<string> Known = [..All, AppMessage, ReplaySaved];

    /// <summary>What this build reports now: <see cref="All"/>, plus app_message while the app messages are on and replay_saved with a replay plugin.</summary>
    public static IReadOnlyList<string> Reported(bool appMessages, bool replays = false)
    {
        if (appMessages && replays)
            return Known;
        if (!appMessages && !replays)
            return All;
        return appMessages ? [..All, AppMessage] : [..All, ReplaySaved];
    }
}

internal static class StewardEventReasons
{
    /// <summary>car_reset: the driver reset the car (CSP reset request or the /reset chat command).</summary>
    public const string Reset = "reset";
    /// <summary>pit_teleport: an admin's /pit.</summary>
    public const string Admin = "admin";
    /// <summary>pit_teleport: ACPitwall's command (pit, disqualify).</summary>
    public const string Steward = "steward";
    /// <summary>pit_teleport: the car fell through the world.</summary>
    public const string Fall = "fall";
    /// <summary>pit_teleport: the client asked for another session type than the server runs.</summary>
    public const string SessionRequest = "session_request";
    /// <summary>pit_teleport: a plugin (e.g. auto moderation).</summary>
    public const string Plugin = "plugin";
}

/// <summary>
/// The events waiting for <see cref="StewardEventStream"/>. Adding never blocks and never fails: an event of a kind
/// ACPitwall did not ask for is dropped silently, and when the queue is full the oldest event is dropped and counted
/// (handed to ACPitwall with the next batch); likewise the oldest incident when <see cref="MaxQueuedIncidents"/> wait. Non-finite numbers are left out of every event (<see cref="StewardEvent.Sanitized"/>).
/// Safe for concurrent use; the game loop only ever calls <see cref="Add"/>.
/// </summary>
internal sealed class StewardEventQueue
{
    internal const int DefaultCapacity = 1024;
    /// <summary>At most this many incident events wait (each up to 512 KB of JSON; enough for all a new session closes at once, <see cref="StewardIncidentRecorder.MaxOpenIncidents"/>); with one more the oldest incident is dropped and counted.</summary>
    internal const int MaxQueuedIncidents = 64;

    private readonly Lock _lock = new();
    private readonly Queue<StewardEvent> _events = new();
    private readonly int _capacity;
    private volatile HashSet<string> _wanted = new(StringComparer.Ordinal);
    private TaskCompletionSource _signal = NewSignal();
    private TaskCompletionSource _wantedSignal = NewSignal();
    private volatile string[] _refused = [];
    private int _dropped;
    private int _incidents;
    private int _wantedVersion;
    private volatile bool _stopped;

    public StewardEventQueue(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The kinds ACPitwall asked for, in the order of <see cref="StewardEventKinds.Known"/>.</summary>
    public IReadOnlyList<string> Wanted
    {
        get
        {
            var wanted = _wanted;
            return StewardEventKinds.Known.Where(wanted.Contains).ToArray();
        }
    }

    public bool IsWanted(string kind) => _wanted.Contains(kind);

    /// <summary>Changes whenever the wanted kinds change, so a caller on a hot path can cache <see cref="IsWanted"/>.</summary>
    public int WantedVersion => Volatile.Read(ref _wantedVersion);

    /// <summary>
    /// Sets the kinds ACPitwall asks for (the "events" of a poll answer); kinds this build does not know are ignored.
    /// Queued events of kinds no longer wanted are dropped (not counted). Ignored once the events are stopped
    /// (<see cref="Stop"/>), and for a kind that is refused (<see cref="Refuse"/>): nobody would send them.
    /// </summary>
    public void SetWanted(IEnumerable<string> kinds)
    {
        var wanted = new HashSet<string>(kinds.Where(StewardEventKinds.Known.Contains), StringComparer.Ordinal);
        lock (_lock)
        {
            if (_stopped)
                return;
            wanted.ExceptWith(_refused);
            _wanted = wanted;
            _wantedSignal.TrySetResult();
            _wantedSignal = NewSignal();
            Interlocked.Increment(ref _wantedVersion);
            if (_events.Count == 0)
                return;
            var kept = _events.Where(e => wanted.Contains(e.Kind)).ToArray();
            _events.Clear();
            foreach (var evt in kept)
                _events.Enqueue(evt);
            _incidents = kept.Count(IsIncident);
        }
    }

    /// <summary>Completes once ACPitwall wants the kind (at once if it does now).</summary>
    public async Task WaitWantedAsync(string kind, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_wanted.Contains(kind))
                    return;
                changed = _wantedSignal.Task;
            }
            await changed.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Takes a single kind off for the run (ACPitwall refused it): it is not wanted or offered any more, the others go on.</summary>
    public void Refuse(string kind)
    {
        lock (_lock)
        {
            _refused = [.._refused, kind];
            _wanted = new HashSet<string>(_wanted.Where(k => k != kind), StringComparer.Ordinal);
            Interlocked.Increment(ref _wantedVersion);
        }
    }

    /// <summary>The kinds without those refused for the run.</summary>
    public IReadOnlyList<string> Offered(IReadOnlyList<string> kinds)
    {
        var refused = _refused;
        return refused.Length == 0 ? kinds : kinds.Where(kind => !refused.Contains(kind)).ToArray();
    }

    /// <summary>Queues the event if ACPitwall wants its kind; returns whether it was queued.</summary>
    public bool Add(StewardEvent evt)
    {
        if (!_wanted.Contains(evt.Kind))
            return false;
        evt = evt.Sanitized();

        TaskCompletionSource signal;
        lock (_lock)
        {
            if (IsIncident(evt) && _incidents >= MaxQueuedIncidents)
                DropOldestIncident();
            if (_events.Count >= _capacity)
            {
                if (IsIncident(_events.Dequeue()))
                    _incidents--;
                _dropped++;
            }
            _events.Enqueue(evt);
            if (IsIncident(evt))
                _incidents++;
            signal = _signal;
        }
        signal.TrySetResult();
        return true;
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _events.Count;
        }
    }

    /// <summary>Completes when an event is queued (at once if one is waiting).</summary>
    public Task WaitAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_events.Count > 0)
                return Task.CompletedTask;
            if (_signal.Task.IsCompleted)
                _signal = NewSignal();
            return _signal.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Takes up to max events, oldest first, and the number dropped since the last take.</summary>
    public (StewardEvent[] Events, int Dropped) Take(int max)
    {
        lock (_lock)
        {
            var count = Math.Min(max, _events.Count);
            var events = new StewardEvent[count];
            for (var i = 0; i < count; i++)
            {
                events[i] = _events.Dequeue();
                if (IsIncident(events[i]))
                    _incidents--;
            }
            var dropped = _dropped;
            _dropped = 0;
            return (events, dropped);
        }
    }

    /// <summary>The events are stopped for the run: the polls report no event kinds any more.</summary>
    public bool Stopped => _stopped;

    /// <summary>
    /// Stops the events for the run (ACPitwall refused them): nothing is wanted or queued any more, and a later
    /// <see cref="SetWanted"/> changes nothing.
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            _wanted = new HashSet<string>(StringComparer.Ordinal);
            Interlocked.Increment(ref _wantedVersion);
            _events.Clear();
            _dropped = 0;
            _incidents = 0;
        }
    }

    private static bool IsIncident(StewardEvent evt) => evt.Kind == StewardEventKinds.Incident;

    /// <summary>Drops the oldest queued incident event and counts it. Must be called with the lock held.</summary>
    private void DropOldestIncident()
    {
        var dropped = false;
        for (var n = _events.Count; n > 0; n--)
        {
            var evt = _events.Dequeue();
            if (!dropped && IsIncident(evt))
            {
                dropped = true;
                continue;
            }
            _events.Enqueue(evt);
        }
        if (dropped)
        {
            _incidents--;
            _dropped++;
        }
    }
}
