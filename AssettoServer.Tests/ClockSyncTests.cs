using AssettoServer.Server;

namespace AssettoServer.Tests;

public class ClockSyncTests
{
    private const int TrueOffset = 123_456;

    /// <summary>
    /// Simulates a ping sent at server time <paramref name="sendTime"/> that reaches the client after
    /// <paramref name="forwardDelay"/> and comes back after <paramref name="returnDelay"/>.
    /// </summary>
    private static bool PongAsym(ClockSync sync, long sendTime, int forwardDelay, int returnDelay, int offset = TrueOffset)
    {
        uint clientTime = unchecked((uint)(sendTime + forwardDelay - offset));
        return sync.AddSample(sendTime + forwardDelay + returnDelay, unchecked((uint)sendTime), clientTime);
    }

    private static bool Pong(ClockSync sync, long sendTime, int rtt, int offset = TrueOffset)
        => PongAsym(sync, sendTime, rtt / 2, rtt - rtt / 2, offset);

    [Test]
    public void NewInstanceHasNoEstimate()
    {
        var sync = new ClockSync();

        Assert.That(sync.HasEstimate, Is.False);
        Assert.That(sync.Offset, Is.Zero);
        Assert.That(sync.Ping, Is.Zero);
        Assert.That(sync.WindowSize, Is.EqualTo(ClockSync.DefaultWindowSize));
        Assert.That(sync.MaxSlewMs, Is.EqualTo(ClockSync.DefaultMaxSlewMs));
    }

