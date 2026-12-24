using System;
using System.Numerics;

namespace AssettoServer.Server;

/// <summary>What the replay (ReplayPlugin) and the car states for ACPitwall (<see cref="StewardCarStateRecorder"/>) take for one uninterrupted drive of a car.</summary>
public static class CarMotion
{
    /// <summary>A sample older than this when it arrives has no usable timestamp and counts for its arrival (ms), as <see cref="PositionUpdateSequencer.MaxMonotonicHoldMs"/>.</summary>
    public const long MaxSampleAgeMs = 2000;

    /// <summary>Whether the car cannot have driven this far (put back to the pits). Speeds in m/s.</summary>
    public static bool IsTeleport(Vector3 from, Vector3 to, float speedFrom, float speedTo, float seconds)
    {
        var speed = Math.Max(20, Math.Max(speedFrom, speedTo));
        return Vector3.Distance(from, to) > 5 + 2.5f * speed * seconds;
    }
}
