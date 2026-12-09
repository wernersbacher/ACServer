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
/// wrapping byte sequence id; a late (reordered) update of an id that was counted as lost takes that loss back. Ping does not show packet loss, so
/// this is what detects a connection that stutters without ever timing out.
/// Thread-safe: <see cref="Record"/> runs on the UDP receive thread, <see cref="GetStats"/> on the main loop.
/// </summary>
internal sealed class PositionUpdateLossTracker
{
    /// <summary>
    /// Gaps in the sequence id up to this size count as lost updates. For a larger gap the id may have wrapped, so the
    /// loss is estimated from the elapsed time instead, or not counted at all after an outage of LateResyncMs or more.
    /// </summary>
    public const int MaxCountedGap = 64;

    /// <summary>
    /// An update older than the highest id is a resync, not a late update, when the highest id advanced this long ago:
    /// after a long outage the byte id wraps and the new ids only look older. Real reordering is far shorter.
    /// </summary>
    public const long LateResyncMs = 1000;

    /// <summary>
    /// An update older than the highest id is a resync, not a late update, after this many older updates in a row with
    /// consecutive ids: the client started its ids anew (or jumped by 128..255) and keeps sending. Replays or duplicates
    /// of old ids are not consecutive and cannot force a resync.
    /// </summary>
    public const int MaxConsecutiveLate = 8;

    private const long NotMissing = long.MinValue;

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
    private long _highestTime;
    private uint _highestRemoteTimestamp;
    private int _consecutiveLate;
    private byte _lastLateId;

    // Per sequence id: time of the sample whose gap counted this id as lost, NotMissing otherwise. Only a late update
    // of an id that is still counted as lost takes a loss back, and from that gap only, so duplicates of old updates
    // cannot cancel real loss.
    private readonly long[] _missingSince = new long[256];

    /// <param name="windowMs">Length of the sliding window in milliseconds</param>
    /// <param name="expectedRateHz">Position updates the client is expected to send per second (CLIENT_SEND_INTERVAL_HZ)</param>
    public PositionUpdateLossTracker(int windowMs, int expectedRateHz)
    {
        _windowMs = windowMs;
        _expectedRateHz = expectedRateHz;
        long expectedSamples = (long)Math.Max(0, expectedRateHz) * Math.Max(0, windowMs) / 1000;
        _samples = new Sample[(int)Math.Clamp(expectedSamples * 2 + 16, 16, 4096)];
        Array.Fill(_missingSince, NotMissing);
    }

    /// <summary>
    /// Records a valid received position update, including ones the <see cref="PositionUpdateSequencer"/> rejects.
    /// </summary>
    /// <param name="sequenceId">PakSequenceId of the update</param>
    /// <param name="remoteTimestamp">Client timestamp of the update: tells a new update of a client that does not advance its sequence id from a duplicate</param>
    /// <param name="serverTime">Server time of reception in milliseconds</param>
    public void Record(byte sequenceId, uint remoteTimestamp, long serverTime)
    {
        lock (_lock)
        {
            Prune(serverTime);

            if (!_hasRecorded)
            {
                _hasRecorded = true;
                _firstTime = serverTime;
                Advance(sequenceId, remoteTimestamp, serverTime);
                Add(serverTime, 0);
                return;
            }

            byte diff = (byte)(sequenceId - _highestSequenceId);
            if (diff == 0)
            {
                // Same id: a duplicate, unless the client timestamp is newer. Then it is a new update of a client that
                // does not advance its sequence id; it arrived, but says nothing about loss.
                if ((int)(remoteTimestamp - _highestRemoteTimestamp) <= 0) return;

                Advance(sequenceId, remoteTimestamp, serverTime);
                Add(serverTime, 0);
                return;
            }

            if (diff < 128)
            {
                int missing = diff - 1;
                int lost;
                if (missing <= MaxCountedGap)
                {
                    lost = missing;
                    for (int k = 1; k < diff; k++)
                        _missingSince[(byte)(_highestSequenceId + k)] = serverTime;
                }
                else
                {
                    // Too many ids to trust the id alone (it may have wrapped). A gap shorter than LateResyncMs is a
                    // dropout below the timeout, e.g. at a high send rate: estimate the loss from the elapsed time.
                    // A longer one is an outage the timeout handles, counting it would only delay the recovery.
                    lost = EstimateLostFromTime(serverTime - _highestTime);
                    for (int k = 1; k < diff; k++)
                        _missingSince[(byte)(_highestSequenceId + k)] = NotMissing;
                }

                _missingSince[sequenceId] = NotMissing;
                Add(serverTime, lost);
                Advance(sequenceId, remoteTimestamp, serverTime);
                return;
            }

            _consecutiveLate = _consecutiveLate > 0 && sequenceId == (byte)(_lastLateId + 1) ? _consecutiveLate + 1 : 1;
            _lastLateId = sequenceId;
            if (serverTime - _highestTime >= LateResyncMs || _consecutiveLate >= MaxConsecutiveLate)
            {
                // Resync: the ids continue from here, what was missing before says nothing about them
                Array.Fill(_missingSince, NotMissing);
                Add(serverTime, 0);
                Advance(sequenceId, remoteTimestamp, serverTime);
                return;
            }

            // Late or reordered update. Only one that was counted as lost when its gap was seen arrived for the first
            // time: it counts as received and takes that loss back. Anything else older (a duplicate, a replay, an id
            // of an uncounted gap or from before the first update) is ignored, so it cannot dilute the loss.
            long gapTime = _missingSince[sequenceId];
            if (gapTime == NotMissing) return;

            _missingSince[sequenceId] = NotMissing;
            Add(serverTime, 0);
            TakeBackOneLost(gapTime);
        }
    }

    private void Advance(byte sequenceId, uint remoteTimestamp, long serverTime)
    {
        _highestSequenceId = sequenceId;
        _highestRemoteTimestamp = remoteTimestamp;
        _highestTime = serverTime;
        _consecutiveLate = 0;
    }

    private int EstimateLostFromTime(long elapsedMs)
    {
        if (elapsedMs >= LateResyncMs || elapsedMs <= 0 || _expectedRateHz <= 0) return 0;

        long estimate = (long)Math.Round(elapsedMs * (double)_expectedRateHz / 1000) - 1;
        return (int)Math.Clamp(estimate, 0, _expectedRateHz);
    }

    /// <summary>Size of the sample buffer, for tests.</summary>
    internal int Capacity
    {
        get
        {
            lock (_lock) return _samples.Length;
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
            _highestTime = 0;
            _highestRemoteTimestamp = 0;
            _consecutiveLate = 0;
            Array.Fill(_missingSince, NotMissing);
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
        // Updates in the same millisecond share a sample, so the buffer holds at most one sample per millisecond of
        // the window however many updates a client sends
        if (_count > 0)
        {
            ref var newest = ref _samples[(_head + _count - 1) % _samples.Length];
            if (newest.Time == time)
            {
                newest.Received++;
                newest.Lost += lost;
                _received++;
                _lost += lost;
                return;
            }
        }

        if (_count == _samples.Length)
            Grow();

        int index = (_head + _count) % _samples.Length;
        _samples[index] = new Sample { Time = time, Received = 1, Lost = lost };
        _count++;
        _received++;
        _lost += lost;
    }

    /// <summary>Takes one lost update back from the sample of the gap at <paramref name="gapTime"/>, if it is still in the window.</summary>
    private void TakeBackOneLost(long gapTime)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            ref var sample = ref _samples[(_head + i) % _samples.Length];
            if (sample.Time != gapTime || sample.Lost <= 0) continue;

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
