using System.Diagnostics;
using System.Numerics;
using AssettoServer.Server;
using AssettoServer.Server.Configuration.Kunos;

namespace AssettoServer.Tests;

public class StewardPositionTrackerTests
{
    private sealed record Crossing(int Car, int Zone, double TimeMs, int? Ahead, double? GapMs);
    private sealed record WrongWayReport(int Car, long TimeMs, long DurationMs, float SpeedKmh);
    private sealed record JumpReport(int Car, long TimeMs, Vector3 From, Vector3 To, string Landing);

    private sealed class Sink : IStewardPositionSink
    {
        public readonly List<Crossing> Crossings = [];
        public readonly List<WrongWayReport> WrongWays = [];
        public readonly List<JumpReport> Jumps = [];
        public bool Silent;

        public void DrsCrossing(int car, StewardDrsDetection zone, double timeMs, int? aheadCar, double? gapMs)
        {
            if (!Silent)
                Crossings.Add(new Crossing(car, zone.Zone, timeMs, aheadCar, gapMs));
        }

        public void WrongWay(int car, long timeMs, long durationMs, float speedKmh, Vector3 position, float spline)
        {
            if (!Silent)
                WrongWays.Add(new WrongWayReport(car, timeMs, durationMs, speedKmh));
        }

        public void Jump(int car, long timeMs, Vector3 from, Vector3 to, float speedBeforeKmh, float speedAfterKmh, long stepMs, string landing)
        {
            if (!Silent)
                Jumps.Add(new JumpReport(car, timeMs, from, to, landing));
        }
    }

    // a circular track of 1000 m: spline s is at angle 2*pi*s on a circle of radius 1000/(2*pi)
    private const float LapLength = 1000f;
    private static readonly float Radius = LapLength / (2 * MathF.PI);

    private static Vector3 At(float spline)
    {
        var angle = spline * 2 * MathF.PI;
        return new Vector3(Radius * MathF.Cos(angle), 0, Radius * MathF.Sin(angle));
    }

    private static (StewardPositionTracker Tracker, Sink Sink) Tracker(params float[] detections)
    {
        var sink = new Sink();
        var zones = detections.Select((d, i) => new StewardDrsDetection(i, d)).ToArray();
        var tracker = new StewardPositionTracker(8, zones, sink) { TrackCrossings = true, TrackWrongWay = true, TrackJumps = true };
        return (tracker, sink);
    }

    /// <summary>Drives a car forwards along the track at speed (m/s) from spline from, one update every stepMs, until toTime.</summary>
    private static float Drive(StewardPositionTracker tracker, int car, float from, float speed, long fromTime, long toTime, long stepMs = 50)
    {
        var spline = from;
        for (var t = fromTime; t <= toTime; t += stepMs)
        {
            spline = (from + speed * (t - fromTime) / 1000f / LapLength) % 1;
            var velocity = new Vector3(speed, 0, 0);
            tracker.Update(car, spline, At(spline), velocity, t);
        }
        return spline;
    }

    [Test]
    public void InterpolatesTheCrossingBetweenTwoUpdates()
    {
        var (tracker, sink) = Tracker(0.25f);
        var velocity = new Vector3(50, 0, 0);

        tracker.Update(0, 0.24f, At(0.24f), velocity, 1000);
        tracker.Update(0, 0.26f, At(0.26f), velocity, 1100);
        Assert.That(sink.Crossings, Is.Empty, "a crossing is reported once it settled");

        tracker.Update(0, 0.27f, At(0.27f), velocity, 1400);

        Assert.That(sink.Crossings, Has.Count.EqualTo(1));
        Assert.That(sink.Crossings[0].TimeMs, Is.EqualTo(1050).Within(0.5));
        Assert.That(sink.Crossings[0].Ahead, Is.Null, "nobody crossed before");
    }

