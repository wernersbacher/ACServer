using System.Numerics;
using System.Runtime.CompilerServices;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

/// <summary>
/// Speed dependent AI spawning (<see cref="AiSpawnPlacement"/>, <see cref="AiSpawnPointFinder"/>): distances as pure
/// functions, then spawn points on synthetic splines
/// </summary>
public class AiSpeedSpawnTests
{
    private const float Tolerance = 1e-3f;

    /// <summary>A random whose draws are fixed: <see cref="NextDouble"/> gives <c>value</c>, the integer draws their minimum</summary>
    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
        public override int Next(int maxValue) => 0;
        public override int Next(int minValue, int maxValue) => minValue;
    }

    private static AiParams Enabled(float behindShare = 0) => new()
    {
        SpeedDependentSpawning = true,
        BehindSpawnShare = behindShare,
    };

    private static float Kph(float kph) => kph / 3.6f;

    // Defaults: MaxSpeedKph 80 (22.2 m/s), safety 60..150 m, offset 100 m, spawn time 12 s, front 80..500 m

    [TestCase(0f)]
    [TestCase(0.5f)]
    [TestCase(5f)]
    [TestCase(22.2f)]
    [TestCase(60f)]
    public void DisabledKeepsTheFixedDistances(float speed)
    {
        var aiParams = new AiParams { SpeedDependentSpawning = false };
        Assert.That(AiSpawnPlacement.AppliesTo(aiParams, speed), Is.False);
        Assert.That(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, speed), Is.EqualTo(aiParams.SpawnSafetyDistanceToPlayerMeters));
        Assert.That(AiSpawnPlacement.PlayerPositionOffsetMeters(aiParams, speed), Is.EqualTo(aiParams.PlayerPositionOffsetMeters));
        Assert.That(AiSpawnPlacement.ShouldSpawnBehind(new AiParams { SpeedDependentSpawning = false, BehindSpawnShare = 1 }, speed, new FixedRandom(0)), Is.False);
    }

    [TestCase(0f)]
    [TestCase(0.99f)]
    public void StationaryPlayerKeepsTheFixedDistances(float speed)
    {
        var aiParams = Enabled(behindShare: 1);
        Assert.That(AiSpawnPlacement.IsStationary(speed), Is.True);
        Assert.That(AiSpawnPlacement.AppliesTo(aiParams, speed), Is.False);
        Assert.That(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, speed), Is.EqualTo(150));
        Assert.That(AiSpawnPlacement.PlayerPositionOffsetMeters(aiParams, speed), Is.EqualTo(100));
        Assert.That(AiSpawnPlacement.ShouldSpawnBehind(aiParams, speed, new FixedRandom(0)), Is.False);
    }

    [TestCase(1f, 60 + 90 * (1 / 22.2222f))]
    [TestCase(11.1111f, 105f)]
    [TestCase(22.2222f, 150f)]
    [TestCase(40f, 150f)]
    public void SafetyDistanceGrowsWithSpeedUpToTheFixedOne(float speed, float expected)
    {
        Assert.That(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(Enabled(), speed), Is.EqualTo(expected).Within(0.01));
    }

    [Test]
    public void SafetyDistanceUsesTheConfiguredMinimum()
    {
        var aiParams = new AiParams { SpeedDependentSpawning = true, MinSpawnSafetyDistanceToPlayerMeters = 30, SpawnSafetyDistanceToPlayerMeters = 130, MaxSpeedKph = 100 };
        Assert.That(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, Kph(25)), Is.EqualTo(55).Within(0.01));
    }

    [TestCase(1f, 100 / 22.2222f)]
    [TestCase(11.1111f, 50f)]
    [TestCase(22.2222f, 100f)]
    [TestCase(50f, 100f)]
    public void PositionOffsetGrowsWithSpeedUpToTheFixedOne(float speed, float expected)
    {
        Assert.That(AiSpawnPlacement.PlayerPositionOffsetMeters(Enabled(), speed), Is.EqualTo(expected).Within(0.01));
    }

    [Test]
    public void OffsetPositionLiesAlongTheVelocity()
    {
        var velocity = new Vector3(0, 0, 11.1111f);
        Assert.That(AiSpawnPlacement.PlayerOffsetPosition(Enabled(), new Vector3(1, 2, 3), velocity).Z, Is.EqualTo(53).Within(0.01));
        Assert.That(AiSpawnPlacement.PlayerOffsetPosition(new AiParams { SpeedDependentSpawning = false }, new Vector3(1, 2, 3), velocity).Z, Is.EqualTo(103).Within(0.01));
        Assert.That(AiSpawnPlacement.PlayerOffsetPosition(Enabled(), new Vector3(1, 2, 3), Vector3.Zero), Is.EqualTo(new Vector3(1, 2, 3)));
    }

    [Test]
    public void SpeedDependentSpawningIsOnByDefault()
    {
        Assert.That(new AiParams().SpeedDependentSpawning, Is.True);
        Assert.That(AiSpawnPlacement.AppliesTo(new AiParams(), 10f), Is.True);
    }

    // speed × 12 s clamped to 80..500, ± 25 % within the clamp
    [TestCase(0f, 80f, 100f)]
    [TestCase(5f, 80f, 100f)]             // 60 m -> minimum
    [TestCase(10f, 90f, 150f)]            // 120 m
    [TestCase(22.2222f, 200f, 333.333f)]  // AI speed: 266.7 m
    [TestCase(60f, 375f, 500f)]           // 720 m -> maximum
    public void FrontWindowFollowsTheSpeed(float speed, float min, float max)
    {
        var (actualMin, actualMax) = AiSpawnPlacement.FrontSpawnWindowMeters(Enabled(), speed);
        Assert.That(actualMin, Is.EqualTo(min).Within(0.01));
        Assert.That(actualMax, Is.EqualTo(max).Within(0.01));
    }

    [Test]
    public void FrontWindowUsesTheConfiguredTimeAndClamp()
    {
        var aiParams = new AiParams { SpeedDependentSpawning = true, SpawnTimeAheadSeconds = 5, MinSpeedSpawnDistanceMeters = 40, MaxSpeedSpawnDistanceMeters = 60 };
        Assert.That(AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 10), Is.EqualTo((40f, 60f)));
        Assert.That(AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 1), Is.EqualTo((40f, 50f)));
        Assert.That(AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 100), Is.EqualTo((45f, 60f)));
    }

    [Test]
    public void BehindWindowIsOutsideTheSafetyDistanceAndInsideTheDespawnRadius()
    {
        // 5 m/s: safety 80.25 m, BehindSpawnMinDistanceMeters 100 m wins; offset 22.5 m, radius 200 m
        var window = AiSpawnPlacement.BehindSpawnWindowMeters(Enabled(), 5);
        Assert.That(window, Is.Not.Null);
        Assert.That(window!.Value.Min, Is.EqualTo(100).Within(0.01));
        Assert.That(window.Value.Max, Is.EqualTo(177.5).Within(0.01));

        // 15 m/s: safety 120.75 m wins over 100 m; offset 67.5 m
        window = AiSpawnPlacement.BehindSpawnWindowMeters(Enabled(), 15);
        Assert.That(window!.Value.Min, Is.EqualTo(120.75).Within(0.01));
        Assert.That(window.Value.Max, Is.EqualTo(132.5).Within(0.01));
    }

    [Test]
    public void BehindWindowCanBeEmpty()
    {
        // 20 m/s: safety 141 m, but only 110 m inside the despawn radius
        Assert.That(AiSpawnPlacement.BehindSpawnWindowMeters(Enabled(), 20), Is.Null);
        Assert.That(AiSpawnPlacement.BehindSpawnWindowMeters(new AiParams { SpeedDependentSpawning = true, BehindSpawnMinDistanceMeters = 250 }, 5), Is.Null);
    }

    [TestCase(1f, true)]
    [TestCase(15.5f, true)]
    [TestCase(15.6f, false)] // 0.7 × 22.2 m/s = 15.56 m/s
    [TestCase(30f, false)]
    public void BehindSpawnsOnlyForSlowPlayers(float speed, bool expected)
    {
        Assert.That(AiSpawnPlacement.ShouldSpawnBehind(Enabled(behindShare: 1), speed, new FixedRandom(0)), Is.EqualTo(expected));
    }

    [TestCase(0.0, 0.25f, true)]
    [TestCase(0.2499, 0.25f, true)]
    [TestCase(0.25, 0.25f, false)]
    [TestCase(0.9, 0.25f, false)]
    [TestCase(0.0, 0f, false)]
    [TestCase(0.9999, 1f, true)]
    public void BehindShareDecidesByTheRandomDraw(double draw, float share, bool expected)
    {
        Assert.That(AiSpawnPlacement.ShouldSpawnBehind(Enabled(behindShare: share), 5, new FixedRandom(draw)), Is.EqualTo(expected));
    }

    [Test]
    public void BehindShareIsTheShareOfSpawns()
    {
        var random = new Random(1234);
        int behind = Enumerable.Range(0, 20_000).Count(_ => AiSpawnPlacement.ShouldSpawnBehind(Enabled(behindShare: 0.3f), 5, random));
        Assert.That(behind / 20_000.0, Is.EqualTo(0.3).Within(0.02));
    }

    [Test]
    public void PickMetersStaysInTheWindow()
    {
        Assert.That(AiSpawnPlacement.PickMeters((50, 80), new FixedRandom(0)), Is.EqualTo(50));
        Assert.That(AiSpawnPlacement.PickMeters((50, 80), new FixedRandom(0.5)), Is.EqualTo(65));
        Assert.That(AiSpawnPlacement.PickMeters((50, 80), new FixedRandom(0.99999)), Is.EqualTo(80).Within(0.01));
    }

    // --- Walking the spline in metres ---

    [Test]
    public void TraverseMetersUsesThePointSpacing()
    {
        // 1.5 m apart, not 1 m: 30 m are 20 points
        using var spline = new TestSpline([("a", AiTestSplines.Line(Vector3.Zero, Vector3.UnitX, Enumerable.Repeat(1.5f, 100)))]);
        var je = new JunctionEvaluator(spline.Spline, false);
        var points = spline.Spline.Points;
        int start = spline.Id("a", 40);

        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, start, 30, true), Is.EqualTo(spline.Id("a", 60)));
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, start, 29, true), Is.EqualTo(spline.Id("a", 60)));
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, start, 30, false), Is.EqualTo(spline.Id("a", 20)));
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, start, 0, true), Is.EqualTo(start));
    }

    [Test]
    public void TraverseMetersCountsUnevenSpacing()
    {
        float[] spacings = [..Enumerable.Repeat(2f, 20), 0.1f, 0f, 5f, 0.5f, 4.4f, ..Enumerable.Repeat(2f, 20)];
        using var spline = new TestSpline([("a", AiTestSplines.Line(Vector3.Zero, Vector3.UnitZ, spacings))]);
        var je = new JunctionEvaluator(spline.Spline, false);
        // 20 × 2 m, then 0.1 + 0 + 5 + 0.5 + 4.4 = 10 m more
        Assert.That(AiSpawnPlacement.TraverseMeters(spline.Spline.Points, je, spline.Id("a", 0), 49.99f, true), Is.EqualTo(spline.Id("a", 25)));
    }

    [Test]
    public void TraverseMetersEndsAtTheSplineEnds()
    {
        using var spline = new TestSpline([("a", AiTestSplines.Line(Vector3.Zero, Vector3.UnitX, Enumerable.Repeat(2f, 50)))]);
        var je = new JunctionEvaluator(spline.Spline, false);
        var points = spline.Spline.Points;
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, spline.Id("a", 45), 20, true), Is.EqualTo(-1));
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, spline.Id("a", 5), 20, false), Is.EqualTo(-1));
        Assert.That(AiSpawnPlacement.TraverseMeters(points, je, spline.Id("a", 45), 10, true), Is.EqualTo(spline.Id("a", 50)));
    }

    [Test]
    public void TraverseMetersWrapsAroundALoop()
    {
        // 200 points 2 m apart on a 400 m circle (chords slightly shorter than 2 m)
        using var spline = new TestSpline([("loop", AiTestSplines.Circle(400, 200))]);
        var je = new JunctionEvaluator(spline.Spline, false);
        var points = spline.Spline.Points;

        int forward = AiSpawnPlacement.TraverseMeters(points, je, spline.Id("loop", 190), 40, true);
        Assert.That(forward, Is.EqualTo(spline.Id("loop", 11)));
        int backward = AiSpawnPlacement.TraverseMeters(points, je, spline.Id("loop", 5), 40, false);
        Assert.That(backward, Is.EqualTo(spline.Id("loop", 184)));
    }

    // --- Spawn points on synthetic splines ---

    private const float Spacing = 1.5f;
    private static readonly Vector3 Road = AiTestSplines.Direction(30);

    /// <summary>A straight one-way road of 1200 points 1.5 m apart (1800 m)</summary>
    private static TestSpline StraightRoad() => new([("a", AiTestSplines.Line(new Vector3(10, 0, -20), Road, Enumerable.Repeat(Spacing, 1200)))]);

    /// <summary>The player safety check of <see cref="AiBehavior"/> for one player, plus optional occupied points</summary>
    private static Func<int, bool> PlayerSafety(AiSpline spline, AiParams aiParams, Vector3 position, Vector3 velocity, Func<int, bool>? occupied = null)
    {
        float safety = AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, velocity.Length());
        return id => Vector3.Distance(spline.Points[id].Position, position) >= safety && occupied?.Invoke(id) != true;
    }

    /// <summary>Signed distance along the road from the player to the spawn point</summary>
    private static float Along(AiSpline spline, int pointId, Vector3 playerPosition) => Vector3.Dot(spline.Points[pointId].Position - playerPosition, Road);

    /// <summary>
    /// The spawn point search before speed dependent spawning, copied from the old <c>AiBehavior.GetSpawnPoint</c> with
    /// its <c>Random.Shared</c> replaced by <paramref name="random"/>
    /// </summary>
    private static int TodaysSpawnPoint(AiSpline spline, JunctionEvaluator je, AiParams aiParams, Random random, Vector3 position, Vector3 velocity, Func<int, bool> isPositionSafe)
    {
        var result = spline.WorldToSpline(position);
        var ops = spline.Operations;
        if (result.PointId < 0 || ops.Points[result.PointId].NextId < 0) return -1;
        int direction = Vector3.Dot(ops.GetForwardVector(result.PointId), velocity) > 0 ? 1 : -1;
        if (result.DistanceSquared > aiParams.MaxPlayerDistanceToAiSplineSquared) return -1;

        int spawnDistance = random.Next(aiParams.MinSpawnDistancePoints, aiParams.MaxSpawnDistancePoints);
        var spawnPointId = je.Traverse(result.PointId, spawnDistance * direction);
        if (spawnPointId >= 0) spawnPointId = RandomLane(spawnPointId);
        if (spawnPointId >= 0 && ops.Points[spawnPointId].NextId >= 0)
            direction = Vector3.Dot(ops.GetForwardVector(spawnPointId), velocity) > 0 ? 1 : -1;
        while (spawnPointId >= 0 && !isPositionSafe(spawnPointId))
            spawnPointId = je.Traverse(spawnPointId, direction * 5);
        if (spawnPointId >= 0) spawnPointId = RandomLane(spawnPointId);
        return spawnPointId;

        int RandomLane(int pointId)
        {
            var lanes = spline.GetLanes(pointId);
            return lanes[random.Next(lanes.Length)];
        }
    }

    [TestCase(false, 12f)]
    [TestCase(false, 0f)]
    [TestCase(true, 0f)]   // stationary: the fixed rules
    [TestCase(true, 0.5f)]
    public void FixedRulesSpawnExactlyAsBefore(bool enabled, float speed)
    {
        using var spline = StraightRoad();
        var je = new JunctionEvaluator(spline.Spline, false);
        var aiParams = new AiParams { SpeedDependentSpawning = enabled, BehindSpawnShare = 1 };
        var position = spline.Spline.Points[spline.Id("a", 100)].Position;
        var velocity = Road * speed;
        // Some occupied points so the safety walk is exercised
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity, id => id % 7 == 0);

        for (int seed = 0; seed < 50; seed++)
        {
            var finder = new AiSpawnPointFinder(spline.Spline, je, aiParams, new Random(seed));
            int expected = TodaysSpawnPoint(spline.Spline, je, aiParams, new Random(seed), position, velocity, isSafe);
            Assert.That(finder.GetSpawnPoint(position, velocity, isSafe), Is.EqualTo(expected), $"seed {seed}");
        }
    }

    [Test]
    public void FixedRulesCountPointsNotMetres()
    {
        using var spline = StraightRoad();
        var aiParams = new AiParams { SpeedDependentSpawning = false };
        var position = spline.Spline.Points[spline.Id("a", 100)].Position;
        var velocity = Road * 20;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(7));

        for (int i = 0; i < 200; i++)
        {
            float along = Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
            // 100..400 points of 1.5 m
            Assert.That(along, Is.InRange(100 * Spacing - Tolerance, 400 * Spacing + Tolerance));
        }
    }

    [TestCase(5f)]
    [TestCase(10f)]
    [TestCase(22.2222f)]
    [TestCase(45f)]
    public void FrontSpawnLandsInTheSpeedWindowAhead(float speed)
    {
        using var spline = StraightRoad();
        var aiParams = Enabled();
        var position = spline.Spline.Points[spline.Id("a", 100)].Position;
        var velocity = Road * speed;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(11));
        var (min, max) = AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, speed);
        float safety = AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, speed);

        for (int i = 0; i < 200; i++)
        {
            float along = Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
            Assert.That(along, Is.GreaterThanOrEqualTo(safety - Tolerance), "inside the safety distance");
            // At most one point past the drawn distance, or the 5-point step that left the safety distance
            Assert.That(along, Is.InRange(min - Tolerance, MathF.Max(max + Spacing, safety + 5 * Spacing) + Tolerance));
        }
    }

    [Test]
    public void SlowPlayerGetsCarsCloserThanBefore()
    {
        using var spline = StraightRoad();
        var position = spline.Spline.Points[spline.Id("a", 100)].Position;
        var velocity = Road * Kph(30);

        float Average(AiParams aiParams)
        {
            var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(3));
            var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
            return Enumerable.Range(0, 200).Average(_ => Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position));
        }

        Assert.That(Average(Enabled()), Is.LessThan(150));
        Assert.That(Average(new AiParams { SpeedDependentSpawning = false }), Is.GreaterThan(300));
    }

    [Test]
    public void OccupiedPointsPushTheFrontSpawnFurtherAhead()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled();
        var position = spline.Spline.Points[spline.Id("a", 100)].Position;
        var velocity = Road * 10;
        // Everything up to 200 m ahead is taken by AI cars
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity, id => Along(spline.Spline, id, position) < 200);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(5));

        float along = Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
        Assert.That(along, Is.InRange(200 - Tolerance, 200 + 5 * Spacing + Tolerance));
    }

    // The draw decides the share (always below 1) and where in the window the car spawns
    private static readonly double[] Draws = [0, 0.3, 0.6, 0.85];

    [TestCase(3f)]
    [TestCase(8f)]
    [TestCase(14f)]
    public void BehindSpawnLandsBehindOutsideTheSafetyDistance(float speed)
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position;
        var velocity = Road * speed;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var (min, max) = AiSpawnPlacement.BehindSpawnWindowMeters(aiParams, speed)!.Value;
        var offsetPosition = AiSpawnPlacement.PlayerOffsetPosition(aiParams, position, velocity);

        foreach (var draw in Draws)
        {
            var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new FixedRandom(draw));
            int pointId = finder.GetSpawnPoint(position, velocity, isSafe);
            float behind = -Along(spline.Spline, pointId, position);
            Assert.That(behind, Is.InRange(min - Tolerance, max + Tolerance));
            Assert.That(Vector3.Distance(spline.Spline.Points[pointId].Position, position),
                Is.GreaterThanOrEqualTo(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, speed) - Tolerance));
            Assert.That(Vector3.Distance(spline.Spline.Points[pointId].Position, offsetPosition), Is.LessThanOrEqualTo(aiParams.PlayerRadiusMeters));
        }
    }

    [Test]
    public void BehindShareMixesBehindAndFrontSpawns()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 0.25f);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position;
        var velocity = Road * 6;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(47));
        var front = AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 6);
        var behind = AiSpawnPlacement.BehindSpawnWindowMeters(aiParams, 6)!.Value;

        int behindCount = 0;
        const int spawns = 2000;
        for (int i = 0; i < spawns; i++)
        {
            float along = Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
            if (along < 0)
            {
                behindCount++;
                Assert.That(-along, Is.InRange(behind.Min - Tolerance, behind.Max + Tolerance));
            }
            else
            {
                Assert.That(along, Is.InRange(front.Min - Tolerance, MathF.Max(front.Max + Spacing, AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, 6) + 5 * Spacing) + Tolerance));
            }
        }

        // A behind spawn that overshoots the despawn radius by a point falls back to the front
        Assert.That(behindCount / (double)spawns, Is.InRange(0.2, 0.27));
    }

    [Test]
    public void BehindSpawnThatWouldDespawnAtOnceFallsBackToTheFront()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position;
        var velocity = Road * 5;
        // Everything up to 250 m behind is taken: a safe point there would lie outside the despawn radius
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity, id => Along(spline.Spline, id, position) is > -250 and < 0);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(17));

        Assert.That(Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position), Is.GreaterThan(0));
    }

    [Test]
    public void BehindSpawnPastTheSplineStartFallsBackToTheFront()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        // 30 m after the start, the behind window starts at 100 m
        var position = spline.Spline.Points[spline.Id("a", 20)].Position;
        var velocity = Road * 5;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(19));
        var (min, max) = AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 5);

        for (int i = 0; i < 50; i++)
        {
            float along = Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
            Assert.That(along, Is.InRange(min - Tolerance, max + Spacing + Tolerance));
        }
    }

    [Test]
    public void FrontSpawnPastTheSplineEndFindsNoPoint()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled();
        // 45 m before the end, the front window starts at 80 m
        var position = spline.Spline.Points[spline.Id("a", 1170)].Position;
        var velocity = Road * 5;
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(23));

        Assert.That(finder.GetSpawnPoint(position, velocity, PlayerSafety(spline.Spline, aiParams, position, velocity)), Is.EqualTo(-1));
    }

    [Test]
    public void FastPlayerNeverGetsBehindSpawns()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position;
        var velocity = Road * 20;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(29));

        for (int i = 0; i < 50; i++)
        {
            Assert.That(Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position), Is.GreaterThan(0));
        }
    }

    [Test]
    public void WrongWayPlayerOnAOneWayRoadGetsNoBehindSpawns()
    {
        // The only lane drives against the player: a car behind them would drive away, so it spawns in front as before
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position;
        var velocity = -Road * 5;
        var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(31));
        var (min, max) = AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 5);

        for (int i = 0; i < 50; i++)
        {
            // Ahead in the player's direction = backwards along the road
            float ahead = -Along(spline.Spline, finder.GetSpawnPoint(position, velocity, isSafe), position);
            Assert.That(ahead, Is.InRange(min - Tolerance, max + Spacing + Tolerance));
        }
    }

    [Test]
    public void BehindSpawnOnATwoWayRoadUsesTheLaneOfThePlayersDirection()
    {
        // Lane "a" along the road, lane "b" 1.8 m beside it in the opposite direction
        var side = Vector3.Cross(Road, Vector3.UnitY) * 1.8f;
        var a = AiTestSplines.Line(new Vector3(10, 0, -20), Road, Enumerable.Repeat(Spacing, 1200));
        var b = a.Reverse().Select(p => p + side).ToArray();
        using var spline = new TestSpline([("a", a), ("b", b)], twoWayTraffic: true);
        Assert.That(spline.Spline.GetLanes(spline.Id("a", 600)).ToArray(), Has.Length.EqualTo(2), "precondition: lanes detected");

        var aiParams = Enabled(behindShare: 1);
        foreach (var (position, velocity) in new[] { (a[600], Road * 5), (b[600], -Road * 5) })
        {
            var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
            foreach (var draw in Draws)
            {
                var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new FixedRandom(draw));
                int pointId = finder.GetSpawnPoint(position, velocity, isSafe);
                Assert.That(Vector3.Dot(spline.Spline.Points[pointId].Position - position, velocity), Is.LessThan(0), "not behind");
                Assert.That(Vector3.Dot(spline.Spline.Operations.GetForwardVector(pointId), velocity), Is.GreaterThan(0), "lane against the player");
            }
        }
    }

    [Test]
    public void SpawnsCrossTheSeamOfALoop()
    {
        // 1000 points 2 m apart on a 2 km circle; the player stands just after the seam (behind) or just before it (front)
        const int count = 1000;
        using var spline = new TestSpline([("loop", AiTestSplines.Circle(2000, count))]);
        var points = spline.Spline.Points;
        var ops = spline.Spline.Operations;

        foreach (var (index, behindShare) in new[] { (10, 1f), (990, 0f) })
        {
            var aiParams = Enabled(behindShare);
            int playerId = spline.Id("loop", index);
            var position = points[playerId].Position;
            var velocity = Vector3.Normalize(ops.GetForwardVector(playerId)) * 5;
            var isSafe = PlayerSafety(spline.Spline, aiParams, position, velocity);
            var window = behindShare > 0 ? AiSpawnPlacement.BehindSpawnWindowMeters(aiParams, 5)!.Value : AiSpawnPlacement.FrontSpawnWindowMeters(aiParams, 5);

            foreach (var draw in Draws)
            {
                var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new FixedRandom(draw));
                int spawnIndex = finder.GetSpawnPoint(position, velocity, isSafe) - spline.Id("loop", 0);
                int steps = behindShare > 0 ? index - spawnIndex : spawnIndex - index;
                steps = (steps + count) % count;
                // Points 2 m apart along the arc, the chords between them a little shorter
                Assert.That(steps * 2f, Is.InRange(window.Min - 1, window.Max + 4), $"player at {index}, spawn at {spawnIndex}");
                Assert.That(Vector3.Distance(points[spawnIndex].Position, position),
                    Is.GreaterThanOrEqualTo(AiSpawnPlacement.SpawnSafetyDistanceToPlayerMeters(aiParams, 5) - Tolerance));
            }
        }
    }

    [Test]
    public void PlayerOffTheSplineGetsNoSpawn()
    {
        using var spline = StraightRoad();
        var aiParams = Enabled(behindShare: 1);
        var position = spline.Spline.Points[spline.Id("a", 600)].Position + Vector3.Cross(Road, Vector3.UnitY) * 20;
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(43));
        Assert.That(finder.GetSpawnPoint(position, Road * 5, _ => true), Is.EqualTo(-1));
    }

    // --- A loop on which no point is safe (players closer than the safety distance everywhere) ---

    /// <summary>
    /// Runs <see cref="AiSpawnPointFinder.GetSpawnPoint"/> on a worker thread, so a search that never ends fails the
    /// test instead of hanging the run
    /// </summary>
    private static int SpawnPointWithin(TimeSpan timeout, AiSpawnPointFinder finder, Vector3 position, Vector3 velocity, Func<int, bool> isSafe)
    {
        var search = Task.Run(() => finder.GetSpawnPoint(position, velocity, isSafe));
        Assert.That(search.Wait(timeout), Is.True, "the spawn point search did not end");
        return search.Result;
    }

    [TestCase(false, 12f)] // fixed rules
    [TestCase(true, 12f)]  // speed dependent, in front
    [TestCase(true, 5f)]   // speed dependent, behind and in front
    public void LoopWithoutASafePointFindsNoPoint(bool speedDependent, float speed)
    {
        // A 400 m loop: the search walks around it again and again
        using var spline = new TestSpline([("loop", AiTestSplines.Circle(400, 200))]);
        var aiParams = new AiParams { SpeedDependentSpawning = speedDependent, BehindSpawnShare = 1, MinSpawnDistancePoints = 10, MaxSpawnDistancePoints = 20 };
        var position = spline.Spline.Points[spline.Id("loop", 0)].Position;
        var velocity = spline.Spline.Operations.GetForwardVector(spline.Id("loop", 0)) * speed;
        int checks = 0;
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(37));

        int pointId = SpawnPointWithin(TimeSpan.FromSeconds(10), finder, position, velocity, _ => { Interlocked.Increment(ref checks); return false; });

        Assert.That(pointId, Is.EqualTo(-1));
        // Bounded per search: one walk in front, at most one behind
        Assert.That(checks, Is.LessThanOrEqualTo(2 * (AiSpawnPointFinder.MaxSafeSearchSteps + 1)));
    }

    [Test]
    public void LoopSpawnsOnceAPointIsFreeAgain()
    {
        using var spline = new TestSpline([("loop", AiTestSplines.Circle(400, 200))]);
        var aiParams = new AiParams { SpeedDependentSpawning = false, MinSpawnDistancePoints = 10, MaxSpawnDistancePoints = 20 };
        var position = spline.Spline.Points[spline.Id("loop", 0)].Position;
        var velocity = spline.Spline.Operations.GetForwardVector(spline.Id("loop", 0)) * 12;
        var finder = new AiSpawnPointFinder(spline.Spline, new JunctionEvaluator(spline.Spline, false), aiParams, new Random(41));

        Assert.That(SpawnPointWithin(TimeSpan.FromSeconds(10), finder, position, velocity, _ => false), Is.EqualTo(-1));

        // The players moved on: half the loop is free, the search reaches it from wherever it starts
        int found = SpawnPointWithin(TimeSpan.FromSeconds(10), finder, position, velocity, id => id >= spline.Id("loop", 100));
        Assert.That(found, Is.GreaterThanOrEqualTo(spline.Id("loop", 100)));
    }
}

