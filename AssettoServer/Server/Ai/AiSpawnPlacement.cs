using System;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Server.Ai;

/// <summary>
/// The distances that decide where AI cars spawn around a player and when they despawn again. Without
/// <see cref="AiParams.SpeedDependentSpawning"/> every value is the fixed one of the configuration, as before.
/// </summary>
/// <remarks>
/// With speed dependent spawning a car spawns about <see cref="AiParams.SpawnTimeAheadSeconds"/> of the player's travel
/// ahead, so a slow player meets traffic close by and a fast one far ahead. The spawn safety distance to a player and
/// the despawn offset in front of a player shrink with the player's speed relative to the AI speed
/// (<see cref="AiParams.MaxSpeedKph"/>). A player slower than the AI can also get cars spawned behind them in their
/// driving direction, which then overtake. A stationary player (below <see cref="StationarySpeedMs"/>) keeps the fixed
/// rules: there is no driving direction to spawn behind and no speed to scale with.
/// </remarks>
public static class AiSpawnPlacement
{
    /// <summary>Players slower than this (3.6 km/h) are treated as stationary and keep the fixed rules</summary>
    public const float StationarySpeedMs = 1;

    /// <summary>Front spawns land within ± this share of the distance the player covers in the spawn time</summary>
    public const float SpawnDistanceJitter = 0.25f;

    // Ends a walk over a loop of duplicate points
    private const int MaxTraverseSteps = 100_000;

    public static bool IsStationary(float speedMs) => speedMs < StationarySpeedMs;

    /// <summary>Whether the speed dependent rules apply to a player at this speed</summary>
    public static bool AppliesTo(AiParams aiParams, float speedMs) => aiParams.SpeedDependentSpawning && !IsStationary(speedMs);

    /// <summary>Speed of the player relative to the AI speed, 0..1</summary>
    public static float SpeedFraction(AiParams aiParams, float speedMs)
        => aiParams.MaxSpeedMs > 0 ? Math.Clamp(speedMs / aiParams.MaxSpeedMs, 0, 1) : 1;

    /// <summary>
    /// Minimum distance of a spawn point to a player driving at <paramref name="speedMs"/>: from
    /// <see cref="AiParams.MinSpawnSafetyDistanceToPlayerMeters"/> for a slow player up to
    /// <see cref="AiParams.SpawnSafetyDistanceToPlayerMeters"/> at the AI speed and above
    /// </summary>
    public static float SpawnSafetyDistanceToPlayerMeters(AiParams aiParams, float speedMs)
    {
        if (!AppliesTo(aiParams, speedMs))
            return aiParams.SpawnSafetyDistanceToPlayerMeters;

        float min = aiParams.MinSpawnSafetyDistanceToPlayerMeters;
        return min + (aiParams.SpawnSafetyDistanceToPlayerMeters - min) * SpeedFraction(aiParams, speedMs);
    }

    /// <summary>
    /// How far the despawn radius is moved ahead of a moving player: <see cref="AiParams.PlayerPositionOffsetMeters"/>
    /// scaled with the player's speed relative to the AI speed, so a slow player does not despawn the cars just behind
    /// them. Applied only to a moving player.
    /// </summary>
    public static float PlayerPositionOffsetMeters(AiParams aiParams, float speedMs)
    {
        if (!AppliesTo(aiParams, speedMs))
            return aiParams.PlayerPositionOffsetMeters;

        return aiParams.PlayerPositionOffsetMeters * SpeedFraction(aiParams, speedMs);
    }

    /// <summary>The position the despawn radius is measured from: the player's position moved along their velocity</summary>
    public static Vector3 PlayerOffsetPosition(AiParams aiParams, Vector3 position, Vector3 velocity)
    {
        if (velocity == Vector3.Zero)
            return position;

        return position + Vector3.Normalize(velocity) * PlayerPositionOffsetMeters(aiParams, velocity.Length());
    }

    /// <summary>
    /// Distance along the spline ahead of the player in which a car spawns: the distance the player covers in
    /// <see cref="AiParams.SpawnTimeAheadSeconds"/>, clamped to <see cref="AiParams.MinSpeedSpawnDistanceMeters"/> ..
    /// <see cref="AiParams.MaxSpeedSpawnDistanceMeters"/>, ± <see cref="SpawnDistanceJitter"/> within the same clamp
    /// </summary>
    public static (float Min, float Max) FrontSpawnWindowMeters(AiParams aiParams, float speedMs)
    {
        float min = aiParams.MinSpeedSpawnDistanceMeters;
        float max = aiParams.MaxSpeedSpawnDistanceMeters;
        float distance = Math.Clamp(MathF.Max(0, speedMs) * aiParams.SpawnTimeAheadSeconds, min, max);
        return (MathF.Max(min, distance * (1 - SpawnDistanceJitter)), MathF.Min(max, distance * (1 + SpawnDistanceJitter)));
    }

    /// <summary>
    /// Distance behind the player in which a car may spawn: at least <see cref="AiParams.BehindSpawnMinDistanceMeters"/>
    /// and the spawn safety distance, at most the despawn radius behind the offset position, so the car is not removed
    /// again before it catches up. Null when the window is empty.
    /// </summary>
    public static (float Min, float Max)? BehindSpawnWindowMeters(AiParams aiParams, float speedMs)
    {
        float min = MathF.Max(aiParams.BehindSpawnMinDistanceMeters, SpawnSafetyDistanceToPlayerMeters(aiParams, speedMs));
        float max = aiParams.PlayerRadiusMeters - PlayerPositionOffsetMeters(aiParams, speedMs);
        return max >= min ? (min, max) : null;
    }

    /// <summary>
    /// Whether this spawn for a player is tried behind them: only with speed dependent spawning, for a moving player
    /// slower than <see cref="AiParams.BehindSpawnSpeedFactor"/> × the AI speed, for a share
    /// <see cref="AiParams.BehindSpawnShare"/> of the spawns
    /// </summary>
    public static bool ShouldSpawnBehind(AiParams aiParams, float speedMs, Random random)
    {
        if (!AppliesTo(aiParams, speedMs) || aiParams.BehindSpawnShare <= 0)
            return false;
        if (speedMs >= aiParams.BehindSpawnSpeedFactor * aiParams.MaxSpeedMs)
            return false;

        return random.NextDouble() < aiParams.BehindSpawnShare;
    }

    /// <summary>A random distance within the window</summary>
    public static float PickMeters((float Min, float Max) window, Random random)
        => window.Min + (float)random.NextDouble() * (window.Max - window.Min);

    /// <summary>
    /// Walks at least <paramref name="meters"/> along the spline from <paramref name="pointId"/>, forwards or backwards,
    /// through junctions as <paramref name="junctionEvaluator"/> decides. The distance is measured between the points
    /// visited, so unevenly spaced points and junction jumps count with their real length.
    /// </summary>
    /// <returns>The point reached, or -1 when the spline ends before</returns>
    public static int TraverseMeters(ReadOnlySpan<SplinePoint> points, JunctionEvaluator junctionEvaluator, int pointId, float meters, bool forward)
    {
        float travelled = 0;
        for (int steps = 0; travelled < meters; steps++)
        {
            if (steps >= MaxTraverseSteps)
                return -1;

            int next = forward ? junctionEvaluator.Next(pointId) : junctionEvaluator.Previous(pointId);
            if (next < 0)
                return -1;

            travelled += Vector3.Distance(points[pointId].Position, points[next].Position);
            pointId = next;
        }

        return pointId;
    }
}
