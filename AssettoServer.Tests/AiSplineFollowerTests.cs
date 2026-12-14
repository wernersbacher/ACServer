using System.Numerics;
using System.Runtime.InteropServices;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Configuration;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing;
using Serilog;

namespace AssettoServer.Tests;

/// <summary>
/// AI cars follow the spline kinematically (<see cref="AiSplineFollower"/>). On a straight road the driving direction
/// must stay the road's direction: a flip for a tick or two is what players see as an AI car spinning on the spot.
/// </summary>
public class AiSplineFollowerTests
{
    private const float MaxHeadingChangeDegrees = 5;

    /// <summary>Builds the immutable spline the way the server does: parse result, mutable spline, cache file, mapped spline</summary>
    private sealed class TestSpline : IDisposable
    {
        private readonly string _path;
        public AiSpline Spline { get; }
        public Dictionary<string, FastLane> Lanes { get; }

        public TestSpline(IEnumerable<(string Name, Vector3[] Positions)> splines, TrafficConfiguration? configuration = null)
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

            var mutable = new MutableAiSpline(Lanes, 2.1f, false, configuration);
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

    private static Vector3 Direction(float headingDegrees)
    {
        float rad = headingDegrees * MathF.PI / 180;
        return new Vector3(MathF.Cos(rad), 0, MathF.Sin(rad));
    }

    /// <summary>Points on a straight line from <paramref name="origin"/>, each <paramref name="spacings"/> apart</summary>
    private static Vector3[] Line(Vector3 origin, Vector3 direction, IEnumerable<float> spacings)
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

    private static float AngleDegrees(Vector3 a, Vector3 b)
    {
        float cos = Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1, 1);
        return MathF.Acos(cos) * 180 / MathF.PI;
    }

    private record struct Pose(Vector3 Position, Vector3 Direction, int PointId);

    /// <summary>Drives in fine steps and records every pose until the spline ends or the distance is covered</summary>
    private static List<Pose> Drive(AiSplineFollower follower, float distance, float step = 0.02f)
    {
        var poses = new List<Pose>();
        Assert.That(follower.TryGetPose(out var position, out var direction), Is.True);
        poses.Add(new Pose(position, direction, follower.CurrentPointId));
        for (float driven = 0; driven < distance; driven += step)
        {
            if (!follower.Advance(step) || !follower.TryGetPose(out position, out direction))
                break;
            poses.Add(new Pose(position, direction, follower.CurrentPointId));
        }

        return poses;
    }

    private static void AssertStraightDrive(List<Pose> poses, Vector3 roadDirection, float maxBackwardMeters = 1e-3f)
    {
        Assert.That(poses, Has.Count.GreaterThan(10));
        for (int i = 0; i < poses.Count; i++)
        {
            var pose = poses[i];
            Assert.That(float.IsFinite(pose.Position.X) && float.IsFinite(pose.Position.Y) && float.IsFinite(pose.Position.Z),
                $"position of pose {i} (point {pose.PointId}) is {pose.Position}");
            Assert.That(float.IsFinite(pose.Direction.X) && float.IsFinite(pose.Direction.Y) && float.IsFinite(pose.Direction.Z),
                $"direction of pose {i} (point {pose.PointId}) is {pose.Direction}");
            Assert.That(AngleDegrees(pose.Direction, roadDirection), Is.LessThan(MaxHeadingChangeDegrees),
                $"pose {i} (point {pose.PointId}) drives {pose.Direction} on a road along {roadDirection}");

            if (i > 0)
            {
                float forward = Vector3.Dot(pose.Position - poses[i - 1].Position, roadDirection);
                Assert.That(forward, Is.GreaterThan(-maxBackwardMeters),
                    $"pose {i} (point {pose.PointId}) moved {forward} m backwards");
            }
        }
    }

    private static IEnumerable<float> Headings() => Enumerable.Range(0, 24).Select(i => i * 15f);

