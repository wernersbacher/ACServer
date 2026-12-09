using AssettoServer.Server;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

/// <summary>
/// Adversarial edge cases of <see cref="PositionUpdateLossTracker"/>: hostile or broken clients, heavy reordering,
/// floods, long outages, clock jumps and configuration extremes.
/// </summary>
public class PositionUpdateLossTrackerEdgeCaseTests
{
    private const int WindowMs = 2_000;
    private const int RateHz = 20;
    private const long T0 = 10_000;

    private static PositionUpdateLossTracker Create(int windowMs = WindowMs, int rateHz = RateHz) => new(windowMs, rateHz);

    /// <summary>Lost updates in the window, derived from the loss share and the known number of received updates.</summary>
    private static int LostCount(PositionUpdateLossStats stats, int received)
    {
        if (stats.LossPercent >= 100) return int.MaxValue;
        return (int)Math.Round(stats.LossPercent * received / (100 - stats.LossPercent));
    }

    // ---- Late packets and duplicates -------------------------------------------------------------------------------

    [Test]
    public void OldDuplicateDoesNotTakeBackARealLoss()
    {
        var tracker = Create();
        for (int i = 0; i <= 10; i++)
            tracker.Record((byte)i, T0 + 50 * i);
        tracker.Record(12, T0 + 550); // 11 lost
        tracker.Record(13, T0 + 600);

        // A network duplicate of an update that arrived long ago is not the lost 11
        tracker.Record(5, T0 + 610);
        tracker.Record(5, T0 + 620);

        Assert.That(LostCount(tracker.GetStats(T0 + 620), received: 15), Is.EqualTo(1));
    }

    [Test]
    public void LateUpdateTakesBackOnlyItsOwnGapNotANewerOne()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(2, T0 + 50); // 1 lost at T0 + 50

        byte id = 2;
        long t = T0 + 50;
        while (t < T0 + 50 + WindowMs + 200)
            tracker.Record(++id, t += 50);
        id += 2; // a new real gap
        tracker.Record(id, t += 50);
        var before = tracker.GetStats(t);
        Assert.That(before.LossPercent, Is.GreaterThan(0f));

