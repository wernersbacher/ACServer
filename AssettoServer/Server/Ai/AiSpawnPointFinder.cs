using System;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Server.Ai;

/// <summary>
/// Finds the spline point where an AI car spawns for a player (<see cref="AiBehavior"/>). Whether a point is free of AI
/// cars and far enough from every player is decided by the caller (<c>isPositionSafe</c>); this class only walks the
/// spline. The distances come from <see cref="AiSpawnPlacement"/>.
/// </summary>
public sealed class AiSpawnPointFinder
{
    // Ends the search for a safe point on a loop where none is safe, e.g. a short track with players closer than the
    // spawn safety distance everywhere. Without it the walk never ends and the AI update stops. Each step is 5 points.
    internal const int MaxSafeSearchSteps = 1000;

    private readonly AiSpline _spline;
    private readonly JunctionEvaluator _junctionEvaluator;
    private readonly AiParams _aiParams;
    private readonly Random _random;

    public AiSpawnPointFinder(AiSpline spline, JunctionEvaluator junctionEvaluator, AiParams aiParams, Random? random = null)
    {
        _spline = spline;
        _junctionEvaluator = junctionEvaluator;
        _aiParams = aiParams;
        _random = random ?? Random.Shared;
    }

    /// <summary>
    /// A spawn point for a player at <paramref name="position"/> driving with <paramref name="velocity"/>, or -1 when
    /// there is none (player off the spline, spline ends, no safe point)
    /// </summary>
    public int GetSpawnPoint(Vector3 position, Vector3 velocity, Func<int, bool> isPositionSafe)
    {
        var result = _spline.WorldToSpline(position);
        var points = _spline.Points;
        var ops = _spline.Operations;

        if (result.PointId < 0 || points[result.PointId].NextId < 0) return -1;

        int direction = Vector3.Dot(ops.GetForwardVector(result.PointId), velocity) > 0 ? 1 : -1;

        // Do not not spawn if a player is too far away from the AI spline, e.g. in pits or in a part of the map without traffic
        if (result.DistanceSquared > _aiParams.MaxPlayerDistanceToAiSplineSquared)
        {
            return -1;
        }

        float speed = velocity.Length();
        int spawnPointId;
        if (AiSpawnPlacement.AppliesTo(_aiParams, speed))
        {
            if (AiSpawnPlacement.ShouldSpawnBehind(_aiParams, speed, _random))
            {
                int behind = GetSpawnPointBehind(result.PointId, direction, position, velocity, isPositionSafe);
                if (behind >= 0)
                    return behind;
            }

            float meters = AiSpawnPlacement.PickMeters(AiSpawnPlacement.FrontSpawnWindowMeters(_aiParams, speed), _random);
            spawnPointId = AiSpawnPlacement.TraverseMeters(points, _junctionEvaluator, result.PointId, meters, direction > 0);
        }
        else
        {
            int spawnDistance = _random.Next(_aiParams.MinSpawnDistancePoints, _aiParams.MaxSpawnDistancePoints);
            spawnPointId = _junctionEvaluator.Traverse(result.PointId, spawnDistance * direction);
        }

        if (spawnPointId >= 0)
        {
            spawnPointId = RandomLane(spawnPointId);
        }

        if (spawnPointId >= 0 && points[spawnPointId].NextId >= 0)
        {
            direction = Vector3.Dot(ops.GetForwardVector(spawnPointId), velocity) > 0 ? 1 : -1;
        }

        for (int steps = 0; spawnPointId >= 0 && !isPositionSafe(spawnPointId); steps++)
        {
            if (steps >= MaxSafeSearchSteps)
                return -1;
            spawnPointId = _junctionEvaluator.Traverse(spawnPointId, direction * 5);
        }

        if (spawnPointId >= 0)
        {
            spawnPointId = RandomLane(spawnPointId);
        }

        return spawnPointId;
    }

    /// <summary>
    /// A spawn point behind the player on a lane that drives in the player's direction, so the car comes up from behind
    /// and overtakes. -1 when there is none; the caller then spawns in front as usual.
    /// </summary>
    private int GetSpawnPointBehind(int playerPointId, int direction, Vector3 position, Vector3 velocity, Func<int, bool> isPositionSafe)
    {
        float speed = velocity.Length();
        if (AiSpawnPlacement.BehindSpawnWindowMeters(_aiParams, speed) is not { } window)
            return -1;

        var points = _spline.Points;
        float meters = AiSpawnPlacement.PickMeters(window, _random);
        // Behind the player is where "ahead" (direction) is not
        int pointId = AiSpawnPlacement.TraverseMeters(points, _junctionEvaluator, playerPointId, meters, direction < 0);
        if (pointId >= 0)
            pointId = SameDirectionLane(pointId, velocity);

        // Lanes in the player's direction: away from the player is backwards along the spline
        for (int steps = 0; pointId >= 0 && !isPositionSafe(pointId); steps++)
        {
            if (steps >= MaxSafeSearchSteps)
                return -1;
            pointId = _junctionEvaluator.Previous(pointId, 5);
        }

        if (pointId >= 0)
            pointId = SameDirectionLane(pointId, velocity);
        if (pointId < 0)
            return -1;

        var spawnPosition = points[pointId].Position;
        // Not closer than the safety distance after the lane change, not so far that it despawns before it catches up
        if (Vector3.Distance(spawnPosition, position) < AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(_aiParams, speed)
            || Vector3.Distance(spawnPosition, AiSpawnPlacement.PlayerOffsetPosition(_aiParams, position, velocity)) > _aiParams.PlayerRadiusMeters)
            return -1;

        return pointId;
    }

    private int RandomLane(int pointId)
    {
        var lanes = _spline.GetLanes(pointId);
        return lanes[_random.Next(lanes.Length)];
    }

    /// <summary>A random lane at <paramref name="pointId"/> whose driving direction is the player's, or -1</summary>
    private int SameDirectionLane(int pointId, Vector3 velocity)
    {
        var lanes = _spline.GetLanes(pointId);
        var ops = _spline.Operations;
        Span<int> candidates = stackalloc int[lanes.Length];
        int count = 0;
        foreach (var lane in lanes)
        {
            if (ops.Points[lane].NextId >= 0 && Vector3.Dot(ops.GetForwardVector(lane), velocity) > 0)
                candidates[count++] = lane;
        }

        return count == 0 ? -1 : candidates[_random.Next(count)];
    }
}
