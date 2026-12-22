using System.Numerics;
using System.Runtime.CompilerServices;
using AssettoServer.Shared.Model;
using ReplayPlugin;
using ReplayPlugin.Data;

namespace AssettoServer.Tests;

/// <summary>Position updates that arrive unevenly become an even motion in the replay (<see cref="ReplayTimeline"/>, <see cref="ReplayMotion"/>).</summary>
public class ReplayTimingTests
{
    private const double Interval = 1000.0 / 30;

    private string _directory = null!;
    private readonly List<ReplaySegment> _segments = [];

    [SetUp]
    public void CreateDirectory() => _directory = Directory.CreateTempSubdirectory("replay-timing-").FullName;

    [TearDown]
    public void DeleteDirectory()
    {
        foreach (var segment in _segments) segment.Dispose();
        _segments.Clear();
        Directory.Delete(_directory, true);
    }

    private sealed record Car(byte SessionId, ushort MotionId, CarStatus Status);

    private sealed record Tick(long Time, Car[] Players, Car[] Ai, short[] AiMappings);

    private static CarStatus Status(long time, Vector3 position, Vector3 velocity = default, float yaw = 0, ushort rpm = 0, byte gear = 1)
        => new() { Timestamp = time, Position = position, Velocity = velocity, Rotation = new Vector3(yaw, 0, 0), EngineRpm = rpm, Gear = gear };

    /// <summary>The tick of a player alone on the server, with the latest update that had arrived.</summary>
    private static Tick Alone(long time, CarStatus status, ushort motionId = 1) => new(time, [new Car(0, motionId, status)], [], [0]);

    private ReplayTimeline Record(IEnumerable<Tick> ticks, long start, long end, double interval = Interval, int framesPerSegment = 100)
    {
        foreach (var chunk in ticks.Chunk(framesPerSegment))
        {
            var segment = new ReplaySegment(Path.Join(_directory, $"{Guid.NewGuid()}.rs1"), 1_000_000);
            _segments.Add(segment);
            using var accessor = segment.CreateAccessor();
            foreach (var tick in chunk)
                Assert.That(accessor.TryAddFrame(tick.Players.Length, tick.Ai.Length, tick.AiMappings.Length, 7, tick, Write), Is.True);
        }

        return new ReplayTimeline(_segments, start, end, interval);
    }

    private static void Write(ref ReplayFrame frame, Tick tick)
    {
        frame.Header.ServerTime = tick.Time;
        for (var i = 0; i < tick.Players.Length; i++)
        {
            frame.CarFrames[i].FromCarStatus(tick.Players[i].SessionId, tick.Players[i].MotionId, tick.Players[i].Status, tick.Time);
            frame.CarFrames[i].AiMappingStartIndex = 0;
        }

        for (var i = 0; i < tick.Ai.Length; i++)
            frame.AiFrames[i].FromCarStatus(tick.Ai[i].SessionId, tick.Ai[i].MotionId, tick.Ai[i].Status, tick.Time);
        tick.AiMappings.CopyTo(frame.AiMappings);
    }

    private static List<(double Time, ReplayCarFrame State)> Play(ReplayTimeline timeline)
    {
        using (timeline)
        {
            var frames = new List<(double, ReplayCarFrame)>();
            while (timeline.MoveNext()) frames.Add((timeline.Time, timeline.StateOf(in timeline.Frame.CarFrames[0])));
            Assert.That(frames, Has.Count.EqualTo((int)timeline.FrameCount));
            return frames;
        }
    }

    // 50 m/s on a circle of 100 m radius
    private static CarStatus OnCircle(double time)
    {
        var angle = time / 1000 * 0.5;
        var (sin, cos) = ((float)Math.Sin(angle), (float)Math.Cos(angle));
        return Status((long)time, new Vector3(100 * cos, 5, 100 * sin), new Vector3(-50 * sin, 0, 50 * cos), (float)Math.IEEERemainder(angle, Math.Tau));
    }

