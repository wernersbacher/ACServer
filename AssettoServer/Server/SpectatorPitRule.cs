using System;
using System.Collections.Generic;
using System.Numerics;

namespace AssettoServer.Server;

internal enum SpectatorPitAction
{
    None,
    SendToPits,
    /// <summary>The car started away from the pit lane line or does not get back to it, so the line or the way back is no good here.</summary>
    GiveUp
}

/// <summary>
/// Decides when the car of a spectator slot has left the pit lane (docs/spectator-slot.md). All the server has is the line
/// <c>pit_lane.ai</c>, which also runs along the track before and after the real pit lane and knows no pit boxes. So "outside"
/// means far away from that line, and the rule rather misses a car beside the line than throws one out of its pit box: it
/// acts only after the player was seen at the line in the pit box, or once in a race that began on the grid.
/// </summary>
internal sealed class SpectatorPitRule(IReadOnlyList<Vector3> pitLane)
{
    /// <summary>Metres from the line, horizontally. The pit boxes of the tracks this was measured on are at most 9 m away, the grid 10 to 36 m.</summary>
    internal const float OutsideDistance = 30;
    /// <summary>Longer than the client app of ACPitwall waits (1 s), so that the app acts first.</summary>
    internal const long OutsideMs = 5000;
    internal const long CooldownMs = 15000;
    /// <summary>After joining, a session change and the start of a race: the game puts the car on the grid or into its pit box.</summary>
    internal const long SettleMs = 10000;
    internal const int MaxTries = 3;
    /// <summary>Without a position for this long nothing is known about the car.</summary>
    internal const long MaxPositionAgeMs = 1000;

    private object? _player;
    private object? _session;
    private long _joinedAt;
    private long _judgedFrom;
    private long? _outsideSince;
    private long _nextTry;
    private int _tries;
    private bool _lineFits;
    private bool _gaveUp;

    /// <param name="player">The loaded client, null for none. Another one starts anew.</param>
    /// <param name="session">Identifies the session, for the settling time</param>
    /// <param name="raceStart">When the race starts or started, null in other sessions</param>
    public SpectatorPitAction Update(long now, object? player, object session, long? raceStart, Vector3 position, long positionTime)
    {
        if (!ReferenceEquals(player, _player))
        {
            _player = player;
            _session = null;
            _joinedAt = now;
            _tries = 0;
            _nextTry = 0;
            _lineFits = _gaveUp = false;
        }

        if (player == null) return SpectatorPitAction.None;

        if (!ReferenceEquals(session, _session))
        {
            _session = session;
            _judgedFrom = now + SettleMs;
            _outsideSince = null;
        }

        // Who joins a running race starts in the pit box
        bool startedOnGrid = raceStart is { } start && _joinedAt < start;
        if (startedOnGrid)
            _judgedFrom = Math.Max(_judgedFrom, raceStart!.Value + SettleMs);

        if (now - positionTime > MaxPositionAgeMs)
        {
            _outsideSince = null;
            return SpectatorPitAction.None;
        }

        if (IsNear(position))
        {
            // In the pit box after joining or being sent there. Later the car may just have driven past the line
            _lineFits |= (now - _joinedAt < SettleMs && !startedOnGrid) || _tries > 0;
            _outsideSince = null;
            _tries = 0;
            if (_lineFits) _gaveUp = false;
            return SpectatorPitAction.None;
        }

        if (_gaveUp || now < _judgedFrom) return SpectatorPitAction.None;

        _outsideSince ??= now;
        if (now - _outsideSince < OutsideMs || now < _nextTry) return SpectatorPitAction.None;

        if (_tries >= (_lineFits ? MaxTries : startedOnGrid ? 1 : 0))
        {
            _gaveUp = true;
            _tries = 0;
            return SpectatorPitAction.GiveUp;
        }

        _tries++;
        _nextTry = now + CooldownMs;
        return SpectatorPitAction.SendToPits;
    }

    private bool IsNear(Vector3 position)
    {
        var point = new Vector2(position.X, position.Z);
        for (int i = 1; i < pitLane.Count; i++)
        {
            var from = new Vector2(pitLane[i - 1].X, pitLane[i - 1].Z);
            var line = new Vector2(pitLane[i].X, pitLane[i].Z) - from;
            float length = line.LengthSquared();
            float share = length > 0 ? Math.Clamp(Vector2.Dot(point - from, line) / length, 0, 1) : 0;
            if (Vector2.DistanceSquared(point, from + share * line) <= OutsideDistance * OutsideDistance) return true;
        }

        return false;
    }
}
