using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace AssettoServer.Server;

/// <summary>A DRS zone for <see cref="StewardPositionTracker"/>: its index in drs_zones.ini and its detection point (normalised spline position).</summary>
internal readonly record struct StewardDrsDetection(int Zone, float Detection);

/// <summary>Takes what <see cref="StewardPositionTracker"/> found. Called only when something happened, never per update.</summary>
internal interface IStewardPositionSink
{
    /// <summary>
    /// The car crossed the detection point of a DRS zone at <paramref name="timeMs"/> (server time, interpolated between two
    /// position updates); <paramref name="aheadCar"/> crossed it last before, <paramref name="gapMs"/> earlier (both null: no
    /// car within <see cref="StewardPositionTracker.GapWindowMs"/>).
    /// </summary>
    void DrsCrossing(int car, StewardDrsDetection zone, double timeMs, int? aheadCar, double? gapMs);

    /// <summary>The car drove backwards along the track at speed for <paramref name="durationMs"/> (reported once per episode).</summary>
    void WrongWay(int car, long timeMs, long durationMs, float speedKmh, Vector3 position, float spline);

    /// <summary>
    /// The car moved between two position updates far more than it can have driven (a reset, a teleport to the pits);
    /// <paramref name="landing"/> is <see cref="StewardPositionTracker.LandingPits"/>, <see cref="StewardPositionTracker.LandingTrack"/>
    /// or <see cref="StewardPositionTracker.LandingUnknown"/>.
    /// </summary>
    void Jump(int car, long timeMs, Vector3 from, Vector3 to, float speedBeforeKmh, float speedAfterKmh, long stepMs, string landing);
}

/// <summary>
/// Evaluates the position updates of the cars at the full client rate for ACPitwall's Steward (docs/acpitwall-bridge.md,
/// "Positions"): crossings of the DRS detection points with the gap to the car ahead, driving the wrong way, and jumps
/// (moves between two updates the car cannot have driven). Everything is per car state in arrays sized at the start, so
/// an update allocates nothing; the sink is only called when something happened. Thread safe (one lock, uncontended on
/// the UDP receive loop).
///
/// Times are server milliseconds of the samples (the client's timestamp mapped to the server clock, so network jitter
/// does not distort the gaps). A crossing is reported <see cref="SettleMs"/> after it happened (at the car's first
/// update after that), so a car ahead whose update about the same moment arrived a little later is still taken into
/// account. The gap of a crossing is the time since the latest earlier crossing of the same detection point by any
/// other car (lapped cars included) within <see cref="GapWindowMs"/>, as ACPitwall's own DRSGapTracker measures it.
///
/// Steps that cannot be trusted give no crossings and no wrong way: a step backwards in time, a step longer than
/// <see cref="MaxStepMs"/>, a spline step of more than <see cref="MaxSplineStep"/> and a jump.
/// </summary>
internal sealed class StewardPositionTracker
{
    public const string LandingPits = "pits";
    public const string LandingTrack = "track";
    public const string LandingUnknown = "unknown";

    /// <summary>How long after a crossing it is reported (the car ahead's update may arrive a little later).</summary>
    public const long SettleMs = 300;
    /// <summary>How long an earlier crossing counts as a car ahead.</summary>
    public const long GapWindowMs = 60_000;
    /// <summary>The longest step between two updates of a car that is still judged.</summary>
    public const long MaxStepMs = 3000;
    /// <summary>The largest spline step (laps) between two updates that is still a step along the track.</summary>
    public const float MaxSplineStep = 0.1f;

    /// <summary>Wrong way: driving backwards along the track faster than this (m/s, 20 km/h) ...</summary>
    public const float WrongWayMinSpeed = 20 / 3.6f;
    /// <summary>... for this long (ms) is driving the wrong way; ...</summary>
    public const long WrongWayMinMs = 3000;
    /// <summary>... after this long driving forwards a new episode can be reported.</summary>
    public const long WrongWayRearmMs = 3000;

    /// <summary>Jump: a step farther than this factor times the distance the car can have driven at the faster of both speeds ...</summary>
    public const float JumpPlausibleFactor = 1.5f;
    /// <summary>... plus this slack (metres) is a jump.</summary>
    public const float JumpSlackMetres = 15f;

    /// <summary>The pit box of a car is learnt where it stands (slower than this, m/s) within <see cref="BoxLearnMs"/> after it was put there.</summary>
    public const float BoxStandstill = 0.5f;
    public const long BoxLearnMs = 10_000;
    /// <summary>A jump that lands this close (metres) to the car's own box is a return to the pits; with its own box unknown, this close to another box.</summary>
    public const float OwnBoxRadius = 12f;
    public const float OtherBoxRadius = 25f;

