using System.Numerics;
using ReplayPlugin.Data;

namespace ReplayPlugin;

/// <summary>
/// One uninterrupted drive of a car: its distinct position updates at the server time they belong to, in order. The
/// buffered frames only hold what had arrived at each tick (a late packet repeats the previous position, the next one
/// jumps twice as far); this gives the state of the car at any time in between. Samples are added and read with rising
/// times, old ones are dropped.
/// </summary>
internal sealed class ReplayMotion
{
    /// <summary>Positions further apart than this are not joined (ms), as PositionUpdateSequencer.ResyncTimeoutMs.</summary>
    public const long MaxGapMs = 1000;
    /// <summary>A sample older than this when it arrives has no usable timestamp and counts for its arrival (ms), as PositionUpdateSequencer.MaxMonotonicHoldMs.</summary>
    public const long MaxAgeMs = 2000;
    /// <summary>Without a next sample a car goes on at its last velocity for this long (ms), then it stands.</summary>
    public const long MaxCoastMs = 250;

    private const float MinCoastSpeed = 0.5f; // m/s; a standing car stays where it is

    private struct Sample
    {
        public long Time;
        public long RawTime;
        public ReplayCarFrame State;
    }

    private readonly List<Sample> _samples = [];
    private int _current;

    /// <summary>Server time of the latest frame this drive was in.</summary>
    public long LastFrameTime { get; private set; }

    public void Add(long frameTime, in ReplayCarFrame state)
    {
        LastFrameTime = frameTime;
        if (state.SampleAgeMs == ReplayCarFrame.NoSample) return;

        var raw = frameTime - state.SampleAgeMs;
        var sample = new Sample { Time = state.SampleAgeMs > MaxAgeMs ? frameTime : raw, RawTime = raw, State = state };
        if (_samples.Count > 0)
        {
            var last = _samples[^1];
            if (raw == last.RawTime) return; // no new update since the last frame
            if (sample.Time < last.Time) return;
            if (sample.Time == last.Time)
            {
                _samples[^1] = sample;
                return;
            }
        }

        _samples.Add(sample);
    }

    /// <summary>The state at <paramref name="time"/>; false if the car has not sent a position update around it.</summary>
    public bool TryGet(double time, out ReplayCarFrame state)
    {
        if (_samples.Count == 0)
        {
            state = default;
            return false;
        }

        while (_current + 1 < _samples.Count && _samples[_current + 1].Time <= time) _current++;
        if (_current > 256)
        {
            _samples.RemoveRange(0, _current);
            _current = 0;
        }

        var from = _samples[_current];
        state = from.State;
        if (time <= from.Time) return true;

        var hasNext = _current + 1 < _samples.Count;
        if (hasNext)
        {
            var to = _samples[_current + 1];
            if (to.Time - from.Time <= MaxGapMs)
            {
                var seconds = (to.Time - from.Time) / 1000f;
                if (!IsTeleport(from.State, to.State, seconds))
                    Interpolate(ref state, to.State, (float)((time - from.Time) / (to.Time - from.Time)), seconds);
                return true;
            }
        }

        var velocity = ToVector3(from.State.Velocity);
        if (velocity.Length() >= MinCoastSpeed)
            state.WorldTranslation += velocity * (float)(Math.Min(time - from.Time, MaxCoastMs) / 1000);
        return true;
    }

    /// <summary>Whether the car cannot have driven this far (put back to the pits).</summary>
    private static bool IsTeleport(in ReplayCarFrame from, in ReplayCarFrame to, float seconds)
    {
        var speed = Math.Max(20, Math.Max(ToVector3(from.Velocity).Length(), ToVector3(to.Velocity).Length()));
        return Vector3.Distance(from.WorldTranslation, to.WorldTranslation) > 5 + 2.5f * speed * seconds;
    }

    private static void Interpolate(ref ReplayCarFrame state, in ReplayCarFrame to, float f, float seconds)
    {
        var way = to.WorldTranslation - state.WorldTranslation;
        var startTangent = LimitTangent(ToVector3(state.Velocity) * seconds, way);
        var endTangent = LimitTangent(ToVector3(to.Velocity) * seconds, way);

        // cubic Hermite, relative to the first position to keep the precision far from the origin
        float f2 = f * f, f3 = f2 * f;
        state.WorldTranslation += (3 * f2 - 2 * f3) * way + (f3 - 2 * f2 + f) * startTangent + (f3 - f2) * endTangent;

        state.WorldOrientation = new Vector3h
        {
            X = LerpAngle(state.WorldOrientation.X, to.WorldOrientation.X, f),
            Y = LerpAngle(state.WorldOrientation.Y, to.WorldOrientation.Y, f),
            Z = LerpAngle(state.WorldOrientation.Z, to.WorldOrientation.Z, f)
        };
        state.Velocity = new Vector3h
        {
            X = Lerp(state.Velocity.X, to.Velocity.X, f),
            Y = Lerp(state.Velocity.Y, to.Velocity.Y, f),
            Z = Lerp(state.Velocity.Z, to.Velocity.Z, f)
        };
        state.EngineRpm = Lerp(state.EngineRpm, to.EngineRpm, f);
        for (var i = 0; i < 4; i++)
            state.WheelAngularSpeed[i] = Lerp(state.WheelAngularSpeed[i], to.WheelAngularSpeed[i], f);
        state.Steer = Lerp(state.Steer, to.Steer, f);
        state.Gas = (byte)MathF.Round(state.Gas + (to.Gas - state.Gas) * f);
        // gear, brake light and status stay those of the last update
    }

    /// <summary>
    /// Keeps the curve between its two positions where the velocity does not match the way (a crash, a standing car):
    /// along the way at most three times its length and never backwards, which makes the cubic monotonic, and across it at most its length.
    /// </summary>
    private static Vector3 LimitTangent(Vector3 tangent, Vector3 way)
    {
        var length = way.Length();
        if (length < 1e-6f) return Vector3.Zero;

        var direction = way / length;
        var along = Vector3.Dot(tangent, direction);
        var across = tangent - along * direction;
        var acrossLength = across.Length();
        if (acrossLength > length) across *= length / acrossLength;
        return Math.Clamp(along, 0, 3 * length) * direction + across;
    }

    private static Vector3 ToVector3(Vector3h v) => new((float)v.X, (float)v.Y, (float)v.Z);

    private static Half Lerp(Half from, Half to, float f)
    {
        var value = (float)from + ((float)to - (float)from) * f;
        return float.IsFinite(value) ? (Half)value : from;
    }

    private static Half LerpAngle(Half from, Half to, float f)
        => (Half)MathF.IEEERemainder((float)from + MathF.IEEERemainder((float)to - (float)from, MathF.Tau) * f, MathF.Tau);
}
