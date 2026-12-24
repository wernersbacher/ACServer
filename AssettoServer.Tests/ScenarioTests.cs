using System.Numerics;
using AssettoServer.LoadTest;

namespace AssettoServer.Tests;

public class ScenarioTests
{
    private const string Anna = """ "name": "Anna", "guid": "76561198000000001", "car": "car" """;

    private static string OneDriver(string steps) => $$"""{"drivers": [{ {{Anna}}, "steps": [{{steps}}] }]}""";

    [Test]
    public void ReadsDriversAndSteps()
    {
        var scenario = Scenario.Parse($$"""
            {
              // comments are allowed
              "drivers": [{ {{Anna}}, "skin": "red", "team": "Team", "steps": [
                {"do": "wait", "for": "session", "session": "race", "timeoutMs": 5000},
                {"from": "green", "atMs": 500, "do": "laps", "count": 2, "timeMs": 90000, "driveMs": 2000, "cuts": 1,
                 "during": [{"do": "collision", "with": "environment", "speedKmh": 40, "atMs": 100, "stopMs": 200}]},
                {"do": "laps", "until": "sessionEnd", "timeMs": 3000, "sectorsMs": [1000, 2000]},
                {"do": "leave", "afterLap": {"lap": 3} }, {"do": "join", "atMs": 1000}
              ]}]
            }
            """);

        var driver = scenario.Drivers.Single();
        Assert.That((driver.Name, driver.Skin, driver.Team, driver.StewardApp), Is.EqualTo(("Anna", "red", "Team", true)));
        Assert.That(driver.Steps.Select(s => s.Name), Is.EqualTo(new[] { "wait", "laps", "laps", "leave", "join" }));
        var laps = (LapsStep)driver.Steps[1];
        Assert.That((laps.From, laps.AtMs, laps.Count, laps.DriveTimeMs), Is.EqualTo((StepStart.Green, 500, (int?)2, 2000)));
        Assert.That(laps.Sectors, Is.EqualTo(new[] { 30000, 30000, 30000 }));
        Assert.That(((CollisionStep)laps.During.Single()).StopMs, Is.EqualTo(200));
        Assert.That(driver.Steps[3].AfterLap, Is.EqualTo(new AfterLap { Lap = 3 }));
    }

