using AssettoServer.Server;

namespace AssettoServer.Tests;

/// <summary>
/// Adversarial and property-style tests for ordering, timestamps and time sync of position updates:
/// <see cref="PositionUpdateSequencer"/>, <see cref="ClockSync"/>, <see cref="PingSchedule"/> and <see cref="TickScheduler"/>.
/// </summary>
public class NetworkTimingEdgeCaseTests
{
    private const int Iterations = 300;

    private static bool IsNewer(byte sequenceId, uint timestamp, byte refSequenceId, uint refTimestamp)
        => PositionUpdateSequencer.CompareSequenceId(sequenceId, refSequenceId) > 0
           || PositionUpdateSequencer.CompareRemoteTimestamp(timestamp, refTimestamp) > 0;

    private static bool IsCatchingUp(byte seq, uint ts, byte refSeq, uint refTs, byte rejectedSeq, uint rejectedTs)
    {
        int seqBehind = (byte)(refSeq - seq);
        long tsBehind = (int)(refTs - ts);
        return seqBehind >= 1 && seqBehind <= PositionUpdateSequencer.MaxStaleSequenceGap
               && tsBehind >= 0 && tsBehind <= PositionUpdateSequencer.MaxStaleTimestampMs
               && PositionUpdateSequencer.CompareSequenceId(seq, rejectedSeq) > 0
               && PositionUpdateSequencer.CompareRemoteTimestamp(ts, rejectedTs) >= 0;
    }

    // ---------------------------------------------------------------- PositionUpdateSequencer.TryAccept

