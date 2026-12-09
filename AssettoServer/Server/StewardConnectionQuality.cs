using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssettoServer.Server;

/// <summary>
/// The connection quality of a driver over one interval (server event connection_quality, docs/acpitwall-bridge.md,
/// "Connection quality"). Per interval: <see cref="PingSamples"/>, <see cref="PingMaxMs"/>, <see cref="JitterMs"/>,
/// <see cref="UpdatesPerSec"/>, <see cref="StaleUpdates"/>, <see cref="GapMaxMs"/>, <see cref="ClockOffsetChangeMs"/>.
/// Current: <see cref="PingMs"/>, <see cref="ClockOffsetMs"/>, <see cref="Ghosted"/>. Cumulative in the session:
/// <see cref="GhostPhases"/>, <see cref="GhostMs"/> (the three ghost fields are null while connection ghosting is off).
/// </summary>
internal readonly record struct StewardConnectionQualityReport(
    int Car, ulong Guid, long TimeMs, string Trigger, long IntervalMs,
    int? PingMs, int PingSamples, int? PingMaxMs, double? JitterMs,
    int? ClockOffsetMs, int? ClockOffsetChangeMs,
    double? UpdatesPerSec, int StaleUpdates, long? GapMaxMs,
    int? GhostPhases, long? GhostMs, bool? Ghosted);

/// <summary>The ghost phases of a driver in the current session (<see cref="StewardConnectionQualityTracker.GhostTotals"/>).</summary>
internal readonly record struct StewardGhostTotals(int Phases, long Ms, bool Ghosted);

/// <summary>Takes the reports of <see cref="StewardConnectionQualityTracker"/>. Called only from <see cref="StewardConnectionQualityTracker.Tick"/>.</summary>
internal interface IStewardConnectionQualitySink
{
    void ConnectionQuality(in StewardConnectionQualityReport report);
}

/// <summary>
/// Measures the connection quality of the connected drivers for ACPitwall's Steward from what the server already sees:
/// the ping samples of <see cref="ClockSync"/> (round trip time, smoothed ping, clock offset), the position updates
/// <see cref="PositionUpdateSequencer"/> accepted and the ones it dropped as stale, and the ghost phases of
/// <see cref="ConnectionGhostService"/>. Every <see cref="IntervalMs"/> per driver (counted from its first position update,
/// so the reports of the cars are spread out) it reports the interval; a ghost phase that starts or ends reports at
/// once, but never sooner than <see cref="MinReportGapMs"/> after the car's previous report.
///
/// A driver is reported from its first position update on, also when it then goes silent (that is the interesting
/// case). A new driver, a new session and switching the tracking on start a new interval. The ghost phases are counted
/// per driver (SteamID) and session, like ConnectionGhostService counts them, so a reconnect keeps them; they are tracked
/// also while nothing is reported. Position updates and ping samples are only counted while <see cref="Enabled"/>.
///
/// Per car state in an array sized at the start: a position update, a dropped update and a ping sample allocate nothing.
/// Thread safe (one lock); times are server milliseconds.
/// </summary>
internal sealed class StewardConnectionQualityTracker
{
    /// <summary>The length of a regular report interval.</summary>
    public const long IntervalMs = 10_000;
    /// <summary>A report caused by a ghost phase comes at least this long after the car's previous report.</summary>
    public const long MinReportGapMs = 2_000;

    public const string TriggerPeriod = "period";
    public const string TriggerGhostStarted = "ghost_started";
    public const string TriggerGhostEnded = "ghost_ended";

    private struct CarState
    {
        public bool Connected;
        public ulong Guid;
        public long IntervalStart;
        public string? Trigger;

        /// <summary>Server time of the last accepted position update, 0: none yet (the car is not reported).</summary>
        public long LastUpdate;
        public int Updates;
        public int Stale;
        public long GapMax;

        public int PingSamples;
        public int PingMax;
        public long JitterSum;
        public int JitterCount;
        public int LastRtt;
        public bool HasRtt;
        public int Ping;
        public bool HasPing;
        public int Offset;
        public bool HasOffset;
        public int ReportedOffset;
        public bool HasReportedOffset;
    }

    private struct Ghost
    {
        public int Phases;
        public long CompletedMs;
        public bool Ghosted;
        public long Since;
    }