    [TestCase("""{"do": "fly"}""", "fly")]
    [TestCase("""{"atMs": 5}""", "steps[0]")]
    [TestCase("""{"do": "laps", "count": 1}""", "timeMs")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 2000, "cutz": 1}""", "cutz")]
    [TestCase("""{"do": "chat", "text": "a", "text": "b"}""", "text")]
    [TestCase("""{"do": "chat", "text": null}""", "text")]
    [TestCase("""{"do": "leave", "from": "lunch"}""", "from")]
    [TestCase("""{"do": "laps", "timeMs": 2000}""", "count or until")]
    [TestCase("""{"do": "laps", "count": 1, "until": "sessionEnd", "timeMs": 2000}""", "count or until")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 100}""", "driveMs")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 2000, "sectorsMs": [500, 600]}""", "add up to 1100")]
    [TestCase("""{"do": "laps", "count": 2, "timeMs": 9000, "pit": {"stopMs": 1000}}""", "count 1")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 3000, "pit": {"stopMs": 1000}}""", "stands too long")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 2000, "during": [{"do": "leave", "atMs": 2000}]}""", "after the end")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 2000, "during": [{"do": "rejoin"}]}""", "rejoin")]
    [TestCase("""{"do": "laps", "count": 1, "timeMs": 2000, "during": [{"do": "jump"}]}""", "while driving")]
    [TestCase("""{"do": "collision", "with": "Ben", "speedKmh": 5}""", "'Ben'")]
    [TestCase("""{"do": "collision", "with": "environment", "speedKmh": -5}""", "speedKmh")]
    [TestCase("""{"do": "leave", "afterLap": {"driver": "Ben", "lap": 1}}""", "'Ben'")]
    [TestCase("""{"do": "wait", "for": "session"}""", "session is needed")]
    [TestCase("""{"do": "wait", "for": "chat", "timeoutMs": 0}""", "timeoutMs")]
    [TestCase("""{"do": "app", "text": "é"}""", "ASCII")]
    [TestCase("""{"do": "jump", "spline": 1}""", "spline")]
    [TestCase("""{"do": "leave"}, {"do": "chat", "text": "bye"}""", "a join is missing")]
    [TestCase("""{"do": "tyre", "compound": "S"}, {"do": "join"}""", "already connected")]
    public void RefusesAnInvalidStepAndSaysWhy(string steps, string reason)
    {
        Assert.That(() => Scenario.Parse(OneDriver(steps)), Throws.TypeOf<ScenarioException>().With.Message.Contains(reason));
    }

    [TestCase("""{"drivers": []}""", "1 to 63")]
    [TestCase("""{"driver": []}""", "driver")]
    [TestCase("""{"circleRadiusM": 5, "drivers": [{"name": "A", "guid": "76561198000000001", "car": "car", "steps": []}]}""", "circleRadiusM")]
    [TestCase("not json", "invalid JSON")]
    [TestCase("null", "empty")]
    [TestCase("""{"drivers": [{"name": "A", "guid": "12345", "car": "car", "steps": []}]}""", "driver 'A': guid")]
    [TestCase("""{"drivers": [{"name": "A", "guid": 76561198000000001, "car": "car", "steps": []}]}""", "guid")]
    [TestCase("""{"drivers": [{"name": "A", "guid": "76561198000000001", "car": "../car", "steps": []}]}""", "car must")]
    public void RefusesAnInvalidDriver(string json, string reason)
    {
        Assert.That(() => Scenario.Parse(json), Throws.TypeOf<ScenarioException>().With.Message.Contains(reason));
    }

    [Test]
    public void ReportsAllProblemsAtOnce()
    {
        var error = Assert.Throws<ScenarioException>(() => Scenario.Parse($$"""
            {"drivers": [{ {{Anna}}, "steps": [{"do": "chat", "text": ""}] }, { {{Anna}}, "steps": [{"do": "app", "text": "é"}] }]}
            """));

        Assert.That(error!.Message.Split(Environment.NewLine), Has.Length.EqualTo(4), error.Message);
    }

    [Test]
    public void SectorsAreDrivenInTheirTime()
    {
        var timing = LapTiming.Create([1000, 2000, 1000])!;

        Assert.That(timing.At(0).Share, Is.Zero);
        Assert.That(timing.At(1000).Share, Is.EqualTo(1 / 3d).Within(1e-9));
        Assert.That(timing.At(2000).Share, Is.EqualTo(0.5).Within(1e-9));
        Assert.That(timing.At(3000).Share, Is.EqualTo(2 / 3d).Within(1e-9));
        Assert.That(timing.At(4000).Share, Is.EqualTo(1).Within(1e-9));
        Assert.That(timing.At(500).Speed, Is.EqualTo(2 * timing.At(2000).Speed).Within(1e-12));
        Assert.That(timing.TimeOf(0.5), Is.EqualTo(2000).Within(1e-6));
    }

    [Test]
    public void AStandstillDoesNotChangeTheLapTime()
    {
        var timing = LapTiming.Create([2000, 2000], new Standstill(500, 1000))!;

        Assert.That(timing.At(500).Share, Is.EqualTo(timing.At(1499).Share).Within(1e-9));
        Assert.That(timing.At(1000).Speed, Is.Zero);
        Assert.That(timing.At(2000).Share, Is.EqualTo(0.5).Within(1e-9));
        Assert.That(LapTiming.Create([2000, 2000], new Standstill(0, 2000)), Is.Null, "no time left to drive");
        Assert.That(LapTiming.Create([2000, 2000], new Standstill(3500, 1000)), Is.Null, "stands beyond the finish line");
    }

    [Test]
    public void ThePitStopIsAtThePitBox()
    {
        var timing = LapTiming.CreateWithStopAt([1000, 1000, 2000], 0.95, 1000)!;

        Assert.That(timing.Stop.Length, Is.EqualTo(1000));
        Assert.That(timing.At(timing.Stop.At + 500), Is.EqualTo((0.95, 0d)).Within(1e-9));
        Assert.That(timing.At(4000).Share, Is.EqualTo(1).Within(1e-9));
        Assert.That(LapTiming.CreateWithStopAt([1000, 1000, 2000], 0.6, 1000), Is.Null, "before the last sector");
    }

    [Test]
    public void EveryLapOfAStepFollowsTheSameClock()
    {
        var step = (LapsStep)Scenario.Parse(OneDriver("""
            {"do": "laps", "count": 3, "timeMs": 60000, "sectorsMs": [15000, 45000], "driveMs": 2000,
             "during": [{"do": "collision", "with": "environment", "speedKmh": 30, "atMs": 2600, "stopMs": 200}]}
            """)).Drivers[0].Steps[0];

        Assert.That(step.Timing(0, 0)!.SectorEnd(0), Is.EqualTo(500));
        Assert.That(step.Timing(0, 0)!.At(700).Speed, Is.GreaterThan(0));
        Assert.That(step.Timing(1, 0)!.At(700).Speed, Is.Zero, "stands in the second lap only");
        Assert.That(step.Timing(1, 0)!.Length, Is.EqualTo(2000));
    }

    [Test]
    public void LapsEndAtTheFinishLine()
    {
        var line = new DrivingLine(TrackLap.Circle(300), slots: 4);
        double length = line.Length;

        Assert.That(line.LapEnd(line.GridSlot(3)), Is.EqualTo(length), "the start behind the line is no lap of its own");
        Assert.That(line.LapEnd(line.PitBox(3)), Is.EqualTo(length));
        Assert.That(line.LapEnd(length), Is.EqualTo(2 * length));
        Assert.That(line.LapEnd(1.9 * length), Is.EqualTo(3 * length));
    }

    [Test]
    public void TheCarMovesWithoutJumpsThroughThePitLane()
    {
        var line = new DrivingLine(TrackLap.Circle(300), slots: 4);
        double box = line.PitBox(2);
        Vector3 Position(double distance, double? pitsAt) => line.Pose(distance, 50, leavesPits: distance < 0, pitsAt).Sample.Position;

        double end = 2 * line.Length;
        var previous = Position(box, null);
        for (double distance = box; distance < end + 10; distance += 1)
        {
            var position = Position(distance, end);
            Assert.That(Vector3.Distance(position, previous), Is.LessThan(2), $"at {distance}");
            previous = position;
        }

        Assert.That(Vector3.Distance(Position(end + box, end), Position(box, null)), Is.LessThan(0.5), "the stop is in the own box");
        Assert.That(Vector3.Distance(Position(end + box, null), Position(end + box, end)), Is.EqualTo(12).Within(0.1), "beside the track");
    }

    [Test]
    public void TheCarLooksWhereItDrives()
    {
        var line = new DrivingLine(TrackLap.Circle(300), slots: 4);
        double end = 2 * line.Length;
        for (double distance = line.PitBox(2); distance < end; distance += 1)
        {
            var way = line.Pose(distance + 0.5, 50, distance < 0, end).Sample.Position - line.Pose(distance - 0.5, 50, distance < 0, end).Sample.Position;
            Assert.That(Vector3.Dot(line.Pose(distance, 50, distance < 0, end).Sample.Tangent, Vector3.Normalize(way)), Is.GreaterThan(0.9995), $"at {distance}, also into the pit lane");
        }
    }

    [Test]
    public void TheServerReadsTheFramesOfAnAppMessage()
    {
        string message = new('x', 2000);

        var frames = AppMessageFrames.Split(7, message).ToList();
        var received = new AppMessageFrames();

        Assert.That(frames, Is.EqualTo(Server.StewardAppFrames.Split(7, message)));
        Assert.That(frames.Select(received.Add), Is.EqualTo(new[] { null, null, message }));
        Assert.That(Server.StewardAppPacket.PacketType, Is.EqualTo(AppMessageFrames.EventType));
        Assert.That(Server.StewardAppInbox.MaxMessage, Is.EqualTo(AppMessageFrames.MaxMessage));
        Assert.That(() => received.Add("8.1.3:x"), Throws.TypeOf<IOException>(), "the first frame is missing");
    }
}