    /// <summary>
    /// Ticks at about 30 Hz (jittering, one longer stall) that see updates sent at 30 Hz with 30 to 90 ms of latency,
    /// and every three seconds a hole of 300 ms after which everything arrives at once.
    /// </summary>
    private static List<Tick> JitteredTicks(int seconds)
    {
        var random = new Random(1);
        var updates = new List<(double Arrival, CarStatus Status)>();
        double lastArrival = 0;
        for (var i = 0; i < seconds * 30; i++)
        {
            var sent = Math.Floor(1000 + i * Interval);
            var arrival = sent + 30 + random.NextDouble() * 60;
            if (sent % 3000 < 300) arrival = Math.Max(arrival, sent - sent % 3000 + 300);
            lastArrival = Math.Max(lastArrival, arrival);
            updates.Add((lastArrival, OnCircle(sent)));
        }

        var ticks = new List<Tick>();
        var next = 0;
        for (var i = 0; i < seconds * 30; i++)
        {
            if (i is >= 100 and < 103) continue; // the server fell behind and dropped three ticks
            var time = (long)(1100 + i * Interval + random.NextDouble() * 4);
            while (next + 1 < updates.Count && updates[next + 1].Arrival <= time) next++;
            ticks.Add(Alone(time, updates[next].Status));
        }

        return ticks;
    }

    [Test]
    public void UnevenArrivalGivesAnEvenMotionAtTheRightTime()
    {
        var ticks = JitteredTicks(20);
        var repeated = ticks.Zip(ticks.Skip(1)).Count(t => t.First.Players[0].Status == t.Second.Players[0].Status);
        Assert.That(repeated, Is.GreaterThan(ticks.Count / 10), "the buffer itself must jerk");

        var frames = Play(Record(ticks, 2000, 18_000));

        Assert.That(frames, Has.Count.EqualTo(480));
        Assert.That(frames[0].Time, Is.EqualTo(2000));
        for (var i = 0; i < frames.Count; i++)
        {
            // where the car really was at the server time of the frame, not where it had been when the packet arrived
            Assert.That(Vector3.Distance(frames[i].State.WorldTranslation, OnCircleExact(frames[i].Time)), Is.LessThan(0.05f), $"frame {i}");
            if (i == 0) continue;
            var step = Vector3.Distance(frames[i].State.WorldTranslation, frames[i - 1].State.WorldTranslation);
            Assert.That(step, Is.EqualTo(50 * Interval / 1000).Within(0.03), $"frame {i}");
        }
    }

    private static Vector3 OnCircleExact(double time)
        => new(100 * (float)Math.Cos(time / 2000), 5, 100 * (float)Math.Sin(time / 2000));

    [Test]
    public void AllCarsAreShownAtTheSameServerTime()
    {
        // side by side at 40 m/s, one with 20 ms and one with 120 ms of latency
        static CarStatus At(long time, float z) => Status(time, new Vector3(time * 0.04f, 0, z), new Vector3(40, 0, 0));
        var ticks = Enumerable.Range(0, 100).Select(i => 1000 + i * 50L)
            .Select(t => new Tick(t, [new Car(0, 1, At(t - 20, 0)), new Car(1, 2, At(t - 120, 3))], [], [0]));

        using var timeline = Record(ticks, 2000, 4000, 50);
        while (timeline.MoveNext())
        {
            var frame = timeline.Frame;
            Assert.That(timeline.StateOf(in frame.CarFrames[0]).WorldTranslation.X, Is.EqualTo(timeline.Time * 0.04).Within(0.01));
            Assert.That(timeline.StateOf(in frame.CarFrames[1]).WorldTranslation.X, Is.EqualTo(timeline.Time * 0.04).Within(0.01));
        }
    }

