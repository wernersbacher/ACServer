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

    private bool _hasAccepted;
    private byte _lastSequenceId;
    private uint _lastRemoteTimestamp;
    private long _lastAcceptedServerTime;
    private int _consecutiveRejects;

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
            || _consecutiveRejects >= MaxConsecutiveRejects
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
        return false;
    }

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
