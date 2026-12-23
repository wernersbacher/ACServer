using System.Numerics;
using AssettoServer.Server;

namespace AssettoServer.Tests;

public class ConnectionGhostProgressTests
{
    private const long Start = 100_000;

    [Test]
    public void SlowCornersAtBothEndsOfALongPhaseAreNotSuspicious()
    {
        // The false warning this guards against: 20 m/s at both ends, 50 m/s in between
        var sim = new Sim();
        sim.Drive(1_000, 20);
        sim.Progress.Start();
        sim.Drive(5_000, 20);
        sim.Drive(50_000, 50);
        sim.Drive(5_000, 20);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(2_700).Within(1));
        Assert.That(sim.Progress.HighestSpeed, Is.EqualTo(50));
        Assert.That(sim.IsSuspicious, Is.False);
    }

    [Test]
    public void DistanceDrivenDuringTheOutageBeforeThePhaseIsExpected()
    {
        // UpdateTimeoutMs 2000: the phase starts 2 s after the last update, the distance is measured from that update on
        var sim = new Sim();
        sim.Drive(1_000, 80);
        sim.Outage(2_000);
        sim.Progress.Start();
        sim.Resume(80, outageMs: 2_000);
        sim.Drive(3_000, 80);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(5_100 * 0.08f).Within(1));
        Assert.That(sim.IsSuspicious, Is.False);
    }

    [Test]
    public void AWarpIsSuspicious()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.Start();
        sim.Drive(2_000, 50);
        sim.Jump(500);
        sim.Drive(2_000, 50);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(700).Within(1));
        Assert.That(sim.IsSuspicious, Is.True);
    }

    [Test]
    public void TheSpeedBeforeThePhaseDoesNotCount()
    {
        var sim = new Sim();
        sim.Drive(1_000, 80);
        sim.Drive(1_000, 20);
        sim.Progress.Start();
        sim.Drive(1_000, 30);

        Assert.That(sim.Progress.HighestSpeed, Is.EqualTo(30));
    }

    [Test]
    public void ASessionChangeIsNoDrivenDistance()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.Start();
        sim.Drive(1_000, 50);
        sim.StatusReplaced();
        sim.Progress.ExpectTeleport();
        sim.StatusReplaced();
        // The client still reports the old position until it handled the new session
        sim.Drive(500, 50);
        sim.Jump(3_000);
        sim.Drive(3_000, 0);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(75).Within(1));
        Assert.That(sim.Progress.IsTeleportExpected, Is.False);
        Assert.That(sim.IsSuspicious, Is.False);
    }

    [Test]
    public void AReplacedStatusAloneIsNoDrivenDistance()
    {
        // Evaluated between the new Status and the session change notification
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.Start();
        sim.StatusReplaced();
        sim.Drive(1_000, 50);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(50).Within(1));
    }

    [Test]
    public void APhaseStartingBetweenSessionChangeAndTeleportIsNotSuspicious()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.ExpectTeleport();
        sim.Outage(20_000);
        sim.Progress.Start();
        Assert.That(sim.Progress.IsTeleportExpected, Is.True, "the outage does not use up the window");

        sim.Jump(3_000);
        sim.Drive(3_000, 0);

        Assert.That(sim.Progress.TraveledMeters, Is.Zero);
        Assert.That(sim.IsSuspicious, Is.False);
    }

    [Test]
    public void OnlyOneJumpPerTeleportIsLeftOut()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.Start();
        sim.Progress.ExpectTeleport();
        sim.Jump(3_000);
        sim.Drive(1_000, 50);
        sim.Jump(500);
        sim.Drive(1_000, 50);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(600).Within(1));
        Assert.That(sim.IsSuspicious, Is.True);
    }

    [Test]
    public void ATeleportThatNeverShowsUpIsForgotten()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.ExpectTeleport();
        sim.Drive(ConnectionGhostProgress.TeleportWindowUpdates * 100, 50);

        Assert.That(sim.Progress.IsTeleportExpected, Is.False);
        sim.Progress.Start();
        sim.Jump(500);
        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(500).Within(1));
    }

    [TestCase(80, 0f)]
    [TestCase(500, 500f)]
    public void ACarResetOnlyExcusesAJumpToANearbyPosition(float jump, float traveled)
    {
        var sim = new Sim();
        sim.Drive(1_000, 0);
        sim.Progress.Start();
        sim.Progress.ExpectCarReset();
        sim.Jump(jump);

        Assert.That(sim.Progress.TraveledMeters, Is.EqualTo(traveled).Within(0.1));
    }

    [Test]
    public void ACarResetDoesNotNarrowAPendingPitTeleport()
    {
        var sim = new Sim();
        sim.Drive(1_000, 0);
        sim.Progress.Start();
        sim.Progress.ExpectTeleport();
        sim.Progress.ExpectCarReset();
        sim.Jump(3_000);

        Assert.That(sim.Progress.TraveledMeters, Is.Zero);
    }

    [Test]
    public void ResetForgetsThePositionOfThePreviousPlayer()
    {
        var sim = new Sim();
        sim.Drive(1_000, 50);
        sim.Progress.ExpectTeleport();
        sim.Progress.Reset();
        Assert.That(sim.Progress.IsTeleportExpected, Is.False);

        sim.Jump(3_000);
        sim.Progress.Start();

        Assert.That(sim.Progress.TraveledMeters, Is.Zero);
        Assert.That(sim.Progress.DurationMs, Is.Zero);
        Assert.That(sim.Progress.HighestSpeed, Is.Zero);
    }

    /// <summary>A car on a straight line, evaluated every 100 ms like the service does.</summary>
    private sealed class Sim
    {
        public ConnectionGhostProgress Progress { get; } = new();
        private float _x = 1_000;
        private float _speed;
        private long _now = Start;
        private long _updateTime = Start;

        public bool IsSuspicious =>
            ConnectionGhostAnalysis.IsSuspiciousProgress(Progress.TraveledMeters, Progress.HighestSpeed, Progress.DurationMs);

        public void Drive(int durationMs, float speed)
        {
            for (int t = 0; t < durationMs; t += 100)
            {
                _x += speed * 0.1f;
                Step(speed);
            }
        }

        /// <summary>No updates: the last known state is evaluated again.</summary>
        public void Outage(int durationMs)
        {
            for (int t = 0; t < durationMs; t += 100)
            {
                _now += 100;
                Progress.Update(new Vector3(_x, 0, 0), _speed, _updateTime);
            }
        }

        /// <summary>The first update after an outage: the car drove on meanwhile.</summary>
        public void Resume(float speed, int outageMs)
        {
            _x += speed * (outageMs + 100) / 1000f;
            Step(speed);
        }

        public void Jump(float meters)
        {
            _x += meters;
            Step(0);
        }

        public void StatusReplaced()
        {
            _now += 100;
            Progress.Update(Vector3.Zero, 0, _updateTime);
        }

        private void Step(float speed)
        {
            _now += 100;
            _updateTime = _now;
            _speed = speed;
            Progress.Update(new Vector3(_x, 0, 0), speed, _updateTime);
        }
    }
}
