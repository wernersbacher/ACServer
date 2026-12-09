using System;

namespace AssettoServer.Server;

/// <summary>
/// Decides whether an incoming position update of one car is newer than the last accepted one (UDP can reorder
/// and duplicate packets) and sanitizes the timestamp that is forwarded to the other players.
/// Designed to fail open: whenever the decision is ambiguous or updates have been dropped for too long,
/// the update is accepted, so a car can never freeze.
/// </summary>
internal sealed class PositionUpdateSequencer
{
    /// <summary>
    /// Accept the next update when nothing was accepted for this long, in server milliseconds.
    /// </summary>
    public const long ResyncTimeoutMs = 1000;

    /// <summary>
    /// Accept the next update after this many updates in a row were rejected.
    /// </summary>
    public const int MaxConsecutiveRejects = 4;

    /// <summary>
    /// A forwarded timestamp is held at the last forwarded value only when it would step back by at most this much.
    /// A larger step back is a clock discontinuity, holding the old value would freeze the car's timestamp.
    /// </summary>
    public const long MaxMonotonicHoldMs = 2000;

    /// <summary>
    /// A rejected update whose sequence id is at most this far behind the reference counts as "slightly behind".
    /// 64 updates are about one second at the highest common send rate (60 Hz), matching <see cref="MaxStaleTimestampMs"/>.
    /// </summary>
    public const int MaxStaleSequenceGap = 64;

    /// <summary>
    /// A rejected update whose timestamp is at most this far behind the reference counts as "slightly behind".
    /// Updates delayed by more than <see cref="ResyncTimeoutMs"/> are not plausible reordering of the same stream
    /// any more but a reset client (restart, counters from 0), which the count based resync exists for.
    /// </summary>
    public const long MaxStaleTimestampMs = ResyncTimeoutMs;

    private bool _hasAccepted;
    private byte _lastSequenceId;
    private uint _lastRemoteTimestamp;
    private long _lastAcceptedServerTime;
    private int _consecutiveRejects;
    private byte _lastRejectedSequenceId;
    private uint _lastRejectedRemoteTimestamp;

    private bool _hasTimestamp;
    private long _lastTimestamp;

    public int ConsecutiveRejects => _consecutiveRejects;

    public void Reset()
    {
        _hasAccepted = false;
        _lastSequenceId = 0;
        _lastRemoteTimestamp = 0;
        _lastAcceptedServerTime = 0;
        _consecutiveRejects = 0;
        _lastRejectedSequenceId = 0;
        _lastRejectedRemoteTimestamp = 0;
        _hasTimestamp = false;
        _lastTimestamp = 0;
    }

    /// <summary>
    /// Returns true if the update should be applied. Accepted updates become the reference for the next decision.
    /// </summary>
    public bool TryAccept(byte sequenceId, uint remoteTimestamp, long serverTime, bool rejectOutOfOrder)
    {
        if (!rejectOutOfOrder
            || !_hasAccepted
            || serverTime - _lastAcceptedServerTime > ResyncTimeoutMs
            || (_consecutiveRejects >= MaxConsecutiveRejects && !IsCatchingUp(sequenceId, remoteTimestamp))
            || IsNewer(sequenceId, remoteTimestamp))
        {
            _hasAccepted = true;
            _lastSequenceId = sequenceId;
            _lastRemoteTimestamp = remoteTimestamp;
            _lastAcceptedServerTime = serverTime;
            _consecutiveRejects = 0;
            return true;
        }

        _consecutiveRejects++;
        _lastRejectedSequenceId = sequenceId;
        _lastRejectedRemoteTimestamp = remoteTimestamp;
        return false;
    }

    /// <summary>
    /// A stale update that is slightly behind the reference and newer than the previously rejected one belongs to a
    /// burst of reordered updates that is catching up with the reference (e.g. a slow path flushing its queue). The
    /// count based resync must not accept it, otherwise the rest of the burst looks newer and rewinds the car.
    /// The time based resync still accepts it after <see cref="ResyncTimeoutMs"/>, so the car can never freeze.
    /// </summary>
    private bool IsCatchingUp(byte sequenceId, uint remoteTimestamp)
    {
        int sequenceBehind = (byte)(_lastSequenceId - sequenceId);
        long timestampBehind = (int)(_lastRemoteTimestamp - remoteTimestamp);
        return sequenceBehind is >= 1 and <= MaxStaleSequenceGap
               && timestampBehind is >= 0 and <= MaxStaleTimestampMs
               && CompareSequenceId(sequenceId, _lastRejectedSequenceId) > 0
               && CompareRemoteTimestamp(remoteTimestamp, _lastRejectedRemoteTimestamp) >= 0;
    }

    /// <summary>
    /// Raw timestamp of an update in server time (client timestamp + clock offset). Without a clock offset estimate
    /// (before the first pong) the client clock is meaningless on the server timeline, so the arrival time is used:
    /// the update just arrived, so it is the best estimate there is.
    /// </summary>
    public static long GetRawTimestamp(uint remoteTimestamp, int timeOffset, bool hasClockEstimate, long serverTime)
        => hasClockEstimate ? remoteTimestamp + (long)timeOffset : serverTime;

    private bool IsNewer(byte sequenceId, uint remoteTimestamp)
    {
        int sequenceOrder = CompareSequenceId(sequenceId, _lastSequenceId);
        int timestampOrder = CompareRemoteTimestamp(remoteTimestamp, _lastRemoteTimestamp);

        // Stale when neither criterion says newer. Contradicting criteria are ambiguous (client clock jump, client
        // restarting, never increasing or reversing its sequence), so they are accepted.
        return sequenceOrder > 0 || timestampOrder > 0;
    }

    /// <summary>
    /// Compares two wrapping byte sequence ids: 1..127 ahead is newer, 128..255 ahead is older.
    /// </summary>
    public static int CompareSequenceId(byte sequenceId, byte reference)
    {
        byte diff = (byte)(sequenceId - reference);
        if (diff == 0) return 0;
        return diff < 128 ? 1 : -1;
    }

    /// <summary>
    /// Compares two wrapping client timestamps in milliseconds.
    /// </summary>
    public static int CompareRemoteTimestamp(uint timestamp, uint reference)
    {
        return Math.Sign((int)(timestamp - reference));
    }

    /// <summary>
    /// Converts the raw forwarded timestamp (client timestamp + clock offset) into server time: wrapped onto the
    /// server timeline, never ahead of the server time and never behind the previously forwarded timestamp.
    /// Old timestamps are not moved forward otherwise.
    /// </summary>
    public long SanitizeTimestamp(long rawTimestamp, long serverTime)
    {
        // Receivers only see the lower 32 bits, so pick the value closest to the server time with the same lower 32 bits.
        long timestamp = serverTime + (int)(uint)(rawTimestamp - serverTime);

        if (timestamp > serverTime)
        {
            timestamp = serverTime;
        }

        if (_hasTimestamp && timestamp < _lastTimestamp && _lastTimestamp - timestamp <= MaxMonotonicHoldMs)
        {
            timestamp = _lastTimestamp;
        }

        _hasTimestamp = true;
        _lastTimestamp = timestamp;
        return timestamp;
    }
}
