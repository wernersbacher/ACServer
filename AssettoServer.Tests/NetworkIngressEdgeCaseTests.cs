using System.Numerics;
using System.Runtime.InteropServices;
using AssettoServer.Server;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

/// <summary>
/// Edge cases of what comes in over UDP: the packet reader, the position update layout and validation, and ping
/// responses as ACUdpServer feeds them into ClockSync. ACUdpServer itself is not constructed here (it needs a full
/// server), its dispatch is mirrored where it matters (packet id byte, then the payload read from the same reader).
/// </summary>
public class NetworkIngressEdgeCaseTests
{
    // seq 1, timestamp 4, 3 vectors 36, tyres/steer/wheel 6, rpm 2, gear 1, flags 4, performance delta 2, gas 1, spline 4
    private const int PositionUpdateSize = 61;

    private static PositionUpdateIn Update(Vector3 position = default, Vector3 rotation = default, Vector3 velocity = default,
        byte sequenceId = 1, uint timestamp = 1000, ushort rpm = 3000, byte gear = 3, short performanceDelta = 0,
        float normalizedPosition = 0.5f, CarStatusFlags flags = 0)
        => new(sequenceId, timestamp, position, rotation, velocity, 10, 11, 12, 13, 100, 101, rpm, gear, flags,
            performanceDelta, 200, normalizedPosition);

    private static byte[] Serialize(in PositionUpdateIn update)
    {
        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(in update);
        return buffer.AsSpan(0, length).ToArray();
    }

    /// <summary>Reads a datagram the way ACUdpServer does: packet id byte, then the payload from the same reader.</summary>
    private static (ACServerProtocol Id, PositionUpdateIn Update, int ReadPosition) ReadPositionDatagram(byte[] datagram, int size)
    {
        var reader = new PacketReader(null, datagram.AsMemory(0, size));
        var id = (ACServerProtocol)reader.Read<byte>();
        var update = reader.Read<PositionUpdateIn>();
        return (id, update, reader.ReadPosition);
    }

    private static float RandomFloatBits(Random random)
    {
        Span<byte> bytes = stackalloc byte[4];
        random.NextBytes(bytes);
        return MemoryMarshal.Read<float>(bytes);
    }

    private static Vector3 RandomVectorBits(Random random) => new(RandomFloatBits(random), RandomFloatBits(random), RandomFloatBits(random));

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool ExpectedValid(in PositionUpdateIn u)
        => Finite(u.Position) && Finite(u.Rotation) && Finite(u.Velocity)
           && MathF.Abs(u.Position.X) <= 100_000 && MathF.Abs(u.Position.Y) <= 100_000 && MathF.Abs(u.Position.Z) <= 100_000
           && MathF.Abs(u.Velocity.X) <= 500 && MathF.Abs(u.Velocity.Y) <= 500 && MathF.Abs(u.Velocity.Z) <= 500;

    // ---------------------------------------------------------------- layout and parsing

    [Test]
    public void PositionUpdateHasTheWireSizeOfTheProtocol()
    {
        Assert.That(Marshal.SizeOf<PositionUpdateIn>(), Is.EqualTo(PositionUpdateSize));
        Assert.That(Serialize(Update()), Has.Length.EqualTo(1 + PositionUpdateSize));
    }

    [Test]
    public void RandomPositionUpdatesSurviveTheRoundTripBitExact()
    {
        var random = new Random(4711);
        var raw = new byte[PositionUpdateSize];
        for (int i = 0; i < 2000; i++)
        {
            random.NextBytes(raw);
            var original = MemoryMarshal.Read<PositionUpdateIn>(raw);

            var datagram = Serialize(original);
            var (id, parsed, readPosition) = ReadPositionDatagram(datagram, datagram.Length);

            Assert.That(id, Is.EqualTo(ACServerProtocol.PositionUpdate));
            Assert.That(readPosition, Is.EqualTo(datagram.Length));
            var parsedBytes = MemoryMarshal.AsBytes(new ReadOnlySpan<PositionUpdateIn>(in parsed)).ToArray();
            Assert.That(parsedBytes, Is.EqualTo(raw), $"iteration {i}");
        }
    }

