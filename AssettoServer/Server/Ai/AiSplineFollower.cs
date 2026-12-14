using System;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using JPBotelho;

namespace AssettoServer.Server.Ai;

/// <summary>
/// Kinematic follower of the AI spline: the segment an AI state is on, its progress along it and the smoothed position
/// and driving direction there. <see cref="AiState"/> adds speed, obstacles and lights on top.
/// </summary>
/// <remarks>
/// The curve through the points is a Catmull-Rom spline whose tangents are scaled to the length of the segment they
/// belong to. Uniform tangents, (next - previous) / 2, are longer than a short segment between two long ones; the curve
/// then loops backwards inside the short segment and the car turns around for a moment, even on a straight road.
/// </remarks>
public sealed class AiSplineFollower
{
    /// <summary>Segments shorter than this (duplicate points) are passed without being driven</summary>
    public const float MinSegmentLengthMeters = 0.01f;

    // Ends the walk over a loop of duplicate points
    private const int MaxPointsPerAdvance = 10_000;

    // How far the car looks for the continuation ahead of it where a spline overlaps the one it is connected to
    private const int MaxBacktrackPoints = 16;
    private const float MaxBacktrackMeters = 10;
    private const float MaxBacktrackLateralMeters = 1.5f;

    private readonly AiSpline _spline;
    private readonly Action<int, int>? _pointChanged;
    private readonly Action<int, float>? _pointEntered;

    private Vector3 _startTangent;
    private Vector3 _endTangent;
    private float _currentVecLength;
    private float _currentVecProgress;
    private Vector3 _lastDirection = Vector3.UnitZ;
    // Direction of the last segment the car completed
    private Vector3 _travelDirection = Vector3.UnitZ;

    /// <param name="spline">The spline to follow</param>
    /// <param name="junctionEvaluator">Junction decisions of the AI state</param>
    /// <param name="pointChanged">Called with the old and the new point before <see cref="CurrentPointId"/> changes</param>
    /// <param name="pointEntered">Called after the follower moved onto a point while driving, with the length of its segment</param>
    public AiSplineFollower(AiSpline spline, JunctionEvaluator junctionEvaluator, Action<int, int>? pointChanged = null, Action<int, float>? pointEntered = null)
    {
        _spline = spline;
        JunctionEvaluator = junctionEvaluator;
        _pointChanged = pointChanged;
        _pointEntered = pointEntered;
    }

    public JunctionEvaluator JunctionEvaluator { get; }

    /// <summary>Start point of the current segment</summary>
    public int CurrentPointId
    {
        get;
        private set
        {
            _pointChanged?.Invoke(field, value);
            field = value;
        }
    }

    /// <summary>Length of the current segment in meters</summary>
    public float SegmentLength => _currentVecLength;

    /// <summary>Distance driven on the current segment in meters</summary>
    public float SegmentProgress => _currentVecProgress;

    /// <summary>Position on the current segment, 0 at its start point and 1 at its end point</summary>
    public float SegmentT => _currentVecLength >= MinSegmentLengthMeters ? Math.Clamp(_currentVecProgress / _currentVecLength, 0, 1) : 1;

