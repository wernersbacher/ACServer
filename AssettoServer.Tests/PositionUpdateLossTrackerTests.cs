using AssettoServer.Server;

namespace AssettoServer.Tests;

public class PositionUpdateLossTrackerTests
{
    private const int WindowMs = 2_000;
    private const int RateHz = 20;
    private const long T0 = 10_000;

    // 2000 ms at 20 Hz: 40 updates expected per window
    private const float ExpectedPerWindow = RateHz * WindowMs / 1000f;

    private static PositionUpdateLossTracker Create(int windowMs = WindowMs, int rateHz = RateHz) => new(windowMs, rateHz);

    private static float Loss(int lost, int received) => lost / (float)(lost + received) * 100;

    private static float Rate(int received, float expected = ExpectedPerWindow) => received / expected * 100;

    [Test]
    public void NothingRecordedIsInvalidWithoutLoss()
    {
        var tracker = Create();

        var stats = tracker.GetStats(T0);

        Assert.That(stats.IsValid, Is.False);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(0f));
    }

    [Test]
    public void FirstRecordCountsOneReceivedAndNoLoss()
    {
        var tracker = Create();
        tracker.Record(200, T0);

        var stats = tracker.GetStats(T0);

        Assert.That(stats.IsValid, Is.False);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(1)).Within(1e-4f));
    }

    [Test]
    public void FirstRecordWithAnyIdIsNoGap()
    {
        var tracker = Create();
        tracker.Record(100, T0);
        tracker.Record(101, T0 + 50);

        Assert.That(tracker.GetStats(T0 + 50).LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void ContiguousIdsAtFullRateHaveNoLossAndFullRate()
    {
        var tracker = Create();
        for (int i = 0; i < 100; i++)
            tracker.Record((byte)i, T0 + 50 * i);

        // Window (T0 + 2950, T0 + 4950] holds the updates 60..99, exactly 40
        var stats = tracker.GetStats(T0 + 50 * 99);

        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(100f).Within(1e-4f));
    }

    [Test]
    public void SingleGapCountsMissingIdsAsLost()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(5, T0 + 50);

        // 1..4 missing: 4 lost, 2 received
        Assert.That(tracker.GetStats(T0 + 50).LossPercent, Is.EqualTo(Loss(4, 2)).Within(1e-3f));
    }

    [Test]
    public void SeveralGapsAddUp()
    {
        var tracker = Create();
        long t = T0;
        foreach (byte id in new byte[] { 0, 1, 2, 3, 6, 7, 10 })
            tracker.Record(id, t += 50);

        // 4, 5, 8, 9 missing: 4 lost, 7 received
        var stats = tracker.GetStats(t);
        Assert.That(stats.LossPercent, Is.EqualTo(Loss(4, 7)).Within(1e-3f));
        Assert.That(stats.LossPercent, Is.EqualTo(36.3636f).Within(1e-3f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(7)).Within(1e-4f));
    }

    [Test]
    public void EveryOtherIdMissingIsFiftyPercentLoss()
    {
        var tracker = Create();
        for (int i = 0; i < 40; i++)
            tracker.Record((byte)(i * 2), T0 + 100 * i);

        // Window (T0 + 1900, T0 + 3900] holds the updates 20..39, each with one lost id before it
        var stats = tracker.GetStats(T0 + 100 * 39);
        Assert.That(stats.LossPercent, Is.EqualTo(50f).Within(1e-3f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(20)).Within(1e-4f));
    }

    [Test]
    public void DuplicateIsIgnoredCompletely()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(1, T0 + 50);
        tracker.Record(1, T0 + 60);
        tracker.Record(1, T0 + 70);
        tracker.Record(2, T0 + 100);

        var stats = tracker.GetStats(T0 + 100);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(3)).Within(1e-4f));
    }

    [Test]
    public void DuplicateAfterGapAddsNoFurtherLoss()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(3, T0 + 50);
        tracker.Record(3, T0 + 100);

        var stats = tracker.GetStats(T0 + 100);
        Assert.That(stats.LossPercent, Is.EqualTo(Loss(2, 2)).Within(1e-3f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(2)).Within(1e-4f));
    }

    [Test]
    public void DuplicateOfFirstRecordIsIgnored()
    {
        var tracker = Create();
        tracker.Record(7, T0);
        tracker.Record(7, T0 + 10);

        var stats = tracker.GetStats(T0 + 10);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(1)).Within(1e-4f));
    }

    [Test]
    public void WraparoundIsContiguous()
    {
        var tracker = Create();
        tracker.Record(253, T0);
        tracker.Record(254, T0 + 50);
        tracker.Record(255, T0 + 100);
        tracker.Record(0, T0 + 150);
        tracker.Record(1, T0 + 200);

        var stats = tracker.GetStats(T0 + 200);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(5)).Within(1e-4f));
    }

    [Test]
    public void GapAcrossWraparoundIsCounted()
    {
        var tracker = Create();
        tracker.Record(254, T0);
        tracker.Record(2, T0 + 50);

        // 255, 0, 1 missing
        Assert.That(tracker.GetStats(T0 + 50).LossPercent, Is.EqualTo(Loss(3, 2)).Within(1e-3f));
    }

    [Test]
    public void ManyLapsOfTheSequenceIdWithoutGapsHaveNoLoss()
    {
        var tracker = Create(windowMs: 60_000);
        for (int i = 0; i < 1_000; i++)
            tracker.Record((byte)i, T0 + 50 * i);

        Assert.That(tracker.GetStats(T0 + 50 * 999).LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void GapOfExactlyMaxCountedGapIsCounted()
    {
        Assert.That(PositionUpdateLossTracker.MaxCountedGap, Is.EqualTo(64));

        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(65, T0 + 50);

        Assert.That(tracker.GetStats(T0 + 50).LossPercent, Is.EqualTo(Loss(64, 2)).Within(1e-3f));
    }

    [Test]
    public void GapAboveMaxCountedGapCountsNoLossButTheUpdate()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(66, T0 + 50);

        var stats = tracker.GetStats(T0 + 50);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(2)).Within(1e-4f));
    }

    [Test]
    public void GapAboveMaxCountedGapStillResyncsTheHighestId()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(100, T0 + 50);
        tracker.Record(101, T0 + 100);
        tracker.Record(103, T0 + 150);

        // Only 102 is lost, the 99 ids of the resync do not count
        var stats = tracker.GetStats(T0 + 150);
        Assert.That(stats.LossPercent, Is.EqualTo(Loss(1, 4)).Within(1e-3f));
    }

    [Test]
    public void LargestNewerDiffIsResyncWithoutLoss()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(127, T0 + 50);
        tracker.Record(128, T0 + 100);

        var stats = tracker.GetStats(T0 + 100);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(3)).Within(1e-4f));
    }

    [Test]
    public void DiffOf128IsOlderAndKeepsTheHighestId()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(128, T0 + 50);
        // 128 was never counted as lost (it is from before the first update), so it is ignored completely:
        // neither received nor lost. Older ids that were not missing must not dilute the loss.
        // Still contiguous to 0, as 128 did not become the highest id
        tracker.Record(1, T0 + 100);

        var stats = tracker.GetStats(T0 + 100);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(2)).Within(1e-4f));
    }

    [Test]
    public void LatePacketTakesOneLostBack()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(1, T0 + 50);
        tracker.Record(2, T0 + 100);
        tracker.Record(5, T0 + 150);
        Assert.That(tracker.GetStats(T0 + 150).LossPercent, Is.EqualTo(Loss(2, 4)).Within(1e-3f));

        tracker.Record(3, T0 + 160);
        Assert.That(tracker.GetStats(T0 + 160).LossPercent, Is.EqualTo(Loss(1, 5)).Within(1e-3f));

        tracker.Record(4, T0 + 170);
        var stats = tracker.GetStats(T0 + 170);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(6)).Within(1e-4f));
    }

    [Test]
    public void LatePacketKeepsTheHighestId()
    {
        var tracker = Create();
        tracker.Record(10, T0);
        tracker.Record(12, T0 + 50);
        tracker.Record(11, T0 + 60);
        tracker.Record(13, T0 + 100);

        // 11 arrived late: no loss left, and 13 follows 12 without a gap
        var stats = tracker.GetStats(T0 + 100);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(4)).Within(1e-4f));
    }

    [Test]
    public void LatePacketWithoutLossInWindowDoesNotGoBelowZero()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(1, T0 + 50);
        tracker.Record(2, T0 + 100);
        // Older ids although nothing was lost: a duplicate and an id from before the first update. Neither was counted
        // as lost, so both are ignored completely (neither received nor lost), otherwise replays would dilute the loss.
        tracker.Record(1, T0 + 150);
        tracker.Record(250, T0 + 200);

        var stats = tracker.GetStats(T0 + 200);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(3)).Within(1e-4f));

        // A later gap still counts in full, nothing negative was banked
        tracker.Record(4, T0 + 250);
        var after = tracker.GetStats(T0 + 250);
        Assert.That(after.LossPercent, Is.EqualTo(Loss(1, 4)).Within(1e-3f));
    }

    [Test]
    public void MoreLatePacketsThanLostDoNotGoBelowZero()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(2, T0 + 50);
        tracker.Record(1, T0 + 60);
        // Duplicates of the late update: it already took its loss back, the copies are ignored completely
        tracker.Record(1, T0 + 70);
        tracker.Record(1, T0 + 80);

        Assert.That(tracker.GetStats(T0 + 80).LossPercent, Is.EqualTo(0f));

        tracker.Record(4, T0 + 100);
        Assert.That(tracker.GetStats(T0 + 100).LossPercent, Is.EqualTo(Loss(1, 4)).Within(1e-3f));
    }

    [Test]
    public void LatePacketDoesNotTakeBackLossThatLeftTheWindow()
    {
        var tracker = Create();
        tracker.Record(0, T0);
        tracker.Record(3, T0 + 50); // 1 and 2 lost at T0 + 50

        // Contiguous updates until the lost sample is out of the window
        byte id = 3;
        long t = T0 + 50;
        while (t < T0 + 50 + WindowMs + 500)
            tracker.Record(++id, t += 50);
        Assert.That(tracker.GetStats(t).LossPercent, Is.EqualTo(0f));

        tracker.Record(2, t += 10); // very late
        Assert.That(tracker.GetStats(t).LossPercent, Is.EqualTo(0f));

        // A new single gap counts exactly one, the late packet did not bank a negative loss
        id += 2;
        tracker.Record(id, t += 50);
        // Window (T0 + 610, T0 + 2610]: 39 contiguous updates T0 + 650 .. T0 + 2550, the late one and the new one
        Assert.That(t, Is.EqualTo(T0 + 2_610));
        Assert.That(tracker.GetStats(t).LossPercent, Is.EqualTo(Loss(1, 41)).Within(1e-3f));
    }

    [Test]
    public void LatePacketTakesBackTheMostRecentLoss()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(3, 1_100); // 2 lost at 1100
        tracker.Record(5, 2_500); // 1 lost at 2500
        tracker.Record(4, 2_600); // late, takes back the loss at 2500

        // 4 received, 2 + 1 - 1 lost
        Assert.That(tracker.GetStats(2_600).LossPercent, Is.EqualTo(Loss(2, 4)).Within(1e-3f));

        // Window (1200, 3200]: the loss at 1100 left, the one at 2500 was taken back
        var stats = tracker.GetStats(3_200);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(2)).Within(1e-4f));
    }

    [Test]
    public void LatePacketSkipsSamplesWithoutLoss()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(3, 1_100); // 2 lost at 1100
        tracker.Record(4, 1_200);
        tracker.Record(5, 1_300);
        tracker.Record(2, 1_400); // late, the most recent sample with loss is the one at 1100

        Assert.That(tracker.GetStats(1_400).LossPercent, Is.EqualTo(Loss(1, 5)).Within(1e-3f));

        // The remaining loss leaves the window together with the sample at 1100
        Assert.That(tracker.GetStats(3_100).LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void SampleAtWindowStartIsOutsideAndOneLaterIsInside()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);

        Assert.That(tracker.GetStats(2_999).UpdateRatePercent, Is.EqualTo(Rate(1)).Within(1e-4f));
        var atBoundary = tracker.GetStats(3_000);
        Assert.That(atBoundary.UpdateRatePercent, Is.EqualTo(0f));
        Assert.That(atBoundary.LossPercent, Is.EqualTo(0f));
    }

    [Test]
    public void LossLeavesTheWindowExactlyAtTheBoundary()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(3, 1_001); // 2 lost at 1001
        tracker.Record(4, 2_000);

        Assert.That(tracker.GetStats(3_000).LossPercent, Is.EqualTo(Loss(2, 2)).Within(1e-3f));

        var stats = tracker.GetStats(3_001);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(1)).Within(1e-4f));
    }

    [Test]
    public void EmptyWindowAfterSilenceHasNoLossAndNoRate()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(10, 1_050);

        var stats = tracker.GetStats(10_000);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(0f));
    }

    [Test]
    public void StatsBecomeValidOnlyAfterOneWindowSinceTheFirstRecord()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);

        Assert.That(tracker.GetStats(1_000).IsValid, Is.False);
        Assert.That(tracker.GetStats(2_999).IsValid, Is.False);
        Assert.That(tracker.GetStats(3_000).IsValid, Is.True);
        Assert.That(tracker.GetStats(50_000).IsValid, Is.True);
    }

    [Test]
    public void ValidityCountsFromTheFirstRecordNotTheLatest()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        for (int i = 1; i < 40; i++)
            tracker.Record((byte)i, 1_000 + 50 * i);

        Assert.That(tracker.GetStats(2_999).IsValid, Is.False);
        Assert.That(tracker.GetStats(3_000).IsValid, Is.True);
    }

    [Test]
    public void InvalidStatsStillCarryComputedValues()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(2, 1_050);

        var stats = tracker.GetStats(1_050);
        Assert.That(stats.IsValid, Is.False);
        Assert.That(stats.LossPercent, Is.EqualTo(Loss(1, 2)).Within(1e-3f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(2)).Within(1e-4f));
    }

    [TestCase(1_000, 10, 5, 50f)]
    [TestCase(1_000, 10, 10, 100f)]
    [TestCase(2_000, 20, 10, 25f)]
    [TestCase(2_000, 18, 9, 25f)]
    [TestCase(500, 20, 3, 30f)]
    public void UpdateRatePercentIsReceivedShareOfExpected(int windowMs, int rateHz, int received, float expected)
    {
        var tracker = Create(windowMs, rateHz);
        for (int i = 0; i < received; i++)
            tracker.Record((byte)i, T0 + i);

        Assert.That(tracker.GetStats(T0 + received - 1).UpdateRatePercent, Is.EqualTo(expected).Within(1e-3f));
    }

    [Test]
    public void UpdateRatePercentIsClampedTo100()
    {
        var tracker = Create(1_000, 10);
        for (int i = 0; i < 25; i++)
            tracker.Record((byte)i, T0 + 10 * i);

        Assert.That(tracker.GetStats(T0 + 240).UpdateRatePercent, Is.EqualTo(100f));
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(-20)]
    public void NonPositiveExpectedRateMeansFullRate(int rateHz)
    {
        var tracker = Create(WindowMs, rateHz);
        Assert.That(tracker.GetStats(T0).UpdateRatePercent, Is.EqualTo(100f));

        tracker.Record(0, T0);
        tracker.Record(1, T0 + 50);
        Assert.That(tracker.GetStats(T0 + 50).UpdateRatePercent, Is.EqualTo(100f));
    }

    [Test]
    public void ResetForgetsEverything()
    {
        var tracker = Create();
        for (int i = 0; i < 60; i++)
            tracker.Record((byte)(i * 3), T0 + 50 * i);
        Assert.That(tracker.GetStats(T0 + 50 * 59).IsValid, Is.True);
        Assert.That(tracker.GetStats(T0 + 50 * 59).LossPercent, Is.GreaterThan(0f));

        tracker.Reset();

        var stats = tracker.GetStats(T0 + 50 * 59);
        Assert.That(stats.IsValid, Is.False);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(0f));
    }

    [Test]
    public void FirstRecordAfterResetIsNoGapAndRestartsValidity()
    {
        var tracker = Create();
        tracker.Record(0, 1_000);
        tracker.Record(1, 1_050);
        tracker.Reset();

        // Far away from the old highest id, but the first record after a reset
        tracker.Record(30, 5_000);
        tracker.Record(31, 5_050);

        Assert.That(tracker.GetStats(6_999).IsValid, Is.False);
        var stats = tracker.GetStats(7_000);
        Assert.That(stats.IsValid, Is.True);
        Assert.That(stats.LossPercent, Is.EqualTo(0f));
        Assert.That(stats.UpdateRatePercent, Is.EqualTo(Rate(1)).Within(1e-4f));
    }

    [Test]
    public void ConcurrentRecordAndGetStatsStaySane()
    {
        var tracker = Create();
        long latest = T0;
        const int count = 200_000;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var done = new ManualResetEventSlim();

        var writer = new Thread(() =>
        {
            try
            {
                for (int i = 0; i < count; i++)
                {
                    long t = T0 + i;
                    tracker.Record((byte)i, t);
                    Volatile.Write(ref latest, t);
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e.ToString());
            }
            finally
            {
                done.Set();
            }
        });

        var reader = new Thread(() =>
        {
            try
            {
                while (!done.IsSet)
                {
                    var stats = tracker.GetStats(Volatile.Read(ref latest));
                    if (float.IsNaN(stats.LossPercent) || stats.LossPercent < 0 || stats.LossPercent > 100)
                        failures.Enqueue($"loss {stats.LossPercent}");
                    if (float.IsNaN(stats.UpdateRatePercent) || stats.UpdateRatePercent < 0 || stats.UpdateRatePercent > 100)
                        failures.Enqueue($"rate {stats.UpdateRatePercent}");
                    // Contiguous ids only
                    if (stats.LossPercent != 0)
                        failures.Enqueue($"unexpected loss {stats.LossPercent}");
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e.ToString());
            }
        });

        writer.Start();
        reader.Start();
        Assert.That(writer.Join(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(reader.Join(TimeSpan.FromSeconds(30)), Is.True);

        Assert.That(failures, Is.Empty);
        var final = tracker.GetStats(T0 + count - 1);
        Assert.That(final.IsValid, Is.True);
        Assert.That(final.LossPercent, Is.EqualTo(0f));
        Assert.That(final.UpdateRatePercent, Is.EqualTo(100f));
    }
}