    [TestCase(1000L, true)]
    [TestCase(1500L, false)]
    public void OnlyAShortGapIsBridged(long gap, bool bridged)
    {
        static CarStatus At(long time) => Status(time, new Vector3(time * 0.02f, 0, 0), new Vector3(20, 0, 0));
        var ticks = Enumerable.Range(0, 100).Select(i => i * 50L)
            .Select(t => Alone(t, At(t is > 2000 && t < 2000 + gap ? 2000 : t)));

        var frames = Play(Record(ticks, 1000, 4500, 50));

        Assert.That(frames, Has.Count.EqualTo(70));
        foreach (var (time, state) in frames)
        {
            var expected = bridged || time <= 2000 || time >= 2000 + gap ? time : Math.Min(time, 2000 + ReplayMotion.MaxCoastMs);
            Assert.That(state.WorldTranslation.X, Is.EqualTo(expected * 0.02).Within(0.01), $"{time}");
        }
    }

    [Test]
    public void ATeleportIsNotDriven()
    {
        var track = new Vector3(500, 0, 0);
        var pits = new Vector3(0, 0, 300);
        var ticks = Enumerable.Range(0, 100).Select(i => i * 50L)
            .Select(t => Alone(t, t < 2000 ? Status(t - 20, track, new Vector3(5, 0, 0)) : Status(t - 20, pits)));

        foreach (var (time, state) in Play(Record(ticks, 1000, 3000, 37)))
            Assert.That(state.WorldTranslation.Z, Is.EqualTo(time < 1980 ? 0 : 300), $"{time}");
    }

    [Test]
    public void TwoDriversOfASlotAreNotJoined()
    {
        // the second driver starts 2 m away, close enough to be the same car; the slot is empty for a second or not at all
        foreach (var pause in new[] { 0, 1000 })
        {
            _segments.ForEach(s => s.Dispose());
            _segments.Clear();
            var ticks = Enumerable.Range(0, 100).Select(i => i * 50L).Select(t =>
                t < 2000 ? Alone(t, Status(t - 80, new Vector3(1, 0, 0)))
                : t < 2000 + pause ? new Tick(t, [], [], [])
                : Alone(t, Status(t - 80, new Vector3(3, 0, 0)), 2));

            using var timeline = Record(ticks, 1000, 4000, 20);
            while (timeline.MoveNext())
            {
                var cars = timeline.Frame.CarFrames;
                var gone = timeline.Time >= 2000 && timeline.Time < 2000 + pause;
                Assert.That(cars.Length, Is.EqualTo(gone ? 0 : 1), $"{timeline.Time}");
                if (!gone) Assert.That(timeline.StateOf(in cars[0]).WorldTranslation.X, Is.EqualTo(timeline.Time < 2000 ? 1 : 3), $"{timeline.Time}");
            }
        }
    }

    [Test]
    public void ACarWithoutAnUpdateYetIsShownWhereItAppears()
    {
        // a new session resets the state of the car: no timestamp, position 0
        var ticks = Enumerable.Range(0, 100).Select(i => i * 50L)
            .Select(t => t < 2000 ? Alone(t, Status(t - 30, new Vector3(100, 0, 0)))
                : Alone(t, t < 2200 ? new CarStatus() : Status(t - 30, new Vector3(200, 0, 0)), 2));

        foreach (var (time, state) in Play(Record(ticks, 1000, 3000, 50)))
            Assert.That(state.WorldTranslation.X, Is.EqualTo(time < 2000 ? 100 : 200), $"{time}");
    }

    [Test]
    public void AnglesTurnTheShortWayAndDiscreteValuesAreNotMixed()
    {
        var ticks = new[]
        {
            Alone(1000, Status(1000, Vector3.Zero, default, 3.1f, 4000, 3)),
            Alone(1100, Status(1100, Vector3.Zero, default, -3.1f, 6000, 4)),
            Alone(1200, Status(1200, Vector3.Zero, default, -3.1f, 6000, 4))
        };

        var frames = Play(Record(ticks, 1000, 1200, 25));

        Assert.That(frames, Has.Count.EqualTo(8));
        foreach (var (time, state) in frames.Take(4))
        {
            Assert.That(Math.Abs((float)state.WorldOrientation.X), Is.InRange(3.09f, 3.15f), $"{time}");
            Assert.That((float)state.EngineRpm, Is.EqualTo(4000 + (time - 1000) * 20).Within(4));
            Assert.That(state.Gear, Is.EqualTo(3));
        }

        Assert.That(frames[4].State.Gear, Is.EqualTo(4));
    }

