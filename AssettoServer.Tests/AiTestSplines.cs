using System.Numerics;
using AssettoServer.Server.Ai.Configuration;
using AssettoServer.Server.Ai.Splines;
using Serilog;

namespace AssettoServer.Tests;

/// <summary>Builds the immutable spline the way the server does: parse result, mutable spline, cache file, mapped spline</summary>
internal sealed class TestSpline : IDisposable
{
    private readonly string _path;
    public AiSpline Spline { get; }
    public Dictionary<string, FastLane> Lanes { get; }

    public TestSpline(IEnumerable<(string Name, Vector3[] Positions)> splines, TrafficConfiguration? configuration = null, bool twoWayTraffic = false)
    {
        Lanes = new Dictionary<string, FastLane>();
        int idOffset = 0;
        foreach (var (name, positions) in splines)
        {
            var points = positions.Select((p, i) => new SplinePoint
            {
                Id = idOffset + i,
                Position = p,
                Radius = 1000,
                JunctionStartId = -1,
                JunctionEndId = -1,
                LeftId = -1,
                RightId = -1,
                NextId = -1,
                PreviousId = -1,
                LanesId = -1
            }).ToArray();
            Lanes.Add(name, FastLaneParser.CreateFastLane(name, points, false, Log.Logger));
            idOffset += points.Length;
        }

        var mutable = new MutableAiSpline(Lanes, 2.1f, twoWayTraffic, configuration);
        _path = Path.Join(Path.GetTempPath(), $"aispline-test-{Guid.NewGuid():N}.aic");
        new AiSplineWriter().ToFile(mutable, _path);
        Spline = new AiSpline(_path);
    }

    public int Id(string name, int index) => Lanes[name].Points[index].Id;

    public void Dispose()
    {
        Spline.Dispose();
        File.Delete(_path);
    }
}

internal static class AiTestSplines
{
    public static Vector3 Direction(float headingDegrees)
    {
        float rad = headingDegrees * MathF.PI / 180;
        return new Vector3(MathF.Cos(rad), 0, MathF.Sin(rad));
    }

    /// <summary>Points on a straight line from <paramref name="origin"/>, each <paramref name="spacings"/> apart</summary>
    public static Vector3[] Line(Vector3 origin, Vector3 direction, IEnumerable<float> spacings)
    {
        var result = new List<Vector3> { origin };
        float s = 0;
        foreach (var spacing in spacings)
        {
            s += spacing;
            result.Add(origin + direction * s);
        }

        return result.ToArray();
    }

    /// <summary>A closed circle of <paramref name="count"/> points with the given circumference</summary>
    public static Vector3[] Circle(float circumference, int count)
    {
        float radius = circumference / (2 * MathF.PI);
        return Enumerable.Range(0, count)
            .Select(i => new Vector3(radius * MathF.Cos(i * 2 * MathF.PI / count), 0, radius * MathF.Sin(i * 2 * MathF.PI / count)))
            .ToArray();
    }
}
