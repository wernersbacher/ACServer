using System;
using System.Numerics;

namespace AssettoServer.Server;

/// <summary>
/// Tells when the car of a spectator slot drives, which it never should (docs/spectator-slot.md): it left the place where it
/// was put. That place is wherever the game, an app or the server puts the car, so it works on every track and on the grid.
/// </summary>
internal sealed class SpectatorStandstill
{
    /// <summary>Metres from its place the car may move. More than ACPitwall's app allows (5 m), so that the app acts first.</summary>
    internal const float Tolerance = 10;
    /// <summary>After joining, a session change and being sent back nothing is judged for this long, also the shortest time between two returns.</summary>
    internal const long SettleMs = 5000;
    /// <summary>While settling, the place follows a car slower than this (m/s).</summary>
    internal const float StandingSpeed = 0.5f;
    /// <summary>A step farther than this factor times the distance driven at the faster of both speeds ...</summary>
    internal const float JumpFactor = 1.5f;
    /// <summary>... plus this slack (metres) is a jump, not driving.</summary>
    internal const float JumpSlack = 5;

    private object? _player;
    private object? _session;
    private long _settledAt;
    private Vector2? _place;
    private Vector2 _last;
    private float _lastSpeed;
    private long _lastTime;

    /// <param name="player">The loaded client, null for none</param>
    /// <param name="session">Identifies the session</param>
    /// <param name="positionTime">When the position arrived</param>
    /// <returns>Whether the car has to be sent back to the pits</returns>
    public bool HasLeft(long now, object? player, object session, Vector3 position, Vector3 velocity, long positionTime)
    {
        if (!ReferenceEquals(player, _player) || !ReferenceEquals(session, _session))
        {
            _player = player;
            _session = session;
            _settledAt = now + SettleMs;
            _place = null;
            // A new player's first update may still be on its way
            _lastTime = positionTime;
            return false;
        }

        if (player == null || positionTime == _lastTime) return false;

        var point = new Vector2(position.X, position.Z);
        float speed = velocity.Length();
        float driven = Math.Max(speed, _lastSpeed) * (positionTime - _lastTime) / 1000 * JumpFactor + JumpSlack;
        if (_place == null || Vector2.Distance(point, _last) > driven || (now < _settledAt && speed < StandingSpeed))
            _place = point;
        (_last, _lastSpeed, _lastTime) = (point, speed, positionTime);

        if (now < _settledAt || Vector2.Distance(point, _place.Value) <= Tolerance) return false;

        _settledAt = now + SettleMs;
        return true;
    }
}