    private readonly Lock _lock = new();
    private readonly IStewardConnectionQualitySink _sink;
    private readonly bool _ghosting;
    private readonly CarState[] _cars;
    private readonly Dictionary<ulong, Ghost> _ghosts = new();
    private volatile bool _enabled;

    /// <param name="ghosting">whether connection ghosting is on (otherwise the ghost fields are left out)</param>
    public StewardConnectionQualityTracker(int carCount, bool ghosting, IStewardConnectionQualitySink sink)
    {
        _sink = sink;
        _ghosting = ghosting;
        _cars = new CarState[Math.Max(0, carCount)];
    }

    /// <summary>
    /// Whether position updates and ping samples are counted and reports made (ACPitwall asks for connection_quality).
    /// After switching it on, call <see cref="Connect"/> for every connected driver to start its interval.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>
    /// A driver connected (or the tracking was switched on): a new interval starts. lastUpdateTime (0: none yet), pingMs
    /// and clockOffsetMs are what is known of the connection already.
    /// </summary>
    public void Connect(int car, ulong guid, long now, long lastUpdateTime = 0, int? pingMs = null, int? clockOffsetMs = null)
    {
        if ((uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            c = default;
            c.Connected = true;
            c.Guid = guid;
            c.IntervalStart = now;
            c.LastUpdate = lastUpdateTime;
            c.Ping = pingMs.GetValueOrDefault();
            c.HasPing = pingMs.HasValue;
            c.Offset = clockOffsetMs.GetValueOrDefault();
            c.HasOffset = clockOffsetMs.HasValue;
        }
    }

    /// <summary>The driver left: the car is not reported any more, and a ghost phase of the driver ends.</summary>
    public void Disconnect(int car, long now)
    {
        if ((uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            if (c.Connected)
                EndGhost(c.Guid, now);
            c = default;
        }
    }

    /// <summary>A new session: every interval starts anew and the ghost phases count from zero (a running one goes on, counted from now, not as a new phase).</summary>
    public void ResetSession(long now)
    {
        lock (_lock)
        {
            for (var i = 0; i < _cars.Length; i++)
            {
                ref var c = ref _cars[i];
                if (c.Connected)
                    StartInterval(ref c, now, false);
            }

            var running = new List<ulong>();
            foreach (var (guid, ghost) in _ghosts)
            {
                if (ghost.Ghosted)
                    running.Add(guid);
            }
            _ghosts.Clear();
            foreach (var guid in running)
                _ghosts[guid] = new Ghost { Ghosted = true, Since = now };
        }
    }

    /// <summary>An accepted position update of the car at server time now.</summary>
    public void PositionUpdate(int car, long now)
    {
        if (!_enabled || (uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            if (!c.Connected)
                return;
            if (c.LastUpdate == 0)
            {
                // the first update after loading: the driver's intervals start now
                StartInterval(ref c, now, false);
            }
            else
            {
                var gap = now - c.LastUpdate;
                if (gap > c.GapMax)
                    c.GapMax = gap;
            }
            c.Updates++;
            c.LastUpdate = now;
        }
    }

    /// <summary>A position update of the car that was dropped as stale (older than one accepted before).</summary>
    public void StaleUpdate(int car)
    {
        if (!_enabled || (uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            if (c.Connected)
                c.Stale++;
        }
    }

    /// <summary>An accepted ping sample: its round trip time, and the smoothed ping and clock offset after it.</summary>
    public void PingSample(int car, int roundTripMs, int pingMs, int clockOffsetMs)
    {
        if (!_enabled || (uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            if (!c.Connected)
                return;
            if (c.PingSamples == 0 || roundTripMs > c.PingMax)
                c.PingMax = roundTripMs;
            c.PingSamples++;
            if (c.HasRtt)
            {
                c.JitterSum += Math.Abs((long)roundTripMs - c.LastRtt);
                c.JitterCount++;
            }
            c.LastRtt = roundTripMs;
            c.HasRtt = true;
            c.Ping = pingMs;
            c.HasPing = true;
            c.Offset = clockOffsetMs;
            c.HasOffset = true;
        }
    }

    /// <summary>A ghost phase of the driver started at server time now (ConnectionGhostService.GhostStarted).</summary>
    public void GhostStarted(int car, ulong guid, long now)
    {
        lock (_lock)
        {
            ref var ghost = ref CollectionsMarshal.GetValueRefOrAddDefault(_ghosts, guid, out _);
            if (!ghost.Ghosted)
            {
                ghost.Ghosted = true;
                ghost.Since = now;
                ghost.Phases++;
            }
            Trigger(car, guid, TriggerGhostStarted);
        }
    }

    /// <summary>A ghost phase of the driver ended at server time now (ConnectionGhostService.GhostEnded).</summary>
    public void GhostEnded(int car, ulong guid, long now)
    {
        lock (_lock)
        {
            EndGhost(guid, now);
            Trigger(car, guid, TriggerGhostEnded);
        }
    }

    /// <summary>The ghost phases of a driver in the current session: how many, how long in total (a running one up to now) and whether one runs.</summary>
    public StewardGhostTotals GhostTotals(ulong guid, long now)
    {
        lock (_lock)
            return Totals(guid, now);
    }

    /// <summary>Reports every car whose interval is due (<see cref="IntervalMs"/>, or a pending ghost report after <see cref="MinReportGapMs"/>).</summary>
    public void Tick(long now)
    {
        if (!_enabled)
            return;
        lock (_lock)
        {
            for (var i = 0; i < _cars.Length; i++)
            {
                ref var c = ref _cars[i];
                if (!c.Connected || c.LastUpdate == 0)
                    continue;
                var elapsed = now - c.IntervalStart;
                if (elapsed <= 0 || (elapsed < IntervalMs && (c.Trigger == null || elapsed < MinReportGapMs)))
                    continue;

                var report = Report(i, ref c, now, elapsed);
                StartInterval(ref c, now, true);
                _sink.ConnectionQuality(in report);
            }
        }
    }

    private StewardConnectionQualityReport Report(int car, ref CarState c, long now, long elapsed)
    {
        var gapMax = Math.Max(c.GapMax, now - c.LastUpdate);
        int? ghostPhases = null;
        long? ghostMs = null;
        bool? ghosted = null;
        if (_ghosting)
        {
            var totals = Totals(c.Guid, now);
            ghostPhases = totals.Phases;
            ghostMs = totals.Ms;
            ghosted = totals.Ghosted;
        }

        return new StewardConnectionQualityReport(car, c.Guid, now, c.Trigger ?? TriggerPeriod, elapsed,
            c.HasPing ? c.Ping : null,
            c.PingSamples,
            c.PingSamples > 0 ? c.PingMax : null,
            c.JitterCount > 0 ? Math.Round((double)c.JitterSum / c.JitterCount, 1) : null,
            c.HasOffset ? c.Offset : null,
            c.HasOffset && c.HasReportedOffset ? unchecked(c.Offset - c.ReportedOffset) : null,
            Math.Round(c.Updates * 1000.0 / elapsed, 1),
            c.Stale,
            gapMax,
            ghostPhases, ghostMs, ghosted);
    }

    /// <summary>Starts a new interval; reported: the clock offset now is the reference of the next change.</summary>
    private static void StartInterval(ref CarState c, long now, bool reported)
    {
        c.IntervalStart = now;
        c.Trigger = null;
        c.Updates = 0;
        c.Stale = 0;
        c.GapMax = 0;
        c.PingSamples = 0;
        c.PingMax = 0;
        c.JitterSum = 0;
        c.JitterCount = 0;
        c.HasReportedOffset = reported && c.HasOffset;
        c.ReportedOffset = c.Offset;
    }

    private void Trigger(int car, ulong guid, string trigger)
    {
        if ((uint)car < (uint)_cars.Length && _cars[car].Connected && _cars[car].Guid == guid)
            _cars[car].Trigger = trigger;
    }

    private void EndGhost(ulong guid, long now)
    {
        ref var ghost = ref CollectionsMarshal.GetValueRefOrNullRef(_ghosts, guid);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref ghost) || !ghost.Ghosted)
            return;
        ghost.CompletedMs += Math.Max(0, now - ghost.Since);
        ghost.Ghosted = false;
    }

    private StewardGhostTotals Totals(ulong guid, long now)
    {
        if (!_ghosts.TryGetValue(guid, out var ghost))
            return default;
        return new StewardGhostTotals(ghost.Phases, ghost.CompletedMs + (ghost.Ghosted ? Math.Max(0, now - ghost.Since) : 0), ghost.Ghosted);
    }
}
