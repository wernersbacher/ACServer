using System;

namespace AssettoServer.Server;

/// <summary>
/// Position update loss and rate of one car over the last window.
/// </summary>
/// <param name="IsValid">The window is filled: the first update was recorded at least one window ago. Ignore the other values otherwise.</param>
/// <param name="LossPercent">Share of the position updates that were lost (gaps in the sequence ids), 0..100</param>
/// <param name="UpdateRatePercent">Received position updates as a share of the expected update rate, 0..100</param>
public readonly record struct PositionUpdateLossStats(bool IsValid, float LossPercent, float UpdateRatePercent);

/// <summary>
/// Counts received and lost position updates of one car in a sliding window. Lost updates are derived from gaps in the
/// wrapping byte sequence id; a late (reordered) update takes one lost update back. Ping does not show packet loss, so
/// this is what detects a connection that stutters without ever timing out.
/// Thread-safe: <see cref="Record"/> runs on the UDP receive thread, <see cref="GetStats"/> on the main loop.
/// </summary>
internal sealed class PositionUpdateLossTracker
{
    /// <summary>
    /// Gaps in the sequence id up to this size count as lost updates. A larger gap is a resync after a long outage,
    /// the sequence id says nothing about how many updates were lost then.
    /// </summary>
    public const int MaxCountedGap = 64;

    private struct Sample
    {
        public long Time;
        public int Received;
        public int Lost;
    }

    private readonly System.Threading.Lock _lock = new();
    private readonly int _windowMs;
    private readonly int _expectedRateHz;

    // Ring buffer of samples, oldest at _head. Grows only when more updates arrive than it was sized for.
    private Sample[] _samples;
    private int _head;
    private int _count;
    private int _received;
    private int _lost;

    private bool _hasRecorded;
    private byte _highestSequenceId;
    private long _firstTime;

    /// <param name="windowMs">Length of the sliding window in milliseconds</param>
    /// <param name="expectedRateHz">Position updates the client is expected to send per second (CLIENT_SEND_INTERVAL_HZ)</param>
    public PositionUpdateLossTracker(int windowMs, int expectedRateHz)
    {
        _windowMs = windowMs;
        _expectedRateHz = expectedRateHz;
        long expectedSamples = (long)Math.Max(0, expectedRateHz) * Math.Max(0, windowMs) / 1000;
        _samples = new Sample[(int)Math.Clamp(expectedSamples * 2 + 16, 16, 4096)];
    }

    /// <summary>
    /// Records a valid received position update, including ones the <see cref="PositionUpdateSequencer"/> rejects.
    /// </summary>
    public void Record(byte sequenceId, long serverTime)
    {
        lock (_lock)
        {
            Prune(serverTime);

            if (!_hasRecorded)
            {
                _hasRecorded = true;
                _highestSequenceId = sequenceId;
                _firstTime = serverTime;
                Add(serverTime, 0);
                return;
            }

            byte diff = (byte)(sequenceId - _highestSequenceId);
            if (diff == 0) return;

            if (diff < 128)
            {
                int missing = diff - 1;
                Add(serverTime, missing <= MaxCountedGap ? missing : 0);
                _highestSequenceId = sequenceId;
                return;
            }

            // Late or reordered update: it was counted as lost when the gap was seen, take that back
            Add(serverTime, 0);
            TakeBackOneLost();
        }
    }

    public PositionUpdateLossStats GetStats(long now)
    {
        lock (_lock)
        {
            Prune(now);

            bool isValid = _hasRecorded && now - _firstTime >= _windowMs;
            int total = _lost + _received;
            float lossPercent = total > 0 ? _lost * 100f / total : 0;

            float updateRatePercent;
            if (_expectedRateHz <= 0)
            {
                updateRatePercent = 100;
            }
            else
            {
                float expected = _expectedRateHz * _windowMs / 1000f;
                updateRatePercent = expected > 0 ? Math.Clamp(_received / expected * 100, 0, 100) : 100;
            }

            return new PositionUpdateLossStats(isValid, lossPercent, updateRatePercent);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _head = 0;
            _count = 0;
            _received = 0;
            _lost = 0;
            _hasRecorded = false;
            _highestSequenceId = 0;
            _firstTime = 0;
        }
    }

    /// <summary>Drops the samples that left the window (time &lt;= now - windowMs).</summary>
    private void Prune(long now)
    {
        long cutoff = now - _windowMs;
        while (_count > 0)
        {
            ref var oldest = ref _samples[_head];
            if (oldest.Time > cutoff) break;

            _received -= oldest.Received;
            _lost -= oldest.Lost;
            _head = (_head + 1) % _samples.Length;
            _count--;
        }
    }

    private void Add(long time, int lost)
    {
        if (_count == _samples.Length)
            Grow();

        int index = (_head + _count) % _samples.Length;
        _samples[index] = new Sample { Time = time, Received = 1, Lost = lost };
        _count++;
        _received++;
        _lost += lost;
    }

    private void TakeBackOneLost()
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            ref var sample = ref _samples[(_head + i) % _samples.Length];
            if (sample.Lost <= 0) continue;

            sample.Lost--;
            _lost--;
            return;
        }
    }

    private void Grow()
    {
        var grown = new Sample[_samples.Length * 2];
        for (int i = 0; i < _count; i++)
            grown[i] = _samples[(_head + i) % _samples.Length];

        _samples = grown;
        _head = 0;
    }
}
