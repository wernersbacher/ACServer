using AssettoServer.Server;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

/// <summary>
/// Adversarial edge cases of the connection ghosting: a real <see cref="PositionUpdateLossTracker"/> feeding the
/// <see cref="ConnectionGhostPolicy"/> with the default configuration, evaluated every 100 ms like the service does.
/// </summary>
public class ConnectionGhostEdgeCaseTests
{
    private const long Start = 100_000;
    private const float NoCar = float.PositiveInfinity;

    // ---- Long outages ----------------------------------------------------------------------------------------------

    [TestCase(140)]
    [TestCase(200)]
    public void TimeoutGhostDoesNotEndWhileTheConnectionStillLosesUpdatesAfterALongOutage(int outageIds)
    {
        // 18 Hz: after an outage of 128..255 ids the new ids look older than the highest one. The loss after the outage
        // (20 %, every fifth update) must stay visible, or the ghost ends and starts again as a new event.
        var sim = new Sim(rateHz: 18);
        sim.Drive(10_000);
        sim.Drive(outageIds * sim.IntervalMs, delivered: _ => false);
        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));

        sim.Drive(15_000, delivered: i => i % 5 != 4);

        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
    }

    [TestCase(140)]
    [TestCase(200)]
    public void CleanConnectionAfterALongOutageRecovers(int outageIds)
    {
        var sim = new Sim(rateHz: 18);
        sim.Drive(10_000);
        sim.Drive(outageIds * sim.IntervalMs, delivered: _ => false);
        long resumed = sim.Now;
        sim.Drive(15_000);

        Assert.That(sim.Transitions.Select(t => t.Transition),
            Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded }));
        // Window filled again, then the stable time
        Assert.That(sim.Transitions[1].Time - resumed, Is.LessThanOrEqualTo(2_000 + 3_000 + 300));
    }

    // ---- Sequence id jumps, duplicates, reordering ----------------------------------------------------------------

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void SingleSequenceJumpNeverGhosts(int seed)
    {
        // A client that restarts its sequence ids (any jump 1..255) on top of a mild 5 % random loss
        var random = new Random(seed);
        for (int run = 0; run < 40; run++)
        {
            var sim = new Sim(rateHz: 20);
            int jumpAt = random.Next(50, 150);
            int jump = random.Next(1, 256);
            sim.Drive(15_000, delivered: _ => random.NextDouble() >= 0.05, jump: i => i == jumpAt ? jump : 0);

            Assert.That(sim.Transitions, Is.Empty, $"seed {seed} run {run}: jump {jump} at update {jumpAt}");
        }
    }

    [Test]
    public void DuplicatedAndReorderedUpdatesNeverGhost()
    {
        // Every update arrives twice, the copy after the next update, and every tenth pair is swapped
        var random = new Random(5);
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        var tracker = new PositionUpdateLossTracker(2_000, 20);
        var transitions = new List<ConnectionGhostTransition>();
        long now = Start;
        long lastUpdate = 0;
        for (int i = 0; i < 1_200; i++)
        {
            now += 50;
            byte id = (byte)(i % 10 == 0 ? i + 1 : i % 10 == 1 ? i - 1 : i);
            tracker.Record(id, now);
            tracker.Record((byte)(id - 1), now + random.Next(0, 3));
            lastUpdate = now;
            if (i % 2 == 0)
            {
                var transition = policy.Evaluate(now, lastUpdate, 50, NoCar, tracker.GetStats(now));
                if (transition != ConnectionGhostTransition.None) transitions.Add(transition);
            }
        }

        Assert.That(transitions, Is.Empty);
        Assert.That(tracker.GetStats(now).LossPercent, Is.LessThan(5f));
    }

    [TestCase(30)]
    [TestCase(60)]
    [TestCase(144)]
    [TestCase(255)]
    public void CleanConnectionWithJitterNeverGhostsAtAnyRate(int rateHz)
    {
        var random = new Random(rateHz);
        var sim = new Sim(rateHz);
        sim.Drive(60_000, jitterMs: () => random.Next(0, 30));

        Assert.That(sim.Transitions, Is.Empty);
    }

    // ---- Ping samples through ClockSync ----------------------------------------------------------------------------

    [TestCase(0)]
    [TestCase(300)]
    [TestCase(900)]
    public void PingJumpGhostsAboutFiveSecondsLater(int jumpAfterPingMs)
    {
        long jump = Start + 30_000 + jumpAfterPingMs;
        long? ghost = FirstGhostWithPings(sendTime => sendTime >= jump ? 500 : 50, 60_000);

        Assert.That(ghost, Is.Not.Null);
        // Two samples at 1 s, their round trip time, then HighPingGraceMs
        Assert.That(ghost!.Value - jump, Is.InRange(4_000, 5_700));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(30)]
    public void SinglePingSpikeDoesNotGhost(int spikeSample)
    {
        long spike = Start + spikeSample * 1_000L;

        // Also without grace
        Assert.That(FirstGhostWithPings(sendTime => sendTime == spike ? 900 : 50, 60_000), Is.Null);
        Assert.That(FirstGhostWithPings(sendTime => sendTime == spike ? 900 : 50, 60_000, highPingGraceMs: 0), Is.Null);
    }

    /// <summary>One ping per second through <see cref="ClockSync"/>, the policy gets <see cref="ClockSync.RecentPing"/> every 100 ms.</summary>
    private static long? FirstGhostWithPings(Func<long, int> roundTripTime, int durationMs, int highPingGraceMs = 3_000)
    {
        var sync = new ClockSync();
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration { HighPingGraceMs = highPingGraceMs });
        var pongs = new Queue<(long Send, long Receive)>();
        for (long now = Start; now < Start + durationMs; now += 10)
        {
            if ((now - Start) % 1_000 == 0)
                pongs.Enqueue((now, now + roundTripTime(now)));
            while (pongs.TryPeek(out var pong) && pong.Receive <= now)
            {
                pongs.Dequeue();
                long clientTime = pong.Send + (pong.Receive - pong.Send) / 2;
                Assert.That(sync.AddSample(pong.Receive, (uint)pong.Send, (uint)clientTime), Is.True);
            }

            if (now % 100 == 0 && policy.Evaluate(now, now, sync.RecentPing, NoCar) == ConnectionGhostTransition.GhostStarted)
            {
                Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.HighPing));
                return now;
            }
        }

        return null;
    }

    // ---- Policy timers across ghost phases -------------------------------------------------------------------------

    [Test]
    public void GraceTimersDoNotCarryOverAcrossAGhostPhase()
    {
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        var bad = new PositionUpdateLossStats(true, 40, 20);
        var good = new PositionUpdateLossStats(true, 0, 100);
        long t = Start;

        // All three grace timers run (loss, rate, ping), then a timeout ghosts first
        for (; t < Start + 1_500; t += 100)
            Assert.That(policy.Evaluate(t, t, 500, NoCar, bad), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.Evaluate(t, t - 1_000, 500, NoCar, bad), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));

        // Still bad for a while, then clean until the ghost ends
        for (t += 100; t < Start + 6_000; t += 100)
            policy.Evaluate(t, t, 500, NoCar, bad);
        var ended = ConnectionGhostTransition.None;
        for (; ended != ConnectionGhostTransition.GhostEnded; t += 100)
            ended = policy.Evaluate(t, t, 50, NoCar, good);

        // Bad again: no new ghost before the shortest grace (PacketLossGraceMs) has fully run again
        long badAgain = t;
        for (; t < badAgain + 2_000; t += 100)
            Assert.That(policy.Evaluate(t, t, 500, NoCar, bad), Is.EqualTo(ConnectionGhostTransition.None), $"at {t - badAgain} ms");
        Assert.That(policy.Evaluate(t, t, 500, NoCar, bad), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void HighPingGraceDoesNotCarryOverFromBeforeTheGhost()
    {
        // MaxPingMs 350, HighPingGraceMs 3000: high ping during the whole ghost phase, then normal for recovery
        var policy = new ConnectionGhostPolicy(new ConnectionGhostingConfiguration());
        long t = Start;
        for (; t < Start + 2_500; t += 100)
            policy.Evaluate(t, t, 400, NoCar);
        Assert.That(policy.Evaluate(t, t - 1_000, 400, NoCar), Is.EqualTo(ConnectionGhostTransition.GhostStarted));

        var transition = ConnectionGhostTransition.None;
        for (t += 100; transition != ConnectionGhostTransition.GhostEnded; t += 100)
            transition = policy.Evaluate(t, t, 50, NoCar);

        long pingAgain = t;
        for (; t < pingAgain + 3_000; t += 100)
            Assert.That(policy.Evaluate(t, t, 400, NoCar), Is.EqualTo(ConnectionGhostTransition.None));
        Assert.That(policy.Evaluate(t, t, 400, NoCar), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    // ---- Flapping and the kick limit -------------------------------------------------------------------------------

    [TestCase(1)]
    [TestCase(17)]
    [TestCase(99)]
    [TestCase(2024)]
    [TestCase(65535)]
    public void ConnectionHoveringAroundTheLimitsCannotFlap(int seed)
    {
        // 10 minutes of segments that are just good, just bad, dropouts around the timeout and ping around the limit
        var random = new Random(seed);
        var configuration = new ConnectionGhostingConfiguration { MaxGhostEventsPerSession = 0 };
        var sim = new Sim(rateHz: 20, configuration);
        while (sim.Now < Start + 600_000)
        {
            int duration = random.Next(100, 4_000);
            sim.Ping = random.Next(4) == 0 ? random.Next(330, 380) : 60;
            switch (random.Next(5))
            {
                case 0:
                    sim.Drive(duration);
                    break;
                case 1:
                    double loss = random.NextDouble() * 0.3 + 0.1;
                    sim.Drive(duration, delivered: _ => random.NextDouble() >= loss);
                    break;
                case 2:
                    sim.Drive(random.Next(800, 1_300), delivered: _ => false);
                    break;
                case 3:
                    sim.Drive(duration, delivered: i => i % 2 == 0);
                    break;
                default:
                    sim.Drive(duration, delivered: i => i % 3 == 0 || random.Next(4) == 0);
                    break;
            }
        }

        var config = sim.Policy;
        long? ghostStart = null;
        long? lastEnd = null;
        foreach (var (time, transition, cause) in sim.Transitions)
        {
            if (transition == ConnectionGhostTransition.GhostStarted)
            {
                Assert.That(ghostStart, Is.Null, $"seed {seed}: started twice at {time}");
                ghostStart = time;
                // Loss and rate need the full grace with the condition holding, which is not possible right after recovery
                if (lastEnd != null && cause is ConnectionGhostCause.PacketLoss or ConnectionGhostCause.LowUpdateRate)
                    Assert.That(time - lastEnd.Value, Is.GreaterThanOrEqualTo(configuration.PacketLossGraceMs), $"seed {seed} at {time}");
                if (lastEnd != null && cause is ConnectionGhostCause.HighPing)
                    Assert.That(time - lastEnd.Value, Is.GreaterThanOrEqualTo(configuration.HighPingGraceMs), $"seed {seed} at {time}");
            }
            else
            {
                Assert.That(transition, Is.EqualTo(ConnectionGhostTransition.GhostEnded));
                Assert.That(ghostStart, Is.Not.Null, $"seed {seed}: ended without start at {time}");
                Assert.That(time - ghostStart!.Value, Is.GreaterThanOrEqualTo(configuration.RecoveryStableMs), $"seed {seed} at {time}");
                ghostStart = null;
                lastEnd = time;
            }
        }

        // A ghost phase lasts at least RecoveryStableMs: at most 60 s / 3 s = 20 starts in any minute
        var starts = sim.Transitions.Where(t => t.Transition == ConnectionGhostTransition.GhostStarted).Select(t => t.Time).ToList();
        for (int i = 0; i < starts.Count; i++)
            Assert.That(starts.Count(s => s >= starts[i] && s < starts[i] + 60_000), Is.LessThanOrEqualTo(60_000 / configuration.RecoveryStableMs),
                $"seed {seed}");
        Assert.That(config.EventCount, Is.EqualTo(starts.Count));
    }

    [TestCase(3)]
    [TestCase(8)]
    [TestCase(13)]
    public void KickHappensExactlyOnceAtTheLimitWhateverTheCauses(int seed)
    {
        var random = new Random(seed);
        var configuration = new ConnectionGhostingConfiguration();
        var sim = new Sim(rateHz: 20, configuration);
        while (sim.Now < Start + 600_000)
        {
            sim.Ping = random.Next(3) == 0 ? 500 : 60;
            switch (random.Next(3))
            {
                case 0:
                    sim.Drive(random.Next(1_000, 6_000));
                    break;
                case 1:
                    sim.Drive(random.Next(1_000, 2_000), delivered: _ => false);
                    break;
                default:
                    sim.Drive(random.Next(1_000, 6_000), delivered: _ => random.Next(2) == 0);
                    break;
            }
        }

        var transitions = sim.Transitions.Select(t => t.Transition).ToList();
        int kickIndex = transitions.IndexOf(ConnectionGhostTransition.Kick);
        Assert.That(kickIndex, Is.GreaterThanOrEqualTo(0), $"seed {seed}: never kicked");
        Assert.That(kickIndex, Is.EqualTo(transitions.Count - 1), $"seed {seed}: transitions after the kick");
        Assert.That(transitions.Count(t => t == ConnectionGhostTransition.GhostStarted), Is.EqualTo(configuration.MaxGhostEventsPerSession));
        Assert.That(sim.Policy.EventCount, Is.EqualTo(configuration.MaxGhostEventsPerSession + 1));
        Assert.That(sim.Policy.IsKicked, Is.True);
    }

    [Test]
    public void ResetAfterKickAllowsAFreshStartButReconnectKeepsTheCount()
    {
        var configuration = new ConnectionGhostingConfiguration { MaxGhostEventsPerSession = 1 };
        var policy = new ConnectionGhostPolicy(configuration);
        Assert.That(policy.Evaluate(Start, Start - 1_000, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        long t = Start;
        for (int i = 0; i < 40; i++) policy.Evaluate(t += 100, t, 50, NoCar);
        Assert.That(policy.IsGhost, Is.False);
        Assert.That(policy.Evaluate(t += 100, t - 1_000, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.Kick));

        // The same player reconnects: one more drop kicks again
        policy.Reset(policy.EventCount);
        Assert.That(policy.IsKicked, Is.False);
        Assert.That(policy.Evaluate(t += 100, t - 1_000, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.Kick));

        // A new player starts from zero
        policy.Reset();
        Assert.That(policy.Evaluate(t += 100, t - 1_000, 50, NoCar), Is.EqualTo(ConnectionGhostTransition.GhostStarted));
    }

    // ---- Simulation ------------------------------------------------------------------------------------------------

    /// <summary>
    /// A client sending position updates at <c>rateHz</c> with increasing sequence ids into a real tracker, the policy
    /// evaluated every 100 ms with the tracker's stats.
    /// </summary>
    private sealed class Sim
    {
        public ConnectionGhostPolicy Policy { get; }
        public PositionUpdateLossTracker Tracker { get; }
        public List<(long Time, ConnectionGhostTransition Transition, ConnectionGhostCause Cause)> Transitions { get; } = [];
        public int IntervalMs { get; }
        public long Now { get; private set; } = Start;
        public int Ping { get; set; } = 50;

        private readonly double _intervalMs;
        private double _clock = Start;
        private long _lastUpdate;
        private long _lastArrival;
        private long _nextEvaluation = Start;
        private byte _sequenceId;

        public Sim(int rateHz, ConnectionGhostingConfiguration? configuration = null)
        {
            configuration ??= new ConnectionGhostingConfiguration();
            Policy = new ConnectionGhostPolicy(configuration);
            Tracker = new PositionUpdateLossTracker(configuration.PacketLossWindowMs, rateHz);
            _intervalMs = 1000.0 / rateHz;
            IntervalMs = (int)Math.Round(_intervalMs);
        }

        /// <param name="durationMs">How long the client sends</param>
        /// <param name="delivered">Whether update i of this call arrives</param>
        /// <param name="jump">Extra sequence id jump before update i of this call</param>
        /// <param name="jitterMs">Network delay of an update</param>
        public void Drive(int durationMs, Func<int, bool>? delivered = null, Func<int, int>? jump = null, Func<int>? jitterMs = null)
        {
            double end = _clock + durationMs;
            for (int i = 0; _clock + _intervalMs <= end; i++)
            {
                _clock += _intervalMs;
                _sequenceId = (byte)(_sequenceId + 1 + (jump?.Invoke(i) ?? 0));
                // Server time is monotonic, a delayed update delays the ones behind it
                long arrival = _lastArrival = Math.Max(_lastArrival, (long)_clock + (jitterMs?.Invoke() ?? 0));
                EvaluateUntil(arrival);
                if (delivered?.Invoke(i) ?? true)
                {
                    Tracker.Record(_sequenceId, arrival);
                    _lastUpdate = Math.Max(_lastUpdate, arrival);
                }
            }

            EvaluateUntil((long)end);
        }

        private void EvaluateUntil(long time)
        {
            while (_nextEvaluation <= time)
            {
                Now = _nextEvaluation;
                var transition = Policy.Evaluate(Now, _lastUpdate, Ping, NoCar, Tracker.GetStats(Now));
                if (transition != ConnectionGhostTransition.None)
                    Transitions.Add((Now, transition, Policy.Cause));
                _nextEvaluation += 100;
            }
        }
    }
}

/// <summary>
/// The validator requires enough expected position updates per PacketLossWindowMs for meaningful loss and rate stats.
/// </summary>
public class PacketLossWindowValidationTests
{
    private const string WindowProperty = "Extra.Network.ConnectionGhosting.PacketLossWindowMs";

    private static List<FluentValidation.Results.ValidationFailure> Validate(byte refreshRateHz, ConnectionGhostingConfiguration ghosting)
    {
        // ACServerConfiguration can only be constructed from files on disk: fill an uninitialized instance
        var configuration = (AssettoServer.Server.Configuration.ACServerConfiguration)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(AssettoServer.Server.Configuration.ACServerConfiguration));
        var type = typeof(AssettoServer.Server.Configuration.ACServerConfiguration);
        type.GetProperty("Extra")!.SetValue(configuration, new ACExtraConfiguration { Network = new NetworkConfiguration { ConnectionGhosting = ghosting } });
        type.GetField("<Server>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(configuration, new AssettoServer.Server.Configuration.Kunos.ServerConfiguration { RefreshRateHz = refreshRateHz });

        return new AssettoServer.Server.Configuration.ACServerConfigurationValidator().Validate(configuration).Errors
            .Where(e => e.PropertyName == WindowProperty)
            .ToList();
    }

    [Test]
    public void OneHertzWithAHalfSecondWindowIsRejected()
    {
        var errors = Validate(1, new ConnectionGhostingConfiguration { PacketLossWindowMs = 500, PacketLossGraceMs = 500 });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0].ErrorMessage, Does.Contain("CLIENT_SEND_INTERVAL_HZ").And.Contain("PacketLossWindowMs"));
    }

    [TestCase(20, 500)]
    [TestCase(10, 1_000)]
    [TestCase(5, 2_000)]
    [TestCase(1, 10_000)]
    public void ExactlyTenUpdatesPerWindowIsAccepted(int rateHz, int windowMs)
    {
        Assert.That(Validate((byte)rateHz, new ConnectionGhostingConfiguration { PacketLossWindowMs = windowMs, PacketLossGraceMs = windowMs }), Is.Empty);
    }

    [TestCase(19, 500)]
    [TestCase(4, 2_000)]
    [TestCase(1, 9_999)]
    public void FewerThanTenUpdatesPerWindowIsRejected(int rateHz, int windowMs)
    {
        Assert.That(Validate((byte)rateHz, new ConnectionGhostingConfiguration { PacketLossWindowMs = windowMs, PacketLossGraceMs = windowMs }), Has.Count.EqualTo(1));
    }

    [Test]
    public void DefaultsAndHighRatesAreAccepted()
    {
        Assert.That(Validate(18, new ConnectionGhostingConfiguration()), Is.Empty);
        Assert.That(Validate(30, new ConnectionGhostingConfiguration()), Is.Empty);
        Assert.That(Validate(255, new ConnectionGhostingConfiguration { PacketLossWindowMs = 10_000, PacketLossGraceMs = 10_000 }), Is.Empty);
    }

    [Test]
    public void LowRateIsAcceptedWhenTheLossRulesOrTheGhostingAreOff()
    {
        var shortWindow = new ConnectionGhostingConfiguration { PacketLossWindowMs = 500, PacketLossGraceMs = 500, MaxPacketLossPercent = 0, MinUpdateRatePercent = 0 };
        Assert.That(Validate(1, shortWindow), Is.Empty);
        Assert.That(Validate(1, new ConnectionGhostingConfiguration { Enabled = false, PacketLossWindowMs = 500, PacketLossGraceMs = 500 }), Is.Empty);
        Assert.That(Validate(1, new ConnectionGhostingConfiguration { PacketLossWindowMs = 500, PacketLossGraceMs = 500, MaxPacketLossPercent = 0 }), Has.Count.EqualTo(1));
        Assert.That(Validate(1, new ConnectionGhostingConfiguration { PacketLossWindowMs = 500, PacketLossGraceMs = 500, MinUpdateRatePercent = 0 }), Has.Count.EqualTo(1));
    }
}