    [Test]
    public void FirstSampleSetsOffsetAndPingDirectly()
    {
        var sync = new ClockSync(16, 4);

        Assert.That(Pong(sync, 10_000, 80), Is.True);

        Assert.That(sync.HasEstimate, Is.True);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.EqualTo(80));
        Assert.That(sync.RoundTripTimeMs, Is.EqualTo(80));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(37)]
    [TestCase(80)]
    [TestCase(999)]
    public void FirstSampleMatchesLegacyFormula(int rtt)
    {
        var sync = new ClockSync();
        const long now = 50_000;
        const int clientTime = 7_777;

        sync.AddSample(now, (uint)(now - rtt), clientTime);

        int legacyPing = (ushort)(now - (now - rtt));
        int legacyOffset = (int)now - (legacyPing / 2 + clientTime);
        Assert.That(sync.Offset, Is.EqualTo(legacyOffset));
        Assert.That(sync.Ping, Is.EqualTo(legacyPing));
    }

    [Test]
    public void ConstantSymmetricLatencyGivesExactOffset()
    {
        var sync = new ClockSync();

        for (int i = 0; i < 50; i++)
            Assert.That(Pong(sync, 1_000 + i * 1000L, 60), Is.True);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.EqualTo(60));
        Assert.That(sync.AcceptedSamples, Is.EqualTo(50));
    }

    [Test]
    public void SingleJitterSpikeDoesNotMoveOffsetOrPing()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 10; i++)
            Pong(sync, 1_000 + i * 1000L, 50);

        // Spike delays only the return path by 90 ms; the raw sample would be 45 ms off
        PongAsym(sync, 11_000, 25, 25 + 90);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.EqualTo(50));
    }

    [Test]
    public void RepeatedJitterSpikesDoNotMoveOffset()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 100; i++)
        {
            int extra = i % 3 == 1 ? 120 : 0;
            PongAsym(sync, 1_000 + i * 1000L, 20, 20 + extra);
            Assert.That(sync.Offset, Is.EqualTo(TrueOffset), $"sample {i}");
        }
    }

    [Test]
    public void ForwardPathSpikeDoesNotMoveOffset()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 10; i++)
            Pong(sync, 1_000 + i * 1000L, 30);

        PongAsym(sync, 11_000, 15 + 200, 15);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void PingIsMedianAndIgnoresOutliers()
    {
        var sync = new ClockSync(5, 4);
        int[] rtts = [40, 42, 400, 41, 43];
        for (int i = 0; i < rtts.Length; i++)
            Pong(sync, 1_000 + i * 1000L, rtts[i]);

        Assert.That(sync.Ping, Is.EqualTo(42));
    }

    [Test]
    public void PingMedianOfEvenSampleCountIsMeanOfMiddleValues()
    {
        var sync = new ClockSync(4, 4);
        int[] rtts = [40, 50, 60, 1000];
        for (int i = 0; i < rtts.Length; i++)
            Pong(sync, 1_000 + i * 1000L, rtts[i]);

        Assert.That(sync.Ping, Is.EqualTo(55));
    }

    [Test]
    public void PingFollowsPersistentLatencyChangeWithinWindow()
    {
        var sync = new ClockSync(8, 4);
        long t = 1_000;
        for (int i = 0; i < 8; i++, t += 1000)
            Pong(sync, t, 30);
        for (int i = 0; i < 8; i++, t += 1000)
            Pong(sync, t, 150);

        Assert.That(sync.Ping, Is.EqualTo(150));
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void ConstantHighLatencyWithJitterGivesStableOffset()
    {
        var sync = new ClockSync();
        var random = new Random(1234);
        int? previous = null;
        for (int i = 0; i < 500; i++)
        {
            int forward = 150 + random.Next(0, 60);
            int back = 150 + random.Next(0, 60);
            Assert.That(PongAsym(sync, 1_000 + i * 1000L, forward, back), Is.True);

            Assert.That(Math.Abs(sync.Offset - TrueOffset), Is.LessThanOrEqualTo(30), $"sample {i}");
            if (previous is { } p)
                Assert.That(Math.Abs(sync.Offset - p), Is.LessThanOrEqualTo(sync.MaxSlewMs), $"sample {i}");
            previous = sync.Offset;
        }

        Assert.That(sync.Ping, Is.InRange(300, 420));
    }

    [Test]
    public void RandomQueueingDelaysNeverChangeOffsetFasterThanSlewLimit()
    {
        var random = new Random(42);
        var sync = new ClockSync(16, 4);
        int previous = 0;
        for (int i = 0; i < 2000; i++)
        {
            // Exponential-ish queueing on top of a 20 ms base path in each direction
            int forward = 20 + (int)(-Math.Log(1 - random.NextDouble()) * 15);
            int back = 20 + (int)(-Math.Log(1 - random.NextDouble()) * 15);
            PongAsym(sync, 1_000 + i * 200L, forward, back);

            if (i > 0)
                Assert.That(Math.Abs(sync.Offset - previous), Is.LessThanOrEqualTo(4), $"sample {i}");
            Assert.That(Math.Abs(sync.Offset - TrueOffset), Is.LessThanOrEqualTo(25), $"sample {i}");
            previous = sync.Offset;
        }
    }

    [Test]
    public void SmallOffsetChangeIsSlewedAtMaxRate()
    {
        var sync = new ClockSync(1, 4);
        Pong(sync, 1_000, 40);

        var offsets = new List<int>();
        for (int i = 1; i <= 6; i++)
        {
            Pong(sync, 1_000 + i * 1000L, 40, TrueOffset + 20);
            offsets.Add(sync.Offset);
        }

        Assert.That(offsets, Is.EqualTo(new[]
        {
            TrueOffset + 4, TrueOffset + 8, TrueOffset + 12, TrueOffset + 16, TrueOffset + 20, TrueOffset + 20
        }));
    }

    [Test]
    public void NegativeOffsetChangeIsSlewedAtMaxRate()
    {
        var sync = new ClockSync(1, 3);
        Pong(sync, 1_000, 40);

        Pong(sync, 2_000, 40, TrueOffset - 10);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset - 3));
        Pong(sync, 3_000, 40, TrueOffset - 10);
        Pong(sync, 4_000, 40, TrueOffset - 10);
        Pong(sync, 5_000, 40, TrueOffset - 10);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset - 10));
    }

    [Test]
    public void ChangeWithinSlewLimitIsAppliedImmediately()
    {
        var sync = new ClockSync(1, 4);
        Pong(sync, 1_000, 40);
        Pong(sync, 2_000, 40, TrueOffset + 3);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 3));
    }

    [Test]
    public void SlowClockDriftIsTracked()
    {
        var sync = new ClockSync(8, 4);
        int offset = TrueOffset;
        for (int i = 0; i < 300; i++)
        {
            // 2 ms drift per sample
            offset += 2;
            Pong(sync, 1_000 + i * 1000L, 40, offset);
        }

        // All samples have the same round trip time, so the newest one wins and the drift is followed within the slew limit
        Assert.That(offset - sync.Offset, Is.InRange(0, 2 * 8));
    }

    [TestCase(1_000)]
    [TestCase(-1_000)]
    [TestCase(200)]
    [TestCase(-5_000_000)]
    [TestCase(int.MaxValue / 2)]
    public void PersistentClockJumpIsAppliedAfterConfirmation(int jump)
    {
        var sync = new ClockSync(16, 4);
        long t = 1_000;
        for (int i = 0; i < 10; i++, t += 1000)
            Pong(sync, t, 40);

        int newOffset = unchecked(TrueOffset + jump);
        for (int i = 1; i < ClockSync.StepConfirmSamples; i++, t += 1000)
        {
            Pong(sync, t, 40, newOffset);
            Assert.That(sync.Offset, Is.EqualTo(TrueOffset), $"sample {i} must not be applied yet");
        }

        Pong(sync, t, 40, newOffset);
        Assert.That(sync.Offset, Is.EqualTo(newOffset));

        // Old samples from before the jump must not pull the offset back
        for (int i = 0; i < 20; i++)
        {
            t += 1000;
            Pong(sync, t, 60, newOffset);
            Assert.That(sync.Offset, Is.EqualTo(newOffset));
        }
    }

    [Test]
    public void ClockJumpWithJitteryLatencyIsAppliedNearTheNewOffset()
    {
        var sync = new ClockSync();
        long t = 1_000;
        for (int i = 0; i < 16; i++, t += 1000)
            Pong(sync, t, 40);

        int newOffset = TrueOffset + 3_000;
        PongAsym(sync, t, 20, 90, newOffset);
        t += 1000;
        PongAsym(sync, t, 20, 20, newOffset);
        t += 1000;
        PongAsym(sync, t, 70, 20, newOffset);

        Assert.That(sync.Offset, Is.EqualTo(newOffset));
        Assert.That(sync.Ping, Is.EqualTo(90));
    }

    [Test]
    public void SingleManipulatedSampleIsIgnored()
    {
        var sync = new ClockSync();
        long t = 1_000;
        for (int i = 0; i < 5; i++, t += 1000)
            Pong(sync, t, 40);

        Assert.That(Pong(sync, t, 40, TrueOffset + 100_000), Is.True);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void InterruptedJumpCandidatesDoNotCauseStep()
    {
        var sync = new ClockSync();
        long t = 1_000;
        for (int i = 0; i < 5; i++, t += 1000)
            Pong(sync, t, 40);

        for (int round = 0; round < 10; round++)
        {
            for (int i = 0; i < ClockSync.StepConfirmSamples - 1; i++, t += 1000)
                Pong(sync, t, 40, TrueOffset + 5_000);
            Pong(sync, t, 40);
            t += 1000;
        }

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void AlternatingOutliersDoNotCauseStep()
    {
        var sync = new ClockSync();
        long t = 1_000;
        for (int i = 0; i < 5; i++, t += 1000)
            Pong(sync, t, 40);

        for (int i = 0; i < 20; i++, t += 1000)
            Pong(sync, t, 40, TrueOffset + (i % 2 == 0 ? 2_000 : -2_000));

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void DeviationExplainedByLatencyIsNotAStep()
    {
        var sync = new ClockSync(16, 4);
        long t = 1_000;
        for (int i = 0; i < 5; i++, t += 1000)
            Pong(sync, t, 20);

        // Fully asymmetric 1 s delay on the return path: the raw offset is ~500 ms off but within rtt/2
        for (int i = 0; i < 10; i++, t += 1000)
            PongAsym(sync, t, 10, 10 + 1000);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void DuplicatePongIsRejected()
    {
        var sync = new ClockSync();
        Assert.That(Pong(sync, 1_000, 40), Is.True);
        Assert.That(Pong(sync, 2_000, 40), Is.True);

        Assert.That(Pong(sync, 2_000, 40, TrueOffset + 3), Is.False);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.AcceptedSamples, Is.EqualTo(2));
    }

    [Test]
    public void OldPongArrivingAfterNewerOneIsRejected()
    {
        var sync = new ClockSync(1, 4);
        Assert.That(Pong(sync, 1_000, 40), Is.True);
        Assert.That(Pong(sync, 1_400, 40), Is.True);

        // Pong of the ping sent at 1200 arrives after the one sent at 1400
        Assert.That(sync.AddSample(1_500, 1_200, unchecked((uint)(1_220 - TrueOffset - 3))), Is.False);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));

        Assert.That(Pong(sync, 1_600, 40), Is.True);
    }

    [Test]
    public void MultipleOutstandingPingsAreMatchedByEchoedSendTime()
    {
        var sync = new ClockSync();
        // Fast pinging: pings every 200 ms with a 500 ms round trip time, so two or three are outstanding
        for (int i = 0; i < 30; i++)
            Assert.That(Pong(sync, 1_000 + i * 200L, 500), Is.True);

        Assert.That(sync.Ping, Is.EqualTo(500));
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void PacketLossDoesNotAffectEstimate()
    {
        var sync = new ClockSync();
        long[] received = [1_000, 2_000, 6_000, 7_000, 15_000, 40_000];
        foreach (long t in received)
            Assert.That(Pong(sync, t, 70), Is.True);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.EqualTo(70));
    }

    [Test]
    public void PongFromTheFutureIsRejected()
    {
        var sync = new ClockSync();
        Pong(sync, 1_000, 40);

        Assert.That(sync.AddSample(2_000, 2_500, 0), Is.False);
        Assert.That(sync.AddSample(2_000, 2_001, 0), Is.False);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.EqualTo(40));
    }

    [Test]
    public void FuturePongIsRejectedAsFirstSample()
    {
        var sync = new ClockSync();

        Assert.That(sync.AddSample(2_000, 3_000, 0), Is.False);
        Assert.That(sync.HasEstimate, Is.False);
    }

    [Test]
    public void ZeroRoundTripTimeIsAccepted()
    {
        var sync = new ClockSync();

        Assert.That(Pong(sync, 1_000, 0), Is.True);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        Assert.That(sync.Ping, Is.Zero);
    }

    [TestCase(ClockSync.MaxRoundTripTimeMs, true)]
    [TestCase(ClockSync.MaxRoundTripTimeMs + 1, false)]
    [TestCase(60_000, false)]
    [TestCase(int.MaxValue, false)]
    public void AbsurdRoundTripTimeIsRejected(int rtt, bool accepted)
    {
        var sync = new ClockSync();

        Assert.That(sync.AddSample(rtt + 1_000L, 1_000, 0), Is.EqualTo(accepted));
        Assert.That(sync.HasEstimate, Is.EqualTo(accepted));
    }

    [Test]
    public void AbsurdRoundTripTimeDoesNotAffectEstimate()
    {
        var sync = new ClockSync();
        Pong(sync, 1_000, 40);

        Assert.That(Pong(sync, 2_000, 20_000), Is.False);
        Assert.That(sync.Ping, Is.EqualTo(40));
        Assert.That(Pong(sync, 3_000, 40), Is.True);
    }

    [Test]
    public void RejectedSampleDoesNotAdvanceDuplicateDetection()
    {
        var sync = new ClockSync();
        Pong(sync, 1_000, 40);

        // A manipulated pong claiming a send time in the future must not block the following genuine pongs
        Assert.That(sync.AddSample(2_000, 1_000_000, 0), Is.False);
        Assert.That(Pong(sync, 2_000, 40), Is.True);
    }

    [Test]
    public void PingNeverOverflowsUshort()
    {
        var sync = new ClockSync();
        Pong(sync, 1_000, ClockSync.MaxRoundTripTimeMs);

        Assert.That(sync.Ping, Is.EqualTo(ClockSync.MaxRoundTripTimeMs));
        Assert.That((int)sync.Ping, Is.EqualTo(sync.RoundTripTimeMs));
    }

    [Test]
    public void ServerTimeWrapAroundIsHandled()
    {
        var sync = new ClockSync();
        long t = uint.MaxValue - 2_500L;
        for (int i = 0; i < 6; i++, t += 1000)
        {
            Assert.That(Pong(sync, t, 60), Is.True, $"sample {i}");
            Assert.That(sync.Ping, Is.EqualTo(60));
            Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        }
    }

    [Test]
    public void PingStraddlingServerTimeWrapAroundHasCorrectRoundTripTime()
    {
        var sync = new ClockSync();
        uint sendTime = uint.MaxValue - 10;
        long receiveTime = (long)uint.MaxValue + 30;

        Assert.That(sync.AddSample(receiveTime, sendTime, 0), Is.True);
        Assert.That(sync.Ping, Is.EqualTo(40));
    }

    [Test]
    public void ServerTimesBeyond32BitAreHandled()
    {
        var sync = new ClockSync();
        long t = 5L * uint.MaxValue + 12_345;
        for (int i = 0; i < 5; i++, t += 1000)
            Assert.That(Pong(sync, t, 50), Is.True);

        Assert.That(sync.Ping, Is.EqualTo(50));
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [TestCase(int.MaxValue)]
    [TestCase(int.MinValue)]
    [TestCase(-1)]
    [TestCase(0)]
    public void ExtremeOffsetsWrapLikeNetworkTimestamps(int offset)
    {
        var sync = new ClockSync(4, 4);
        for (int i = 0; i < 10; i++)
            Pong(sync, 1_000 + i * 1000L, 40, offset);

        Assert.That(sync.Offset, Is.EqualTo(offset));
    }

    [Test]
    public void SlewAcrossIntWrapAroundTakesShortestWay()
    {
        var sync = new ClockSync(1, 4);
        Pong(sync, 1_000, 40, int.MaxValue - 1);
        Pong(sync, 2_000, 40, unchecked(int.MaxValue + 9));

        Assert.That(sync.Offset, Is.EqualTo(unchecked(int.MaxValue + 3)));
    }

    [Test]
    public void ClientClockAheadOfServerGivesNegativeOffset()
    {
        var sync = new ClockSync();
        Pong(sync, 1_000, 40, -3_600_000);

        Assert.That(sync.Offset, Is.EqualTo(-3_600_000));
    }

    [Test]
    public void ClientTimeWrapAroundIsHandled()
    {
        var sync = new ClockSync();
        // Client clock near the end of the 32 bit range
        int offset = unchecked((int)(1_000 - (uint.MaxValue - 500)));
        for (int i = 0; i < 5; i++)
            Assert.That(Pong(sync, 1_000 + i * 1000L, 40, offset), Is.True);

        Assert.That(sync.Offset, Is.EqualTo(offset));
    }

    [Test]
    public void SendTimeWrapAroundDoesNotLookLikeDuplicate()
    {
        var sync = new ClockSync();
        Assert.That(sync.AddSample(uint.MaxValue - 100L + 40, uint.MaxValue - 100, 0), Is.True);
        Assert.That(sync.AddSample(uint.MaxValue + 900L + 40, unchecked((uint)(uint.MaxValue + 900L)), 1_000), Is.True);
    }

    [Test]
    public void WindowSizeOneFollowsLatestSampleWithSlew()
    {
        var sync = new ClockSync(1, 4);
        Pong(sync, 1_000, 20);
        // Asymmetric sample 10 ms off: with a window of one it is the best sample
        PongAsym(sync, 2_000, 10, 30);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 4));
        Assert.That(sync.Ping, Is.EqualTo(40));
    }

    [TestCase(0)]
    [TestCase(-5)]
    public void InvalidWindowSizeIsTreatedAsOne(int windowSize)
    {
        var sync = new ClockSync(windowSize, 4);
        Pong(sync, 1_000, 20);
        Pong(sync, 2_000, 100);

        Assert.That(sync.WindowSize, Is.EqualTo(1));
        Assert.That(sync.Ping, Is.EqualTo(100));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void NonPositiveMaxSlewMeansUnlimited(int maxSlew)
    {
        var sync = new ClockSync(1, maxSlew);
        Pong(sync, 1_000, 40);
        Pong(sync, 2_000, 40, TrueOffset + 30);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 30));
    }

    [Test]
    public void BestSampleAgesOutOfWindow()
    {
        var sync = new ClockSync(4, 100);
        long t = 1_000;
        Pong(sync, t, 10);
        // Later samples have a higher rtt and a slightly different offset (within rtt/2, not a step)
        for (int i = 0; i < 3; i++)
        {
            t += 1000;
            Pong(sync, t, 60, TrueOffset + 20);
            Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
        }

        t += 1000;
        Pong(sync, t, 60, TrueOffset + 20);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 20));
    }

    [Test]
    public void NewestSampleWinsRoundTripTimeTie()
    {
        var sync = new ClockSync(8, 100);
        Pong(sync, 1_000, 40);
        Pong(sync, 2_000, 40, TrueOffset + 5);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 5));
    }

    [Test]
    public void ResetClearsState()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 5; i++)
            Pong(sync, 100_000 + i * 1000L, 40);

        sync.Reset();

        Assert.That(sync.HasEstimate, Is.False);
        Assert.That(sync.Offset, Is.Zero);
        Assert.That(sync.Ping, Is.Zero);
        Assert.That(sync.AcceptedSamples, Is.Zero);
        Assert.That(sync.RecentPing, Is.Zero);

        // New player: earlier send times and a completely different clock are accepted directly
        Assert.That(Pong(sync, 1_000, 90, -42), Is.True);
        Assert.That(sync.Offset, Is.EqualTo(-42));
        Assert.That(sync.Ping, Is.EqualTo(90));
    }

    [Test]
    public void ResetDiscardsPendingStepCandidates()
    {
        var sync = new ClockSync();
        long t = 1_000;
        for (int i = 0; i < 5; i++, t += 1000)
            Pong(sync, t, 40);
        for (int i = 0; i < ClockSync.StepConfirmSamples - 1; i++, t += 1000)
            Pong(sync, t, 40, TrueOffset + 10_000);

        sync.Reset();
        Pong(sync, t, 40);
        t += 1000;
        Pong(sync, t, 40, TrueOffset + 10_000);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }

    [Test]
    public void FastStartPhaseFollowedByNormalPingingStaysStable()
    {
        var sync = new ClockSync();
        var random = new Random(7);
        long t = 1_000;
        // Start phase: 200 ms interval, then normal: 1000 ms
        for (int i = 0; i < 100; i++, t += 200)
            PongAsym(sync, t, 30 + random.Next(0, 20), 30 + random.Next(0, 20));
        int afterStart = sync.Offset;
        for (int i = 0; i < 100; i++, t += 1000)
            PongAsym(sync, t, 30 + random.Next(0, 20), 30 + random.Next(0, 20));

        Assert.That(Math.Abs(afterStart - TrueOffset), Is.LessThanOrEqualTo(10));
        Assert.That(Math.Abs(sync.Offset - TrueOffset), Is.LessThanOrEqualTo(10));
    }

    [Test]
    public void RecentPingIsTheMedianOfTheLastThreeSamples()
    {
        var sync = new ClockSync();
        // Missing samples count as 0: a single first sample may be a spike
        (int Rtt, int Recent)[] samples = [(500, 0), (60, 60), (70, 70), (500, 70), (80, 80), (400, 400), (450, 400), (50, 400), (60, 60)];
        for (int i = 0; i < samples.Length; i++)
        {
            Assert.That(Pong(sync, 1_000 + i * 1000L, samples[i].Rtt), Is.True);
            Assert.That(sync.RecentPing, Is.EqualTo(samples[i].Recent), $"sample {i}");
        }
    }

    [Test]
    public void RecentPingIncludesStepCandidates()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 10; i++)
            Pong(sync, 1_000 + i * 1000L, 40);

        Pong(sync, 11_000, 500, TrueOffset + 10_000);
        Assert.That(sync.RecentPing, Is.EqualTo(40));
        Pong(sync, 12_000, 500, TrueOffset + 10_000);

        Assert.That(sync.RecentPing, Is.EqualTo(500));
        Assert.That(sync.Ping, Is.EqualTo(40));
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset), "step not confirmed yet");
    }

    [Test]
    public void RecentPingIgnoresRejectedSamples()
    {
        var sync = new ClockSync();
        for (int i = 0; i < 3; i++)
            Pong(sync, 1_000 + i * 1000L, 40);

        for (int i = 0; i < 3; i++)
            Assert.That(Pong(sync, 3_000, 500), Is.False, "duplicate");

        Assert.That(sync.RecentPing, Is.EqualTo(40));
    }

    [Test]
    public void ConvergesFromBadFirstSample()
    {
        var sync = new ClockSync(16, 4);
        // First sample is heavily asymmetric, 40 ms off but explained by its round trip time
        PongAsym(sync, 1_000, 5, 85);
        Assert.That(sync.Offset, Is.EqualTo(TrueOffset + 40));

        for (int i = 1; i <= 20; i++)
            Pong(sync, 1_000 + i * 1000L, 40);

        Assert.That(sync.Offset, Is.EqualTo(TrueOffset));
    }
}