    [Test]
    public void AStandingCarStaysStill()
    {
        // the game still reports a residual velocity, and the updates arrive unevenly
        var position = new Vector3(1234.567f, 12.3f, -987.654f);
        var ticks = Enumerable.Range(0, 100).Select(i => i * 50L)
            .Select(t => Alone(t, Status(t - t % 150 - 40, position, new Vector3(0.02f, -0.1f, 0.01f))));

        var frames = Play(Record(ticks, 1000, 4950));

        Assert.That(frames.Select(f => f.State.WorldTranslation), Is.All.EqualTo(position));
        Assert.That(frames.All(f => (float)f.State.WheelAngularSpeed[0] == 0), Is.True, "a standing wheel is not NaN");
    }

    [Test]
    public void ACrashDoesNotOvershoot()
    {
        // 50 m/s into a wall 4 m ahead, the next update 300 ms later
        var ticks = new[]
        {
            Alone(1000, Status(1000, Vector3.Zero, new Vector3(50, 0, 0))),
            Alone(1300, Status(1300, new Vector3(4, 0, 0), new Vector3(-3, 0, 0))),
            Alone(1400, Status(1400, new Vector3(4, 0, 0)))
        };

        var x = Play(Record(ticks, 1000, 1400, 10)).Select(f => f.State.WorldTranslation.X).ToArray();

        Assert.That(x, Is.Ordered);
        Assert.That(x, Is.All.InRange(0f, 4.0001f));
    }

    [Test]
    public void TheWindowUsesUpdatesFromBeforeAndAfterIt()
    {
        static CarStatus At(long time) => Status(time, new Vector3(time * 0.03f, 0, 0), new Vector3(30, 0, 0));
        // an update every 400 ms, 90 ms late: neither end of the window has one of its own
        var ticks = Enumerable.Range(0, 100).Select(i => i * 50L).Select(t => Alone(t, At(Math.Max(1, (t - 90) / 400 * 400))));

        var frames = Play(Record(ticks, 2010, 3190, 20));

        Assert.That(frames, Has.Count.EqualTo(59));
        foreach (var (time, state) in frames)
            Assert.That(state.WorldTranslation.X, Is.EqualTo(time * 0.03).Within(0.01), $"{time}");
    }

    [Test]
    public void AtTheEndOfTheBufferACarGoesOnForAMoment()
    {
        static CarStatus At(long time) => Status(time, new Vector3(time * 0.03f, 0, 0), new Vector3(30, 0, 0));
        var ticks = Enumerable.Range(0, 61).Select(i => i * 50L).Select(t => Alone(t, At(Math.Max(1, Math.Min(t - 100, 2600)))));

        foreach (var (time, state) in Play(Record(ticks, 2000, 3050, 50)))
            Assert.That(state.WorldTranslation.X, Is.EqualTo(Math.Min(time, 2600 + ReplayMotion.MaxCoastMs) * 0.03).Within(0.01), $"{time}");
    }

    [TestCase(1000L, 11_000L, 300)]
    [TestCase(1017L, 11_017L, 300)]
    [TestCase(1000L, 1000L, 0)]
    public void TheFrameCountIsTheLengthOfTheWindow(long start, long end, int expected)
    {
        var random = new Random(2);
        var ticks = Enumerable.Range(0, 400).Select(i => (long)(i * Interval + random.NextDouble() * 5)).Select(t => Alone(t, OnCircle(t + 1)));

        var frames = Play(Record(ticks, start, end));

        Assert.That(frames, Has.Count.EqualTo(expected));
        if (expected > 0) Assert.That(frames[0].Time, Is.EqualTo(start));
    }