    [Test]
    public void TheGapIsTheTimeToTheCarThatCrossedLastBefore()
    {
        var (tracker, sink) = Tracker(0.25f);

        // car 0 crosses at 2000 ms, car 1 at 2600 ms, car 2 at 3000 ms (all at 50 m/s = 0.05 laps/s)
        var t0 = 2000 - (long)(0.05f / 0.05f * 1000);
        Drive(tracker, 0, 0.20f, 50, t0, 6000);
        Drive(tracker, 1, 0.20f, 50, t0 + 600, 6000);
        Drive(tracker, 2, 0.20f, 50, t0 + 1000, 6000);

        var byCar = sink.Crossings.ToDictionary(c => c.Car);
        Assert.That(byCar[0].Ahead, Is.Null);
        Assert.That(byCar[1].Ahead, Is.EqualTo(0));
        Assert.That(byCar[1].GapMs, Is.EqualTo(600).Within(2));
        Assert.That(byCar[2].Ahead, Is.EqualTo(1));
        Assert.That(byCar[2].GapMs, Is.EqualTo(400).Within(2));
    }

    [Test]
    public void ACarAheadWhoseUpdateArrivesLaterStillCounts()
    {
        var (tracker, sink) = Tracker(0.5f);
        var v = new Vector3(50, 0, 0);

        // car 1 crosses at 1050, its updates are handled first; car 0 crossed at 1020, its update comes 100 ms later
        tracker.Update(1, 0.49f, At(0.49f), v, 1000);
        tracker.Update(1, 0.51f, At(0.51f), v, 1100);
        tracker.Update(0, 0.495f, At(0.495f), v, 1000);
        tracker.Update(0, 0.5075f, At(0.5075f), v, 1050);
        tracker.Update(1, 0.53f, At(0.53f), v, 1400);
        tracker.Update(0, 0.53f, At(0.53f), v, 1400);

        var car1 = sink.Crossings.Single(c => c.Car == 1);
        Assert.That(car1.Ahead, Is.EqualTo(0));
        Assert.That(car1.GapMs, Is.EqualTo(30).Within(1));
    }

    [Test]
    public void CrossesADetectionPointAtTheStartFinishLine()
    {
        var (tracker, sink) = Tracker(0.0f, 1.0f);
        var v = new Vector3(50, 0, 0);

        tracker.Update(0, 0.99f, At(0.99f), v, 1000);
        tracker.Update(0, 0.01f, At(0.01f), v, 1400);
        tracker.Update(0, 0.02f, At(0.02f), v, 1800);

        Assert.That(sink.Crossings.Select(c => c.Zone), Is.EquivalentTo(new[] { 0, 1 }), "a detection point at 1 is the one at 0");
        Assert.That(sink.Crossings[0].TimeMs, Is.EqualTo(1200).Within(1));
    }

    [Test]
    public void AnOldCrossingIsNoCarAhead()
    {
        var (tracker, sink) = Tracker(0.25f);
        var v = new Vector3(50, 0, 0);

        tracker.Update(0, 0.24f, At(0.24f), v, 1000);
        tracker.Update(0, 0.26f, At(0.26f), v, 1100);
        tracker.Update(0, 0.27f, At(0.27f), v, 1500);
        tracker.Update(1, 0.24f, At(0.24f), v, 70_000);
        tracker.Update(1, 0.26f, At(0.26f), v, 70_100);
        tracker.Update(1, 0.27f, At(0.27f), v, 70_500);

        Assert.That(sink.Crossings.Single(c => c.Car == 1).Ahead, Is.Null);
    }

    [Test]
    public void UntrustedStepsGiveNoCrossing()
    {
        var (tracker, sink) = Tracker(0.25f);
        var v = new Vector3(50, 0, 0);

        // a teleport over the detection point (100 m in 50 ms), a long gap in the updates, a step backwards
        tracker.Update(0, 0.20f, At(0.20f), v, 1000);
        tracker.Update(0, 0.30f, At(0.30f), v, 1050);
        tracker.Update(1, 0.24f, At(0.24f), v, 1000);
        tracker.Update(1, 0.26f, At(0.26f), v, 5000);
        tracker.Update(2, 0.26f, At(0.26f), v, 1000);
        tracker.Update(2, 0.24f, At(0.24f), v, 1050);
        tracker.Update(2, 0.25f, At(0.25f), v, 900);
        foreach (var car in new[] { 0, 1, 2 })
            tracker.Update(car, 0.4f, At(0.4f), Vector3.Zero, 9000);

        Assert.That(sink.Crossings, Is.Empty);
    }

