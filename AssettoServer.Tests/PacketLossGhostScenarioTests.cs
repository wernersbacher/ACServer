using AssettoServer.Server;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

/// <summary>
/// End to end scenarios of a real <see cref="PositionUpdateLossTracker"/> feeding the <see cref="ConnectionGhostPolicy"/>
/// with the default configuration: the client sends 20 position updates per second with increasing sequence ids,
/// the policy is evaluated every 100 ms like the service does.
/// </summary>
public class PacketLossGhostScenarioTests
{
    private const long Start = 100_000;
    private const int SendIntervalMs = 50;
    private const int RateHz = 1000 / SendIntervalMs;

    [Test]
    public void CleanConnectionNeverGhosts()
    {
        var sim = new Scenario();
        sim.Drive(60_000);

        Assert.That(sim.Transitions, Is.Empty);
        var stats = sim.Tracker.GetStats(sim.Now);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void BurstyLossOfThirtyPercentGhostsForPacketLoss()
    {
        var sim = new Scenario();
        sim.Drive(5_000);
        long lossStart = sim.Now;

        // Per 2 s: one burst of 8 updates (400 ms) and one of 4 (200 ms), 12 of 40 lost, never close to the timeout
        sim.Drive(20_000, BurstyThirtyPercent);

        Assert.That(sim.MaxUpdateGapMs, Is.LessThan(1_000));
        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
        // The window needs some loss in it plus the grace
        Assert.That(sim.Transitions[0].Time, Is.LessThanOrEqualTo(lossStart + 2_000 + 2_000 + 500));
        Assert.That(sim.SawUpdateTimeout, Is.False);
        Assert.That(sim.Policy.IsGhost, Is.True);
    }

    [Test]
    public void BurstyLossFromTheFirstUpdateGhostsOnceStatsAreValid()
    {
        var sim = new Scenario();
        sim.Drive(20_000, BurstyThirtyPercent);

        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
        // Stats are valid one window after the first update, then the grace runs
        Assert.That(sim.Transitions[0].Time, Is.GreaterThanOrEqualTo(Start + 2_000 + 2_000));
        Assert.That(sim.Transitions[0].Time, Is.LessThanOrEqualTo(Start + 2_000 + 2_000 + 200));
        Assert.That(sim.SawUpdateTimeout, Is.False);
    }

    [TestCase(1)]
    [TestCase(7)]
    [TestCase(2024)]
    public void RandomBurstyLossGhostsForPacketLossWithoutTimeout(int seed)
    {
        var random = new Random(seed);
        var sim = new Scenario();
        sim.Drive(3_000);

        // Every second one burst of 4..8 updates (200..400 ms) at a random position, 30 % on average
        int burstStart = 0, burstLength = 0;
        sim.Drive(30_000, i =>
        {
            int slot = i % RateHz;
            if (slot == 0)
            {
                burstLength = random.Next(4, 9);
                burstStart = random.Next(0, RateHz - burstLength + 1);
            }

            return slot < burstStart || slot >= burstStart + burstLength;
        });

        Assert.That(sim.MaxUpdateGapMs, Is.LessThan(1_000));
        Assert.That(sim.Transitions, Is.Not.Empty);
        Assert.That(sim.Transitions[0].Transition, Is.EqualTo(ConnectionGhostTransition.GhostStarted));
        Assert.That(sim.Transitions.Where(t => t.Transition == ConnectionGhostTransition.GhostStarted).Select(t => t.Cause),
            Has.All.EqualTo(ConnectionGhostCause.PacketLoss));
        Assert.That(sim.SawUpdateTimeout, Is.False);
    }

    [TestCase(1)]
    [TestCase(99)]
    [TestCase(12345)]
    public void FivePercentRandomLossNeverGhosts(int seed)
    {
        var random = new Random(seed);
        var sim = new Scenario();
        sim.Drive(60_000, _ => random.NextDouble() >= 0.05);

        Assert.That(sim.Transitions, Is.Empty);
        Assert.That(sim.Policy.IsGhost, Is.False);
    }

    [Test]
    public void GhostRecoversAfterLossEnds()
    {
        var sim = new Scenario();
        sim.Drive(3_000);
        sim.Drive(10_000, BurstyThirtyPercent);
        Assert.That(sim.Policy.IsGhost, Is.True);
        Assert.That(sim.Policy.Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));

        long cleanStart = sim.Now;
        sim.Drive(15_000);

        Assert.That(sim.Transitions.Select(t => t.Transition),
            Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded }));
        long ended = sim.Transitions[1].Time;
        var config = new ConnectionGhostingConfiguration();
        // At least RecoveryStableMs of a clean connection, at most until the loss left the window plus RecoveryStableMs
        Assert.That(ended, Is.GreaterThanOrEqualTo(cleanStart + config.RecoveryStableMs));
        Assert.That(ended, Is.LessThanOrEqualTo(cleanStart + config.PacketLossWindowMs + config.RecoveryStableMs + 500));
        Assert.That(sim.Policy.IsGhost, Is.False);
        Assert.That(sim.Policy.EventCount, Is.EqualTo(1));
    }

    [Test]
    public void ClientSendingOnlyEveryThirdUpdateGhostsForLowUpdateRate()
    {
        var sim = new Scenario();
        sim.Drive(3_000);
        long lowRateStart = sim.Now;

        // Contiguous sequence ids, so no loss, but only a third of the expected rate (150 ms intervals)
        sim.Drive(20_000, sends: i => i % 3 == 0);

        Assert.That(sim.MaxUpdateGapMs, Is.LessThan(1_000));
        Assert.That(sim.Tracker.GetStats(sim.Now).LossPercent, Is.EqualTo(0f));
        Assert.That(sim.Tracker.GetStats(sim.Now).UpdateRatePercent, Is.LessThan(50f));
        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.LowUpdateRate));
        Assert.That(sim.Transitions[0].Time, Is.LessThanOrEqualTo(lowRateStart + 2_000 + 2_000 + 500));
        Assert.That(sim.SawUpdateTimeout, Is.False);
    }

    [Test]
    public void ClientSendingEverySecondUpdateIsNoLowRate()
    {
        // 50 % is exactly the minimum, which is not below it
        var sim = new Scenario();
        sim.Drive(3_000);
        sim.Drive(30_000, sends: i => i % 2 == 0);

        Assert.That(sim.Transitions, Is.Empty);
    }

    [TestCase(200)]
    [TestCase(300)]
    public void ShortSingleDropoutDoesNotGhost(int dropoutMs)
    {
        var sim = new Scenario();
        sim.Drive(5_000);
        sim.Drive(dropoutMs, _ => false);
        sim.Drive(10_000);

        Assert.That(sim.Transitions, Is.Empty);
    }

    /// <summary>
    /// A single dropout below the update timeout loses up to 19 updates, which count as lost when the next update
    /// arrives: well above 20 % of the window. But they stay in the window for less than PacketLossWindowMs, and the
    /// grace is at least the window, so a single dropout never makes a ghost; that is the update timeout's job.
    /// </summary>
    [TestCase(450)]
    [TestCase(700)]
    [TestCase(900)]
    [TestCase(940)]
    public void SingleDropoutBelowTimeoutDoesNotGhost(int dropoutMs)
    {
        var sim = new Scenario();
        sim.Drive(5_000);
        sim.Drive(dropoutMs, _ => false);
        sim.Drive(10_000);

        Assert.That(sim.MaxUpdateGapMs, Is.LessThan(1_000));
        Assert.That(sim.Transitions, Is.Empty);
    }

    [TestCase(1_200)]
    [TestCase(3_000)]
    public void SingleDropoutsFarEnoughApartDoNotGhost(int cleanBetweenMs)
    {
        // The loss of a 900 ms dropout counts when it ends and stays in the 2 s window; the next dropout ends
        // cleanBetweenMs + 900 ms later, after the previous loss has left the window, so the condition never lasts
        // as long as the grace
        var sim = new Scenario();
        sim.Drive(5_000);
        for (int i = 0; i < 10; i++)
        {
            sim.Drive(900, _ => false);
            sim.Drive(cleanBetweenMs);
        }

        Assert.That(sim.Transitions, Is.Empty);
    }

    [TestCase(300)]
    [TestCase(1_000)]
    public void RepeatedDropoutsBelowTimeoutGhostForPacketLoss(int cleanBetweenMs)
    {
        // Each dropout alone is tolerated, but the next one arrives while the last one is still in the window
        var sim = new Scenario();
        sim.Drive(5_000);
        for (int i = 0; i < 6; i++)
        {
            sim.Drive(800, _ => false);
            sim.Drive(cleanBetweenMs);
        }

        Assert.That(sim.MaxUpdateGapMs, Is.LessThan(1_000));
        Assert.That(sim.SawUpdateTimeout, Is.False);
        Assert.That(sim.Transitions.Select(t => t.Transition), Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.PacketLoss));
    }

    [Test]
    public void LongDropoutIsTimeoutGhostAndRecovers()
    {
        var sim = new Scenario();
        sim.Drive(5_000);
        sim.Drive(5_000, _ => false); // 100 updates lost, more than MaxCountedGap
        long cleanStart = sim.Now;
        sim.Drive(10_000);

        Assert.That(sim.Transitions.Select(t => t.Transition),
            Is.EqualTo(new[] { ConnectionGhostTransition.GhostStarted, ConnectionGhostTransition.GhostEnded }));
        Assert.That(sim.Transitions[0].Cause, Is.EqualTo(ConnectionGhostCause.UpdateTimeout));
        // The resync after the long outage counts no loss (it would block recovery for a full window plus more),
        // only the update rate has to fill up again: 75 % of the window, then RecoveryStableMs
        Assert.That(sim.Transitions[1].Time, Is.GreaterThanOrEqualTo(cleanStart + 1_400 + 3_000));
        Assert.That(sim.Transitions[1].Time, Is.LessThanOrEqualTo(cleanStart + 1_500 + 3_000 + 200));
        Assert.That(sim.Tracker.GetStats(sim.Now).LossPercent, Is.EqualTo(0f));
    }

    private static bool BurstyThirtyPercent(int i)
    {
        int slot = i % 40;
        return slot is not (>= 5 and <= 12 or >= 25 and <= 28);
    }

    private sealed class Scenario
    {
        public ConnectionGhostingConfiguration Configuration { get; } = new();
        public ConnectionGhostPolicy Policy { get; }
        public PositionUpdateLossTracker Tracker { get; }
        public List<(long Time, ConnectionGhostTransition Transition, ConnectionGhostCause Cause)> Transitions { get; } = [];
        public long Now { get; private set; } = Start - SendIntervalMs;
        public long LastUpdate { get; private set; }
        public long MaxUpdateGapMs { get; private set; }
        public bool SawUpdateTimeout { get; private set; }

        private byte _sequenceId;
        private int _tick;

        public Scenario()
        {
            Policy = new ConnectionGhostPolicy(Configuration);
            Tracker = new PositionUpdateLossTracker(Configuration.PacketLossWindowMs, RateHz);
        }

        /// <param name="durationMs">How long to drive</param>
        /// <param name="delivered">Whether the update sent in the given tick of this call arrives, all of them by default</param>
        /// <param name="sends">Whether the client sends an update in the given tick of this call (with the next sequence id), every tick by default</param>
        public void Drive(int durationMs, Func<int, bool>? delivered = null, Func<int, bool>? sends = null)
        {
            for (int i = 0; i < durationMs / SendIntervalMs; i++)
            {
                Now += SendIntervalMs;
                _tick++;

                if (sends?.Invoke(i) ?? true)
                {
                    _sequenceId++;
                    if (delivered?.Invoke(i) ?? true)
                    {
                        if (LastUpdate > 0)
                            MaxUpdateGapMs = Math.Max(MaxUpdateGapMs, Now - LastUpdate);
                        Tracker.Record(_sequenceId, Now);
                        LastUpdate = Now;
                    }
                }

                if (_tick % 2 == 0)
                {
                    var transition = Policy.Evaluate(Now, LastUpdate, 50, float.PositiveInfinity, Tracker.GetStats(Now));
                    if (transition != ConnectionGhostTransition.None)
                        Transitions.Add((Now, transition, Policy.Cause));
                    if (Policy.IsGhost && Policy.Cause == ConnectionGhostCause.UpdateTimeout)
                        SawUpdateTimeout = true;
                }
            }
        }
    }
}