    private struct CarState
    {
        public bool HasSample;
        public float Spline;
        public Vector3 Position;
        public float Speed;
        public long Time;

        public long WrongMs;
        public long ForwardMs;
        public bool WrongReported;

        public bool HasBox;
        public Vector3 Box;
        public bool LearnBox;
        public long LearnUntil;
    }

    private readonly Lock _lock = new();
    private readonly IStewardPositionSink _sink;
    private readonly StewardDrsDetection[] _zones;
    private readonly CarState[] _cars;
    // per zone and car: the latest and the previous crossing time ([zone, car, 0|1]), NaN: none
    private readonly double[] _crossings;
    // per zone and car: a crossing not reported yet, NaN: none
    private readonly double[] _pending;

    public StewardPositionTracker(int carCount, IReadOnlyList<StewardDrsDetection> zones, IStewardPositionSink sink)
    {
        _sink = sink;
        _cars = new CarState[Math.Max(0, carCount)];
        _zones = new StewardDrsDetection[zones.Count];
        for (var i = 0; i < zones.Count; i++)
            _zones[i] = zones[i] with { Detection = zones[i].Detection >= 1 ? 0 : zones[i].Detection };
        _crossings = new double[_zones.Length * _cars.Length * 2];
        _pending = new double[_zones.Length * _cars.Length];
        Array.Fill(_crossings, double.NaN);
        Array.Fill(_pending, double.NaN);
    }

    public bool TrackCrossings { get; set; }
    public bool TrackWrongWay { get; set; }
    public bool TrackJumps { get; set; }

    public int ZoneCount => _zones.Length;

