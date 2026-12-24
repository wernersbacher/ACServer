using System.Numerics;
using AssettoServer.Server;

namespace AssettoServer.Tests;

/// <summary>When a spectator is sent back to the pits (docs/spectator-slot.md).</summary>
public class SpectatorPitRuleTests
{
    private static readonly Vector3 Box = new(8, 0, 50);
    private static readonly Vector3 Track = new(200, 0, 50);

    private SpectatorPitRule _rule = null!;
    private object? _player;
    private object _session = null!;
    private long? _raceStart;
    private long _now;

    [SetUp]
    public void Start()
    {
        _rule = new SpectatorPitRule([new Vector3(0, 5, 0), new Vector3(0, 5, 100)]);
        _player = new object();
        _session = new object();
        _raceStart = null;
        _now = 100_000;
    }

    /// <summary>The car stays there; the seconds after which the rule did something.</summary>
    private List<(double Second, SpectatorPitAction Action)> Stay(Vector3 position, double seconds, long positionAge = 0)
    {
        var actions = new List<(double, SpectatorPitAction)>();
        long start = _now;
        for (; _now < start + seconds * 1000; _now += 250)
        {
            var action = _rule.Update(_now, _player, _session, _raceStart, position, _now - positionAge);
            if (action != SpectatorPitAction.None)
                actions.Add(((_now - start) / 1000.0, action));
        }

        return actions;
    }

    private void ChangeSession(long? raceStartsIn = null)
    {
        _session = new object();
        _raceStart = _now + raceStartsIn;
    }

    [Test]
    public void SendsACarBackThatStaysOutside()
    {
        Assert.That(Stay(Box, 20), Is.Empty);
        Assert.That(Stay(Track, 4), Is.Empty);
        Assert.That(Stay(Box, 1), Is.Empty);
        Assert.That(Stay(Track, 5.5), Is.EqualTo(new[] { (5.0, SpectatorPitAction.SendToPits) }));
        Assert.That(Stay(Box, 60), Is.Empty);
        Assert.That(Stay(Track, 6), Has.Count.EqualTo(1), "leaves again");
    }

    [Test]
    public void TheAppSendsTheCarBackFirst()
    {
        Stay(Box, 20);
        for (int i = 0; i < 5; i++)
        {
            Assert.That(Stay(Track, 2), Is.Empty);
            Assert.That(Stay(Box, 3), Is.Empty);
        }
    }

    [Test]
    public void GivesUpWhenTheClientDoesNotGoBackAndTakesUpAgainInThePits()
    {
        Stay(Box, 20);
        Assert.That(Stay(Track, 300), Is.EqualTo(new[]
        {
            (5.0, SpectatorPitAction.SendToPits), (20.0, SpectatorPitAction.SendToPits), (35.0, SpectatorPitAction.SendToPits), (50.0, SpectatorPitAction.GiveUp)
        }));
        Stay(Box, 1);
        Assert.That(Stay(Track, 6).Select(a => a.Action), Is.EqualTo(new[] { SpectatorPitAction.SendToPits }));
    }

    [Test]
    public void LeavesACarAloneWhoseBoxIsNotAtTheLine()
    {
        Assert.That(Stay(Track, 60).Select(a => a.Action), Is.EqualTo(new[] { SpectatorPitAction.GiveUp }));
        Stay(Box, 5); // drives past the line
        ChangeSession(raceStartsIn: 5000);
        Assert.That(Stay(Track, 60), Is.Empty);

        _player = new object();
        Stay(Box, 20);
        Assert.That(Stay(Track, 6).Select(a => a.Action), Is.EqualTo(new[] { SpectatorPitAction.SendToPits }), "another player");
    }

    [Test]
    public void ToleratesTheGridUntilTheRaceRuns()
    {
        Stay(Box, 20);
        ChangeSession(raceStartsIn: 60_000);
        Assert.That(Stay(Track, 100)[0], Is.EqualTo((75.0, SpectatorPitAction.SendToPits)), "10 s after the start and 5 s outside");
    }

    [Test]
    public void AfterLoadingOnTheGridOneTryTellsWhetherTheLineFits()
    {
        ChangeSession(raceStartsIn: 30_000);
        Assert.That(Stay(Track, 46), Is.EqualTo(new[] { (45.0, SpectatorPitAction.SendToPits) }));
        Stay(Box, 5);
        Assert.That(Stay(Track, 60).Count(a => a.Action == SpectatorPitAction.SendToPits), Is.EqualTo(3));

        _player = new object();
        ChangeSession(raceStartsIn: 30_000);
        Assert.That(Stay(Track, 120).Select(a => a.Action), Is.EqualTo(new[] { SpectatorPitAction.SendToPits, SpectatorPitAction.GiveUp }));
    }

    [Test]
    public void ASessionChangeAndALostConnectionStartTheTimeAnew()
    {
        Stay(Box, 20);
        Stay(Track, 4);
        ChangeSession();
        Assert.That(Stay(Track, 14.5), Is.Empty);

        _player = new object();
        Stay(Box, 20);
        Stay(Track, 4);
        Assert.That(Stay(Track, 60, positionAge: 1500), Is.Empty);
        Assert.That(Stay(Track, 4), Is.Empty);
    }

    [TestCase(8, 50, false)]
    [TestCase(29, 50, false)]
    [TestCase(31, 50, true)]
    [TestCase(0, 129, false)]
    [TestCase(0, 131, true)]
    public void MeasuresTheHorizontalDistanceToTheLine(float x, float z, bool outside)
    {
        Stay(Box, 20);
        Assert.That(Stay(new Vector3(x, 80, z), 6), Has.Count.EqualTo(outside ? 1 : 0));
    }

    [Test]
    public void ReadsTheLineOfTheTrack()
    {
        string file = Path.GetTempFileName();
        try
        {
            PitLaneFile.Write(file, Vector3.Zero, new Vector3(1, 2, 3));
            Assert.That(SpectatorPitService.ReadLine(file), Is.EqualTo(new[] { Vector3.Zero, new Vector3(1, 2, 3) }));
            PitLaneFile.Write(file, Vector3.One);
            Assert.That(() => SpectatorPitService.ReadLine(file), Throws.TypeOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(file);
        }
    }
}

/// <summary>Writes an AI line like the game's (version 7).</summary>
internal static class PitLaneFile
{
    public static void Write(string path, params Vector3[] points)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new BinaryWriter(File.Create(path));
        foreach (int value in new[] { 7, points.Length, 0, 0 }) writer.Write(value);
        for (int i = 0; i < points.Length; i++)
        {
            writer.Write(points[i].X);
            writer.Write(points[i].Y);
            writer.Write(points[i].Z);
            writer.Write(0f);
            writer.Write(i);
        }

        writer.Write(points.Length);
        for (int i = 0; i < points.Length * 18; i++) writer.Write(0f);
    }
}
