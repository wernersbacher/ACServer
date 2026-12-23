using System;
using System.Numerics;

namespace AssettoServer.Server;

/// <summary>
/// Measures how far one car drove during a ghost phase and how fast it was, from its position at every evaluation. Teleports
/// the server knows about are left out; any other jump counts, a warping ghost is what the stewards have to hear about.
/// Holds no reference to the car so it can be tested without a server.
/// </summary>
internal sealed class ConnectionGhostProgress
{
    /// <summary>
    /// How many evaluations with a new position update an announced teleport may take to show up (10 s). Counted in updates
    /// and not in time, because the client cannot report its new position during an outage.
    /// </summary>
    internal const int TeleportWindowUpdates = 10_000 / ConnectionGhostService.EvaluationIntervalMs;
    /// <summary>A car reset puts the car back on track next to where it was: a jump that lands farther away (meters) is not the reset.</summary>
    internal const float CarResetRadius = 100;

    private bool _hasPosition;
    private Vector3 _position;
    private float _speed;
    private long _updateTime;
    private long _startUpdateTime;
    private int _teleportUpdatesLeft;
    private Vector3? _teleportNear;

    public float TraveledMeters { get; private set; }
    /// <summary>Highest speed in m/s seen since the start of the phase.</summary>
    public float HighestSpeed { get; private set; }
    /// <summary>
    /// Time between the position updates the traveled distance starts and ends with. Longer than the ghost phase after an
    /// outage: what the car drove from its last update before the outage counts as well.
    /// </summary>
    public long DurationMs => _updateTime - _startUpdateTime;
    /// <summary>A teleport was announced and did not show up yet: the car may still be where it was before.</summary>
    public bool IsTeleportExpected => _teleportUpdatesLeft > 0;

    /// <summary>A car whose status was just replaced (session change, new player) has no position until its next update.</summary>
    public static bool IsKnownPosition(Vector3 position) => position != Vector3.Zero;

    /// <summary>Takes the current state of the car, also outside of a ghost phase.</summary>
    /// <param name="updateTime">Server time of the last accepted position update</param>
    public void Update(Vector3 position, float speed, long updateTime)
    {
        if (!IsKnownPosition(position)) return;

        if (!_hasPosition)
        {
            _hasPosition = true;
            _startUpdateTime = updateTime;
        }
        else
        {
            float distance = Vector3.Distance(_position, position);
            if (IsTeleport(position, distance, speed, updateTime))
                _teleportUpdatesLeft = 0;
            else
                TraveledMeters += distance;

            if (_teleportUpdatesLeft > 0 && updateTime != _updateTime)
                _teleportUpdatesLeft--;
        }

        _position = position;
        _speed = speed;
        _updateTime = updateTime;
        HighestSpeed = MathF.Max(HighestSpeed, speed);
    }

    /// <summary>A ghost phase starts at the last known position.</summary>
    public void Start()
    {
        TraveledMeters = 0;
        HighestSpeed = _speed;
        _startUpdateTime = _updateTime;
    }

    /// <summary>The server had the car put into its pit box or on the grid: its next jump is not driving.</summary>
    public void ExpectTeleport()
    {
        _teleportUpdatesLeft = TeleportWindowUpdates;
        _teleportNear = null;
    }

    /// <summary>The server had the car put back on track close to where it is.</summary>
    public void ExpectCarReset()
    {
        // The car may be anywhere after a teleport that is still to come
        if (_teleportUpdatesLeft == 0 || _teleportNear != null)
            _teleportNear = _position;
        _teleportUpdatesLeft = TeleportWindowUpdates;
    }

    /// <summary>Forgets everything, e.g. when the car gets a new player.</summary>
    public void Reset()
    {
        _hasPosition = false;
        _position = default;
        _speed = 0;
        _updateTime = 0;
        _startUpdateTime = 0;
        _teleportUpdatesLeft = 0;
        _teleportNear = null;
        TraveledMeters = 0;
        HighestSpeed = 0;
    }

    private bool IsTeleport(Vector3 position, float distance, float speed, long updateTime)
    {
        if (_teleportUpdatesLeft == 0) return false;
        if (_teleportNear is { } near && Vector3.Distance(near, position) > CarResetRadius) return false;

        return ConnectionGhostAnalysis.IsSuspiciousProgress(distance, MathF.Max(_speed, speed), updateTime - _updateTime);
    }
}