    [Test]
    public void ANewSessionForgetsTheCrossings()
    {
        var (tracker, sink) = Tracker(0.25f);
        Drive(tracker, 0, 0.2f, 50, 0, 3000);
        tracker.ResetSession(false);
        Drive(tracker, 1, 0.2f, 50, 3500, 6000);

        Assert.That(sink.Crossings.Single(c => c.Car == 1).Ahead, Is.Null);
    }

    [Test]
    public void ReportsDrivingTheWrongWayOncePerEpisode()
    {
        var (tracker, sink) = Tracker();

        // 30 km/h backwards for 5 s
        var speed = 30 / 3.6f;
        var spline = 0.5f;
        var t = 1000L;
        for (; t <= 6000; t += 50)
        {
            spline -= speed * 0.05f / LapLength;
            tracker.Update(0, spline, At(spline), new Vector3(speed, 0, 0), t);
        }

        Assert.That(sink.WrongWays, Has.Count.EqualTo(1));
        Assert.That(sink.WrongWays[0].DurationMs, Is.InRange(StewardPositionTracker.WrongWayMinMs, StewardPositionTracker.WrongWayMinMs + 100));
        Assert.That(sink.WrongWays[0].SpeedKmh, Is.EqualTo(30).Within(0.1));

        // turned round: forwards long enough re-arms, then backwards again is a new episode
        spline = Drive(tracker, 0, spline, speed, t, t + 4000);
        t += 4050;
        for (var end = t + 3500; t <= end; t += 50)
        {
            spline -= speed * 0.05f / LapLength;
            tracker.Update(0, spline, At(spline), new Vector3(speed, 0, 0), t);
        }

        Assert.That(sink.WrongWays, Has.Count.EqualTo(2));
    }

    [Test]
    public void ASpinOrCreepingBackwardsIsNoWrongWay()
    {
        var (tracker, sink) = Tracker();
        var spline = 0.5f;
        var t = 1000L;

        // a spin: one second backwards at speed, then on again
        for (var end = t + 1000; t <= end; t += 50)
        {
            spline -= 20f * 0.05f / LapLength;
            tracker.Update(0, spline, At(spline), new Vector3(20, 0, 0), t);
        }
        spline = Drive(tracker, 0, spline, 20, t, t + 1000);
        t += 1050;

        // reversing slowly to rejoin
        for (var end = t + 10_000; t <= end; t += 50)
        {
            spline -= 2f * 0.05f / LapLength;
            tracker.Update(0, spline, At(spline), new Vector3(2, 0, 0), t);
        }

        Assert.That(sink.WrongWays, Is.Empty);
    }

    [Test]
    public void FindsJumpsAndTellsWhereTheyLanded()
    {
        var (tracker, sink) = Tracker();
        var box = new Vector3(10, 0, 500);

        // car 0 loads into its box (learnt there), drives off, is put back into its box
        tracker.ResetCar(0, learnBox: true);
        tracker.Update(0, 0.9f, box, Vector3.Zero, 1000);
        tracker.Update(0, 0.9f, box, Vector3.Zero, 1050);
        var spline = Drive(tracker, 0, 0.1f, 60, 15_000, 20_000);
        sink.Jumps.Clear(); // the move from the box onto the track
        tracker.Update(0, 0.9f, box with { X = 12 }, Vector3.Zero, 20_050);

        // car 1 (box unknown) is reset onto the track
        Drive(tracker, 1, 0.5f, 60, 15_000, 20_000);
        tracker.Update(1, 0.2f, At(0.2f), Vector3.Zero, 20_050);

        // car 2 (box unknown) lands next to car 0's box
        Drive(tracker, 2, 0.6f, 60, 15_000, 20_000);
        tracker.Update(2, 0.9f, box with { X = 25 }, Vector3.Zero, 20_050);

        Assert.That(sink.Jumps.Select(j => (j.Car, j.Landing)), Is.EqualTo(new[]
        {
            (0, StewardPositionTracker.LandingPits),
            (1, StewardPositionTracker.LandingUnknown),
            (2, StewardPositionTracker.LandingPits),
        }));
        Assert.That(sink.Jumps[0].From, Is.EqualTo(At(spline)));
    }