        // 1 arrives very late: its loss already left the window, it must not cancel the new gap
        tracker.Record(1, t += 5);
        Assert.That(tracker.GetStats(t).LossPercent, Is.GreaterThan(0f));
    }

    [Test]
    public void LateUpdateFromAnUncountedResyncGapTakesNothingBack()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(2, T0 + 50); // 1 lost, counted
        tracker.Record(100, T0 + 100); // resync, 3..99 not counted
        // 50 was never counted as lost, it must not cancel the loss of 1
        tracker.Record(50, T0 + 110);

        Assert.That(LostCount(tracker.GetStats(T0 + 110), received: 4), Is.EqualTo(1));
    }

    [TestCase(1)]
    [TestCase(42)]
    [TestCase(777)]
    [TestCase(31337)]
    public void ReorderingAndLossCountExactlyTheUpdatesThatNeverArrived(int seed)
    {
        // Large window so nothing leaves it: the count must be exact
        var random = new Random(seed);
        var tracker = Create(windowMs: 10_000, rateHz: 50);
        const int sent = 200; // below 256, so the ids do not wrap

        // The first update arrives first. Some are lost, the others arrive with a random delay (reordering by up to 6 positions)
        var arrivals = new List<(double Time, byte Id)>();
        int lost = 0;
        for (int i = 0; i < sent; i++)
        {
            if (i > 0 && random.NextDouble() < 0.2)
            {
                lost++;
                continue;
            }

            arrivals.Add((i == 0 ? -1 : i * 20 + random.NextDouble() * 120, (byte)i));
        }

        arrivals.Sort((a, b) => a.Time.CompareTo(b.Time));
        long last = 0;
        foreach (var (time, id) in arrivals)
        {
            last = T0 + (long)time;
            tracker.Record(id, last);
        }

        // Lost updates after the highest id that arrived are not known as lost yet
        int sentUpToHighest = arrivals.Select(a => a.Id).Max() + 1;
        int lostUpToHighest = sentUpToHighest - arrivals.Count;
        Assert.That(LostCount(tracker.GetStats(last), arrivals.Count), Is.EqualTo(lostUpToHighest),
            $"seed {seed}: {lost} of {sent} lost in total");
    }

    [Test]
    public void ClientCannotEraseItsLossBySendingOldIdsAgain()
    {
        // Real loss of 30 %; after every update the client also resends an older id it already sent
        var tracker = Create();
        byte id = 0;
        long t = T0;
        int received = 0;
        for (int i = 0; i < 200; i++)
        {
            id++;
            t += 50;
            if (i % 10 is 2 or 5 or 8) continue;

            tracker.Record(id, t);
            received++;
            tracker.Record((byte)(id - 3), t + 1);
        }

        // Without the replays the loss would be 30 %; the replays may dilute it, but not erase it
        Assert.That(tracker.GetStats(t + 1).LossPercent, Is.GreaterThan(10f));
    }

    [Test]
    public void ReplayedOldIdsDoNotDiluteTheLossBelowTheThreshold()
    {
        var tracker = Create();
        byte id = 0;
        long t = T0;
        for (int i = 0; i < 200; i++)
        {
            id++;
            t += 50;
            if (i % 10 is 2 or 5 or 8) continue;

            tracker.Record(id, t);
            tracker.Record((byte)(id - 3), t + 1);
        }

        Assert.That(tracker.GetStats(t + 1).LossPercent, Is.GreaterThan(new ConnectionGhostingConfiguration().MaxPacketLossPercent));
    }

    [Test]
    public void ReplayedOldIdsAreIgnoredCompletely()
    {
        // 30 % loss, and after every update the client replays the last 20 ids that arrived: the stats must be exactly as
        // without the replays. (A replay of an id that was lost is indistinguishable from its late arrival and counts.)
        var plain = Create();
        var replayed = Create();
        var arrived = new List<byte>();
        byte id = 0;
        long t = T0;
        for (int i = 0; i < 80; i++)
        {
            id++;
            t += 50;
            if (i % 10 is 2 or 5 or 8) continue;
            plain.Record(id, t);
            replayed.Record(id, t);
            foreach (byte old in arrived.TakeLast(20).Reverse())
                replayed.Record(old, t);
            arrived.Add(id);
        }

        Assert.That(replayed.GetStats(t), Is.EqualTo(plain.GetStats(t)));
    }

    [Test]
    public void ClientStuckOnOneSequenceIdIsNoLowRate()
    {
        // The sequencer accepts these updates (newer client timestamp), so the tracker must count them as received
        var tracker = Create();
        for (int i = 0; i < 100; i++)
            tracker.Record(7, (uint)(1_000 + 50 * i), T0 + 50 * i);

        var stats = tracker.GetStats(T0 + 50 * 99);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void StuckSequenceIdAcrossTheClientTimestampWrapIsNoLowRate()
    {
        var tracker = Create();
        for (int i = 0; i < 100; i++)
            tracker.Record(7, unchecked(uint.MaxValue - 2_000 + (uint)(50 * i)), T0 + 50 * i);

        Assert.That(tracker.GetStats(T0 + 50 * 99).UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void SameIdWithSameOrOlderClientTimestampIsADuplicate()
    {
        var tracker = Create();
        tracker.Record(7, 1_000u, T0);
        tracker.Record(7, 1_000u, T0 + 10);
        tracker.Record(7, 999u, T0 + 20);
        tracker.Record(7, 500u, T0 + 30);

        Assert.That(tracker.GetStats(T0 + 30).UpdateRatePercent, Is.EqualTo(100f / 40).Within(1e-3f));

        // A newer timestamp still counts, and the highest timestamp follows it
        tracker.Record(7, 1_050u, T0 + 50);
        tracker.Record(7, 1_050u, T0 + 60);
        Assert.That(tracker.GetStats(T0 + 60).UpdateRatePercent, Is.EqualTo(200f / 40).Within(1e-3f));
    }

    [Test]
    public void ClientThatAdvancesItsIdAgainAfterBeingStuckCountsGapsNormally()
    {
        var tracker = Create();
        long t = T0;
        uint ts = 0;
        for (int i = 0; i < 20; i++)
            tracker.Record(7, ts += 50, t += 50);
        tracker.Record(8, ts += 50, t += 50);
        tracker.Record(10, ts += 100, t += 100); // 9 lost

        Assert.That(LostCount(tracker.GetStats(t), received: 22), Is.EqualTo(1));
    }

    [Test]
    public void ClientStuckOnOneSequenceIdShowsNoLoss()
    {
        var tracker = Create();
        for (int i = 0; i < 100; i++)
            tracker.Record(7, T0 + 50 * i);

        var stats = tracker.GetStats(T0 + 50 * 99);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
    }

    // ---- Long outages and sequence id jumps ------------------------------------------------------------------------

    [TestCase(130)]
    [TestCase(150)]
    [TestCase(200)]
    [TestCase(254)]
    public void LossAfterALongOutageIsVisibleAgain(int outageIds)
    {
        // 18 Hz, the AC default: an outage of 128..255 ids makes the next ids look older than the highest one
        const int rateHz = 18;
        const int intervalMs = 1000 / rateHz;
        var tracker = Create(rateHz: rateHz);
        byte id = 0;
        long t = T0;
        for (int i = 0; i < 40; i++)
            tracker.Record(id++, t += intervalMs);

        id = (byte)(id + outageIds);
        t += outageIds * intervalMs;

        // After the outage every fifth update is lost: 20 %
        for (int i = 0; i < 2 * rateHz * WindowMs / 1000; i++)
        {
            id++;
            t += intervalMs;
            if (i % 5 == 4) continue;
            tracker.Record(id, t);
        }

        Assert.That(tracker.GetStats(t).LossPercent, Is.EqualTo(20f).Within(3f));
    }

    [Test]
    public void ClientRestartingItsSequenceIdsWithoutPauseStaysSane()
    {
        // Highest id 200, then the client starts again at 0 and keeps sending: 0..200 look older at first
        var tracker = Create();
        long t = T0;
        for (int i = 0; i <= 200; i++)
            tracker.Record((byte)i, t += 50);
        for (int i = 0; i < 400; i++)
        {
            tracker.Record((byte)i, t += 50);
            var stats = tracker.GetStats(t);
            Assert.That(stats.LossPercent, Is.InRange(0f, 100f));
            Assert.That(stats.UpdateRatePercent, Is.InRange(0f, 100f));
        }

        var end = tracker.GetStats(t);
        Assert.That(end.LossPercent, Is.EqualTo(0f));
        Assert.That(end.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void RestartToLowerIdsWithoutPauseResyncsAndCountsLossAgain()
    {
        var tracker = Create();
        long t = T0;
        for (int i = 0; i <= 50; i++)
            tracker.Record((byte)i, t += 50);

        // Restart at 0: 0..6 look older and are ignored, 7 is the MaxConsecutiveLate-th in a row and resyncs
        for (int i = 0; i < 40; i++)
            tracker.Record((byte)i, t += 50);
        tracker.Record(41, t += 50); // 40 lost

        long now = t;
        int received = 40 - (PositionUpdateLossTracker.MaxConsecutiveLate - 1) + 1;
        Assert.That(LostCount(tracker.GetStats(now), received), Is.EqualTo(1));
    }

    [Test]
    public void ReplaysCannotForceAResync()
    {
        // A burst of old, non-consecutive ids (far more than MaxConsecutiveLate) must not move the highest id back
        var tracker = Create();
        long t = T0;
        for (int i = 0; i <= 100; i++)
            tracker.Record((byte)i, t += 50);
        for (int k = 0; k < 50; k++)
            tracker.Record((byte)(90 - (k * 7) % 40), t);
        tracker.Record(101, t += 50);

        Assert.That(tracker.GetStats(t).LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void SingleSequenceJumpLeavesTheWindowCompletely()
    {
        for (int jump = 1; jump <= 255; jump++)
        {
            var tracker = Create();
            byte id = 0;
            long t = T0;
            for (int i = 0; i < 60; i++)
                tracker.Record(id++, t += 50);
            id = (byte)(id + jump);
            for (int i = 0; i < 100; i++)
                tracker.Record(id++, t += 50);

            var stats = tracker.GetStats(t);
            Assert.That(stats.LossPercent, Is.EqualTo(0f), $"jump {jump}");
            Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f), $"jump {jump}");
        }
    }

    // ---- Floods ----------------------------------------------------------------------------------------------------

    [Test]
    public void FloodOfUpdatesKeepsMemoryBoundedByTheWindow()
    {
        var tracker = Create();
        byte id = 0;
        // 10 distinct updates per millisecond for 5 s: 50 000 updates, 25 times the window
        for (long t = T0; t < T0 + 5_000; t++)
            for (int k = 0; k < 10; k++)
                tracker.Record(++id, t);

        Assert.That(tracker.Capacity, Is.LessThanOrEqualTo(2 * (WindowMs + 1) + 64));
        var stats = tracker.GetStats(T0 + 4_999);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f));
    }

    [Test]
    public void FloodOfLateUpdatesKeepsMemoryBounded()
    {
        var tracker = Create();
        byte id = 0;
        for (long t = T0; t < T0 + 5_000; t++)
        {
            tracker.Record(++id, t);
            for (int k = 0; k < 10; k++)
                tracker.Record((byte)(id - 1 - k), t);
        }

        Assert.That(tracker.Capacity, Is.LessThanOrEqualTo(2 * (WindowMs + 1) + 64));
    }

    [Test]
    public void FloodWithRealLossStillShowsTheLoss()
    {
        // Ten times the expected rate does not dilute a 30 % loss
        var tracker = Create();
        byte id = 0;
        long t = T0;
        for (int i = 0; i < 2_000; i++)
        {
            id++;
            if (i % 10 is 1 or 4 or 7) continue;
            tracker.Record(id, t += 5);
        }

        var stats = tracker.GetStats(t);
        Assert.That(stats.LossPercent, Is.EqualTo(30f).Within(1f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f));
    }

    // ---- Time ------------------------------------------------------------------------------------------------------

    [Test]
    public void ServerTimeJumpingForwardHoursForgetsTheOldWindow()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(30, T0 + 50); // 29 lost

        long later = T0 + 5L * 3_600_000;
        for (int i = 0; i < 40; i++)
            tracker.Record((byte)(31 + i), later + 50 * i);

        var stats = tracker.GetStats(later + 50 * 39);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void StatsQueriedForAnEarlierTimeDoNotBreakLaterStats()
    {
        var tracker = Create();
        for (int i = 0; i < 100; i++)
            tracker.Record((byte)i, T0 + 50 * i);

        var past = tracker.GetStats(T0 - 1_000_000);
        Assert.That(past.IsValid, Is.False);
        Assert.That(past.LossPercent, Is.InRange(0f, 100f));
        Assert.That(past.UpdateRatePercent, Is.InRange(0f, 100f));

        var now = tracker.GetStats(T0 + 50 * 99);
        Assert.That(now.LossPercent, Is.EqualTo(0f));
        Assert.That(now.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void ValidityAtTheExactWindowBoundary()
    {
        var tracker = Create();
        tracker.Record(0, 0);
        Assert.That(tracker.GetStats(WindowMs - 1).IsValid, Is.False);
        Assert.That(tracker.GetStats(WindowMs).IsValid, Is.True);
    }

    [Test]
    public void NegativeAndHugeServerTimesWork()
    {
        foreach (long start in new[] { -5_000_000L, 0L, long.MaxValue / 4 })
        {
            var tracker = Create();
            for (int i = 0; i < 100; i++)
                tracker.Record((byte)i, start + 50 * i);
            var stats = tracker.GetStats(start + 50 * 99);
            Assert.That(stats.IsValid, Is.True, $"start {start}");
            Assert.That(stats.LossPercent, Is.EqualTo(0f), $"start {start}");
            Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f), $"start {start}");
        }
    }

    [TestCase(11)]
    [TestCase(23)]
    [TestCase(4711)]
    public void RandomHostileInputKeepsStatsInRangeAndRecoversAfterAQuietWindow(int seed)
    {
        var random = new Random(seed);
        var tracker = Create();
        long t = T0;
        for (int i = 0; i < 20_000; i++)
        {
            int op = random.Next(100);
            if (op < 2)
                t -= random.Next(0, 5_000); // clock going backwards (must never happen, must not break anything)
            else if (op < 3)
                t += random.Next(0, 100_000);
            else
                t += random.Next(0, 30);

            if (op % 7 == 0)
                tracker.GetStats(t + random.Next(-3_000, 3_000));
            else if (op == 50)
                tracker.Reset();
            else
                tracker.Record((byte)random.Next(256), t);

            var stats = tracker.GetStats(t);
            Assert.That(stats.LossPercent, Is.InRange(0f, 100f), $"seed {seed} step {i}");
            Assert.That(stats.UpdateRatePercent, Is.InRange(0f, 100f), $"seed {seed} step {i}");
        }

        // Then a clean client: once the window is past the chaos the stats are exact again
        t += 10_000;
        byte id = (byte)random.Next(256);
        for (int i = 0; i < 100; i++)
            tracker.Record(id++, t += 50);

        var clean = tracker.GetStats(t);
        Assert.That(clean.IsValid, Is.True);
        Assert.That(clean.LossPercent, Is.EqualTo(0f));
        Assert.That(clean.UpdateRatePercent, Is.EqualTo(100f).Within(1e-3f));
    }

    [Test]
    public void ResetThenImmediateStatsAreEmptyAndInvalid()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(20, T0 + 50);
        tracker.Reset();

        var stats = tracker.GetStats(T0 + 60);
        Assert.That(stats.IsValid, Is.False);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(0f));
    }

    [Test]
    public void ResetForgetsWhichIdsWereLost()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(5, T0 + 50); // 1..4 lost
        tracker.Reset();

        // New player: 10, 11, 12, then a gap at 14, then 3 (from the old player's range, behind the first record)
        tracker.Record(10, T0 + 100);
        tracker.Record(11, T0 + 150);
        tracker.Record(12, T0 + 200);
        tracker.Record(14, T0 + 250);
        tracker.Record(3, T0 + 260);

        Assert.That(LostCount(tracker.GetStats(T0 + 260), received: 5), Is.EqualTo(1));
    }

    // ---- Configuration extremes the validator permits --------------------------------------------------------------

    [TestCase(500, 1)]
    [TestCase(500, 255)]
    [TestCase(10_000, 1)]
    [TestCase(10_000, 255)]
    public void ExtremeWindowAndRateWorkForACleanClient(int windowMs, int rateHz)
    {
        var tracker = Create(windowMs, rateHz);
        double interval = 1000.0 / rateHz;
        long last = 0;
        int count = (int)(3 * windowMs / interval) + 2;
        for (int i = 0; i < count; i++)
            tracker.Record((byte)i, last = T0 + (long)(i * interval));

        var stats = tracker.GetStats(last);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.InRange(0f, 100f));
        Assert.That(tracker.Capacity, Is.LessThanOrEqualTo(4 * (windowMs + 1)));
    }

    [TestCase(500, 20)]
    [TestCase(1_000, 10)]
    [TestCase(2_000, 5)]
    public void PerfectClientAtTheValidatorBoundaryNeverShowsALowRate(int windowMs, int rateHz)
    {
        // Exactly 10 expected updates per window, the least the validator permits; arrivals jitter by up to 20 ms
        Assert.That(rateHz * windowMs / 1000, Is.EqualTo(10));
        var random = new Random(windowMs);
        var tracker = Create(windowMs, rateHz);
        int intervalMs = 1000 / rateHz;
        long nextSend = T0;
        long nextArrival = long.MaxValue;
        long lastArrival = T0;
        byte id = 0;
        for (long t = T0; t < T0 + 30_000; t++)
        {
            if (t == nextSend)
            {
                nextArrival = lastArrival = Math.Max(lastArrival, nextSend + random.Next(0, 21));
                nextSend += intervalMs;
            }

            if (t == nextArrival)
            {
                tracker.Record(id++, t);
                nextArrival = long.MaxValue;
            }

            var stats = tracker.GetStats(t);
            if (!stats.IsValid) continue;
            Assert.That(stats.UpdateRatePercent, Is.GreaterThanOrEqualTo(new ConnectionGhostingConfiguration().MinUpdateRatePercent), $"at {t - T0}");
            Assert.That(stats.LossPercent, Is.EqualTo(0f));
        }
    }

    [TestCase(20, 150, 2)] // at 20 Hz 100 ids in 150 ms are a jump, not 99 lost updates
    [TestCase(100, 700, 69)]
    [TestCase(100, 990, 98)]
    [TestCase(100, 999, 99)]
    [TestCase(255, 600, 152)]
    public void LargeGapBelowAnOutageCountsTheLossEstimatedFromTime(int rateHz, int elapsedMs, int expectedLost)
    {
        var tracker = Create(rateHz: rateHz);
        tracker.Record(0, T0);
        tracker.Record(100, T0 + elapsedMs);

        Assert.That(LostCount(tracker.GetStats(T0 + elapsedMs), received: 2), Is.EqualTo(expectedLost));
    }

    [TestCase(1_000)]
    [TestCase(5_000)]
    public void LargeGapAfterAnOutageCountsNoLoss(int elapsedMs)
    {
        // Outages are the timeout's job; counting them would only block the recovery for a window
        var tracker = Create(rateHz: 100);
        tracker.Record(0, T0);
        tracker.Record(100, T0 + elapsedMs);

        Assert.That(tracker.GetStats(T0 + elapsedMs).LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void LateUpdateFromAnEstimatedGapIsIgnored()
    {
        // The ids of an estimated gap are not individually known as lost: their late arrival changes nothing
        var tracker = Create(rateHz: 100);
        tracker.Record(0, T0);
        tracker.Record(100, T0 + 700);
        var before = tracker.GetStats(T0 + 700);
        tracker.Record(50, T0 + 705);

        Assert.That(tracker.GetStats(T0 + 705), Is.EqualTo(before));
    }

    [Test]
    public void LongerDropoutsAtAHighRateCountAtLeastAsMuchLossAsShorterOnes()
    {
        static float LossWithDropouts(int dropoutMs)
        {
            const int rateHz = 100;
            var tracker = new PositionUpdateLossTracker(WindowMs, rateHz);
            byte id = 0;
            long t = T0;
            for (int i = 0; i < 1_000; i++)
            {
                id++;
                t += 10;
                if (i % 200 < dropoutMs / 10) continue;
                tracker.Record(id, t);
            }

            return tracker.GetStats(t).LossPercent;
        }

        Assert.That(LossWithDropouts(700), Is.GreaterThanOrEqualTo(LossWithDropouts(600)));
    }
}

internal static class PositionUpdateLossTrackerTestExtensions
{
    /// <summary>
    /// Records an update without client timestamp information (always 0): an update with the same id as the highest one
    /// is then a duplicate, like before the timestamp was passed.
    /// </summary>
    public static void Record(this PositionUpdateLossTracker tracker, byte sequenceId, long serverTime)
        => tracker.Record(sequenceId, 0u, serverTime);
}