    /// <summary>A driver connected or left: nothing of the car carries over (its box stays with the car slot); learnBox: its first standstill is its box.</summary>
    public void ResetCar(int car, bool learnBox)
    {
        if ((uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            ref var c = ref _cars[car];
            var box = c.Box;
            var hasBox = c.HasBox;
            c = default;
            c.Box = box;
            c.HasBox = hasBox;
            c.LearnBox = learnBox;
            for (var z = 0; z < _zones.Length; z++)
                _pending[z * _cars.Length + car] = double.NaN;
        }
    }

    /// <summary>A new session: the crossings of the previous one do not count, the game places every car again (learnBoxes: in its box).</summary>
    public void ResetSession(bool learnBoxes)
    {
        lock (_lock)
        {
            Array.Fill(_crossings, double.NaN);
            Array.Fill(_pending, double.NaN);
            for (var i = 0; i < _cars.Length; i++)
            {
                ref var c = ref _cars[i];
                c.HasSample = false;
                c.WrongMs = 0;
                c.ForwardMs = 0;
                c.WrongReported = false;
                c.LearnBox = learnBoxes;
                c.LearnUntil = 0;
            }
        }
    }

    /// <summary>The car is put into its pit box (the server sent it the session again): where it stands next is its box.</summary>
    public void ExpectBox(int car)
    {
        if ((uint)car >= (uint)_cars.Length)
            return;
        lock (_lock)
        {
            _cars[car].LearnBox = true;
            _cars[car].LearnUntil = 0;
        }
    }

    /// <summary>Takes a position update of a car (spline 0..1, world position, velocity in m/s, sample time in server ms).</summary>
    public void Update(int car, float spline, Vector3 position, Vector3 velocity, long timeMs)
    {
        if ((uint)car >= (uint)_cars.Length || (position.X == 0 && position.Z == 0) || float.IsNaN(spline))
            return;

        if (spline >= 1)
            spline = 0;
        var valid = spline >= 0;

        lock (_lock)
        {
            ref var c = ref _cars[car];
            var speed = velocity.Length();

            if (c.LearnBox)
            {
                c.LearnBox = false;
                c.LearnUntil = timeMs + BoxLearnMs;
            }
            if (c.LearnUntil != 0)
            {
                if (timeMs > c.LearnUntil)
                    c.LearnUntil = 0;
                else if (speed < BoxStandstill)
                {
                    c.Box = position;
                    c.HasBox = true;
                }
            }

            if (!c.HasSample)
            {
                Take(ref c, spline, position, speed, timeMs);
                return;
            }

            var step = timeMs - c.Time;
            if (step <= 0)
                return; // out of order or the same moment: the previous sample stays the reference

            if (step > MaxStepMs)
            {
                c.WrongMs = 0;
                Take(ref c, spline, position, speed, timeMs);
                return;
            }

            var dx = position.X - c.Position.X;
            var dz = position.Z - c.Position.Z;
            var distance = MathF.Sqrt(dx * dx + dz * dz);
            var allowed = JumpPlausibleFactor * MathF.Max(speed, c.Speed) * (step / 1000f) + JumpSlackMetres;
            if (distance > allowed)
            {
                if (TrackJumps)
                    _sink.Jump(car, timeMs, c.Position, position, c.Speed * 3.6f, speed * 3.6f, step, Classify(car, position));
                c.WrongMs = 0;
                c.ForwardMs = 0;
                Take(ref c, spline, position, speed, timeMs);
                return;
            }

            var delta = valid && c.Spline >= 0 ? spline - c.Spline : 0;
            if (delta > 0.5f)
                delta -= 1;
            else if (delta < -0.5f)
                delta += 1;

            if (MathF.Abs(delta) <= MaxSplineStep)
            {
                if (TrackWrongWay)
                    WrongWay(car, ref c, delta, speed, step, position, spline, timeMs);
                if (TrackCrossings && delta > 0)
                    Crossings(car, c.Spline, delta, c.Time, step);
            }

            Take(ref c, spline, position, speed, timeMs);

            if (TrackCrossings)
                Settle(car, timeMs);
        }
    }

    private static void Take(ref CarState c, float spline, Vector3 position, float speed, long timeMs)
    {
        c.HasSample = true;
        c.Spline = spline;
        c.Position = position;
        c.Speed = speed;
        c.Time = timeMs;
    }

    private void WrongWay(int car, ref CarState c, float delta, float speed, long step, Vector3 position, float spline, long timeMs)
    {
        if (speed < WrongWayMinSpeed || delta == 0)
            return;

        if (delta < 0)
        {
            c.WrongMs += step;
            c.ForwardMs = 0;
            if (!c.WrongReported && c.WrongMs >= WrongWayMinMs)
            {
                c.WrongReported = true;
                _sink.WrongWay(car, timeMs, c.WrongMs, speed * 3.6f, position, spline);
            }
            return;
        }

        c.ForwardMs += step;
        if (c.ForwardMs >= WrongWayRearmMs)
        {
            c.WrongMs = 0;
            c.WrongReported = false;
        }
    }

    /// <summary>Notes the detection points crossed in a forward step of delta laps from the spline position from.</summary>
    private void Crossings(int car, float from, float delta, long fromTime, long step)
    {
        for (var z = 0; z < _zones.Length; z++)
        {
            var offset = _zones[z].Detection - from;
            if (offset < 0)
                offset += 1;
            if (offset <= 0 || offset > delta)
                continue;

            var at = fromTime + step * (double)(offset / delta);
            var i = (z * _cars.Length + car) * 2;
            _crossings[i + 1] = _crossings[i];
            _crossings[i] = at;

            var p = z * _cars.Length + car;
            // a crossing still waiting (two laps within the settle time cannot happen): the newer one wins
            _pending[p] = at;
        }
    }

    /// <summary>Reports the car's crossings that happened at least <see cref="SettleMs"/> before now.</summary>
    private void Settle(int car, long now)
    {
        for (var z = 0; z < _zones.Length; z++)
        {
            var p = z * _cars.Length + car;
            var at = _pending[p];
            if (double.IsNaN(at) || now - at < SettleMs)
                continue;
            _pending[p] = double.NaN;

            var ahead = -1;
            var best = double.NaN;
            for (var k = 0; k < _cars.Length; k++)
            {
                if (k == car)
                    continue;
                var i = (z * _cars.Length + k) * 2;
                for (var j = 0; j < 2; j++)
                {
                    var t = _crossings[i + j];
                    if (double.IsNaN(t) || t > at || at - t > GapWindowMs)
                        continue;
                    if (double.IsNaN(best) || t > best)
                    {
                        best = t;
                        ahead = k;
                    }
                }
            }

            if (ahead < 0)
                _sink.DrsCrossing(car, _zones[z], at, null, null);
            else
                _sink.DrsCrossing(car, _zones[z], at, ahead, at - best);
        }
    }

    /// <summary>Where a jump to the position landed. Must be called with the lock held.</summary>
    private string Classify(int car, Vector3 to)
    {
        ref var own = ref _cars[car];
        if (own.HasBox)
            return Horizontal(own.Box, to) <= OwnBoxRadius ? LandingPits : LandingTrack;

        for (var k = 0; k < _cars.Length; k++)
        {
            if (k != car && _cars[k].HasBox && Horizontal(_cars[k].Box, to) <= OtherBoxRadius)
                return LandingPits;
        }

        return LandingUnknown;
    }

    private static float Horizontal(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