    [Test]
    public void FastDrivingAndCollisionsAreNoJumps()
    {
        var (tracker, sink) = Tracker();

        // 300 km/h with updates every 50 to 200 ms (jitter, lost packets)
        var speed = 300 / 3.6f;
        var t = 1000L;
        var spline = 0f;
        var steps = new long[] { 50, 50, 200, 50, 120, 50 };
        for (var i = 0; i < 600; i++)
        {
            var step = steps[i % steps.Length];
            t += step;
            spline = (spline + speed * step / 1000f / LapLength) % 1;
            tracker.Update(0, spline, At(spline), new Vector3(speed, 0, 0), t);
        }

        // a heavy hit: 20 m sideways within 100 ms at 150 km/h
        var hit = At(spline) + new Vector3(0, 0, 20);
        tracker.Update(0, spline, hit, new Vector3(150 / 3.6f, 0, 0), t + 100);

        Assert.That(sink.Jumps, Is.Empty);
    }

    [Test]
    public void ReportsNothingThatIsNotWanted()
    {
        var (tracker, sink) = Tracker(0.25f);
        tracker.TrackCrossings = false;
        tracker.TrackJumps = false;
        tracker.TrackWrongWay = false;

        Drive(tracker, 0, 0.2f, 50, 0, 3000);
        tracker.Update(0, 0.9f, At(0.9f), Vector3.Zero, 3050);

        Assert.That(sink.Crossings, Is.Empty);
        Assert.That(sink.Jumps, Is.Empty);
    }

    [Test]
    public void SkipsTheZoneOfTheDisableFile()
    {
        var zones = new[]
        {
            new DrsZones.DrsZone { Detection = 0.25f, Start = 0.3f, End = 0.45f },
            new DrsZones.DrsZone { Detection = 0f, Start = 0f, End = 0.0001f },
            new DrsZones.DrsZone { Detection = 0.9f, Start = 0.95f, End = 0.05f },
        };

        Assert.That(ServerStewardPositionMonitor.UsableZones(zones), Is.EqualTo(new[]
        {
            new StewardDrsDetection(0, 0.25f),
            new StewardDrsDetection(2, 0.9f),
        }));
    }

    /// <summary>
    /// The cost on the game loop: 24 cars at 20 Hz with three DRS zones and every check on. An update must not allocate and
    /// stays far below the budget of a position update (measured: well under a microsecond).
    /// </summary>
    [Test]
    public void BenchmarkAnUpdateAllocatesNothingAndIsCheap()
    {
        const int cars = 24;
        var sink = new Sink { Silent = true };
        var tracker = new StewardPositionTracker(cars,
            [new StewardDrsDetection(0, 0.1f), new StewardDrsDetection(1, 0.4f), new StewardDrsDetection(2, 0.7f)], sink)
        {
            TrackCrossings = true, TrackWrongWay = true, TrackJumps = true,
        };

        var positions = new Vector3[1000];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = At(i / 1000f);

        void Run(int updates)
        {
            for (var n = 0; n < updates; n++)
            {
                var car = n % cars;
                var tick = n / cars;
                var spline = (car * 0.013f + tick * 0.0025f) % 1;
                tracker.Update(car, spline, positions[(int)(spline * 1000) % 1000], new Vector3(50, 0, 0), 1000 + tick * 50L);
            }
        }

        Run(100_000); // warm up (JIT)

        const int measured = 1_000_000;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        Run(measured);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        var nsPerUpdate = elapsed.TotalMilliseconds * 1_000_000 / measured;
        TestContext.Out.WriteLine($"StewardPositionTracker.Update: {nsPerUpdate:F0} ns per update, {allocated} bytes allocated in {measured} updates");

        Assert.That(allocated, Is.EqualTo(0), "an update allocates nothing");
        Assert.That(nsPerUpdate, Is.LessThan(5000), "an update costs far less than 5 µs");
    }
}