    /// <summary>
    /// For ANY input stream: a reject only happens when the update is not newer than the reference and the last accept
    /// is at most ResyncTimeoutMs ago, so a car is never frozen for longer than that. Fewer than MaxConsecutiveRejects
    /// rejects in a row always lead to a reject; after that, only an update that is catching up with the reference
    /// (slightly behind it and newer than the previously rejected one) is still rejected. An update older than the
    /// reference is accepted only through one of the two resync paths.
    /// </summary>
    [Test]
    public void ArbitraryStreamsOnlyRejectAndRewindAsDocumented([Values(0, 1, 2, 3, 4)] int mode)
    {
        var random = new Random(1234 + mode);
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            var sequencer = new PositionUpdateSequencer();
            bool hasRef = false;
            byte refSeq = 0;
            uint refTs = 0;
            long refTime = 0;
            byte rejectedSeq = 0;
            uint rejectedTs = 0;
            long serverTime = random.NextInt64(0, 1L << 40);
            byte seq = (byte)random.Next(256);
            uint ts = (uint)random.NextInt64(0, 1L << 32);
            int rejectsInRow = 0;
            bool lastRejected = false;

            for (int i = 0; i < 400; i++)
            {
                serverTime += mode >= 3 ? random.Next(0, 3) : random.Next(0, 120);
                switch (mode)
                {
                    case 0: // pure noise
                        seq = (byte)random.Next(256);
                        ts = (uint)random.NextInt64(0, 1L << 32);
                        break;
                    case 1: // small random steps in both directions, wrapping freely
                        seq = (byte)(seq + random.Next(-3, 4));
                        ts = unchecked(ts + (uint)random.Next(-200, 201));
                        break;
                    case 2: // mostly duplicates and constant values
                        if (random.Next(10) == 0) seq = (byte)random.Next(256);
                        if (random.Next(10) == 0) ts = unchecked(ts - (uint)random.Next(0, 5000));
                        break;
                    case 3: // hostile: always behind the reference, in random order
                        seq = (byte)(refSeq - random.Next(1, 128));
                        ts = unchecked(refTs - (uint)random.Next(0, 1300));
                        break;
                    default: // hostile: stale bursts catching up with the reference, near the stale limits
                        if (lastRejected && random.Next(8) != 0)
                        {
                            seq = (byte)(seq + random.Next(0, 3));
                            ts = unchecked(ts + (uint)random.Next(-5, 40));
                        }
                        else if (random.Next(6) == 0)
                        {
                            seq = (byte)(refSeq + 1);
                            ts = unchecked(refTs + 17);
                        }
                        else
                        {
                            seq = (byte)(refSeq - random.Next(1, PositionUpdateSequencer.MaxStaleSequenceGap + 4));
                            ts = unchecked(refTs - (uint)random.Next(0, (int)PositionUpdateSequencer.MaxStaleTimestampMs + 40));
                        }
                        break;
                }

                bool newer = !hasRef || IsNewer(seq, ts, refSeq, refTs);
                bool timedOut = hasRef && serverTime - refTime > PositionUpdateSequencer.ResyncTimeoutMs;
                int rejectsBefore = sequencer.ConsecutiveRejects;
                if (rejectsBefore != rejectsInRow) Assert.Fail($"reject counter {rejectsBefore}, expected {rejectsInRow}");
                bool countResync = rejectsBefore >= PositionUpdateSequencer.MaxConsecutiveRejects
                                   && !IsCatchingUp(seq, ts, refSeq, refTs, rejectedSeq, rejectedTs);

                bool accepted = sequencer.TryAccept(seq, ts, serverTime, true);

                if (accepted != (newer || timedOut || countResync))
                    Assert.Fail($"iteration {iteration}, update {i}: accepted {accepted}");
                if (!accepted && serverTime - refTime > PositionUpdateSequencer.ResyncTimeoutMs)
                    Assert.Fail($"iteration {iteration}, update {i}: frozen for {serverTime - refTime} ms");

                lastRejected = !accepted;
                if (accepted)
                {
                    hasRef = true;
                    refSeq = seq;
                    refTs = ts;
                    refTime = serverTime;
                    rejectsInRow = 0;
                }
                else
                {
                    rejectedSeq = seq;
                    rejectedTs = ts;
                    rejectsInRow++;
                }
            }
        }
    }

    /// <summary>
    /// A genuine client whose byte sequence id and 32 bit timestamp wrap at the same moment, with jitter that swaps
    /// neighbours, losses and duplicates: every update newer than all accepted ones is accepted, nothing older is.
    /// </summary>
    [Test]
    public void ReorderedLossyStreamAcrossSimultaneousWrapIsDeliveredInOrder()
    {
        var random = new Random(42);
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            const int count = 600;
            int interval = random.Next(16, 56);
            byte startSeq = (byte)random.Next(200, 256);
            // Make the timestamp wrap on the same update as the sequence id
            int wrapIndex = 256 - startSeq;
            uint startTs = unchecked((uint)(0 - wrapIndex * interval - random.Next(0, interval)));

            // Arrival order: each update is delayed by 0..1 slots, some are lost, some duplicated
            var arrivals = new List<(double Time, int Index)>();
            for (int n = 0; n < count; n++)
            {
                if (random.Next(20) == 0) continue;
                arrivals.Add((n + random.NextDouble() * 1.9, n));
                if (random.Next(30) == 0) arrivals.Add((n + random.NextDouble() * 1.9, n));
            }

            arrivals.Sort((a, b) => a.Time.CompareTo(b.Time));

            var sequencer = new PositionUpdateSequencer();
            int lastAccepted = -1;
            foreach (var (time, n) in arrivals)
            {
                bool accepted = sequencer.TryAccept((byte)(startSeq + n), unchecked(startTs + (uint)(n * interval)),
                    1_000_000 + (long)(time * interval), true);
                if (accepted != n > lastAccepted)
                    Assert.Fail($"iteration {iteration}, update {n} after {lastAccepted}: accepted {accepted}");
                if (accepted) lastAccepted = n;
            }
        }
    }

    /// <summary>
    /// A client that restarts and counts both its sequence id and its clock from 0 again, whatever its previous state:
    /// the new stream is picked up after at most MaxConsecutiveRejects updates when it starts far behind the previous
    /// state, within ResyncTimeoutMs when it starts only slightly behind (indistinguishable from a stale burst), and then
    /// flows without a single reject.
    /// </summary>
    [Test]
    public void ClientRestartWithBothCountersAtZeroIsPickedUpFromAnyState()
    {
        uint[] previousTimestamps = [0, 1, 54, 1000, 2_000_000, int.MaxValue, (uint)int.MaxValue + 1, uint.MaxValue - 54, uint.MaxValue];
        foreach (uint previousTs in previousTimestamps)
        {
            for (int previousSeq = 0; previousSeq < 256; previousSeq++)
            {
                var sequencer = new PositionUpdateSequencer();
                Assert.That(sequencer.TryAccept((byte)previousSeq, previousTs, 0, true), Is.True);

                int firstAccepted = -1;
                for (int n = 0; n < 80; n++)
                {
                    bool accepted = sequencer.TryAccept((byte)n, (uint)(n * 17), 10 + n * 17, true);
                    if (firstAccepted < 0)
                    {
                        if (accepted) firstAccepted = n;
                    }
                    else
                    {
                        Assert.That(accepted, Is.True, $"update {n} after restart from {previousSeq}/{previousTs}");
                    }
                }

                bool farBehind = previousTs > PositionUpdateSequencer.MaxStaleTimestampMs + 100
                                 && previousTs < uint.MaxValue - PositionUpdateSequencer.MaxStaleTimestampMs;
                Assert.That(firstAccepted, Is.GreaterThanOrEqualTo(0), $"restart from {previousSeq}/{previousTs}");
                if (farBehind)
                    Assert.That(firstAccepted, Is.LessThanOrEqualTo(PositionUpdateSequencer.MaxConsecutiveRejects), $"restart from {previousSeq}/{previousTs}");
                else
                    Assert.That(firstAccepted * 17, Is.LessThanOrEqualTo(PositionUpdateSequencer.ResyncTimeoutMs + 17), $"restart from {previousSeq}/{previousTs}");
            }
        }
    }

    /// <summary>
    /// Server time standing still or (hypothetically) running backwards disables the time based resync, the
    /// count based one must still keep the car alive.
    /// </summary>
    [Test]
    public void ResyncByCountWorksWhenServerTimeStandsStillOrRunsBackwards()
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(100, 10_000, 1_000_000, true), Is.True);

        long serverTime = 1_000_000;
        int accepted = 0;
        for (int i = 0; i < 100; i++)
        {
            serverTime -= i % 2 * 5_000;
            if (sequencer.TryAccept(100, 10_000, serverTime, true)) accepted++;
        }

        Assert.That(accepted, Is.EqualTo(100 / (PositionUpdateSequencer.MaxConsecutiveRejects + 1)));
    }

    [Test]
    public void ResyncTimeoutIsExactUnderServerTimeBeyond32Bits()
    {
        long start = (1L << 32) - 300;
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(10, 1000, start, true), Is.True);

        Assert.That(sequencer.TryAccept(9, 900, start + PositionUpdateSequencer.ResyncTimeoutMs, true), Is.False);
        Assert.That(sequencer.TryAccept(9, 900, start + PositionUpdateSequencer.ResyncTimeoutMs + 1, true), Is.True);
    }

    /// <summary>
    /// MaxConsecutiveRejects counts packets, not time. A burst of stale updates that arrives right after a newer one (a
    /// reordered path flushing its queue) used to trip the count based resync within a few milliseconds: the 5th stale
    /// update became the reference and every later update of the burst was accepted as "newer", so the car was rewound
    /// by several frames and then jumped forward again. Updates catching up with the reference are not resynced by count.
    /// </summary>
    [Test]
    public void BurstOfStaleUpdatesDoesNotRewindTheCar()
    {
        var sequencer = new PositionUpdateSequencer();
        const int interval = 17;
        int lastApplied = -1;
        // Updates 10..19 took a slow path, 20 overtook them; the slow ones arrive within 2 ms after it
        int[] arrival = [.. Enumerable.Range(0, 10), 20, .. Enumerable.Range(10, 10), 21, 22];
        long serverTime = 0;
        foreach (int n in arrival)
        {
            serverTime += n is >= 10 and < 20 ? 0 : interval;
            if (sequencer.TryAccept((byte)n, (uint)(1000 + n * interval), serverTime, true))
            {
                Assert.That(n, Is.GreaterThan(lastApplied), "applied update rewinds the car");
                lastApplied = n;
            }
        }
    }

    /// <summary>
    /// The burst exception keeps the fail-open guarantee: a stream that keeps catching up without ever reaching the
    /// reference is still accepted after ResyncTimeoutMs, and a duplicate of a rejected stale update (not newer than
    /// it) still triggers the count based resync.
    /// </summary>
    [Test]
    public void CatchingUpStreamIsStillAcceptedAfterTheResyncTimeout()
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(100, 100_000, 0, true), Is.True);

        long serverTime = 0;
        int n = 0;
        bool accepted = false;
        while (!accepted)
        {
            serverTime += 17;
            // Creeps up by one id per update, always 1..64 behind and slightly behind in time
            accepted = sequencer.TryAccept((byte)(40 + n), (uint)(99_000 + n), serverTime, true);
            n++;
        }

        Assert.That(serverTime, Is.EqualTo(PositionUpdateSequencer.ResyncTimeoutMs / 17 * 17 + 17));

        var duplicate = new PositionUpdateSequencer();
        Assert.That(duplicate.TryAccept(100, 100_000, 0, true), Is.True);
        for (int i = 0; i < PositionUpdateSequencer.MaxConsecutiveRejects; i++)
            Assert.That(duplicate.TryAccept((byte)(95 + i), (uint)(99_900 + i * 17), 1 + i, true), Is.False);
        Assert.That(duplicate.TryAccept(98, 99_951, 10, true), Is.True, "duplicate of the last rejected update");
    }

    [TestCase(PositionUpdateSequencer.MaxStaleSequenceGap + 1, 100, true)]
    [TestCase(PositionUpdateSequencer.MaxStaleSequenceGap, 100, false)]
    [TestCase(10, PositionUpdateSequencer.MaxStaleTimestampMs + 1, true)]
    [TestCase(10, PositionUpdateSequencer.MaxStaleTimestampMs, false)]
    public void StaleLimitsDecideBetweenBurstAndReset(int sequenceBehind, long timestampBehind, bool resyncByCount)
    {
        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(200, 1_000_000, 0, true), Is.True);

        // The rejected updates climb, so they are catching up unless they are beyond the stale limits
        uint ts = (uint)(1_000_000 - timestampBehind - 4);
        byte seq = (byte)(200 - sequenceBehind - 4);
        for (int i = 0; i < PositionUpdateSequencer.MaxConsecutiveRejects; i++)
            Assert.That(sequencer.TryAccept(seq++, ts++, 1 + i, true), Is.False);

        Assert.That(sequencer.TryAccept(seq, ts, 10, true), Is.EqualTo(resyncByCount));
    }

    // ---------------------------------------------------------------- PositionUpdateSequencer.SanitizeTimestamp

    /// <summary>
    /// For any raw timestamp stream and non-decreasing server time: the output is never in the future, never steps back
    /// by MaxMonotonicHoldMs or less, keeps the lower 32 bits of the raw value unless clamped or held, and is never moved
    /// further back than the raw value (old timestamps are passed through).
    /// </summary>
    [Test]
    public void SanitizedTimestampInvariantsHoldForArbitraryStreams([Values(0L, 1L << 31, 1L << 32, (1L << 32) - 5_000, 1L << 50)] long serverStart)
    {
        var random = new Random((int)(serverStart % 100_000) + 7);
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            var sequencer = new PositionUpdateSequencer();
            long serverTime = serverStart + random.Next(0, 100);
            long offset = random.NextInt64(-(1L << 33), 1L << 33);
            uint client = (uint)random.NextInt64(0, 1L << 32);
            bool hasLast = false;
            long last = 0;

            for (int i = 0; i < 300; i++)
            {
                int step = random.Next(0, 60);
                serverTime += step;
                client = unchecked(client + (uint)step);
                switch (random.Next(12))
                {
                    case 0: client = unchecked(client - (uint)random.Next(0, 2_500)); break; // backward jump around the hold limit
                    case 1: client = unchecked(client + (uint)random.Next(0, 5_000)); break; // forward jump
                    case 2: client = (uint)random.NextInt64(0, 1L << 32); break; // garbage
                    case 3: offset += random.Next(-8, 9); break; // offset slew
                }

                long raw = client + offset;
                long output = sequencer.SanitizeTimestamp(raw, serverTime);
                long mapped = serverTime + (int)(uint)(raw - serverTime);

                string? failure = null;
                if (output > serverTime)
                    failure = "future timestamp";
                else if (hasLast && output < last && last - output <= PositionUpdateSequencer.MaxMonotonicHoldMs)
                    failure = "small step back";
                else if (hasLast && output < last && output != mapped)
                    failure = "a step back is only the raw value itself";
                else if (output != serverTime && !(hasLast && output == last) && (uint)output != (uint)raw)
                    failure = "lower 32 bits changed";
                else if (output < Math.Min(mapped, serverTime))
                    failure = "moved further into the past than raw";
                else if (Math.Abs(output - serverTime) > 1L << 31)
                    failure = "not the closest value on the server timeline";

                if (failure != null)
                    Assert.Fail($"{failure}: iteration {iteration}, update {i}, raw {raw}, server {serverTime}, last {last}, output {output}");

                hasLast = true;
                last = output;
            }
        }
    }

    /// <summary>
    /// The forwarded timestamp is frozen at most MaxMonotonicHoldMs of server time when the client clock jumps back
    /// and then runs at real speed again, whatever the size of the jump.
    /// </summary>
    [TestCase(1)]
    [TestCase(500)]
    [TestCase(1_999)]
    [TestCase(2_000)]
    [TestCase(2_001)]
    [TestCase(60_000)]
    public void HeldTimestampIsReleasedWithinTheHoldLimit(int jumpBack)
    {
        var sequencer = new PositionUpdateSequencer();
        long serverTime = (1L << 32) - 1_000;
        const int offset = 3_000;
        const int interval = 17;
        const int Lag = 20;
        // The client clock wraps 2^32 in the run while the server time crosses 2^32 too
        uint client = unchecked((uint)(serverTime - Lag - offset));

        for (int i = 0; i < 50; i++)
        {
            serverTime += interval;
            client = unchecked(client + interval);
            sequencer.SanitizeTimestamp(client + offset, serverTime);
        }

        client = unchecked(client - (uint)jumpBack);
        long previous = sequencer.SanitizeTimestamp(client + offset, serverTime);
        long frozenSince = serverTime;
        long longestFreeze = 0;
        for (int i = 0; i < 400; i++)
        {
            serverTime += interval;
            client = unchecked(client + interval);
            long output = sequencer.SanitizeTimestamp(client + offset, serverTime);
            if (output != previous) frozenSince = serverTime;
            longestFreeze = Math.Max(longestFreeze, serverTime - frozenSince);
            previous = output;
        }

        Assert.That(longestFreeze, Is.LessThanOrEqualTo(PositionUpdateSequencer.MaxMonotonicHoldMs));
        Assert.That(previous, Is.EqualTo(serverTime - Lag - jumpBack), "back on the raw clock");
    }

    /// <summary>
    /// Sender and receiver clocks anywhere in the 32 bit range, server time anywhere: what the receiver sees after the
    /// (uint) truncation in GetPositionUpdateForCar is the sender's update time expressed in the receiver's clock.
    /// </summary>
    [Test]
    public void ForwardedTimestampIsSendersTimeInReceiversClockForAnyOffsets()
    {
        var random = new Random(99);
        for (int iteration = 0; iteration < 2_000; iteration++)
        {
            long serverTime = random.NextInt64(0, 1L << 45);
            uint senderClient0 = (uint)random.NextInt64(0, 1L << 32);
            uint receiverClient0 = (uint)random.NextInt64(0, 1L << 32);
            int rtt = random.Next(0, 400) * 2;

            var senderSync = new ClockSync();
            var receiverSync = new ClockSync();
            // Exact symmetric pings: the estimate equals the true offset
            uint ping = unchecked((uint)serverTime);
            Assert.That(senderSync.AddSample(serverTime + rtt, ping, unchecked(senderClient0 + (uint)(rtt / 2))), Is.True);
            Assert.That(receiverSync.AddSample(serverTime + rtt, ping, unchecked(receiverClient0 + (uint)(rtt / 2))), Is.True);
            int senderOffset = senderSync.Offset;
            int receiverOffset = receiverSync.Offset;
            Assert.That(unchecked((uint)serverTime - senderClient0), Is.EqualTo(unchecked((uint)senderOffset)));

            var sequencer = new PositionUpdateSequencer();
            uint previousSeen = 0;
            for (int i = 0; i < 20; i++)
            {
                int age = random.Next(0, 200);
                long now = serverTime + rtt + 1_000 + i * 20;
                uint senderUpdateTime = unchecked(senderClient0 + (uint)(now - serverTime - age));
                long timestamp = sequencer.SanitizeTimestamp(senderUpdateTime + (long)senderOffset, now);
                uint seen = (uint)(timestamp - receiverOffset);

                uint expected = unchecked(receiverClient0 + (uint)(timestamp - serverTime));
                Assert.That(seen, Is.EqualTo(expected));
                Assert.That(unchecked(receiverClient0 + (uint)(now - serverTime) - seen), Is.InRange(0u, 200u), "age in the receiver's clock");
                if (i > 0)
                    Assert.That(PositionUpdateSequencer.CompareRemoteTimestamp(seen, previousSeen), Is.GreaterThanOrEqualTo(0), "receiver sees time going back");
                previousSeen = seen;
            }
        }
    }

    // ---------------------------------------------------------------- ClockSync

    private static (int Rtt, int OffsetError) Simulate(ClockSync sync, long sendTime, int baseRtt, int forwardQueue, int returnQueue, int trueOffset)
    {
        int forward = baseRtt / 2 + forwardQueue;
        int back = baseRtt - baseRtt / 2 + returnQueue;
        uint clientTime = unchecked((uint)(sendTime + forward - trueOffset));
        sync.AddSample(sendTime + forward + back, unchecked((uint)sendTime), clientTime);
        return (forward + back, (back - forward) / 2);
    }

    /// <summary>
    /// After a real clock jump of any size, with random queueing on both paths, the published offset converges and the
    /// time it takes is bounded by the window, the step confirmation and the slew rate.
    /// </summary>
    [Test]
    public void OffsetConvergesAfterAClockJumpWithinABoundedNumberOfSamples(
        [Values(1, 2, 16, 128)] int windowSize, [Values(1, 4, 1_000)] int maxSlew)
    {
        var random = new Random(windowSize * 31 + maxSlew);
        int worst = 0;
        int iterations = windowSize >= 128 ? 12 : 40;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            var sync = new ClockSync(windowSize, maxSlew);
            int baseRtt = random.Next(0, 300);
            int queue = random.Next(0, 80);
            int trueOffset = random.Next(int.MinValue, int.MaxValue);
            long sendTime = random.NextInt64(0, 1L << 40);

            for (int i = 0; i < windowSize * 3 + 20; i++, sendTime += 250)
                Simulate(sync, sendTime, baseRtt, random.Next(0, queue + 1), random.Next(0, queue + 1), trueOffset);

            int jump = random.Next(3) switch
            {
                0 => random.Next(-100, 101),
                1 => random.Next(-3_000, 3_001),
                _ => random.Next(int.MinValue, int.MaxValue),
            };
            trueOffset = unchecked(trueOffset + jump);
            int smallestDistance = (int)Math.Min(Math.Abs((long)jump), baseRtt / 2 + queue + ClockSync.StepToleranceMs);
            int bound = 3 * windowSize + ClockSync.StepConfirmSamples + smallestDistance / maxSlew + 10;

            int converged = -1;
            for (int i = 0; i < bound + 200; i++, sendTime += 250)
            {
                Simulate(sync, sendTime, baseRtt, random.Next(0, queue + 1), random.Next(0, queue + 1), trueOffset);
                long error = Math.Abs((long)unchecked(sync.Offset - trueOffset));
                if (error <= queue / 2 + 1)
                {
                    if (converged < 0) converged = i;
                }
                else
                {
                    converged = -1;
                }
            }

            Assert.That(converged, Is.InRange(0, bound), $"jump {jump}, rtt {baseRtt}, queue {queue}");
            worst = Math.Max(worst, converged);
        }

        TestContext.Out.WriteLine($"worst convergence: {worst} samples");
    }

    /// <summary>
    /// A client clock that jumps by less than the step threshold is only slewed. With a high round trip time the
    /// threshold is large, so the time until converged grows with it, but it is still bounded by threshold / slew.
    /// </summary>
    [TestCase(0, 49)]
    [TestCase(300, 199)]
    [TestCase(ClockSync.MaxRoundTripTimeMs, 5_049)]
    public void SubThresholdJumpIsSlewedInBoundedTime(int rtt, int jump)
    {
        var sync = new ClockSync(16, 4);
        long sendTime = 1_000;
        for (int i = 0; i < 20; i++, sendTime += 1000) Simulate(sync, sendTime, rtt, 0, 0, 5_000);

        int samples = 0;
        while (sync.Offset != 5_000 + jump && samples < 10_000)
        {
            Simulate(sync, sendTime, rtt, 0, 0, 5_000 + jump);
            sendTime += 1000;
            samples++;
        }

        Assert.That(sync.Offset, Is.EqualTo(5_000 + jump));
        Assert.That(samples, Is.EqualTo((jump + 3) / 4), "one slew step per sample, never stepped");
    }

    [Test]
    public void AllIdenticalSamplesKeepAnExactEstimate([Values(1, 128)] int windowSize)
    {
        var sync = new ClockSync(windowSize, 4);
        for (int i = 0; i < 1_000; i++)
        {
            Assert.That(sync.AddSample(10_000 + i * 100L + 40, (uint)(10_000 + i * 100), 777), Is.True);
            // The client clock does not move: every sample says the offset grows by 100 ms, so it steps
        }

        var steady = new ClockSync(windowSize, 4);
        for (int i = 0; i < 1_000; i++)
        {
            Assert.That(steady.AddSample(10_000 + i * 100L + 40, (uint)(10_000 + i * 100), (uint)(777 + i * 100)), Is.True);
            Assert.That(steady.Offset, Is.EqualTo(10_000 + 20 - 777));
            Assert.That(steady.RoundTripTimeMs, Is.EqualTo(40));
        }

        Assert.That(Math.Abs((long)unchecked(sync.Offset - (10_000 + 999 * 100 + 20 - 777))), Is.LessThanOrEqualTo(2 * 100 + ClockSync.StepToleranceMs),
            "a frozen client clock is followed by steps");
    }

    [Test]
    public void ZeroRoundTripTimeSamplesStepOnAJump()
    {
        var sync = new ClockSync();
        long t = 1L << 33;
        for (int i = 0; i < 20; i++, t += 200) Simulate(sync, t, 0, 0, 0, -50_000);

        for (int i = 0; i < ClockSync.StepConfirmSamples - 1; i++, t += 200)
        {
            Simulate(sync, t, 0, 0, 0, -50_000 + ClockSync.StepToleranceMs + 1);
            Assert.That(sync.Offset, Is.EqualTo(-50_000), "not yet confirmed");
        }

        Simulate(sync, t, 0, 0, 0, -50_000 + ClockSync.StepToleranceMs + 1);
        Assert.That(sync.Offset, Is.EqualTo(-50_000 + ClockSync.StepToleranceMs + 1));
    }

    /// <summary>
    /// Heavy outliers of both signs (one in three samples hugely delayed on one path) must neither step the offset nor
    /// move it at all once a clean minimum round trip sample is in the window.
    /// </summary>
    [Test]
    public void AsymmetricOutliersOfBothSignsNeverMoveASettledOffset([Values(2, 16, 128)] int windowSize)
    {
        var sync = new ClockSync(windowSize, 4);
        var random = new Random(windowSize);
        long t = 0;
        Simulate(sync, t, 30, 0, 0, 1_000);
        for (int i = 0; i < 2_000; i++)
        {
            t += 100;
            if (i % 3 == 0)
            {
                bool forward = random.Next(2) == 0;
                int delay = random.Next(100, 4_000);
                Simulate(sync, t, 30, forward ? delay : 0, forward ? 0 : delay, 1_000);
            }
            else
            {
                Simulate(sync, t, 30, 0, 0, 1_000);
            }

            Assert.That(sync.Offset, Is.EqualTo(1_000), $"sample {i}");
        }
    }

    /// <summary>
    /// Window size 1 has no history to fall back to: an outlier within the step tolerance becomes the target at once,
    /// but the slew limit bounds how far a single outlier can move the offset.
    /// </summary>
    [Test]
    public void WindowSizeOneOutlierMovesOffsetByAtMostTheSlewLimit()
    {
        var sync = new ClockSync(1, 4);
        long t = 0;
        for (int i = 0; i < 10; i++, t += 100) Simulate(sync, t, 30, 0, 0, 1_000);

        Simulate(sync, t, 30, 0, 300, 1_000);
        Assert.That(sync.Offset, Is.EqualTo(1_000 + 4));
        t += 100;
        Simulate(sync, t, 30, 0, 0, 1_000);
        Assert.That(sync.Offset, Is.EqualTo(1_000));
    }

    /// <summary>
    /// The pong of a ping sent before a server time wrap (2^32 ms) that arrives after newer pongs is still recognised as
    /// old, also when the first sample after a reset is right at the wrap.
    /// </summary>
    [Test]
    public void DuplicateDetectionAcrossServerTimeWrapAfterReset()
    {
        var sync = new ClockSync();
        long t = (1L << 32) - 150;
        Simulate(sync, t, 20, 0, 0, 0);
        sync.Reset();

        Assert.That(sync.AddSample(t + 220, (uint)(t + 200), (uint)(t + 210)), Is.True, "first sample after reset");
        Assert.That(sync.AddSample(t + 330, (uint)(t + 300), (uint)(t + 315)), Is.True, "across the wrap");
        Assert.That(sync.AddSample(t + 340, (uint)(t + 200), (uint)(t + 210)), Is.False, "old pong");
        Assert.That(sync.AddSample(t + 350, (uint)(t + 300), (uint)(t + 315)), Is.False, "duplicate pong");
    }

    /// <summary>
    /// After a jump, the trustworthy low round trip samples all exceed the tolerance (step candidates) while every
    /// third sample has a high round trip time and is within its larger tolerance. Such a slower sample does not refute
    /// the candidates: it used to reset the confirmation, so the step never happened and the offset only crept towards
    /// the new value over about 3 * (WindowSize + jump / MaxSlewMs) samples (165 at the defaults).
    /// </summary>
    [TestCase(16, 200)]
    [TestCase(16, -200)]
    [TestCase(128, 200)]
    [TestCase(1, 200)]
    public void InterleavedHighRoundTripSamplesDoNotBlockTheStep(int windowSize, int jump)
    {
        var sync = new ClockSync(windowSize, ClockSync.DefaultMaxSlewMs);
        long t = 0;
        for (int i = 0; i < windowSize + 5; i++, t += 1000) Simulate(sync, t, 20, 0, 0, 1_000);
        Assert.That(sync.Offset, Is.EqualTo(1_000));

        int samples = 0;
        while (sync.Offset != 1_000 + jump && samples < 10_000)
        {
            Simulate(sync, t, samples % 3 == 2 ? 400 : 20, 0, 0, 1_000 + jump);
            t += 1000;
            samples++;
        }

        Assert.That(sync.Offset, Is.EqualTo(1_000 + jump));
        Assert.That(samples, Is.EqualTo(ClockSync.StepConfirmSamples + 1), "stepped on the third candidate");
    }

    /// <summary>
    /// An in-tolerance sample that is at least as fast as the candidates still refutes them, also after slower ones
    /// were let through: no step from interrupted candidates.
    /// </summary>
    [Test]
    public void EquallyFastInToleranceSampleStillResetsTheStepConfirmation()
    {
        var sync = new ClockSync();
        long t = 0;
        for (int i = 0; i < 20; i++, t += 1000) Simulate(sync, t, 20, 0, 0, 1_000);

        for (int round = 0; round < 20; round++)
        {
            Simulate(sync, t += 1000, 20, 0, 0, 1_300); // candidate
            Simulate(sync, t += 1000, 400, 0, 0, 1_000); // slower, in tolerance: kept
            Simulate(sync, t += 1000, 20, 0, 0, 1_300); // candidate
            Simulate(sync, t += 1000, 20, 0, 0, 1_000); // as fast, in tolerance: resets
        }

        Assert.That(sync.Offset, Is.EqualTo(1_000));
    }

    /// <summary>
    /// The very first position updates of a player arrive before the first ping was even sent (the first update
    /// triggers SendFirstUpdate, pings start afterwards), so TimeOffset is still 0. The raw timestamp used to be the bare
    /// client clock, mapped onto the server timeline up to 2^31 ms (24.8 days) in the past. Without a clock estimate the
    /// arrival time is forwarded instead.
    /// </summary>
    [Test]
    public void UpdatesBeforeTheFirstPongAreNotForwardedWithArbitrarilyOldTimestamps()
    {
        const long serverTime = 600_000;
        const uint clientClock = 3_000_000_000; // about 15 days behind the server on the 32 bit circle
        var sequencer = new PositionUpdateSequencer();

        long timestamp = sequencer.SanitizeTimestamp(
            PositionUpdateSequencer.GetRawTimestamp(clientClock, 0, hasClockEstimate: false, serverTime), serverTime);

        Assert.That(timestamp, Is.EqualTo(serverTime));
        Assert.That(PositionUpdateSequencer.GetRawTimestamp(clientClock, -5, hasClockEstimate: true, serverTime), Is.EqualTo(clientClock - 5L));
    }

    /// <summary>
    /// Transition from "no estimate" (arrival time) to the first clock estimate: the forwarded timestamp never goes
    /// back, any hold lasts at most the one way latency plus age of the update (well within MaxMonotonicHoldMs), and
    /// afterwards the timestamps follow the client clock exactly. Clocks and server time anywhere, including wraps.
    /// </summary>
    [Test]
    public void TransitionToTheFirstClockEstimateNeitherJumpsBackNorFreezes()
    {
        var random = new Random(77);
        for (int iteration = 0; iteration < 500; iteration++)
        {
            long serverTime = random.NextInt64(0, 1L << 40);
            uint client = (uint)random.NextInt64(0, 1L << 32);
            int trueOffset = unchecked((int)((uint)serverTime - client));
            int interval = random.Next(16, 56);
            int oneWay = random.Next(0, 300);
            int estimateError = random.Next(-30, 31);
            int estimateAfter = random.Next(0, 20);

            var sequencer = new PositionUpdateSequencer();
            long last = long.MinValue;
            long frozenSince = 0;
            for (int i = 0; i < 80; i++)
            {
                serverTime += interval;
                client = unchecked(client + (uint)interval);
                // The update was sent oneWay ms before it arrived
                uint remote = unchecked(client - (uint)oneWay);
                bool hasEstimate = i >= estimateAfter;
                long raw = PositionUpdateSequencer.GetRawTimestamp(remote, unchecked(trueOffset + estimateError), hasEstimate, serverTime);
                long output = sequencer.SanitizeTimestamp(raw, serverTime);

                if (output < last) Assert.Fail($"iteration {iteration}, update {i}: went back from {last} to {output}");
                if (output != last) frozenSince = serverTime;
                if (serverTime - frozenSince > oneWay + Math.Abs(estimateError) + interval)
                    Assert.Fail($"iteration {iteration}, update {i}: frozen for {serverTime - frozenSince} ms");
                if (i >= estimateAfter + (oneWay + 30) / interval + 2 && output != Math.Min(serverTime, serverTime - oneWay + estimateError))
                    Assert.Fail($"iteration {iteration}, update {i}: not on the client clock");
                last = output;
            }
        }
    }

    // ---------------------------------------------------------------- PingSchedule

    [Test]
    public void PingIntervalIsAlwaysWithinConfiguredBoundsForArbitraryTimes()
    {
        var random = new Random(5);
        long[] specials = [long.MinValue, long.MinValue + 1, -1, 0, 1, long.MaxValue - 1, long.MaxValue, 1L << 32];
        for (int i = 0; i < 20_000; i++)
        {
            long now = i < specials.Length ? specials[i] : random.NextInt64(long.MinValue, long.MaxValue);
            long? start = random.Next(4) switch
            {
                0 => null,
                1 => specials[random.Next(specials.Length)],
                2 => now + random.Next(-30_000, 30_000),
                _ => random.NextInt64(long.MinValue, long.MaxValue),
            };
            int interval = random.Next(100, 5_001);
            int startInterval = random.Next(50, 5_001);

            int result = PingSchedule.GetIntervalMs(now, start, interval, startInterval);

            Assert.That(result, Is.InRange(PingSchedule.MinIntervalMs, interval));
            if (start is { } s && now >= s - PingSchedule.SessionStartWindowBeforeMs && now <= s + PingSchedule.SessionStartWindowAfterMs
                && Math.Abs((decimal)now - s) < 1_000_000)
                Assert.That(result, Is.EqualTo(Math.Min(interval, startInterval)));
        }
    }

    /// <summary>
    /// The loop takes a long hang (a huge gap in server time): exactly one ping is due afterwards, not a burst, and the
    /// interval is kept from then on.
    /// </summary>
    [Test]
    public void HugeServerTimeGapGivesOnePingNotABurst()
    {
        long lastPing = 1_000;
        long now = 1_000;
        int sent = 0;
        foreach (long step in new long[] { 10, 10, 1L << 40, 10, 10, 10 })
        {
            now += step;
            if (PingSchedule.IsPingDue(now, lastPing, 1_000))
            {
                lastPing = now;
                sent++;
            }
        }

        Assert.That(sent, Is.EqualTo(1));
        Assert.That(PingSchedule.IsPingDue(now + 999 - 30, lastPing, 1_000), Is.False);
    }

    // ---------------------------------------------------------------- TickScheduler

    /// <summary>
    /// A clock that randomly jumps forward and backward by any amount: every WaitForNextTick returns after a bounded
    /// number of waits, the next tick is never scheduled more than two periods ahead and lateness is never negative.
    /// </summary>
    [Test]
    public void TickSchedulerSurvivesArbitraryClockJumps([Values(1, 18, 60, 120)] int rateHz, [Values(false, true)] bool coarseSleep)
    {
        const long frequency = 10_000_000;
        var random = new Random(rateHz * 2 + (coarseSleep ? 1 : 0));
        long now = random.NextInt64(0, 1L << 50);
        int waits = 0;
        var scheduler = new TickScheduler(rateHz, () => now, frequency, coarseSleep,
            ms => { waits++; now += ms * frequency / 1000; },
            () => { waits++; now += frequency / 10_000; });

        for (int i = 0; i < 2_000; i++)
        {
            switch (random.Next(10))
            {
                case 0: now += random.NextInt64(0, 1L << 45); break;
                case 1: now -= random.NextInt64(0, 1L << 45); break;
                case 2: now -= random.NextInt64(0, 3 * scheduler.Period); break;
            }

            waits = 0;
            long late = scheduler.WaitForNextTick();

            Assert.That(late, Is.GreaterThanOrEqualTo(0));
            Assert.That(waits, Is.LessThan(3 * scheduler.Period * 1000 / frequency + 50), "wait loop does not terminate");
            Assert.That(scheduler.NextTick - now, Is.InRange(0, scheduler.Period + (long)(TickScheduler.FineSleepToleranceMs * frequency / 1000)), "next tick scheduled too far ahead");
        }
    }
}
