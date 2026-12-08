using System.Numerics;
using AssettoServer.Server;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Utils;

namespace AssettoServer.Tests;

public class ConnectionGhostPolicyTests
{
    private const long Start = 100_000;

    [Test]
    public void StableConnectionNeverBecomesGhost()
    {
        var sim = new Simulation();
        sim.Drive(60_000);

        Assert.That(sim.Transitions, Is.Empty);
        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Policy.EventCount, Is.Zero);
    }

    [TestCase(200)]
    [TestCase(500)]
    [TestCase(900)]
    public void ShortDropoutBelowTimeoutDoesNotGhost(int dropoutMs)
    {
        var sim = new Simulation();
        sim.Drive(1_000);
        sim.Dropout(dropoutMs);
        sim.Drive(5_000);

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void DropoutJustBelowTimeoutDoesNotGhost()
    {
        var policy = new ConnectionGhostPolicy(Config());

        Assert.That(policy.Evaluate(Start + 999, Start, 50, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.IsGhost, Is.False);
    }

    [Test]
    public void MissingUpdatesForTimeoutMakeGhostImmediately()
    {
        var policy = new ConnectionGhostPolicy(Config());

        Assert.That(policy.Evaluate(Start + 1_000, Start, 50, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));
        Assert.That(policy.GhostSince, Is.EqualTo(Start + 1_000));
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void UnknownLastUpdateTimeIsNoTimeout()
    {
        var policy = new ConnectionGhostPolicy(Config());

        Assert.That(policy.Evaluate(Start + 60_000, 0, 50, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.IsGhost, Is.False);
    }

    [Test]
    public void UnknownLastUpdateTimeStillGhostsOnHighPing()
    {
        var policy = new ConnectionGhostPolicy(Config());
        policy.Evaluate(Start, 0, 500, float.PositiveInfinity);

        Assert.That(policy.Evaluate(Start + 3_000, 0, 500, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.HighPing));
    }

    [Test]
    public void UnknownLastUpdateTimeDoesNotBlockRecovery()
    {
        var policy = new ConnectionGhostPolicy(Config());
        policy.Evaluate(Start, 0, 500, float.PositiveInfinity);
        policy.Evaluate(Start + 3_000, 0, 500, float.PositiveInfinity);
        policy.Evaluate(Start + 3_100, 0, 50, float.PositiveInfinity);

        Assert.That(policy.Evaluate(Start + 6_100, 0, 50, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void UpdateTimeInTheFutureIsNoTimeout()
    {
        var policy = new ConnectionGhostPolicy(Config());

        Assert.That(policy.Evaluate(Start, Start + 5_000, 50, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.None));
    }

    [TestCase(500)]
    [TestCase(2_000)]
    [TestCase(2_900)]
    public void PingSpikeShorterThanGraceDoesNotGhost(int spikeMs)
    {
        var sim = new Simulation();
        sim.Drive(1_000);
        sim.Ping = 800;
        sim.Drive(spikeMs);
        sim.Ping = 50;
        sim.Drive(10_000);

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void RepeatedPingSpikesShorterThanGraceDoNotAddUp()
    {
        var sim = new Simulation();
        for (int i = 0; i < 20; i++)
        {
            sim.Ping = 800;
            sim.Drive(2_500);
            sim.Ping = 50;
            sim.Drive(200);
        }

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void PersistentHighPingMakesGhostAfterGrace()
    {
        var sim = new Simulation { Ping = 400 };
        sim.Drive(2_900);
        Assert.That(sim.Policy.IsGhost, Is.False);

        sim.Drive(200);
        Assert.That(sim.Transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Policy.Cause, Is.EqualTo(ConnectionGhostCause.HighPing));
    }

    [Test]
    public void PingExactlyAtLimitIsAcceptable()
    {
        var sim = new Simulation { Ping = 350 };
        sim.Drive(30_000);

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void PingFlappingAroundLimitDoesNotGhost()
    {
        var sim = new Simulation();
        for (int i = 0; i < 300; i++)
        {
            sim.Ping = i % 2 == 0 ? 351 : 349;
            sim.Drive(100);
        }

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void ZeroMaxPingDisablesPingRule()
    {
        var sim = new Simulation(Config(maxPing: 0)) { Ping = 2_000 };
        sim.Drive(60_000);

        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void ZeroGraceMakesGhostOnFirstHighPing()
    {
        var policy = new ConnectionGhostPolicy(Config(highPingGrace: 0));

        Assert.That(policy.Evaluate(Start, Start, 400, float.PositiveInfinity), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    [Test]
    public void GhostEndsAfterRecoveryStableTime()
    {
        var sim = new Simulation();
        sim.Drive(1_000);
        sim.Dropout(2_000);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.Drive(2_900);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.Drive(200);
        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded }));
        Assert.That(sim.Policy.Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));
        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void InterruptionDuringRecoveryRestartsStableTime()
    {
        var sim = new Simulation();
        sim.Dropout(1_000);
        sim.Drive(2_500);
        sim.Dropout(600);
        sim.Drive(2_500);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.Drive(600);
        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void UpdateGapsAroundTimeoutKeepGhostWithoutFlapping()
    {
        var sim = new Simulation();
        sim.Dropout(1_000);
        for (int i = 0; i < 50; i++)
        {
            sim.Dropout(i % 2 == 0 ? 600 : 1_100);
            sim.Drive(100);
        }

        Assert.That(sim.Transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void HighPingDuringRecoveryRestartsStableTime()
    {
        var sim = new Simulation();
        sim.Dropout(1_000);
        sim.Drive(2_500);
        sim.Ping = 400;
        sim.Drive(100);
        sim.Ping = 50;
        sim.Drive(2_900);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.Drive(200);
        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void RecoveryNextToAnotherCarKeepsGhostUntilClear()
    {
        var sim = new Simulation { NearestCar = 5 };
        sim.Dropout(1_000);
        sim.Drive(10_000);

        Assert.That(sim.Policy.IsGhost, Is.True);
        Assert.That(sim.Policy.IsWaitingForClearance, Is.True);

        sim.NearestCar = 14.9f;
        sim.Drive(500);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.NearestCar = 15;
        sim.Drive(100);
        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Policy.IsWaitingForClearance, Is.False);
        Assert.That(sim.Transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded }));
    }

    [Test]
    public void ConnectionDropWhileWaitingForClearanceNeedsStableTimeAgain()
    {
        var sim = new Simulation { NearestCar = 5 };
        sim.Dropout(1_000);
        sim.Drive(5_000);
        sim.Dropout(700);
        Assert.That(sim.Policy.IsWaitingForClearance, Is.False);

        sim.NearestCar = float.PositiveInfinity;
        sim.Drive(2_500);
        Assert.That(sim.Policy.IsGhost, Is.True);

        sim.Drive(600);
        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void NoOtherCarMeansClear()
    {
        var sim = new Simulation { NearestCar = float.PositiveInfinity };
        sim.Dropout(1_000);
        sim.Drive(3_100);

        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void NewDropoutAfterRecoveryIsNewEvent()
    {
        var sim = new Simulation();
        sim.Dropout(1_000);
        sim.Drive(3_100);
        sim.Dropout(1_000);

        Assert.That(sim.Policy.IsGhost, Is.True);
        Assert.That(sim.Policy.EventCount, Is.EqualTo(2));
    }

    [Test]
    public void LagSwitchPatternLeadsToKick()
    {
        var sim = new Simulation();
        for (int i = 0; i < 5; i++)
        {
            sim.Dropout(1_200);
            sim.Drive(3_200);
        }

        Assert.That(sim.Policy.EventCount, Is.EqualTo(5));
        Assert.That(sim.Transitions, Does.Not.Contain(ConnectionGhostTransition.Kick));

        sim.Dropout(1_200);
        Assert.That(sim.Transitions[^1], Is.EqualTo(ConnectionGhostTransition.Kick));
        Assert.That(sim.Policy.IsKicked, Is.True);
        Assert.That(sim.Policy.IsGhost, Is.True);
        Assert.That(sim.Policy.EventCount, Is.EqualTo(6));
    }

    [Test]
    public void KickedPlayerStaysGhostWithoutFurtherTransitions()
    {
        var sim = new Simulation(Config(maxEvents: 1));
        sim.Dropout(1_000);
        sim.Drive(3_100);
        sim.Dropout(1_000);
        int count = sim.Transitions.Count;

        sim.Drive(30_000);
        sim.Dropout(5_000);

        Assert.That(sim.Transitions, Has.Count.EqualTo(count));
        Assert.That(sim.Policy.IsGhost, Is.True);
    }

    [Test]
    public void LagSwitchWithinOneGhostPhaseCountsOnce()
    {
        var sim = new Simulation();
        for (int i = 0; i < 20; i++)
        {
            sim.Dropout(1_200);
            sim.Drive(1_000);
        }

        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
        Assert.That(sim.Policy.IsGhost, Is.True);
    }

    [Test]
    public void ZeroMaxEventsNeverKicks()
    {
        var sim = new Simulation(Config(maxEvents: 0));
        for (int i = 0; i < 50; i++)
        {
            sim.Dropout(1_200);
            sim.Drive(3_200);
        }

        Assert.That(sim.Policy.EventCount, Is.EqualTo(50));
        Assert.That(sim.Transitions, Does.Not.Contain(ConnectionGhostTransition.Kick));
    }

    [Test]
    public void SessionChangeResetsEventCount()
    {
        var sim = new Simulation();
        for (int i = 0; i < 5; i++)
        {
            sim.Dropout(1_200);
            sim.Drive(3_200);
        }

        sim.Policy.ResetEventCount();
        for (int i = 0; i < 5; i++)
        {
            sim.Dropout(1_200);
            sim.Drive(3_200);
        }

        Assert.That(sim.Transitions, Does.Not.Contain(ConnectionGhostTransition.Kick));
        Assert.That(sim.Policy.EventCount, Is.EqualTo(5));
    }

    [Test]
    public void SessionChangeDuringGhostPhaseKeepsGhost()
    {
        var sim = new Simulation();
        sim.Dropout(1_000);
        sim.Policy.ResetEventCount();

        Assert.That(sim.Policy.IsGhost, Is.True);
        Assert.That(sim.Policy.EventCount, Is.Zero);

        sim.Drive(3_100);
        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void ResetForNewPlayerClearsEverything()
    {
        var sim = new Simulation(Config(maxEvents: 2));
        sim.Dropout(1_000);
        sim.Drive(3_100);
        sim.Dropout(1_000);

        sim.Policy.Reset();

        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Policy.EventCount, Is.Zero);
        Assert.That(sim.Policy.IsKicked, Is.False);
        Assert.That(sim.Policy.Cause, Is.EqualTo(ConnectionGhostCause.None));

        sim.Transitions.Clear();
        sim.Drive(10_000);
        Assert.That(sim.Transitions, Is.Empty);
    }

    [Test]
    public void ResetDuringHighPingRestartsGrace()
    {
        var sim = new Simulation { Ping = 400 };
        sim.Drive(2_500);
        sim.Policy.Reset();
        sim.Drive(2_500);

        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void ReconnectingPlayerKeepsEventCount()
    {
        var sim = new Simulation();
        sim.Policy.Reset(eventCount: 5);

        sim.Dropout(1_000);

        Assert.That(sim.Transitions, Is.EqualTo(new[] { ConnectionGhostTransition.Kick }));
    }

    [Test]
    public void ConfigurationDefaultsMatchDocumentation()
    {
        var config = new ConnectionGhostingConfiguration();

        Assert.That(config.Enabled, Is.True);
        Assert.That(config.UpdateTimeoutMs, Is.EqualTo(1_000));
        Assert.That(config.MaxPingMs, Is.EqualTo(350));
        Assert.That(config.HighPingGraceMs, Is.EqualTo(3_000));
        Assert.That(config.RecoveryStableMs, Is.EqualTo(3_000));
        Assert.That(config.ReenableClearanceMeters, Is.EqualTo(5));
        Assert.That(config.ReenableClearanceSeconds, Is.EqualTo(0.5f));
        Assert.That(config.MaxGhostEventsPerSession, Is.EqualTo(5));
    }

    [Test]
    public void EffectiveClearanceIsTheDistanceForCarsAtTheSameSpeed()
    {
        var velocity = new Vector3(50, 0, 0);

        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(6f, velocity, velocity, 0.5f), Is.EqualTo(6f));
    }

    [Test]
    public void EffectiveClearanceShrinksWithTheSpeedDifference()
    {
        // 20 m/s difference (72 km/h) costs 10 m at 0.5 s: 12 m apart is only 2 m of effective clearance
        float clearance = ConnectionGhostAnalysis.EffectiveClearance(12f, new Vector3(60, 0, 0), new Vector3(40, 0, 0), 0.5f);

        Assert.That(clearance, Is.EqualTo(2f).Within(1e-4f));
    }

    [Test]
    public void EffectiveClearanceUsesTheSpeedDifferenceInAnyDirection()
    {
        // Same speed, different heading (e.g. a car spinning across the track) is still a speed difference
        float clearance = ConnectionGhostAnalysis.EffectiveClearance(10f, new Vector3(30, 0, 0), new Vector3(0, 0, 40), 0.5f);

        Assert.That(clearance, Is.EqualTo(10f - 25f).Within(1e-4f));
    }

    [Test]
    public void EffectiveClearanceIgnoresTheSpeedWhenSecondsAreZeroOrNegative()
    {
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(6f, new Vector3(80, 0, 0), Vector3.Zero, 0f), Is.EqualTo(6f));
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(6f, new Vector3(80, 0, 0), Vector3.Zero, -1f), Is.EqualTo(6f));
    }

    [Test]
    public void EffectiveClearanceKeepsNoNearbyCarAsInfinite()
    {
        float clearance = ConnectionGhostAnalysis.EffectiveClearance(float.PositiveInfinity, new Vector3(80, 0, 0), Vector3.Zero, 0.5f);

        Assert.That(float.IsPositiveInfinity(clearance), Is.True);
    }

    [Test]
    public void EffectiveClearanceTreatsInvalidInputAsNoClearance()
    {
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(float.NaN, Vector3.Zero, Vector3.Zero, 0.5f), Is.EqualTo(0f));
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(20f, new Vector3(float.NaN, 0, 0), Vector3.Zero, 0.5f), Is.EqualTo(0f));
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(20f, new Vector3(float.PositiveInfinity, 0, 0), Vector3.Zero, 0.5f), Is.EqualTo(0f));
    }

    [Test]
    public void CarAlongsideAtTheSameSpeedBlocksReenablingAtDefaultClearance()
    {
        var config = new ConnectionGhostingConfiguration();
        var velocity = new Vector3(55, 0, 0);

        // Side by side, about 2.5 m center to center
        float clearance = ConnectionGhostAnalysis.EffectiveClearance(2.5f, velocity, velocity, config.ReenableClearanceSeconds);

        Assert.That(clearance, Is.LessThan(config.ReenableClearanceMeters));
    }

    [Test]
    public void FasterCarClosingInBlocksReenablingAlthoughItIsBeyondTheMinimumDistance()
    {
        var config = new ConnectionGhostingConfiguration();

        // 8 m behind, 10 m/s (36 km/h) faster: 8 - 5 = 3 m effective, below 5 m
        float clearance = ConnectionGhostAnalysis.EffectiveClearance(8f, new Vector3(50, 0, 0), new Vector3(60, 0, 0), config.ReenableClearanceSeconds);

        Assert.That(clearance, Is.LessThan(config.ReenableClearanceMeters));
    }

    [TestCase(0.5f, 0.6f, 0.1f)]
    [TestCase(0.6f, 0.5f, -0.1f)]
    [TestCase(0.95f, 0.05f, 0.1f)]
    [TestCase(0.05f, 0.95f, -0.1f)]
    [TestCase(0.3f, 0.3f, 0f)]
    [TestCase(0.1f, 0.5f, 0.4f)]
    [TestCase(0.1f, 0.7f, -0.4f)]
    public void SignedTrackDeltaHandlesStartFinishLine(float from, float to, float expected)
    {
        Assert.That(ConnectionGhostAnalysis.SignedTrackDelta(from, to), Is.EqualTo(expected).Within(1e-5f));
    }

    [Test]
    public void CountOvertakesCountsOnlyCarsPassedNearby()
    {
        float[] start = [0.02f, 0.05f, -0.03f, 0.3f, float.NaN, 0.04f, 0.01f];
        float[] end = [-0.01f, 0.01f, -0.05f, -0.2f, -0.01f, float.NaN, -0.4f];

        Assert.That(ConnectionGhostAnalysis.CountOvertakes(start, end), Is.EqualTo(1));
    }

    [Test]
    public void CountOvertakesAcrossStartFinishLine()
    {
        float[] start = [ConnectionGhostAnalysis.SignedTrackDelta(0.98f, 0.01f)];
        float[] end = [ConnectionGhostAnalysis.SignedTrackDelta(0.03f, 0.02f)];

        Assert.That(ConnectionGhostAnalysis.CountOvertakes(start, end), Is.EqualTo(1));
    }

    [Test]
    public void CountOvertakesWithoutCars()
    {
        Assert.That(ConnectionGhostAnalysis.CountOvertakes([], []), Is.Zero);
    }

    [TestCase(100f, 50f, 50f, 2_000, false)]
    [TestCase(160f, 30f, 60f, 3_000, false)]
    [TestCase(25f, 0f, 0f, 3_000, false)]
    [TestCase(400f, 50f, 50f, 2_000, true)]
    [TestCase(200f, 0f, 0f, 5_000, true)]
    public void SuspiciousProgress(float traveled, float startSpeed, float endSpeed, long durationMs, bool expected)
    {
        Assert.That(ConnectionGhostAnalysis.IsSuspiciousProgress(traveled, startSpeed, endSpeed, durationMs), Is.EqualTo(expected));
    }

    [Test]
    public void DisabledGhostingIsNotSupportedWithoutWarning()
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration { Enabled = false }, CSPVersion.V0_2_8, out var warning);

        Assert.That(supported, Is.False);
        Assert.That(warning, Is.Null);
    }

    [TestCase(null)]
    [TestCase(CSPVersion.V0_2_8 - 1)]
    [TestCase(1937)]
    public void TooLowMinimumCspVersionDisablesGhostingWithWarning(int? version)
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration(), (uint?)version, out var warning);

        Assert.That(supported, Is.False);
        Assert.That(warning, Does.Contain("0.2.8"));
    }

    [TestCase(CSPVersion.V0_2_8)]
    [TestCase(CSPVersion.V0_2_8 + 1000)]
    public void SufficientMinimumCspVersionEnablesGhosting(int version)
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration(), (uint)version, out var warning);

        Assert.That(supported, Is.True);
        Assert.That(warning, Is.Null);
    }

    private static ConnectionGhostingConfiguration Config(int maxPing = 350, int highPingGrace = 3_000, int maxEvents = 5) => new()
    {
        Enabled = true,
        UpdateTimeoutMs = 1_000,
        MaxPingMs = maxPing,
        HighPingGraceMs = highPingGrace,
        RecoveryStableMs = 3_000,
        ReenableClearanceMeters = 15,
        MaxGhostEventsPerSession = maxEvents
    };

    /// <summary>
    /// Evaluates the policy every 100 ms like the service, with a client that sends 20 updates per second unless it drops out.
    /// </summary>
    private sealed class Simulation
    {
        private const int Tick = 100;

        public ConnectionGhostPolicy Policy { get; }
        public List<ConnectionGhostTransition> Transitions { get; } = [];
        public long Now { get; private set; } = Start;
        public long LastUpdate { get; private set; } = Start;
        public int Ping { get; set; } = 50;
        public float NearestCar { get; set; } = 100;

        public Simulation(ConnectionGhostingConfiguration? configuration = null)
        {
            Policy = new ConnectionGhostPolicy(configuration ?? Config());
        }

        public void Drive(int durationMs) => Advance(durationMs, sendUpdates: true);

        public void Dropout(int durationMs) => Advance(durationMs, sendUpdates: false);

        private void Advance(int durationMs, bool sendUpdates)
        {
            long end = Now + durationMs;
            while (Now < end)
            {
                Now = Math.Min(Now + Tick, end);
                if (sendUpdates)
                    LastUpdate = Now - 25;

                var transition = Policy.Evaluate(Now, LastUpdate, Ping, NearestCar);
                if (transition != ConnectionGhostTransition.None)
                    Transitions.Add(transition);
            }
        }
    }
}
