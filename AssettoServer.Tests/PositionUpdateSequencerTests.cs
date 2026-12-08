using AssettoServer.Server;

namespace AssettoServer.Tests;

public class PositionUpdateSequencerTests
{
    private const int IntervalMs = 55;

    private static PositionUpdateSequencer CreateStarted(byte sequenceId = 10, uint remoteTimestamp = 100_000, long serverTime = 5_000)
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(sequenceId, remoteTimestamp, serverTime, true), Is.True);
        return sequencer;
    }

    [TestCase(0, 0, 0)]
    [TestCase(1, 0, 1)]
    [TestCase(0, 1, -1)]
    [TestCase(127, 0, 1)]
    [TestCase(128, 0, -1)]
    [TestCase(255, 0, -1)]
    [TestCase(0, 255, 1)]
    [TestCase(5, 250, 1)]
    [TestCase(250, 5, -1)]
    [TestCase(100, 228, -1)]
    [TestCase(100, 229, 1)]
    public void CompareSequenceIdHandlesWraparound(int sequenceId, int reference, int expected)
    {
        Assert.That(PositionUpdateSequencer.CompareSequenceId((byte)sequenceId, (byte)reference), Is.EqualTo(expected));
    }

    [TestCase(10u, 10u, 0)]
    [TestCase(11u, 10u, 1)]
    [TestCase(9u, 10u, -1)]
    [TestCase(5u, uint.MaxValue - 5, 1)]
    [TestCase(uint.MaxValue - 5, 5u, -1)]
    [TestCase(0u, uint.MaxValue, 1)]
    public void CompareRemoteTimestampHandlesWraparound(uint timestamp, uint reference, int expected)
    {
        Assert.That(PositionUpdateSequencer.CompareRemoteTimestamp(timestamp, reference), Is.EqualTo(expected));
    }

    [Test]
    public void FirstUpdateIsAlwaysAccepted()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.TryAccept(200, 0, 0, true), Is.True);
    }

    [Test]
    public void InOrderStreamIsFullyAccepted()
    {
        var sequencer = new PositionUpdateSequencer();
        byte sequenceId = 0;
        uint remote = 1_000;
        long server = 0;

        for (int i = 0; i < 1000; i++)
        {
            Assert.That(sequencer.TryAccept(sequenceId++, remote, server, true), Is.True, $"update {i}");
            remote += IntervalMs;
            server += IntervalMs;
        }
    }

    [Test]
    public void SequenceWraparoundFrom255To0IsAccepted()
    {
        var sequencer = CreateStarted(254, 1000, 0);

        Assert.That(sequencer.TryAccept(255, 1055, 55, true), Is.True);
        Assert.That(sequencer.TryAccept(0, 1110, 110, true), Is.True);
        Assert.That(sequencer.TryAccept(1, 1165, 165, true), Is.True);
    }

    [Test]
    public void OldPacketAcrossWraparoundIsRejected()
    {
        var sequencer = CreateStarted(254, 1000, 0);
        Assert.That(sequencer.TryAccept(1, 1165, 165, true), Is.True);

        Assert.That(sequencer.TryAccept(255, 1055, 170, true), Is.False);
        Assert.That(sequencer.TryAccept(0, 1110, 175, true), Is.False);
    }

    [Test]
    public void ExactDuplicateIsRejected()
    {
        var sequencer = CreateStarted(10, 1000, 0);

        Assert.That(sequencer.TryAccept(10, 1000, 5, true), Is.False);
    }

    [Test]
    public void SwappedNeighboursKeepTheNewerOne()
    {
        var sequencer = CreateStarted(10, 1000, 0);

        Assert.That(sequencer.TryAccept(12, 1110, 110, true), Is.True);
        Assert.That(sequencer.TryAccept(11, 1055, 112, true), Is.False);
        Assert.That(sequencer.TryAccept(13, 1165, 165, true), Is.True);
    }

    [Test]
    public void PacketDelayedByManyUpdatesIsRejected()
    {
        var sequencer = CreateStarted(0, 1000, 0);
        for (byte i = 1; i <= 20; i++)
        {
            Assert.That(sequencer.TryAccept(i, 1000 + i * 55u, i * 55, true), Is.True);
        }

        Assert.That(sequencer.TryAccept(3, 1165, 1110, true), Is.False);
        Assert.That(sequencer.TryAccept(21, 1000 + 21 * 55u, 1155, true), Is.True);
    }

    [Test]
    public void LargeGapFromPacketLossIsAccepted()
    {
        var sequencer = CreateStarted(10, 1000, 0);

        Assert.That(sequencer.TryAccept(100, 1000 + 90 * 55u, 500, true), Is.True);
    }

    [Test]
    public void SequenceGapOfMoreThanHalfTheRangeIsAcceptedWhenTimestampIsNewer()
    {
        var sequencer = CreateStarted(0, 1000, 0);

        Assert.That(sequencer.TryAccept(200, 1000 + 200 * 55u, 900, true), Is.True);
    }

    [Test]
    public void OlderSequenceWithOlderTimestampIsRejected()
    {
        var sequencer = CreateStarted(50, 5000, 0);

        Assert.That(sequencer.TryAccept(49, 4945, 10, true), Is.False);
    }

    [Test]
    public void OlderSequenceWithEqualTimestampIsRejected()
    {
        var sequencer = CreateStarted(50, 5000, 0);

        Assert.That(sequencer.TryAccept(49, 5000, 10, true), Is.False);
    }

    [Test]
    public void SameSequenceWithOlderTimestampIsRejected()
    {
        var sequencer = CreateStarted(50, 5000, 0);

        Assert.That(sequencer.TryAccept(50, 4900, 10, true), Is.False);
    }

    [Test]
    public void NewerSequenceWithEqualTimestampIsAccepted()
    {
        var sequencer = CreateStarted(50, 5000, 0);

        Assert.That(sequencer.TryAccept(51, 5000, 10, true), Is.True);
    }

    [Test]
    public void ContradictingCriteriaAreAccepted()
    {
        var sequencer = CreateStarted(50, 5000, 0);

        Assert.That(sequencer.TryAccept(51, 4000, 10, true), Is.True, "newer sequence, older timestamp");
        Assert.That(sequencer.TryAccept(40, 4100, 20, true), Is.True, "older sequence, newer timestamp");
    }

    [Test]
    public void ClientThatNeverIncreasesSequenceIdKeepsUpdating()
    {
        var sequencer = CreateStarted(7, 1000, 0);

        for (int i = 1; i < 200; i++)
        {
            Assert.That(sequencer.TryAccept(7, 1000 + (uint)(i * IntervalMs), i * IntervalMs, true), Is.True, $"update {i}");
        }
    }

    [Test]
    public void ClientThatNeverIncreasesSequenceIdStillDropsReorderedUpdates()
    {
        var sequencer = CreateStarted(7, 1000, 0);
        Assert.That(sequencer.TryAccept(7, 1110, 110, true), Is.True);

        Assert.That(sequencer.TryAccept(7, 1055, 112, true), Is.False);
    }

    [Test]
    public void ClientCountingBackwardsKeepsUpdating()
    {
        var sequencer = CreateStarted(200, 1000, 0);
        byte sequenceId = 200;

        for (int i = 1; i < 300; i++)
        {
            sequenceId--;
            Assert.That(sequencer.TryAccept(sequenceId, 1000 + (uint)(i * IntervalMs), i * IntervalMs, true), Is.True, $"update {i}");
        }
    }

    [Test]
    public void ClientWithConstantSequenceAndTimestampIsNeverFrozen()
    {
        var sequencer = CreateStarted(7, 1000, 0);
        int accepted = 0;

        for (int i = 1; i <= 100; i++)
        {
            if (sequencer.TryAccept(7, 1000, i * 10, true)) accepted++;
        }

        Assert.That(accepted, Is.EqualTo(100 / (PositionUpdateSequencer.MaxConsecutiveRejects + 1)));
    }

    [Test]
    public void ClientWithSequenceAndTimestampRunningBackwardsIsNeverFrozen()
    {
        var sequencer = CreateStarted(200, 100_000, 0);
        int accepted = 0;
        long lastAccepted = 0;

        for (int i = 1; i <= 100; i++)
        {
            if (sequencer.TryAccept((byte)(200 - i), (uint)(100_000 - i * IntervalMs), i * 10, true))
            {
                accepted++;
                Assert.That(i - lastAccepted, Is.LessThanOrEqualTo(PositionUpdateSequencer.MaxConsecutiveRejects + 1));
                lastAccepted = i;
            }
        }

        Assert.That(accepted, Is.GreaterThanOrEqualTo(100 / (PositionUpdateSequencer.MaxConsecutiveRejects + 1)));
    }

    [Test]
    public void ConsecutiveRejectsTriggerResync()
    {
        var sequencer = CreateStarted(100, 10_000, 0);

        for (int i = 0; i < PositionUpdateSequencer.MaxConsecutiveRejects; i++)
        {
            Assert.That(sequencer.TryAccept(90, 9_000, 10 + i, true), Is.False);
        }
        Assert.That(sequencer.ConsecutiveRejects, Is.EqualTo(PositionUpdateSequencer.MaxConsecutiveRejects));

        Assert.That(sequencer.TryAccept(90, 9_000, 20, true), Is.True);
        Assert.That(sequencer.ConsecutiveRejects, Is.Zero);
    }

    [Test]
    public void ResyncedUpdateBecomesTheNewReference()
    {
        var sequencer = CreateStarted(100, 10_000, 0);
        for (int i = 0; i <= PositionUpdateSequencer.MaxConsecutiveRejects; i++)
        {
            sequencer.TryAccept(20, 2_000, 10 + i, true);
        }

        Assert.That(sequencer.TryAccept(21, 2_055, 100, true), Is.True);
        Assert.That(sequencer.TryAccept(20, 2_000, 105, true), Is.False);
    }

    [Test]
    public void AcceptedUpdateResetsRejectCounter()
    {
        var sequencer = CreateStarted(100, 10_000, 0);
        for (int i = 0; i < PositionUpdateSequencer.MaxConsecutiveRejects - 1; i++)
        {
            Assert.That(sequencer.TryAccept(99, 9_945, 10, true), Is.False);
        }

        Assert.That(sequencer.TryAccept(101, 10_055, 55, true), Is.True);
        Assert.That(sequencer.TryAccept(100, 10_000, 60, true), Is.False);
        Assert.That(sequencer.ConsecutiveRejects, Is.EqualTo(1));
    }

    [Test]
    public void StaleUpdateIsAcceptedAfterResyncTimeout()
    {
        var sequencer = CreateStarted(100, 10_000, 1_000);

        Assert.That(sequencer.TryAccept(99, 9_945, 1_000 + PositionUpdateSequencer.ResyncTimeoutMs, true), Is.False);
        Assert.That(sequencer.TryAccept(99, 9_945, 1_000 + PositionUpdateSequencer.ResyncTimeoutMs + 1, true), Is.True);
    }

    [Test]
    public void ResyncTimeoutIsMeasuredFromLastAcceptedUpdate()
    {
        var sequencer = CreateStarted(100, 10_000, 0);
        Assert.That(sequencer.TryAccept(101, 10_055, 900, true), Is.True);

        Assert.That(sequencer.TryAccept(50, 5_000, 1_500, true), Is.False);
        Assert.That(sequencer.TryAccept(50, 5_000, 1_901, true), Is.True);
    }

    [Test]
    public void ClientRestartingItsSequenceAndClockAfterLongPauseIsAccepted()
    {
        var sequencer = CreateStarted(180, 900_000, 0);

        Assert.That(sequencer.TryAccept(0, 0, 5_000, true), Is.True);
        Assert.That(sequencer.TryAccept(1, 55, 5_055, true), Is.True);
    }

    [Test]
    public void ResetAcceptsFirstUpdateOfNextPlayer()
    {
        var sequencer = CreateStarted(100, 10_000, 0);
        for (int i = 0; i < 2; i++)
        {
            sequencer.TryAccept(99, 9_945, 10, true);
        }

        sequencer.Reset();

        Assert.That(sequencer.ConsecutiveRejects, Is.Zero);
        Assert.That(sequencer.TryAccept(50, 500, 20, true), Is.True);
        Assert.That(sequencer.TryAccept(49, 445, 25, true), Is.False);
    }

    [Test]
    public void ResetAcceptsDuplicateOfPreviousPlayersLastUpdate()
    {
        var sequencer = CreateStarted(100, 10_000, 0);

        sequencer.Reset();

        Assert.That(sequencer.TryAccept(100, 10_000, 10, true), Is.True);
    }

    [Test]
    public void RemoteTimestampOverflowIsHandled()
    {
        var sequencer = CreateStarted(10, uint.MaxValue - 30, 0);

        Assert.That(sequencer.TryAccept(10, 24, 55, true), Is.True);
        Assert.That(sequencer.TryAccept(10, uint.MaxValue - 10, 60, true), Is.False);
        Assert.That(sequencer.TryAccept(10, 79, 110, true), Is.True);
    }

    [Test]
    public void DisabledFeatureAcceptsEverything()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.TryAccept(100, 10_000, 0, false), Is.True);
        Assert.That(sequencer.TryAccept(100, 10_000, 1, false), Is.True);
        Assert.That(sequencer.TryAccept(50, 5_000, 2, false), Is.True);
        Assert.That(sequencer.TryAccept(49, 4_000, 3, false), Is.True);
        Assert.That(sequencer.ConsecutiveRejects, Is.Zero);
    }

    [Test]
    public void DisabledFeatureStillTracksReferenceForReenabling()
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(100, 10_000, 0, false), Is.True);

        Assert.That(sequencer.TryAccept(99, 9_945, 10, true), Is.False);
    }

    [Test]
    public void ReorderedStreamDeliversMonotonicSequence()
    {
        var sequencer = new PositionUpdateSequencer();
        int[] arrival = [0, 1, 3, 2, 4, 6, 5, 7, 10, 8, 9, 11, 12, 14, 13, 15];
        int lastAccepted = -1;

        for (int i = 0; i < arrival.Length; i++)
        {
            int n = arrival[i];
            bool accepted = sequencer.TryAccept((byte)(250 + n), 1000 + (uint)(n * IntervalMs), i * IntervalMs, true);

            Assert.That(accepted, Is.EqualTo(n > lastAccepted), $"packet {n}");
            if (accepted) lastAccepted = n;
        }
    }

    [Test]
    public void TimestampInThePastIsPassedThrough()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(9_900, 10_000), Is.EqualTo(9_900));
    }

    [Test]
    public void TimestampEqualToServerTimeIsPassedThrough()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(10_000, 10_000), Is.EqualTo(10_000));
    }

    [TestCase(10_001)]
    [TestCase(10_500)]
    [TestCase(1_000_000)]
    public void TimestampInTheFutureIsClampedToServerTime(long raw)
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(raw, 10_000), Is.EqualTo(10_000));
    }

    [Test]
    public void TimestampIsNotMovedForwardBeyondMonotonicity()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(5_000, 10_000), Is.EqualTo(5_000));
        Assert.That(sequencer.SanitizeTimestamp(5_100, 10_100), Is.EqualTo(5_100));
    }

    [Test]
    public void NonMonotonicTimestampIsHeldAtLastValue()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(10_000, 10_010), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(9_980, 10_060), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(10_050, 10_110), Is.EqualTo(10_050));
    }

    [Test]
    public void FutureClampFollowedBySlightlyOlderTimestampStaysMonotonic()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(10_200, 10_000), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(9_990, 10_050), Is.EqualTo(10_000));
    }

    [Test]
    public void ClientClockPersistentlyAheadProducesAdvancingTimestamps()
    {
        var sequencer = new PositionUpdateSequencer();
        long last = long.MinValue;

        for (long server = 10_000; server < 20_000; server += IntervalMs)
        {
            long timestamp = sequencer.SanitizeTimestamp(server + 300, server);
            Assert.That(timestamp, Is.EqualTo(server));
            Assert.That(timestamp, Is.GreaterThan(last));
            last = timestamp;
        }
    }

    [Test]
    public void LargeBackwardsJumpIsNotHeld()
    {
        var sequencer = new PositionUpdateSequencer();
        long jump = PositionUpdateSequencer.MaxMonotonicHoldMs + 1;

        Assert.That(sequencer.SanitizeTimestamp(10_000, 10_000), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(10_000 - jump, 10_050), Is.EqualTo(10_000 - jump));
        Assert.That(sequencer.SanitizeTimestamp(10_055 - jump, 10_100), Is.EqualTo(10_055 - jump));
    }

    [Test]
    public void BackwardsJumpWithinHoldWindowIsHeld()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(10_000, 10_000), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(10_000 - PositionUpdateSequencer.MaxMonotonicHoldMs, 10_050), Is.EqualTo(10_000));
    }

    [Test]
    public void RawTimestampOffByTwoToThe32IsMappedOntoServerTimeline()
    {
        var sequencer = new PositionUpdateSequencer();
        const long wrap = 1L << 32;

        Assert.That(sequencer.SanitizeTimestamp(wrap + 9_950, 10_000), Is.EqualTo(9_950));
        Assert.That(sequencer.SanitizeTimestamp(10_000 - wrap, 10_050), Is.EqualTo(10_000));
        Assert.That(sequencer.SanitizeTimestamp(wrap + 20_000, 10_100), Is.EqualTo(10_100));
    }

    [Test]
    public void RawTimestampFromOverflowingClientClockStaysMonotonic()
    {
        var sequencer = new PositionUpdateSequencer();
        int timeOffset = unchecked((int)(10_000L - (uint.MaxValue - 100)));
        uint remote = uint.MaxValue - 100;
        long last = long.MinValue;

        for (long server = 10_000; server < 10_500; server += IntervalMs)
        {
            long timestamp = sequencer.SanitizeTimestamp(remote + timeOffset, server);
            Assert.That(timestamp, Is.EqualTo(server));
            Assert.That(timestamp, Is.GreaterThan(last));
            last = timestamp;
            remote = unchecked(remote + IntervalMs);
        }
    }

    [Test]
    public void SanitizedTimestampKeepsLower32BitsWhenNotClamped()
    {
        var sequencer = new PositionUpdateSequencer();
        long raw = (3L << 32) + 9_000;

        long timestamp = sequencer.SanitizeTimestamp(raw, 10_000);

        Assert.That((uint)timestamp, Is.EqualTo((uint)raw));
    }

    [Test]
    public void ResetClearsMonotonicTimestamp()
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.SanitizeTimestamp(10_000, 10_000), Is.EqualTo(10_000));

        sequencer.Reset();

        Assert.That(sequencer.SanitizeTimestamp(9_000, 10_050), Is.EqualTo(9_000));
    }

    [Test]
    public void TimestampAtServerStartIsNotNegativeWhenClamped()
    {
        var sequencer = new PositionUpdateSequencer();

        Assert.That(sequencer.SanitizeTimestamp(500, 0), Is.EqualTo(0));
    }
}