    /// <summary>Puts the follower onto the start of the segment beginning at <paramref name="pointId"/></summary>
    public void Teleport(int pointId)
    {
        JunctionEvaluator.Clear();
        CurrentPointId = pointId;
        if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId))
            throw new InvalidOperationException($"Cannot get next spline point for {CurrentPointId}");
        var chord = _spline.Points[nextPointId].Position - _spline.Points[CurrentPointId].Position;
        _currentVecLength = chord.Length();
        _currentVecProgress = 0;
        if (_currentVecLength >= MinSegmentLengthMeters)
            _lastDirection = chord / _currentVecLength;
        _travelDirection = _lastDirection;

        CalculateTangents();
    }

    /// <summary>Drives <paramref name="meters"/> along the spline. A negative or invalid distance does not move the car.</summary>
    /// <returns>false when the spline ends</returns>
    public bool Advance(float meters)
    {
        var points = _spline.Points;
        float progress = _currentVecProgress + (meters > 0 && float.IsFinite(meters) ? meters : 0);

        bool recalculateTangents = false;
        int steps = 0;
        // A segment of duplicate points is passed at once, so it is never evaluated
        while (progress > _currentVecLength || _currentVecLength < MinSegmentLengthMeters)
        {
            if (++steps > MaxPointsPerAdvance)
                return false;

            progress = MathF.Max(0, progress - _currentVecLength);

            if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId)
                || !JunctionEvaluator.TryNext(nextPointId, out var nextNextPointId))
            {
                return false;
            }

            if (_currentVecLength >= MinSegmentLengthMeters)
                _travelDirection = (points[nextPointId].Position - points[CurrentPointId].Position) / _currentVecLength;

            CurrentPointId = nextPointId;
            var chord = points[nextNextPointId].Position - points[CurrentPointId].Position;
            _currentVecLength = chord.Length();
            recalculateTangents = true;

            _pointEntered?.Invoke(CurrentPointId, _currentVecLength);

            if (_currentVecLength >= MinSegmentLengthMeters && Vector3.Dot(chord, _travelDirection) < 0)
            {
                progress += SkipBacktrack();
            }
        }

        if (recalculateTangents)
        {
            CalculateTangents();
        }

        _currentVecProgress = progress;

        return true;
    }

    /// <summary>
    /// The segment from the current point turns back by more than 90°: the spline ends past the point it is connected
    /// to (splines joined to the nearest point overlap). Instead of reversing to that point and turning again, the car
    /// continues on the first segment that leads ahead of it, at its own position. Without such a segment close by
    /// (a real hairpin) nothing changes.
    /// </summary>
    /// <returns>The distance to drive on the new current segment to stay at the car's position</returns>
    private float SkipBacktrack()
    {
        var points = _spline.Points;
        var carPosition = points[CurrentPointId].Position;
        Span<int> path = stackalloc int[MaxBacktrackPoints];

        int candidate = CurrentPointId;
        for (int i = 0; i < MaxBacktrackPoints; i++)
        {
            if (!JunctionEvaluator.TryNext(candidate, out var candidateNext)
                || !JunctionEvaluator.TryNext(candidateNext, out _))
                return 0;

            var start = points[candidate].Position;
            var end = points[candidateNext].Position;
            if (Vector3.Distance(end, carPosition) > MaxBacktrackMeters)
                return 0;

            if (Vector3.Dot(end - carPosition, _travelDirection) > 0)
            {
                var segment = end - start;
                float length = segment.Length();
                if (length < MinSegmentLengthMeters)
                    return 0;

                var segmentDirection = segment / length;
                float along = Math.Clamp(Vector3.Dot(carPosition - start, segmentDirection), 0, length);
                if (Vector3.Distance(start + segmentDirection * along, carPosition) > MaxBacktrackLateralMeters)
                    return 0;

                for (int j = 0; j < i; j++)
                {
                    CurrentPointId = path[j];
                    _currentVecLength = j + 1 < i
                        ? (points[path[j + 1]].Position - points[path[j]].Position).Length()
                        : length;
                    _pointEntered?.Invoke(CurrentPointId, _currentVecLength);
                }

                return along;
            }

            path[i] = candidateNext;
            candidate = candidateNext;
        }

        return 0;
    }

    /// <summary>Smoothed position and driving direction (unit vector) at the current progress</summary>
    /// <returns>false when the current point has no successor</returns>
    public bool TryGetPose(out Vector3 position, out Vector3 direction)
    {
        if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPoint))
        {
            position = default;
            direction = default;
            return false;
        }

        var points = _spline.Points;
        var start = points[CurrentPointId].Position;
        var end = points[nextPoint].Position;
        float t = SegmentT;

        position = CatmullRom.CalculatePosition(start, end, _startTangent, _endTangent, t);
        if (!IsFinite(position))
            position = Vector3.Lerp(start, end, t);

        direction = TryNormalize(HermiteDerivative(start, end, _startTangent, _endTangent, t))
                    ?? TryNormalize(end - start)
                    ?? _lastDirection;
        _lastDirection = direction;
        return true;
    }

    private void CalculateTangents()
    {
        if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId))
            throw new InvalidOperationException("Cannot get next spline point");

        var points = _spline.Points;
        Vector3? previous = JunctionEvaluator.TryPrevious(CurrentPointId, out var previousPointId) ? points[previousPointId].Position : null;
        Vector3? nextNext = JunctionEvaluator.TryNext(CurrentPointId, out var nextNextPointId, 2) ? points[nextNextPointId].Position : null;

        (_startTangent, _endTangent) = CalculateTangents(previous, points[CurrentPointId].Position, points[nextPointId].Position, nextNext);
    }

    /// <summary>
    /// Hermite tangents of the segment <paramref name="start"/> -> <paramref name="end"/>, scaled to its length: for even
    /// spacing they equal the uniform Catmull-Rom tangents, for uneven spacing they never point backwards on a straight
    /// line. A neighbour that is missing, a duplicate of the segment's point or lies against the driving direction (the
    /// predecessor of a closed short spline, a wrong junction) is left out, the chord stands in for it.
    /// </summary>
    public static (Vector3 Start, Vector3 End) CalculateTangents(Vector3? previous, Vector3 start, Vector3 end, Vector3? next)
    {
        var chord = end - start;
        float length = chord.Length();
        if (length < MinSegmentLengthMeters)
            return (chord, chord);

        var startTangent = chord;
        if (previous.HasValue)
        {
            var incoming = start - previous.Value;
            float incomingLength = incoming.Length();
            if (incomingLength >= MinSegmentLengthMeters && Vector3.Dot(incoming, chord) > 0)
                startTangent = (end - previous.Value) * (length / (incomingLength + length));
        }

        var endTangent = chord;
        if (next.HasValue)
        {
            var outgoing = next.Value - end;
            float outgoingLength = outgoing.Length();
            if (outgoingLength >= MinSegmentLengthMeters && Vector3.Dot(outgoing, chord) > 0)
                endTangent = (next.Value - start) * (length / (length + outgoingLength));
        }

        return (startTangent, endTangent);
    }

    /// <summary>Derivative of the Hermite curve, not normalized</summary>
    private static Vector3 HermiteDerivative(Vector3 start, Vector3 end, Vector3 startTangent, Vector3 endTangent, float t)
    {
        return (6 * t * t - 6 * t) * start
               + (3 * t * t - 4 * t + 1) * startTangent
               + (-6 * t * t + 6 * t) * end
               + (3 * t * t - 2 * t) * endTangent;
    }

    private static Vector3? TryNormalize(Vector3 v)
    {
        float length = v.Length();
        return length > 1e-6f && float.IsFinite(length) ? v / length : null;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>
    /// Rotation (heading, pitch, roll) in the format of the position updates for a driving direction. The heading is in
    /// (-pi, pi] like the one players' cars send: atan2 - pi/2 alone reaches down to -3pi/2, so a car driving towards -X
    /// would jump by a full turn between two updates.
    /// </summary>
    public static Vector3 ToRotation(Vector3 direction, float camber)
    {
        float heading = MathF.Atan2(direction.Z, direction.X) - MathF.PI / 2;
        if (heading <= -MathF.PI)
            heading += 2 * MathF.PI;

        return new Vector3
        {
            X = heading,
            Y = (MathF.Atan2(new Vector2(direction.Z, direction.X).Length(), direction.Y) - MathF.PI / 2) * -1f,
            Z = camber
        };
    }
}
