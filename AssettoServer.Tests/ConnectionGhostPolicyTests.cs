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

    /// <summary>Evaluates every 100 ms with fresh position updates and the pings given for each time.</summary>
    private static List<ConnectionGhostTransition> DrivePings(ConnectionGhostPolicy policy, ref long now, long durationMs,
        Func<long, int> ping, Func<long, int> sustainedPing, bool sharedOutage = false)
    {
        var transitions = new List<ConnectionGhostTransition>();
        long start = now;
        for (; now - start < durationMs; now += 100)
        {
            var transition = policy.Evaluate(now, now, ping(now - start), float.PositiveInfinity, default, sharedOutage, sustainedPing(now - start));
            if (transition != ConnectionGhostTransition.None) transitions.Add(transition);
        }

        return transitions;
    }

    [Test]
    public void HighPingThatDoesNotLastGhostsButIsNotCounted()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long now = 100_000;
        var transitions = DrivePings(policy, ref now, 200_000, t => t % 10_000 < 5_000 ? 500 : 50, _ => 50);

        Assert.That(transitions.Count(t => t == ConnectionGhostTransition.GhostStarted), Is.EqualTo(20));
        Assert.That(transitions, Has.None.EqualTo(ConnectionGhostTransition.Kick));
        Assert.That(policy.EventCount, Is.Zero);
    }

    [Test]
    public void LastingHighPingIsCountedOnceDuringTheGhostPhase()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long now = 100_000;
        var transitions = DrivePings(policy, ref now, 60_000, _ => 500, t => t < 8_000 ? 50 : 500);

        Assert.That(transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostCounted }));
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void PingJitterDuringOneLastingHighPingIsCountedOnce()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long now = 100_000;
        var transitions = DrivePings(policy, ref now, 200_000, t => t % 10_000 < 5_000 ? 500 : 300, _ => 400);

        Assert.That(transitions.Count(t => t == ConnectionGhostTransition.GhostEnded), Is.GreaterThan(10));
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void SixthLastingHighPingDisconnects()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long now = 100_000;
        for (int i = 0; i < 5; i++)
        {
            var transitions = DrivePings(policy, ref now, 40_000, t => t < 20_000 ? 500 : 50, t => t is >= 8_000 and < 28_000 ? 500 : 50);
            Assert.That(transitions, Has.None.EqualTo(ConnectionGhostTransition.Kick));
        }

        Assert.That(policy.EventCount, Is.EqualTo(5));
        Assert.That(DrivePings(policy, ref now, 20_000, _ => 500, t => t < 8_000 ? 50 : 500),
            Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.Kick }));
    }

    [Test]
    public void LastingHighPingOfASharedOutageIsNeverCounted()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long now = 100_000;
        DrivePings(policy, ref now, 5_000, _ => 500, _ => 50, sharedOutage: true);
        DrivePings(policy, ref now, 60_000, _ => 500, _ => 500);

        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.EventCount, Is.Zero);
    }

    [Test]
    public void OnlyALongGhostPhaseIsLasting()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        Assert.That(policy.IsLastingGhost(200_000), Is.False);

        policy.Evaluate(100_000, 98_000, 50, float.PositiveInfinity);
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.IsLastingGhost(100_000 + ConnectionGhostPolicy.LastingGhostMs - 1), Is.False);
        Assert.That(policy.IsLastingGhost(100_000 + ConnectionGhostPolicy.LastingGhostMs), Is.True);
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

    [TestCase(4, false)]
    [TestCase(5, true)]
    [TestCase(6, true)]
    public void ReconnectingPlayerAtTheLimitIsWarnedAboutTheNextEvent(int eventCount, bool expected)
    {
        var policy = new ConnectionGhostPolicy(Config());
        policy.Reset(eventCount);

        Assert.That(policy.IsNextEventKick, Is.EqualTo(expected));
    }

    [Test]
    public void WithoutALimitNoEventKicks()
    {
        var policy = new ConnectionGhostPolicy(Config(maxEvents: 0));
        policy.Reset(eventCount: 50);

        Assert.That(policy.IsNextEventKick, Is.False);
    }

    // ---- Outages on the server's side ----

    [Test]
    public void SharedOutageMakesAGhostButIsNotCounted()
    {
        var policy = new ConnectionGhostPolicy(Config());

        Assert.That(policy.Evaluate(Start + 1_000, Start, 50, NoCar, default, sharedOutage: true), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.IsCounted, Is.False);
        Assert.That(policy.EventCount, Is.Zero);
    }

    [Test]
    public void SharedOutageNeverKicksButTheNextOwnDropDoes()
    {
        var policy = new ConnectionGhostPolicy(Config());
        policy.Reset(eventCount: 5);

        Assert.That(policy.Evaluate(Start + 1_000, Start, 50, NoCar, default, sharedOutage: true), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.IsKicked, Is.False);
        Assert.That(EvalRange(policy, Start + 1_100, Start + 4_200, default), Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));

        Assert.That(policy.Evaluate(Start + 6_000, Start + 5_000, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.Kick));
        Assert.That(policy.IsCounted, Is.True);
        Assert.That(policy.EventCount, Is.EqualTo(6));
    }

    [Test]
    public void PhaseStaysCountedWhenTheOthersDropOutLater()
    {
        var policy = new ConnectionGhostPolicy(Config());
        policy.Evaluate(Start + 1_000, Start, 50, NoCar);
        policy.Evaluate(Start + 1_100, Start, 50, NoCar, default, sharedOutage: true);

        Assert.That(policy.IsCounted, Is.True);
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [TestCase(1, 1, false)]
    [TestCase(2, 2, false)]
    [TestCase(3, 1, false)]
    [TestCase(3, 2, true)]
    [TestCase(4, 2, false)]
    [TestCase(4, 3, true)]
    [TestCase(20, 10, false)]
    [TestCase(20, 11, true)]
    public void SharedOutageNeedsMoreThanHalfOfAtLeastThreePlayers(int racing, int impaired, bool expected)
    {
        Assert.That(ConnectionGhostPolicy.IsSharedOutage(racing, impaired), Is.EqualTo(expected));
    }

    [TestCase(499, 50, false)]
    [TestCase(500, 50, true)]
    [TestCase(-100, 50, false)]
    [TestCase(0, 350, false)]
    [TestCase(0, 351, true)]
    public void ImpairedByUpdateAgeOrPingBeforeTheGraceTimes(long updateAge, int ping, bool expected)
    {
        Assert.That(ConnectionGhostPolicy.IsImpaired(Config(), Start, Start - updateAge, ping, default), Is.EqualTo(expected));
    }

    [Test]
    public void ImpairedByLossOrUpdateRateOnlyWithValidStats()
    {
        Assert.That(ConnectionGhostPolicy.IsImpaired(LossConfig(), Start, Start, 50, Stats()), Is.False);
        Assert.That(ConnectionGhostPolicy.IsImpaired(LossConfig(), Start, Start, 50, Stats(loss: 21)), Is.True);
        Assert.That(ConnectionGhostPolicy.IsImpaired(LossConfig(), Start, Start, 50, Stats(rate: 49)), Is.True);
        Assert.That(ConnectionGhostPolicy.IsImpaired(LossConfig(), Start, Start, 50, InvalidStats()), Is.False);
    }

    [Test]
    public void DisabledRulesAndUnknownUpdateTimeDoNotImpair()
    {
        var config = LossConfig(maxLoss: 0, minRate: 0, maxPing: 0);

        Assert.That(ConnectionGhostPolicy.IsImpaired(config, Start, 0, 5_000, Stats(loss: 100, rate: 0)), Is.False);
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

    [TestCase(100f, 50f, 2_000, false)]
    [TestCase(160f, 60f, 3_000, false)]
    [TestCase(25f, 0f, 3_000, false)]
    [TestCase(400f, 50f, 2_000, true)]
    [TestCase(200f, 0f, 5_000, true)]
    public void SuspiciousProgress(float traveled, float highestSpeed, long durationMs, bool expected)
    {
        Assert.That(ConnectionGhostAnalysis.IsSuspiciousProgress(traveled, highestSpeed, durationMs), Is.EqualTo(expected));
    }

    [Test]
    public void DisabledGhostingIsNotSupportedWithoutWarning()
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration { Enabled = false }, CSPVersion.V0_2_8, enableClientMessages: false, out var warning);

        Assert.That(supported, Is.False);
        Assert.That(warning, Is.Null);
    }

    [TestCase(null)]
    [TestCase(CSPVersion.V0_2_8 - 1)]
    [TestCase(1937)]
    public void TooLowMinimumCspVersionDisablesGhostingWithWarning(int? version)
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration(), (uint?)version, enableClientMessages: true, out var warning);

        Assert.That(supported, Is.False);
        Assert.That(warning, Does.Contain("0.2.8"));
    }

    [Test]
    public void DisabledClientMessagesDisableGhostingWithWarning()
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration(), CSPVersion.V0_2_8, enableClientMessages: false, out var warning);

        Assert.That(supported, Is.False);
        Assert.That(warning, Does.Contain("EnableClientMessages"));
    }

    [TestCase(CSPVersion.V0_2_8)]
    [TestCase(CSPVersion.V0_2_8 + 1000)]
    public void SufficientMinimumCspVersionEnablesGhosting(int version)
    {
        var supported = ConnectionGhostService.IsSupported(new ConnectionGhostingConfiguration(), (uint)version, enableClientMessages: true, out var warning);

        Assert.That(supported, Is.True);
        Assert.That(warning, Is.Null);
    }

    // ---- Packet loss and low update rate ----

    private const float NoCar = float.PositiveInfinity;

    private static PositionUpdateLossStats Stats(float loss = 0, float rate = 100) => new(true, loss, rate);

    private static PositionUpdateLossStats InvalidStats(float loss = 100, float rate = 0) => new(false, loss, rate);

    private static ConnectionGhostingConfiguration LossConfig(float maxLoss = 20, float minRate = 50, int lossGrace = 1_000,
        int maxPing = 350, int highPingGrace = 3_000, int maxEvents = 5, float clearance = 15) => new()
    {
        Enabled = true,
        UpdateTimeoutMs = 1_000,
        MaxPingMs = maxPing,
        HighPingGraceMs = highPingGrace,
        RecoveryStableMs = 3_000,
        ReenableClearanceMeters = clearance,
        MaxGhostEventsPerSession = maxEvents,
        MaxPacketLossPercent = maxLoss,
        MinUpdateRatePercent = minRate,
        PacketLossWindowMs = 2_000,
        PacketLossGraceMs = lossGrace
    };

    /// <summary>Evaluates with a fresh position update, a good ping and no car nearby.</summary>
    private static ConnectionGhostTransition Eval(ConnectionGhostPolicy policy, long now, PositionUpdateLossStats stats, int ping = 50, float nearestCar = NoCar)
        => policy.Evaluate(now, now - 25, ping, nearestCar, stats);

    /// <summary>Evaluates every 100 ms in [from, to) with the same stats and returns the transitions.</summary>
    private static List<ConnectionGhostTransition> EvalRange(ConnectionGhostPolicy policy, long from, long to, PositionUpdateLossStats stats, int ping = 50, float nearestCar = NoCar)
    {
        var transitions = new List<ConnectionGhostTransition>();
        for (long now = from; now < to; now += 100)
        {
            var transition = Eval(policy, now, stats, ping, nearestCar);
            if (transition != ConnectionGhostTransition.None)
                transitions.Add(transition);
        }

        return transitions;
    }

    [Test]
    public void NewCausesAreAppendedWithoutChangingExistingValues()
    {
        Assert.That((int)ConnectionGhostCause.None, Is.EqualTo(0));
        Assert.That((int)ConnectionGhostCause.UpdateTimeout, Is.EqualTo(1));
        Assert.That((int)ConnectionGhostCause.HighPing, Is.EqualTo(2));
        Assert.That((int)ConnectionGhostCause.PacketLoss, Is.GreaterThan((int)ConnectionGhostCause.HighPing));
        Assert.That((int)ConnectionGhostCause.LowUpdateRate, Is.GreaterThan((int)ConnectionGhostCause.HighPing));
        Assert.That(ConnectionGhostCause.PacketLoss, Is.Not.EqualTo(ConnectionGhostCause.LowUpdateRate));
    }

    [Test]
    public void ConfigurationDefaultsForPacketLoss()
    {
        var config = new ConnectionGhostingConfiguration();

        Assert.That(config.MaxPacketLossPercent, Is.EqualTo(20f));
        Assert.That(config.MinUpdateRatePercent, Is.EqualTo(50f));
        Assert.That(config.PacketLossWindowMs, Is.EqualTo(2_000));
        Assert.That(config.PacketLossGraceMs, Is.EqualTo(2_000));
    }

    [Test]
    public void PacketLossGhostsOnlyAfterGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(Eval(policy, Start, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 500, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 999, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.IsGhost, Is.False);

        Assert.That(Eval(policy, Start + 1_000, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
        Assert.That(policy.GhostSince, Is.EqualTo(Start + 1_000));
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void PacketLossGraceRestartsWhenLossDropsBelowThreshold()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Eval(policy, Start, Stats(loss: 30));
        Eval(policy, Start + 500, Stats(loss: 30));
        Assert.That(Eval(policy, Start + 600, Stats(loss: 10)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 700, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_000, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_699, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));

        Assert.That(Eval(policy, Start + 1_700, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void FlappingPacketLossShorterThanGraceDoesNotGhost()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        var transitions = new List<ConnectionGhostTransition>();
        for (int i = 0; i < 30; i++)
        {
            transitions.AddRange(EvalRange(policy, Start + i * 1_000, Start + i * 1_000 + 900, Stats(loss: 50)));
            transitions.AddRange(EvalRange(policy, Start + i * 1_000 + 900, Start + (i + 1) * 1_000, Stats(loss: 5)));
        }

        Assert.That(transitions, Is.Empty);
    }

    [Test]
    public void PacketLossExactlyAtThresholdDoesNotGhost()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 30_000, Stats(loss: 20)), Is.Empty);
    }

    [Test]
    public void PacketLossJustAboveThresholdGhosts()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 1_100, Stats(loss: 20.01f)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void ZeroMaxPacketLossDisablesPacketLossRule()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxLoss: 0));

        Assert.That(EvalRange(policy, Start, Start + 30_000, Stats(loss: 100)), Is.Empty);
    }

    [Test]
    public void InvalidStatsNeverGhost()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 30_000, InvalidStats(loss: 100, rate: 0)), Is.Empty);
    }

    [Test]
    public void InvalidStatsInBetweenRestartPacketLossGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Eval(policy, Start, Stats(loss: 30));
        Eval(policy, Start + 500, InvalidStats(loss: 30));
        Assert.That(Eval(policy, Start + 600, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_500, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_600, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    [Test]
    public void ZeroPacketLossGraceGhostsOnFirstEvaluation()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(lossGrace: 0));

        Assert.That(Eval(policy, Start, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void LowUpdateRateGhostsOnlyAfterGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(Eval(policy, Start, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 999, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.IsGhost, Is.False);

        Assert.That(Eval(policy, Start + 1_000, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void LowUpdateRateGraceRestartsWhenRateRecovers()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Eval(policy, Start, Stats(rate: 40));
        Eval(policy, Start + 800, Stats(rate: 40));
        Assert.That(Eval(policy, Start + 900, Stats(rate: 60)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_000, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_999, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.None));

        Assert.That(Eval(policy, Start + 2_000, Stats(rate: 40)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
    }

    [Test]
    public void UpdateRateExactlyAtThresholdDoesNotGhost()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 30_000, Stats(rate: 50)), Is.Empty);
    }

    [Test]
    public void UpdateRateJustBelowThresholdGhosts()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 1_100, Stats(rate: 49.99f)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
    }

    [Test]
    public void ZeroMinUpdateRateDisablesUpdateRateRule()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(minRate: 0));

        Assert.That(EvalRange(policy, Start, Start + 30_000, Stats(rate: 0)), Is.Empty);
    }

    [Test]
    public void InvalidStatsWithZeroRateNeverGhostForLowRate()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());

        Assert.That(EvalRange(policy, Start, Start + 30_000, InvalidStats(loss: 0, rate: 0)), Is.Empty);
    }

    [Test]
    public void DisablingPacketLossKeepsUpdateRateRule()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxLoss: 0));

        Assert.That(EvalRange(policy, Start, Start + 1_100, Stats(loss: 90, rate: 10)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
    }

    [Test]
    public void DisablingUpdateRateKeepsPacketLossRule()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(minRate: 0));

        Assert.That(EvalRange(policy, Start, Start + 1_100, Stats(loss: 90, rate: 10)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void TimeoutHasPriorityOverPacketLossAndLowRate()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(highPingGrace: 0));
        var stats = Stats(loss: 90, rate: 10);

        policy.Evaluate(Start, Start, 50, NoCar, stats);
        Assert.That(policy.Evaluate(Start + 1_000, Start, 400, NoCar, stats), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));
    }

    [Test]
    public void PacketLossHasPriorityOverLowRateAndHighPing()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(highPingGrace: 0));
        var stats = Stats(loss: 90, rate: 10);

        Eval(policy, Start, stats);
        Assert.That(Eval(policy, Start + 1_000, stats, ping: 400), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void LowRateHasPriorityOverHighPing()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(highPingGrace: 0));
        var stats = Stats(loss: 0, rate: 10);

        Eval(policy, Start, stats);
        Assert.That(Eval(policy, Start + 1_000, stats, ping: 400), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
    }

    [Test]
    public void HighPingStillGhostsWhenItsGraceRunsOutFirst()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(highPingGrace: 0));

        Assert.That(Eval(policy, Start, Stats(loss: 90, rate: 10), ping: 400), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.HighPing));
    }

    [Test]
    public void PacketLossGhostKeptWhileLossAboveHalfThreshold()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(EvalRange(policy, Start + 1_100, Start + 20_000, Stats(loss: 15)), Is.Empty);
        Assert.That(EvalRange(policy, Start + 20_000, Start + 30_000, Stats(loss: 10.1f)), Is.Empty);
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void PacketLossGhostRecoversAtHalfThresholdAfterStableTime()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));
        EvalRange(policy, Start + 1_100, Start + 5_000, Stats(loss: 15));

        // First stable evaluation at Start + 5000, RecoveryStableMs is 3000
        Assert.That(EvalRange(policy, Start + 5_000, Start + 8_000, Stats(loss: 10)), Is.Empty);
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(Eval(policy, Start + 8_000, Stats(loss: 10)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
        Assert.That(policy.IsGhost, Is.False);
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void PacketLossAboveHalfThresholdDuringRecoveryRestartsStableTime()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));

        EvalRange(policy, Start + 2_000, Start + 4_500, Stats(loss: 0));
        Eval(policy, Start + 4_500, Stats(loss: 12));
        Assert.That(EvalRange(policy, Start + 4_600, Start + 7_600, Stats(loss: 0)), Is.Empty);

        Assert.That(Eval(policy, Start + 7_600, Stats(loss: 0)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void LowRateGhostKeptUntilRateIsHalfwayToFull()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(rate: 40));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));

        // Above the trigger threshold of 50 but below 50 + (100 - 50) / 2 = 75
        Assert.That(EvalRange(policy, Start + 1_100, Start + 20_000, Stats(rate: 70)), Is.Empty);
        Assert.That(EvalRange(policy, Start + 20_000, Start + 30_000, Stats(rate: 74.9f)), Is.Empty);
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(EvalRange(policy, Start + 30_000, Start + 33_000, Stats(rate: 75)), Is.Empty);
        Assert.That(Eval(policy, Start + 33_000, Stats(rate: 75)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void RecoveryThresholdFollowsTheConfiguredMinimumRate()
    {
        // With a minimum of 80 the connection is stable from 80 + (100 - 80) / 2 = 90 %
        var policy = new ConnectionGhostPolicy(LossConfig(minRate: 80));
        EvalRange(policy, Start, Start + 1_100, Stats(rate: 70));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));

        Assert.That(EvalRange(policy, Start + 1_100, Start + 10_000, Stats(rate: 89.9f)), Is.Empty);
        Assert.That(EvalRange(policy, Start + 10_000, Start + 13_100, Stats(rate: 90)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));
    }

    [Test]
    public void RecoveryThresholdFollowsTheConfiguredMaximumLoss()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxLoss: 40));
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 50));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));

        Assert.That(EvalRange(policy, Start + 1_100, Start + 10_000, Stats(loss: 20.1f)), Is.Empty);
        Assert.That(EvalRange(policy, Start + 10_000, Start + 13_100, Stats(loss: 20)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));
    }

    [Test]
    public void TimeoutGhostAlsoNeedsLowLossToRecover()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        policy.Evaluate(Start, Start, 50, NoCar, Stats());
        Assert.That(policy.Evaluate(Start + 1_000, Start, 50, NoCar, Stats()), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));

        // Updates arrive again, but with 15 % loss the connection is not stable
        Assert.That(EvalRange(policy, Start + 1_100, Start + 10_000, Stats(loss: 15)), Is.Empty);
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(EvalRange(policy, Start + 10_000, Start + 13_100, Stats(loss: 5)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));
    }

    [Test]
    public void InvalidStatsImposeNoRecoveryConstraint()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30, rate: 40));
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(EvalRange(policy, Start + 1_100, Start + 4_100, InvalidStats(loss: 100, rate: 0)), Is.Empty);
        Assert.That(Eval(policy, Start + 4_100, InvalidStats(loss: 100, rate: 0)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void DisabledRulesImposeNoRecoveryConstraint()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxLoss: 0, minRate: 0));
        policy.Evaluate(Start, Start, 50, NoCar, Stats());
        policy.Evaluate(Start + 1_000, Start, 50, NoCar, Stats());
        Assert.That(policy.IsGhost, Is.True);

        Assert.That(EvalRange(policy, Start + 1_100, Start + 4_100, Stats(loss: 100, rate: 0)), Is.Empty);
        Assert.That(Eval(policy, Start + 4_100, Stats(loss: 100, rate: 0)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void PacketLossRecoveryStillWaitsForClearance()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(clearance: 15));
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));

        Assert.That(EvalRange(policy, Start + 1_100, Start + 10_000, Stats(loss: 0), nearestCar: 5), Is.Empty);
        Assert.That(policy.IsGhost, Is.True);
        Assert.That(policy.IsWaitingForClearance, Is.True);

        Assert.That(Eval(policy, Start + 10_000, Stats(loss: 0), nearestCar: 14.9f), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 10_100, Stats(loss: 0), nearestCar: 15), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
        Assert.That(policy.IsWaitingForClearance, Is.False);
    }

    [Test]
    public void PacketLossWhileWaitingForClearanceNeedsStableTimeAgain()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(clearance: 15));
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));
        EvalRange(policy, Start + 1_100, Start + 6_000, Stats(loss: 0), nearestCar: 5);
        Assert.That(policy.IsWaitingForClearance, Is.True);

        Eval(policy, Start + 6_000, Stats(loss: 15), nearestCar: 5);
        Assert.That(policy.IsWaitingForClearance, Is.False);

        Assert.That(EvalRange(policy, Start + 6_100, Start + 9_100, Stats(loss: 0)), Is.Empty);
        Assert.That(Eval(policy, Start + 9_100, Stats(loss: 0)), Is.EqualTo(ConnectionGhostTransition.GhostEnded));
    }

    [Test]
    public void PacketLossGhostsCountTowardsKick()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxEvents: 2));
        long t = Start;
        var transitions = new List<ConnectionGhostTransition>();
        for (int i = 0; i < 3; i++)
        {
            transitions.AddRange(EvalRange(policy, t, t + 1_100, Stats(loss: 30)));
            transitions.AddRange(EvalRange(policy, t + 1_100, t + 4_300, Stats(loss: 0)));
            t += 4_300;
        }

        Assert.That(transitions, Is.EqualTo(new[]
        {
            ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded,
            ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded,
            ConnectionGhostTransition.Kick
        }));
        Assert.That(policy.IsKicked, Is.True);
        Assert.That(policy.EventCount, Is.EqualTo(3));
    }

    [Test]
    public void MixedCausesCountTowardsKick()
    {
        var policy = new ConnectionGhostPolicy(LossConfig(maxEvents: 2));

        // Timeout
        policy.Evaluate(Start, Start, 50, NoCar, Stats());
        Assert.That(policy.Evaluate(Start + 1_000, Start, 50, NoCar, Stats()), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        EvalRange(policy, Start + 1_100, Start + 4_200, Stats());
        Assert.That(policy.IsGhost, Is.False);

        // Low update rate
        Assert.That(EvalRange(policy, Start + 5_000, Start + 6_100, Stats(rate: 10)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        EvalRange(policy, Start + 6_100, Start + 9_200, Stats());
        Assert.That(policy.IsGhost, Is.False);

        // Packet loss
        Assert.That(EvalRange(policy, Start + 10_000, Start + 11_100, Stats(loss: 50)), Is.EqualTo(new[] { ConnectionGhostTransition.Kick }));
        Assert.That(policy.EventCount, Is.EqualTo(3));
        Assert.That(policy.IsKicked, Is.True);
    }

    [Test]
    public void PacketLossAfterRecoveryIsNewEventAfterFullGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));
        Assert.That(EvalRange(policy, Start + 1_100, Start + 4_200, Stats(loss: 0)), Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));

        Assert.That(EvalRange(policy, Start + 5_000, Start + 6_000, Stats(loss: 30)), Is.Empty);
        Assert.That(Eval(policy, Start + 6_000, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.EventCount, Is.EqualTo(2));
    }

    [Test]
    public void ResetClearsPacketLossGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        Eval(policy, Start, Stats(loss: 30));
        Eval(policy, Start + 900, Stats(loss: 30));

        policy.Reset();

        Assert.That(Eval(policy, Start + 1_000, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_999, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 2_000, Stats(loss: 30)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    [Test]
    public void ResetClearsLowRateGrace()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        Eval(policy, Start, Stats(rate: 10));
        Eval(policy, Start + 900, Stats(rate: 10));

        policy.Reset();

        Assert.That(Eval(policy, Start + 1_000, Stats(rate: 10)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 1_999, Stats(rate: 10)), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(Eval(policy, Start + 2_000, Stats(rate: 10)), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    [Test]
    public void ResetDuringPacketLossGhostClearsCause()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 30));
        Assert.That(policy.IsGhost, Is.True);

        policy.Reset();

        Assert.That(policy.IsGhost, Is.False);
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.None));
        Assert.That(EvalRange(policy, Start + 1_100, Start + 10_000, Stats()), Is.Empty);
    }

    [Test]
    public void FourArgumentOverloadIgnoresLossStats()
    {
        // The 4 argument overload behaves as with invalid stats: a running loss grace is cleared
        var policy = new ConnectionGhostPolicy(LossConfig());
        Eval(policy, Start, Stats(loss: 90, rate: 10));

        for (long now = Start + 100; now <= Start + 5_000; now += 100)
            Assert.That(policy.Evaluate(now, now - 25, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.IsGhost, Is.False);
    }

    [Test]
    public void FourArgumentOverloadRecoversPacketLossGhostWithoutLossConstraint()
    {
        var policy = new ConnectionGhostPolicy(LossConfig());
        EvalRange(policy, Start, Start + 1_100, Stats(loss: 90));
        Assert.That(policy.IsGhost, Is.True);

        var transitions = new List<ConnectionGhostTransition>();
        for (long now = Start + 1_100; now <= Start + 4_100; now += 100)
        {
            var transition = policy.Evaluate(now, now - 25, 50, NoCar);
            if (transition != ConnectionGhostTransition.None)
                transitions.Add(transition);
        }

        Assert.That(transitions, Is.EqualTo(new[] { ConnectionGhostTransition.GhostEnded }));
    }

    [TestCase(1)]
    [TestCase(42)]
    [TestCase(1234)]
    public void FourArgumentOverloadMatchesInvalidStats(int seed)
    {
        // Random connection: dropouts, ping spikes and nearby cars, evaluated by both overloads side by side
        var random = new Random(seed);
        var config = LossConfig(maxEvents: 4);
        var withoutStats = new ConnectionGhostPolicy(config);
        var withInvalidStats = new ConnectionGhostPolicy(config);
        var withDefaultStats = new ConnectionGhostPolicy(config);

        long now = Start;
        long lastUpdate = Start;
        int ping = 50;
        float nearestCar = 100;
        for (int i = 0; i < 5_000; i++)
        {
            now += 100;
            if (random.NextDouble() < 0.9) lastUpdate = now - random.Next(0, 60);
            if (random.NextDouble() < 0.05) ping = random.NextDouble() < 0.5 ? 50 : random.Next(300, 800);
            if (random.NextDouble() < 0.05) nearestCar = random.NextDouble() < 0.5 ? 100 : random.Next(0, 30);
            if (random.NextDouble() < 0.002) lastUpdate = now + random.Next(-3_000, -1_000);

            var expected = withoutStats.Evaluate(now, lastUpdate, ping, nearestCar);
            Assert.That(withInvalidStats.Evaluate(now, lastUpdate, ping, nearestCar, InvalidStats(random.Next(0, 101), random.Next(0, 101))), Is.EqualTo(expected), $"step {i}");
            Assert.That(withDefaultStats.Evaluate(now, lastUpdate, ping, nearestCar, default), Is.EqualTo(expected), $"step {i}");
            Assert.That(withInvalidStats.IsGhost, Is.EqualTo(withoutStats.IsGhost));
            Assert.That(withInvalidStats.Cause, Is.EqualTo(withoutStats.Cause));
            Assert.That(withInvalidStats.IsWaitingForClearance, Is.EqualTo(withoutStats.IsWaitingForClearance));
            Assert.That(withInvalidStats.EventCount, Is.EqualTo(withoutStats.EventCount));
        }

        Assert.That(withoutStats.EventCount, Is.GreaterThan(0), "the random connection should have produced ghost phases");
    }

    [Test]
    public void FourArgumentOverloadNeverReportsNewCauses()
    {
        var sim = new Simulation(LossConfig());
        for (int i = 0; i < 10; i++)
        {
            sim.Dropout(1_500);
            sim.Drive(3_200);
            Assert.That(sim.Policy.Cause, Is.Not.EqualTo(ConnectionGhostCause.PacketLoss).And.Not.EqualTo(ConnectionGhostCause.LowUpdateRate));
        }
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
