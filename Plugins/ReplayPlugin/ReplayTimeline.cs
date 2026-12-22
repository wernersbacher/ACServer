using ReplayPlugin.Data;

namespace ReplayPlugin;

/// <summary>
/// Puts the buffered frames of a window [startTime, endTime) on the even time grid the .acreplay format has: frame n is
/// the server time <see cref="FirstTime"/> + n * interval, whatever the tick times were. A grid frame takes what is not
/// motion (which cars are there, the AI cars of each player, sun, player infos) from the latest buffered frame and the
/// state of each car from its <see cref="ReplayMotion"/>. The buffer is read once, a few seconds ahead of the grid.
/// </summary>
internal sealed class ReplayTimeline : IDisposable
{
    /// <summary>The first sample after a grid time is in a frame at most this much later (ms), else the gap is too long to join.</summary>
    private const long LookAheadMs = ReplayMotion.MaxGapMs + ReplayMotion.MaxAgeMs;
    private const long LookBackMs = 1000;
    private const int CleanupInterval = 256;

    private readonly double _intervalMs;
    private readonly List<ReplaySegment.ReplaySegmentAccessor> _accessors = [];
    private readonly Dictionary<(byte SessionId, ushort MotionId), ReplayMotion> _motions = [];
    private readonly Queue<(int Segment, int Frame, long Time)> _ahead = [];
    private (int Segment, int Frame, long Time) _current;
    private bool _hasCurrent;
    private int _readSegment;
    private int _readFrame;
    private long _readTime = long.MinValue;
    private int _index = -1;

    public long FirstTime { get; }
    public uint FrameCount { get; }

    public ReplayTimeline(IEnumerable<ReplaySegment> buffer, long startTime, long endTime, double intervalMs)
    {
        _intervalMs = intervalMs;

        var segments = buffer
            .Where(s => s.Index.Count > 0)
            .SkipWhile(s => s.EndTime < startTime - LookBackMs)
            .TakeWhile(s => s.StartTime < endTime + LookAheadMs)
            .ToList();
        if (!segments.Any(s => s.EndTime >= startTime && s.StartTime < endTime))
            throw new InvalidOperationException("Trying to write replay but no replay segments present");

        // A buffer that begins shortly after the window is filled up, so the moments of the window keep their place
        var first = segments[0].StartTime;
        FirstTime = first <= startTime + ReplayService.StartToleranceMs ? startTime : first;
        var end = Math.Min(endTime, segments[^1].EndTime + intervalMs);
        // the tolerance is for an interval like 33.33 ms, whose multiples miss the end of the window by a hair
        FrameCount = (uint)Math.Max(0, Math.Ceiling((end - FirstTime) / intervalMs - 1e-3));

        foreach (var segment in segments) _accessors.Add(segment.CreateAccessor());
    }

    /// <summary>Server time of the current grid frame.</summary>
    public double Time => FirstTime + _index * _intervalMs;

    /// <summary>The latest buffered frame at the time of the grid frame (the first one before it).</summary>
    public ReplayFrame Frame => _accessors[_current.Segment].GetFrame(_current.Frame);

    public bool MoveNext()
    {
        if (_index + 1 >= FrameCount) return false;
        _index++;

        var time = Time;
        while (_readTime <= time + LookAheadMs && TryRead()) { }

        while (_ahead.TryPeek(out var next) && (!_hasCurrent || next.Time <= time))
        {
            _current = _ahead.Dequeue();
            _hasCurrent = true;
        }

        if (_index % CleanupInterval == 0)
        {
            // the frames still to come no longer have these cars
            foreach (var (key, motion) in _motions)
                if (motion.LastFrameTime < _current.Time) _motions.Remove(key);
        }

        return _hasCurrent;
    }

    /// <summary>The state of a car of <see cref="Frame"/> at <see cref="Time"/>.</summary>
    public ReplayCarFrame StateOf(in ReplayCarFrame car)
        => _motions.TryGetValue((car.SessionId, car.MotionId), out var motion) && motion.TryGet(Time, out var state) ? state : car;

    private bool TryRead()
    {
        while (_readSegment < _accessors.Count && _readFrame >= _accessors[_readSegment].FrameCount)
        {
            if (_readSegment == _accessors.Count - 1) return false; // may still grow
            _readSegment++;
            _readFrame = 0;
        }

        var frame = _accessors[_readSegment].GetFrame(_readFrame);
        // The last segment is still recorded: List.Add counts an item before it stores it
        if (frame.Header.ServerTime < _readTime) return false;

        _readTime = frame.Header.ServerTime;
        _ahead.Enqueue((_readSegment, _readFrame++, _readTime));
        foreach (ref var car in frame.CarFrames) AddSample(in car);
        foreach (ref var car in frame.AiFrames) AddSample(in car);
        return true;
    }

    private void AddSample(in ReplayCarFrame car)
    {
        if (!_motions.TryGetValue((car.SessionId, car.MotionId), out var motion))
            _motions.Add((car.SessionId, car.MotionId), motion = new ReplayMotion());
        motion.Add(_readTime, in car);
    }

    public void Dispose()
    {
        foreach (var accessor in _accessors) accessor.Dispose();
    }
}