    [TestCaseSource(nameof(Headings))]
    public void UnevenlySpacedStraightRoadKeepsHeading(float heading)
    {
        var direction = Direction(heading);
        // Mostly 2 m apart, with the short gaps that joined or resampled splines have
        float[] spacings = [2, 2, 2, 0.15f, 2, 2, 1.5f, 0.05f, 2.5f, 2, 3, 0.3f, 3, 2, 2, 2, 2];
        // Long enough (> 50 m) to stay an open spline
        var positions = Line(new Vector3(100, 5, -50), direction, [..Enumerable.Repeat(2f, 10), ..spacings, ..Enumerable.Repeat(2f, 10)]);
        using var spline = new TestSpline([("a", positions)]);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 8));

        AssertStraightDrive(Drive(follower, 40), direction);
    }

    [Test]
    public void DuplicatePointGivesFinitePose()
    {
        var direction = Direction(30);
        using var spline = new TestSpline([("a", Line(Vector3.Zero, direction, [2, 2, 2, 0, 2, 2, 2, 2, 2]))]);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));

        // Spawned on the point that has a duplicate as its successor
        follower.Teleport(spline.Id("a", 3));
        Assert.That(follower.Advance(0), Is.True);
        Assert.That(follower.TryGetPose(out var position, out var heading), Is.True);
        Assert.That(float.IsFinite(position.X) && float.IsFinite(heading.X), $"pose {position} / {heading}");

        follower.Teleport(spline.Id("a", 0));
        AssertStraightDrive(Drive(follower, 14), direction);
    }

    [Test]
    public void StoppedCarKeepsItsPose()
    {
        var direction = Direction(200);
        using var spline = new TestSpline([("a", Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 10)))]);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 2));
        follower.Advance(0.7f);
        follower.TryGetPose(out var position, out var heading);

        for (int i = 0; i < 10; i++)
        {
            Assert.That(follower.Advance(0), Is.True);
            follower.TryGetPose(out var p, out var h);
            Assert.That(p, Is.EqualTo(position));
            Assert.That(h, Is.EqualTo(heading));
        }
    }

    [Test]
    public void NegativeDistanceDoesNotDriveBackwards()
    {
        var direction = Direction(75);
        using var spline = new TestSpline([("a", Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 10)))]);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 2));
        follower.Advance(0.1f);
        follower.TryGetPose(out var before, out _);

        Assert.That(follower.Advance(-0.5f), Is.True);
        Assert.That(follower.TryGetPose(out var after, out var heading), Is.True);
        Assert.That(Vector3.Dot(after - before, direction), Is.GreaterThanOrEqualTo(0));
        Assert.That(AngleDegrees(heading, direction), Is.LessThan(MaxHeadingChangeDegrees));
    }

    /// <summary>Two splines joined with ConnectEnd where the end of the first lies on the start of the second</summary>
    [TestCase(0f)]
    [TestCase(0.02f)]
    [TestCase(0.2f)]
    public void ConnectEndSeamOnAStraightRoadKeepsHeading(float gap)
    {
        var direction = Direction(135);
        var a = Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 30));
        var b = Line(a[^1] + direction * gap, direction, Enumerable.Repeat(2f, 30));
        var configuration = new TrafficConfiguration
        {
            Splines = [new SplineConfiguration { Name = "a", ConnectEnd = "b@0" }]
        };
        using var spline = new TestSpline([("a", a), ("b", b)], configuration);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 25));

        AssertStraightDrive(Drive(follower, 30), direction);
    }

    /// <summary>
    /// The end of the first spline reaches past the connected point of the second one, as when splines were joined to
    /// the nearest point. The car must not reverse to reach it.
    /// </summary>
    [TestCase(0.5f)]
    [TestCase(1.2f)]
    [TestCase(3.1f)]
    public void OverlappingConnectEndSeamKeepsHeading(float overlap)
    {
        var direction = Direction(290);
        var a = Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 30));
        var b = Line(a[^1] - direction * overlap + new Vector3(0, 0.02f, 0), direction, Enumerable.Repeat(2f, 30));
        var configuration = new TrafficConfiguration
        {
            Splines = [new SplineConfiguration { Name = "a", ConnectEnd = "b@0" }]
        };
        using var spline = new TestSpline([("a", a), ("b", b)], configuration);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 25));

        var poses = Drive(follower, 30);
        AssertStraightDrive(poses, direction);
        Assert.That(poses.Select(p => p.PointId), Does.Contain(spline.Id("b", 5)));
    }

    /// <summary>A sharp turn with few points turns back by more than 90° per segment and must still be driven</summary>
    [Test]
    public void SparseHairpinIsDriven()
    {
        Vector3[] positions =
        [
            ..Line(new Vector3(0, 0, -60), Vector3.UnitZ, Enumerable.Repeat(2f, 40)),
            new Vector3(3, 0, 18.5f),
            ..Line(new Vector3(6, 0, 16), -Vector3.UnitZ, Enumerable.Repeat(2f, 40))
        ];
        using var spline = new TestSpline([("a", positions)]);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 35));

        var visited = Drive(follower, 30).Select(p => p.PointId).Distinct().ToList();
        Assert.That(visited, Is.EqualTo(Enumerable.Range(35, visited.Count).Select(i => spline.Id("a", i))));
        Assert.That(visited, Does.Contain(spline.Id("a", 45)));
    }

    /// <summary>
    /// A straight spline shorter than 50 m: the parser closes it into a loop because its ends are close, so its first
    /// point has the last point (ahead of it) as its predecessor.
    /// </summary>
    [Test]
    public void SpawnOnShortConnectedSplineKeepsHeading()
    {
        var direction = Direction(10);
        var a = Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 20));
        var b = Line(a[^1] + direction * 2, direction, Enumerable.Repeat(2f, 30));
        var configuration = new TrafficConfiguration
        {
            Splines = [new SplineConfiguration { Name = "a", ConnectEnd = "b@0" }]
        };
        using var spline = new TestSpline([("a", a), ("b", b)], configuration);
        var follower = new AiSplineFollower(spline.Spline, new JunctionEvaluator(spline.Spline));
        follower.Teleport(spline.Id("a", 0));

        AssertStraightDrive(Drive(follower, 60), direction);
    }

    [Test]
    public void ConnectEndOpensTheLoopOfAShortSpline()
    {
        var direction = Direction(10);
        var a = Line(Vector3.Zero, direction, Enumerable.Repeat(2f, 20));
        var b = Line(a[^1] + direction * 2, direction, Enumerable.Repeat(2f, 30));
        var configuration = new TrafficConfiguration
        {
            Splines = [new SplineConfiguration { Name = "a", ConnectEnd = "b@0" }]
        };
        using var spline = new TestSpline([("a", a), ("b", b)], configuration);
        var points = spline.Spline.Points;

        Assert.That(points[spline.Id("a", 0)].PreviousId, Is.EqualTo(-1));
        Assert.That(points[spline.Id("a", 20)].NextId, Is.EqualTo(spline.Id("b", 0)));
        Assert.That(points[spline.Id("a", 20)].Length, Is.EqualTo(2).Within(1e-4));
    }

    [Test]
    public void ClosedTrackStaysALoop()
    {
        // A 1 km circle, the last point 5 m before the first
        const float radius = 1000 / (2 * MathF.PI);
        var positions = Enumerable.Range(0, 199)
            .Select(i => new Vector3(radius * MathF.Cos(i * 2 * MathF.PI / 200), 0, radius * MathF.Sin(i * 2 * MathF.PI / 200)))
            .ToArray();
        using var spline = new TestSpline([("track", positions)]);
        var points = spline.Spline.Points;

        Assert.That(points[spline.Id("track", 198)].NextId, Is.EqualTo(spline.Id("track", 0)));
        Assert.That(points[spline.Id("track", 0)].PreviousId, Is.EqualTo(spline.Id("track", 198)));
    }

    [TestCaseSource(nameof(Headings))]
    public void HeadingIsSentInTheRangeOfTheClients(float heading)
    {
        // Players' cars send their heading in (-pi, pi]; a heading outside makes a car spin when interpolated
        for (float offset = -0.5f; offset <= 0.5f; offset += 0.25f)
        {
            var rotation = AiSplineFollower.ToRotation(Direction(heading + offset), 0);
            Assert.That(rotation.X, Is.GreaterThan(-MathF.PI).And.LessThanOrEqualTo(MathF.PI), $"heading {heading + offset}");
        }
    }

    [Test]
    public void HeadingFollowsTheDrivingDirection()
    {
        for (float heading = 0; heading < 360; heading += 7.5f)
        {
            var a = AiSplineFollower.ToRotation(Direction(heading), 0).X;
            var b = AiSplineFollower.ToRotation(Direction(heading + 1), 0).X;
            float delta = MathF.IEEERemainder(b - a, 2 * MathF.PI);
            Assert.That(MathF.Abs(delta), Is.EqualTo(MathF.PI / 180).Within(1e-4), $"heading {heading}");
        }
    }

    [Test]
    public void RotationAndVelocityRoundTripThroughTheCustomUpdate()
    {
        var rotation = new Vector3(-3.1234567f, 0.0123f, -0.25f);
        var velocity = new Vector3(-27.75f, 0.125f, 13.0625f);
        var update = new PositionUpdateOut(3, 7, 123456, 50, new Vector3(1234.5f, 12.25f, -4321.75f), rotation, velocity,
            100, 100, 100, 100, 127, 127, 3000, 2, CarStatusFlags.LightsOn, 0, 0);

        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        update.ToWriterCustom(ref writer);

        // sessionId, pakSequenceId, timestamp, ping, then position, rotation and velocity as float3
        const int positionOffset = 1 + 1 + 4 + 2;
        var floats = MemoryMarshal.Cast<byte, Vector3>(buffer.AsSpan(positionOffset, 3 * 12));
        Assert.That(floats[1], Is.EqualTo(rotation));
        Assert.That(floats[2], Is.EqualTo(velocity));
    }
}