    [Test]
    public void ABufferThatBeginsShortlyAfterTheWindowKeepsTheMomentsInPlace()
    {
        var ticks = Enumerable.Range(0, 100).Select(i => 5000 + i * 50L).Select(t => Alone(t, Status(t, new Vector3(t, 0, 0)))).ToList();

        using (var padded = Record(ticks, 4500, 8000, 50))
            Assert.That((padded.FirstTime, padded.FrameCount), Is.EqualTo((4500L, 70u)));
        using (var late = new ReplayTimeline(_segments, 1000, 8000, 50))
            Assert.That((late.FirstTime, late.FrameCount), Is.EqualTo((5000L, 60u)));
        Assert.Throws<InvalidOperationException>(() => _ = new ReplayTimeline(_segments, 20_000, 30_000, 50));
    }

    [Test]
    public void ABrokenClockOfAClientFallsBackToTheArrival()
    {
        var ticks = Enumerable.Range(0, 200).Select(i => i * 50L + 10_000)
            .Select(t => Alone(t, Status(t - 9000, new Vector3(t * 0.03f, 0, 0), new Vector3(30, 0, 0))));

        foreach (var (time, state) in Play(Record(ticks, 12_000, 15_000, 50)))
            Assert.That(state.WorldTranslation.X, Is.EqualTo(time * 0.03).Within(0.01), $"{time}");
    }

    [Test]
    public void TwoAiCarsOfASlotAreNotMixed()
    {
        // slot 5 drives twice, 10 m apart; the player sees the first one, then the other. Their place in the frame swaps every tick
        static CarStatus At(long time, float z) => Status(time, new Vector3(time * 0.02f, 0, z), new Vector3(20, 0, 0));
        var ticks = Enumerable.Range(0, 100).Select(i => (Time: i * 50L, Swap: i % 2 == 1)).Select(t =>
        {
            Car a = new(5, 10, At(t.Time - 7, 0)), b = new(5, 11, At(t.Time - 7, 10));
            var seesFirst = t.Time < 2500;
            return new Tick(t.Time, [new Car(0, 1, Status(t.Time, Vector3.Zero))], t.Swap ? [b, a] : [a, b], [1, (short)(seesFirst != t.Swap ? 0 : 1)]);
        });

        using var timeline = Record(ticks, 1000, 4000, 20);
        while (timeline.MoveNext())
        {
            var frame = timeline.Frame;
            var mapping = frame.GetAiFrameMappings(frame.CarFrames[0].AiMappingStartIndex);
            var state = timeline.StateOf(in frame.AiFrames[mapping[0]]);
            Assert.That(state.WorldTranslation.X, Is.EqualTo(timeline.Time * 0.02).Within(0.01), $"{timeline.Time}");
            Assert.That(state.WorldTranslation.Z, Is.EqualTo(timeline.Time < 2500 ? 0 : 10), $"{timeline.Time}");
        }
    }

    [Test]
    public void ANewStateOrSpawnIsANewMotion()
    {
        var ids = new ReplayMotionIds();
        CarStatus driver = new(), next = new(), ai = new();

        var first = ids.Get(driver);
        Assert.That(ids.Get(driver), Is.EqualTo(first));
        Assert.That(ids.Get(next), Is.Not.EqualTo(first));
        var spawn = ids.Get(ai, 1);
        Assert.That(ids.Get(ai, 1), Is.EqualTo(spawn));
        Assert.That(ids.Get(ai, 2), Is.Not.EqualTo(spawn));
    }

    [Test]
    public void ABufferedCarStaysSmall() => Assert.That(Unsafe.SizeOf<ReplayCarFrame>(), Is.EqualTo(48));

    [Test]
    public void ACopyDuringAnUpdateIsNoticed()
    {
        var status = new CarStatus();
        var before = status.GetVersion();
        Assert.That(status.IsUnchangedSince(before), Is.True);

        status.BeginUpdate();
        Assert.That(status.IsUnchangedSince(before), Is.False, "an update began during the copy");
        var during = status.GetVersion();
        Assert.That(status.IsUnchangedSince(during), Is.False, "the copy began during an update");

        status.EndUpdate();
        Assert.That(status.IsUnchangedSince(before), Is.False);
        Assert.That(status.IsUnchangedSince(during), Is.False);
        Assert.That(status.IsUnchangedSince(status.GetVersion()), Is.True);
    }
}