public class AiParamsValidatorTests
{
    private static List<string> Validate(AiParams aiParams)
    {
        var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, new ACExtraConfiguration { AiParams = aiParams });

        return new ACServerConfigurationValidator().Validate(configuration).Errors
            .Select(e => e.PropertyName)
            .Where(p => p.StartsWith("Extra.AiParams"))
            .ToList();
    }

    [Test]
    public void DefaultsAreValid()
    {
        Assert.That(Validate(new AiParams()), Is.Empty);
        Assert.That(Validate(new AiParams { SpeedDependentSpawning = true }), Is.Empty);
    }

    private static IEnumerable<TestCaseData> InvalidOptions()
    {
        yield return new TestCaseData(new AiParams { SpawnTimeAheadSeconds = 0 }, "SpawnTimeAheadSeconds");
        yield return new TestCaseData(new AiParams { SpawnTimeAheadSeconds = 500 }, "SpawnTimeAheadSeconds");
        yield return new TestCaseData(new AiParams { MinSpeedSpawnDistanceMeters = 0 }, "MinSpeedSpawnDistanceMeters");
        yield return new TestCaseData(new AiParams { MinSpeedSpawnDistanceMeters = 300, MaxSpeedSpawnDistanceMeters = 200 }, "MaxSpeedSpawnDistanceMeters");
        yield return new TestCaseData(new AiParams { MaxSpeedSpawnDistanceMeters = 10_000 }, "MaxSpeedSpawnDistanceMeters");
        yield return new TestCaseData(new AiParams { MinSpawnSafetyDistanceToPlayerMeters = -1 }, "MinSpawnSafetyDistanceToPlayerMeters");
        yield return new TestCaseData(new AiParams { MinSpawnSafetyDistanceToPlayerMeters = 200 }, "MinSpawnSafetyDistanceToPlayerMeters");
        yield return new TestCaseData(new AiParams { BehindSpawnShare = -0.1f }, "BehindSpawnShare");
        yield return new TestCaseData(new AiParams { BehindSpawnShare = 1.5f }, "BehindSpawnShare");
        yield return new TestCaseData(new AiParams { BehindSpawnSpeedFactor = 1.2f }, "BehindSpawnSpeedFactor");
        yield return new TestCaseData(new AiParams { BehindSpawnMinDistanceMeters = -5 }, "BehindSpawnMinDistanceMeters");
        yield return new TestCaseData(new AiParams { SpeedDependentSpawning = true, BehindSpawnMinDistanceMeters = 200 }, "BehindSpawnMinDistanceMeters");
        yield return new TestCaseData(new AiParams { SpeedDependentSpawning = true, MaxSpeedKph = 0 }, "MaxSpeedKph");
    }

    [TestCaseSource(nameof(InvalidOptions))]
    public void InvalidOptionIsRejected(AiParams aiParams, string property)
    {
        Assert.That(Validate(aiParams), Does.Contain($"Extra.AiParams.{property}"));
    }

    [Test]
    public void BehindDistanceIsOnlyCheckedAgainstTheRadiusWhenUsed()
    {
        Assert.That(Validate(new AiParams { SpeedDependentSpawning = false, BehindSpawnMinDistanceMeters = 300 }), Is.Empty);
        Assert.That(Validate(new AiParams { SpeedDependentSpawning = true, BehindSpawnShare = 0, BehindSpawnMinDistanceMeters = 300 }), Is.Empty);
    }
}