    [Test]
    public void EveryTruncationOfAPositionUpdateIsReadWithoutThrowingOrReadingPastTheDatagram()
    {
        var datagram = Serialize(Update(new Vector3(1, 2, 3), new Vector3(0.1f, 0.2f, 0.3f), new Vector3(4, 5, 6)));
        // Garbage behind the datagram in the receive buffer must never be read
        var buffer = new byte[1500];
        Array.Fill(buffer, (byte)0xAB);
        datagram.CopyTo(buffer, 0);

        for (int size = 1; size <= datagram.Length; size++)
        {
            var (_, update, readPosition) = ReadPositionDatagram(buffer, size);
            Assert.That(readPosition, Is.EqualTo(size), $"size {size}");

            var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<PositionUpdateIn>(in update));
            for (int b = 0; b < bytes.Length; b++)
            {
                byte expected = 1 + b < size ? datagram[1 + b] : (byte)0;
                Assert.That(bytes[b], Is.EqualTo(expected), $"size {size}, byte {b}");
            }
        }
    }

    /// <summary>
    /// Reader level only: the reader
    /// zero-pads (on purpose, for CSP messages). A datagram that is only the packet id therefore becomes a VALID update to
    /// position 0,0,0 with sequence id 0 and timestamp 0, which the sequencer accepts whenever the last sequence id was in
    /// 129..255 (0 is then "newer"). ACUdpServer therefore drops such datagrams, see UdpDatagramGuardTests.
    /// </summary>
    [Test]
    public void APositionUpdateDatagramWithoutPayloadParsesAsAValidUpdateToTheOrigin()
    {
        var (id, update, _) = ReadPositionDatagram([(byte)ACServerProtocol.PositionUpdate], 1);

        Assert.That(id, Is.EqualTo(ACServerProtocol.PositionUpdate));
        Assert.That(update.IsValid(), Is.True);
        Assert.That(update.Position, Is.EqualTo(Vector3.Zero));
        Assert.That(update.PakSequenceId, Is.Zero);

        var sequencer = new PositionUpdateSequencer();
        Assert.That(sequencer.TryAccept(200, 50_000, 10_000, rejectOutOfOrder: true), Is.True);
        Assert.That(sequencer.TryAccept(update.PakSequenceId, update.LastRemoteTimestamp, 10_020, rejectOutOfOrder: true), Is.True,
            "sequence id 0 counts as newer than 200, so the empty update teleports the car to the origin");
    }

    [Test]
    public void AnOversizedDatagramReadsOnlyThePositionUpdate()
    {
        var datagram = Serialize(Update(new Vector3(7, 8, 9)));
        var buffer = new byte[1500];
        Array.Fill(buffer, (byte)0xFF);
        datagram.CopyTo(buffer, 0);

        var (_, update, readPosition) = ReadPositionDatagram(buffer, buffer.Length);

        Assert.That(readPosition, Is.EqualTo(datagram.Length));
        Assert.That(update.Position, Is.EqualTo(new Vector3(7, 8, 9)));
        Assert.That(update.NormalizedPosition, Is.EqualTo(0.5f));
    }

    [Test]
    public void ReadingFromAnEmptyOrExhaustedBufferReturnsZeroAndDoesNotAdvance()
    {
        var reader = new PacketReader(null, Memory<byte>.Empty);
        Assert.That(reader.Read<byte>(), Is.Zero);
        Assert.That(reader.Read<long>(), Is.Zero);
        Assert.That(reader.ReadPosition, Is.Zero);

        reader = new PacketReader(null, new byte[] { 1, 2, 3 });
        Assert.That(reader.Read<int>(), Is.EqualTo(0x030201));
        Assert.That(reader.ReadPosition, Is.EqualTo(3));
        Assert.That(reader.Read<int>(), Is.Zero);
        Assert.That(reader.ReadPosition, Is.EqualTo(3));
    }

    [Test]
    public void StringReadsWithALengthPastTheBufferThrowInsteadOfReadingOutOfBounds()
    {
        // These are only reached through handlers that catch exceptions; the point is a managed exception, never a read
        // past the datagram (ACUdpServer reuses one 1500 byte buffer, so a silent over-read would return old data).
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var reader = new PacketReader(null, new byte[] { 200, (byte)'a' });
            reader.ReadUTF8String();
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            // negative big length
            var reader = new PacketReader(null, new byte[] { 0xFF, 0xFF, (byte)'a' });
            reader.ReadUTF8String(bigLength: true);
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var reader = new PacketReader(null, new byte[] { 1, 0, 0 });
            reader.ReadUTF32String();
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var reader = new PacketReader(null, new byte[] { 1, 2 });
            reader.ReadBytes(new byte[3]);
        });
    }

    [Test]
    public void FixedLengthReadsAreClampedToTheBuffer()
    {
        var reader = new PacketReader(null, new byte[] { (byte)'a', (byte)'b', 0, 0 });
        Assert.That(reader.ReadStringFixed(System.Text.Encoding.ASCII, 100), Is.EqualTo("ab"));
        Assert.That(reader.ReadPosition, Is.EqualTo(4));

        reader = new PacketReader(null, new byte[] { 1, 0, 2, 0, 3 });
        Assert.That(reader.ReadArrayFixed<short>(10).ToArray(), Is.EqualTo(new short[] { 1, 2 }));
        // The odd trailing byte is consumed but not returned
        Assert.That(reader.ReadPosition, Is.EqualTo(5));
    }

    // ---------------------------------------------------------------- IsValid

    private static IEnumerable<TestCaseData> InvalidUpdates()
    {
        foreach (var bad in new[] { float.NaN, -float.NaN, BitConverter.Int32BitsToSingle(0x7F800001), float.PositiveInfinity, float.NegativeInfinity })
        {
            for (int axis = 0; axis < 3; axis++)
            {
                var v = Vector3.Zero;
                v[axis] = bad;
                yield return new TestCaseData(Update(position: v)).SetName($"Position axis {axis} = {bad}");
                yield return new TestCaseData(Update(velocity: v)).SetName($"Velocity axis {axis} = {bad}");
                yield return new TestCaseData(Update(rotation: v)).SetName($"Rotation axis {axis} = {bad}");
            }
        }

        yield return new TestCaseData(Update(position: new Vector3(MathF.BitIncrement(100_000), 0, 0))).SetName("Position just above 100 km");
        yield return new TestCaseData(Update(position: new Vector3(0, 0, -MathF.BitIncrement(100_000)))).SetName("Position just below -100 km");
        yield return new TestCaseData(Update(position: new Vector3(float.MaxValue, 0, 0))).SetName("Position float.MaxValue");
        yield return new TestCaseData(Update(velocity: new Vector3(0, -MathF.BitIncrement(500), 0))).SetName("Velocity just above 500 m/s");
        yield return new TestCaseData(Update(velocity: new Vector3(float.MinValue, 0, 0))).SetName("Velocity float.MinValue");
    }

    [TestCaseSource(nameof(InvalidUpdates))]
    public void InvalidUpdatesAreRejected(PositionUpdateIn update)
    {
        Assert.That(update.IsValid(), Is.False);
    }

    private static IEnumerable<TestCaseData> ValidUpdates()
    {
        yield return new TestCaseData(Update()).SetName("All zero");
        yield return new TestCaseData(Update(position: new Vector3(100_000, -100_000, 100_000))).SetName("Position exactly at the limit");
        yield return new TestCaseData(Update(velocity: new Vector3(-500, 500, -500))).SetName("Velocity exactly at the limit");
        yield return new TestCaseData(Update(velocity: new Vector3(0, -499.9f, 0))).SetName("Long fall");
        yield return new TestCaseData(Update(position: new Vector3(-0f, -0f, -0f), velocity: new Vector3(-0f, 0, 0))).SetName("Negative zero");
        yield return new TestCaseData(Update(position: new Vector3(float.Epsilon, -float.Epsilon, 1e-40f),
            rotation: new Vector3(float.Epsilon, 0, -1e-42f), velocity: new Vector3(1e-45f, 0, 0))).SetName("Denormals");
        yield return new TestCaseData(Update(rotation: new Vector3(MathF.PI, -MathF.PI, 2 * MathF.PI))).SetName("Rotation at +-pi and 2pi");
        yield return new TestCaseData(Update(rotation: new Vector3(1e30f, -float.MaxValue, float.MaxValue))).SetName("Huge finite rotation");
        yield return new TestCaseData(Update(normalizedPosition: 1.0001f)).SetName("Spline slightly above 1");
        yield return new TestCaseData(Update(normalizedPosition: -0.0001f)).SetName("Spline slightly below 0");
        yield return new TestCaseData(Update(normalizedPosition: float.NaN)).SetName("Spline NaN");
        yield return new TestCaseData(Update(normalizedPosition: float.PositiveInfinity)).SetName("Spline infinity");
        yield return new TestCaseData(Update(normalizedPosition: -1e30f)).SetName("Spline huge negative");
        yield return new TestCaseData(Update(gear: 255, rpm: ushort.MaxValue, performanceDelta: short.MinValue)).SetName("Extreme gear rpm delta");
        yield return new TestCaseData(Update(flags: (CarStatusFlags)(-1))).SetName("All status flag bits");
        yield return new TestCaseData(Update(sequenceId: 255, timestamp: uint.MaxValue)).SetName("Max sequence id and timestamp");
    }

    /// <summary>An invalid update disconnects the client, so anything a legitimate client can send must pass.</summary>
    [TestCaseSource(nameof(ValidUpdates))]
    public void OddButHarmlessUpdatesDoNotDisconnect(PositionUpdateIn update)
    {
        Assert.That(update.IsValid(), Is.True);
    }

    [Test]
    public void IsValidMatchesTheReferencePredicateForRandomBitPatterns()
    {
        var random = new Random(1234);
        for (int i = 0; i < 20_000; i++)
        {
            // Mix fully random bits (mostly huge or NaN) with plausible values, so both branches are well covered
            Vector3 Pick() => random.Next(3) switch
            {
                0 => RandomVectorBits(random),
                1 => new Vector3((float)(random.NextDouble() * 2 - 1) * 1000, (float)(random.NextDouble() * 2 - 1) * 1000, (float)(random.NextDouble() * 2 - 1) * 1000),
                _ => Vector3.Zero,
            };

            var update = Update(Pick(), Pick(), Pick(), (byte)random.Next(256), (uint)random.NextInt64(0, uint.MaxValue + 1L),
                (ushort)random.Next(65536), (byte)random.Next(256), (short)random.Next(short.MinValue, short.MaxValue + 1),
                RandomFloatBits(random), (CarStatusFlags)random.Next());

            Assert.That(update.IsValid(), Is.EqualTo(ExpectedValid(update)),
                $"iteration {i}: position {update.Position}, rotation {update.Rotation}, velocity {update.Velocity}");
        }
    }

    // ---------------------------------------------------------------- values that pass IsValid, downstream

    [TestCase(float.NaN, 0.5f)]
    [TestCase(float.PositiveInfinity, 0.5f)]
    [TestCase(0.5f, float.NegativeInfinity)]
    [TestCase(1e30f, 0.25f)]
    [TestCase(-1e30f, 0.25f)]
    [TestCase(1.0001f, 0.0001f)]
    [TestCase(-0.0001f, 0.9999f)]
    [TestCase(float.MaxValue, float.MinValue)]
    public void TrackDeltaOfOddSplineValuesIsNaNOrWithinHalfALap(float from, float to)
    {
        float delta = ConnectionGhostAnalysis.SignedTrackDelta(from, to);

        Assert.That(float.IsNaN(delta) || (delta > -0.5f && delta <= 0.5f), Is.True, $"delta {delta}");
    }

    [Test]
    public void ClearanceOfValidButExtremeUpdatesIsNeverNaN()
    {
        // Largest distance and relative speed IsValid lets through
        var far = new Vector3(100_000, 100_000, 100_000);
        float distance = Vector3.Distance(far, -far);
        var v = new Vector3(500, -500, 500);

        float clearance = ConnectionGhostAnalysis.EffectiveClearance(distance, v, -v, 2);

        Assert.That(float.IsFinite(clearance), Is.True);
        Assert.That(ConnectionGhostAnalysis.EffectiveClearance(float.NaN, v, -v, 2), Is.Zero);
    }

    // ---------------------------------------------------------------- ping responses

    private static PingResponse ReadPong(byte[] datagram, int size)
    {
        var reader = new PacketReader(null, datagram.AsMemory(0, size));
        Assert.That((ACServerProtocol)reader.Read<byte>(), Is.EqualTo(ACServerProtocol.PingPong));
        return reader.ReadPacket<PingResponse>();
    }

    [Test]
    public void PingResponseRoundTripsAndTruncationsAreZeroPadded()
    {
        var buffer = new byte[64];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(new PingResponse { Time = unchecked((int)0xDEADBEEF), ClientTime = -2 });
        Assert.That(length, Is.EqualTo(9));

        var full = ReadPong(buffer, length);
        Assert.That(full.Time, Is.EqualTo(unchecked((int)0xDEADBEEF)));
        Assert.That(full.ClientTime, Is.EqualTo(-2));

        for (int size = 1; size < length; size++)
        {
            var pong = ReadPong(buffer, size);
            int timeBytes = Math.Clamp(size - 1, 0, 4);
            int clientBytes = Math.Clamp(size - 5, 0, 4);
            Assert.That((uint)pong.Time, Is.EqualTo(timeBytes == 0 ? 0 : 0xDEADBEEF & (uint)((1L << (8 * timeBytes)) - 1)), $"size {size}");
            Assert.That((uint)pong.ClientTime, Is.EqualTo(clientBytes == 0 ? 0 : 0xFFFFFFFE & (uint)((1L << (8 * clientBytes)) - 1)), $"size {size}");
        }
    }

    /// <summary>Feeds a parsed pong into ClockSync exactly like ACUdpServer does.</summary>
    private static bool Apply(ClockSync sync, long serverNow, PingResponse pong)
        => sync.AddSample(serverNow, (uint)pong.Time, (uint)pong.ClientTime);

    /// <summary>ClockSync level only: ACUdpServer drops pongs shorter than 9 bytes before they get here, see UdpDatagramGuardTests.</summary>
    [Test]
    public void AnEmptyPongIsOnlyAcceptedInTheFirstTenSecondsOfServerUptime()
    {
        var empty = ReadPong([(byte)ACServerProtocol.PingPong], 1);

        // Time 0 means a ping sent at server start: plausible only while the server is younger than MaxRoundTripTimeMs
        Assert.That(Apply(new ClockSync(), 5_000, empty), Is.True);
        Assert.That(Apply(new ClockSync(), ClockSync.MaxRoundTripTimeMs + 1, empty), Is.False);
        Assert.That(Apply(new ClockSync(), 3_600_000, empty), Is.False);
    }

    [Test]
    public void PongsFromTheFutureOrTooFarInThePastAreDiscardedWithoutTouchingTheEstimate()
    {
        var sync = new ClockSync();
        const long now = 1_000_000;
        Assert.That(Apply(sync, now, new PingResponse { Time = (int)(now - 80), ClientTime = 5_000 }), Is.True);
        int offset = sync.Offset;
        ushort ping = sync.Ping;

        Assert.That(Apply(sync, now + 100, new PingResponse { Time = (int)(now + 101), ClientTime = 5_000 }), Is.False, "future");
        Assert.That(Apply(sync, now + 100, new PingResponse { Time = (int)(now + 100 - ClockSync.MaxRoundTripTimeMs - 1), ClientTime = 5_000 }), Is.False, "too old");
        Assert.That(Apply(sync, now + 100, new PingResponse { Time = int.MinValue, ClientTime = int.MaxValue }), Is.False, "absurd");

        Assert.That(sync.Offset, Is.EqualTo(offset));
        Assert.That(sync.Ping, Is.EqualTo(ping));
    }

    [Test]
    public void DuplicatedAndReplayedPongsAreDiscarded()
    {
        var sync = new ClockSync();
        var first = new PingResponse { Time = 10_000, ClientTime = 1_000 };
        var second = new PingResponse { Time = 11_000, ClientTime = 2_000 };

        Assert.That(Apply(sync, 10_050, first), Is.True);
        Assert.That(Apply(sync, 11_050, second), Is.True);
        int offset = sync.Offset;
        int accepted = sync.AcceptedSamples;

        Assert.That(Apply(sync, 11_060, second), Is.False, "duplicate");
        Assert.That(Apply(sync, 11_070, first), Is.False, "replay of an older ping");
        // A replay with a forged client time is still rejected by the echoed send time
        Assert.That(Apply(sync, 11_080, new PingResponse { Time = 11_000, ClientTime = 999_999 }), Is.False);

        Assert.That(sync.Offset, Is.EqualTo(offset));
        Assert.That(sync.AcceptedSamples, Is.EqualTo(accepted));
    }

    [TestCase(int.MaxValue - 500L)]
    [TestCase(uint.MaxValue - 500L)]
    [TestCase(5L * uint.MaxValue - 500L)]
    public void PongsAcrossTheSignedAndUnsignedWrapOfTheEchoedTimeAreAccepted(long start)
    {
        var sync = new ClockSync();
        for (long send = start; send < start + 2_000; send += 250)
        {
            // The server sends (int)ServerTimeMilliseconds, the client echoes it unchanged
            var pong = new PingResponse { Time = unchecked((int)send), ClientTime = unchecked((int)(send + 30 - 777)) };
            Assert.That(Apply(sync, send + 60, pong), Is.True, $"send {send}");
            Assert.That(sync.Ping, Is.EqualTo(60));
            Assert.That(sync.Offset, Is.EqualTo(777));
        }
    }

    [Test]
    public void RandomHostilePongsNeverProduceAnOutOfRangePing()
    {
        var random = new Random(99);
        var sync = new ClockSync();
        long now = 1_000_000;
        for (int i = 0; i < 50_000; i++)
        {
            now += random.Next(0, 200);
            var pong = new PingResponse { Time = random.Next(4) == 0 ? random.Next() : (int)(now - random.Next(-1000, 12_000)), ClientTime = random.Next() };
            int offsetBefore = sync.Offset;
            ushort pingBefore = sync.Ping;

            bool accepted = Apply(sync, now, pong);

            Assert.That(sync.RoundTripTimeMs, Is.InRange(0, ClockSync.MaxRoundTripTimeMs));
            if (!accepted)
            {
                Assert.That(sync.Offset, Is.EqualTo(offsetBefore));
                Assert.That(sync.Ping, Is.EqualTo(pingBefore));
            }
        }
    }
}
