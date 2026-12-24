using System.Numerics;
using AssettoServer.Server;

namespace AssettoServer.Tests;

/// <summary>When a spectator is sent back to the pits (docs/spectator-slot.md).</summary>
public class SpectatorStandstillTests
{
    private const long Interval = 250;

    private SpectatorStandstill _rule = null!;
    private object? _player;
    private object _session = null!;
    private float _x;
    private long _now;

    [SetUp]
    public void Start()
    {
        _rule = new SpectatorStandstill();
        _player = new object();
        _session = new object();
        _x = 100;
        _now = 100_000;
    }

    /// <summary>Drives on from where the car is; how often it was sent back.</summary>
    private int Drive(float speed, double seconds, bool stopWhenSentBack = false)
    {
        int sentBack = 0;
        for (long end = _now + (long)(seconds * 1000); _now < end; _now += Interval)
        {
            _x += speed * Interval / 1000;
            if (!_rule.HasLeft(_now, _player, _session, new Vector3(_x, 0, 0), new Vector3(speed, 0, 0), _now)) continue;
            sentBack++;
            if (stopWhenSentBack) break;
        }

        return sentBack;
    }

    private int Stand(double seconds) => Drive(0, seconds);

    [TestCase(9.5f, 0)]
    [TestCase(10.5f, 1)]
    public void ToleratesTenMetres(float distance, int sentBack)
    {
        Assert.That(Stand(6), Is.Zero);
        Assert.That(Drive(distance, 1), Is.EqualTo(sentBack));
    }

    [TestCase(0.4f)]
    [TestCase(1)]
    [TestCase(80)]
    public void CatchesACarAtAnySpeed(float speed)
    {
        Stand(6);
        Drive(speed, 11 / speed + 1, stopWhenSentBack: true);
        Assert.That(_x, Is.InRange(110, 111 + speed * Interval / 1000));
    }

    [Test]
    public void ATeleportSetsThePlaceAnew()
    {
        Stand(6);
        foreach (float place in new[] { 80f, 500f, 480f })
        {
            _x = place;
            Assert.That(Stand(1), Is.Zero);
        }

        Assert.That(Drive(5, 1), Is.Zero);
        Assert.That(Drive(5, 1.5), Is.EqualTo(1));
    }

    [Test]
    public void IsQuietAfterItWasSentBack()
    {
        Stand(6);
        Drive(20, 5, stopWhenSentBack: true);
        _x = 100;
        Assert.That(Stand(30), Is.Zero);

        // A box so close that the way back is no jump
        Drive(50, 5, stopWhenSentBack: true);
        _x -= 12;
        Assert.That(Stand(30), Is.Zero);
    }

    [Test]
    public void SendsACarBackAgainThatDrivesOn()
    {
        Stand(6);
        Assert.That(Drive(20, 13), Is.EqualTo(3), "at once and then every 5 s");
    }

    [Test]
    public void ASessionChangeAndAnotherPlayerSetThePlaceAnew()
    {
        Stand(6);
        Drive(5, 1.5);
        _session = new object();
        Assert.That(Stand(6) + Drive(5, 1.5), Is.Zero);

        _player = null;
        Assert.That(Drive(50, 10), Is.Zero);
        _player = new object();
        Assert.That(Stand(6) + Drive(5, 1.5), Is.Zero);
        Assert.That(Drive(5, 1), Is.EqualTo(1));
    }

    [Test]
    public void AGapInThePositionsIsNoJump()
    {
        Stand(6);
        Drive(20, 0.25);
        _now += 1000;
        _x += 20;
        Assert.That(Drive(20, 0.25), Is.EqualTo(1));
    }
}
