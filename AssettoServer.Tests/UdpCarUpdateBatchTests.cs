using System.Numerics;
using AssettoServer.Network.Udp;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.UdpPlugin;

namespace AssettoServer.Tests;

/// <summary>
/// The fork's batched car updates of the UDP plugin protocol (0xE0 turns them on, 0x5A carries them): each entry must
/// be exactly a CarUpdate (0x35) without its type byte, so a receiver decodes both with the same code.
/// </summary>
public class UdpCarUpdateBatchTests
{
    private static CarUpdate Update(int i) => new()
    {
        SessionId = (byte)i,
        Position = new Vector3(i + 0.5f, -i * 2.25f, 1000.125f + i),
        Velocity = new Vector3(-3.5f, 0.75f, i * 10f),
        Gear = (byte)(i % 8),
        EngineRpm = (ushort)(1000 + i * 97),
        NormalizedSplinePosition = i / 64f,
    };

    private static byte[] Single(in CarUpdate update)
    {
        var buffer = new byte[64];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(in update);
        return buffer.AsSpan(0, length).ToArray();
    }

    [Test]
    public void ProtocolIdsAreTheAgreedOnes()
    {
        Assert.That((byte)UdpPluginProtocol.CarUpdateBatch, Is.EqualTo(0x5A));
        Assert.That((byte)UdpPluginProtocol.EnableCarUpdateBatch, Is.EqualTo(0xE0));
        Assert.That(Enum.GetValues<UdpPluginProtocol>().Count(p => (byte)p == 0x5A), Is.EqualTo(1));
        Assert.That(Enum.GetValues<UdpPluginProtocol>().Count(p => (byte)p == 0xE0), Is.EqualTo(1));
    }

    [Test]
    public void AnEntryIsTheCarUpdateWithoutItsTypeByte()
    {
        byte[] single = Single(Update(5));
        Assert.That(single.Length, Is.EqualTo(1 + CarUpdateBatch.EntrySize));
        Assert.That(single[0], Is.EqualTo((byte)UdpPluginProtocol.CarUpdate));

        var buffer = new byte[CarUpdateBatch.MaxSize];
        var batch = new CarUpdateBatch(buffer);
        batch.Add(Update(5));
        int length = batch.Complete();

        Assert.That(length, Is.EqualTo(2 + 32));
        Assert.That(buffer[0], Is.EqualTo(0x5A));
        Assert.That(buffer[1], Is.EqualTo(1));
        Assert.That(buffer.AsSpan(2, 32).ToArray(), Is.EqualTo(single.AsSpan(1).ToArray()));
    }

    [Test]
    public void EntriesFollowEachOtherByteForByte()
    {
        var buffer = new byte[CarUpdateBatch.MaxSize];
        var batch = new CarUpdateBatch(buffer);
        for (int i = 0; i < 3; i++)
            batch.Add(Update(i));
        int length = batch.Complete();

        Assert.That(length, Is.EqualTo(2 + 3 * 32));
        Assert.That(buffer[1], Is.EqualTo(3));
        for (int i = 0; i < 3; i++)
        {
            Assert.That(buffer.AsSpan(2 + i * 32, 32).ToArray(), Is.EqualTo(Single(Update(i)).AsSpan(1).ToArray()), $"entry {i}");
        }
    }

    [Test]
    public void FiftyCarsGoIntoTwoDatagramsOf31And19()
    {
        var buffer = new byte[4096];
        var batch = new CarUpdateBatch(buffer);
        var datagrams = new List<byte[]>();
        for (int i = 0; i < 50; i++)
        {
            if (batch.Add(Update(i)))
                datagrams.Add(buffer.AsSpan(0, batch.Complete()).ToArray());
        }
        int rest = batch.Complete();
        if (rest > 0)
            datagrams.Add(buffer.AsSpan(0, rest).ToArray());

        Assert.That(datagrams.Select(d => d.Length), Is.EqualTo(new[] { 994, 2 + 19 * 32 }));
        Assert.That(datagrams.Select(d => (int)d[1]), Is.EqualTo(new[] { 31, 19 }));
        Assert.That(datagrams.All(d => d[0] == 0x5A && d.Length <= 1024));
        // carIds in order across both datagrams
        var carIds = datagrams.SelectMany(d => Enumerable.Range(0, d[1]).Select(e => (int)d[2 + e * 32]));
        Assert.That(carIds, Is.EqualTo(Enumerable.Range(0, 50)));
    }

    [Test]
    public void ExactlyFullBatchLeavesNothingToSend()
    {
        var batch = new CarUpdateBatch(new byte[CarUpdateBatch.MaxSize]);
        for (int i = 0; i < 30; i++)
            Assert.That(batch.Add(Update(i)), Is.False);
        Assert.That(batch.Add(Update(30)), Is.True);
        Assert.That(batch.Complete(), Is.EqualTo(CarUpdateBatch.MaxSize));
        Assert.That(batch.Complete(), Is.Zero);
    }

    [Test]
    public void AnEmptyBatchSendsNothing()
    {
        var batch = new CarUpdateBatch(new byte[CarUpdateBatch.MaxSize]);
        Assert.That(batch.Complete(), Is.Zero);
    }

    [Test]
    public void AddingToAFullBatchThrows()
    {
        var batch = new CarUpdateBatch(new byte[CarUpdateBatch.MaxSize]);
        for (int i = 0; i < CarUpdateBatch.MaxEntries; i++)
            batch.Add(Update(i));
        Assert.Throws<InvalidOperationException>(() => batch.Add(Update(31)));
    }

    [Test]
    public void TheToggleFollowsTheVersionByte()
    {
        var mode = new CarUpdateBatchMode();
        Assert.That(mode.Enabled, Is.False, "the original protocol is the default");

        mode.Apply(new byte[] { 1 });
        Assert.That(mode.Enabled, Is.True);

        mode.Apply(new byte[] { 1 });
        Assert.That(mode.Enabled, Is.True);

        mode.Apply(new byte[] { 0 });
        Assert.That(mode.Enabled, Is.False);
    }

    [TestCase(new byte[] { 2 })]
    [TestCase(new byte[] { 0xFF })]
    [TestCase(new byte[0])]
    public void UnknownOrMissingVersionsAreIgnored(byte[] payload)
    {
        var mode = new CarUpdateBatchMode();
        mode.Apply(new byte[] { 1 });

        mode.Apply(payload);
        Assert.That(mode.Enabled, Is.True);
    }
}
