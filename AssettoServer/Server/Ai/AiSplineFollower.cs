using System;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using JPBotelho;

namespace AssettoServer.Server.Ai;

/// <summary>
/// Kinematic follower of the AI spline: the segment an AI state is on, its progress along it and the smoothed position
/// and driving direction there. <see cref="AiState"/> adds speed, obstacles and lights on top.
/// </summary>
public sealed class AiSplineFollower
{
    private readonly AiSpline _spline;
    private readonly Action<int, int>? _pointChanged;
    private readonly Action<int, float>? _pointEntered;

    private Vector3 _startTangent;
    private Vector3 _endTangent;
    private float _currentVecLength;
    private float _currentVecProgress;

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
    public float SegmentT => _currentVecProgress / _currentVecLength;

    /// <summary>Puts the follower onto the start of the segment beginning at <paramref name="pointId"/></summary>
    public void Teleport(int pointId)
    {
        JunctionEvaluator.Clear();
        CurrentPointId = pointId;
        if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId))
            throw new InvalidOperationException($"Cannot get next spline point for {CurrentPointId}");
        _currentVecLength = (_spline.Points[nextPointId].Position - _spline.Points[CurrentPointId].Position).Length();
        _currentVecProgress = 0;

        CalculateTangents();
    }

    /// <summary>Drives <paramref name="meters"/> along the spline</summary>
    /// <returns>false when the spline ends</returns>
    public bool Advance(float meters)
    {
        var points = _spline.Points;
        float progress = _currentVecProgress + meters;

        bool recalculateTangents = false;
        while (progress > _currentVecLength)
        {
            progress -= _currentVecLength;

            if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId)
                || !JunctionEvaluator.TryNext(nextPointId, out var nextNextPointId))
            {
                return false;
            }

            CurrentPointId = nextPointId;
            _currentVecLength = (points[nextNextPointId].Position - points[CurrentPointId].Position).Length();
            recalculateTangents = true;

            _pointEntered?.Invoke(CurrentPointId, _currentVecLength);
        }

        if (recalculateTangents)
        {
            CalculateTangents();
        }

        _currentVecProgress = progress;

        return true;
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
        CatmullRom.CatmullRomPoint smoothPos = CatmullRom.Evaluate(points[CurrentPointId].Position,
            points[nextPoint].Position,
            _startTangent,
            _endTangent,
            _currentVecProgress / _currentVecLength);

        position = smoothPos.Position;
        direction = smoothPos.Tangent;
        return true;
    }

    private void CalculateTangents()
    {
        if (!JunctionEvaluator.TryNext(CurrentPointId, out var nextPointId))
            throw new InvalidOperationException("Cannot get next spline point");

        var points = _spline.Points;

        if (JunctionEvaluator.TryPrevious(CurrentPointId, out var previousPointId))
        {
            _startTangent = (points[nextPointId].Position - points[previousPointId].Position) * 0.5f;
        }
        else
        {
            _startTangent = (points[nextPointId].Position - points[CurrentPointId].Position) * 0.5f;
        }

        if (JunctionEvaluator.TryNext(CurrentPointId, out var nextNextPointId, 2))
        {
            _endTangent = (points[nextNextPointId].Position - points[CurrentPointId].Position) * 0.5f;
        }
        else
        {
            _endTangent = (points[nextPointId].Position - points[CurrentPointId].Position) * 0.5f;
        }
    }

    /// <summary>Rotation (heading, pitch, roll) in the format of the position updates for a driving direction</summary>
    public static Vector3 ToRotation(Vector3 direction, float camber)
    {
        return new Vector3
        {
            X = MathF.Atan2(direction.Z, direction.X) - MathF.PI / 2,
            Y = (MathF.Atan2(new Vector2(direction.Z, direction.X).Length(), direction.Y) - MathF.PI / 2) * -1f,
            Z = camber
        };
    }
}
