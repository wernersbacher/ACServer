using System.Numerics;
using System.Runtime.InteropServices;
using AssettoServer.Network.Udp;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

/// <summary>
/// ACUdpServer drops datagrams too short to carry a complete packet, because the packet reader pads missing bytes with
/// zeros: a truncated position update would teleport the car to the origin, an empty pong would feed time 0 into the
/// clock sync.
/// </summary>
public class UdpDatagramGuardTests
{
    private static int SerializedLength<T>(in T packet) where T : IOutgoingNetworkPacket
    {
        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        return writer.WritePacket(in packet);
    }

    [Test]
    public void PositionUpdateNeedsTheFullStruct()
    {
        Assert.That(ACUdpServer.MinimumDatagramSize(ACServerProtocol.PositionUpdate), Is.EqualTo(1 + 61));
        Assert.That(ACUdpServer.MinimumDatagramSize(ACServerProtocol.PositionUpdate), Is.EqualTo(1 + Marshal.SizeOf<PositionUpdateIn>()));
    }

    [Test]
    public void ACompletePositionUpdateAsTheClientWritesItPassesTheGuard()
    {
        // Must never be stricter than the real packet, or every update of every client would be dropped
        var update = new PositionUpdateIn(7, 123_456, new Vector3(1, 2, 3), new Vector3(0.1f, 0.2f, 0.3f), new Vector3(10, 0, 5),
            1, 2, 3, 4, 100, 101, 5000, 4, 0, 0, 255, 0.25f);

        Assert.That(SerializedLength(in update), Is.EqualTo(ACUdpServer.MinimumDatagramSize(ACServerProtocol.PositionUpdate)));
    }

    [Test]
    public void ACompletePingResponsePassesTheGuard()
    {
        var pong = new PingResponse { Time = 1, ClientTime = 2 };

        Assert.That(ACUdpServer.MinimumDatagramSize(ACServerProtocol.PingPong), Is.EqualTo(9));
        Assert.That(SerializedLength(in pong), Is.EqualTo(ACUdpServer.MinimumDatagramSize(ACServerProtocol.PingPong)));
    }

    [TestCase(ACServerProtocol.CarConnect, 2)]
    [TestCase(ACServerProtocol.SessionRequest, 2)]
    [TestCase(ACServerProtocol.Extended, 2)]
    [TestCase(ACServerProtocol.LobbyCheck, 1)]
    public void PacketsWithAShortPayloadNeedTheirFirstByte(ACServerProtocol id, int expected)
    {
        Assert.That(ACUdpServer.MinimumDatagramSize(id), Is.EqualTo(expected));
    }

    [Test]
    public void EveryPacketIdNeedsAtLeastItsOwnByte()
    {
        for (int id = 0; id <= byte.MaxValue; id++)
        {
            int minimum = ACUdpServer.MinimumDatagramSize((ACServerProtocol)id);
            Assert.That(minimum, Is.InRange(1, 1500), $"packet id {id}");
        }
    }

    [Test]
    public void TheGuardSizeIsExactlyWhatTheReaderConsumes()
    {
        // The smallest size the guard lets through is exactly the size at which the reader no longer pads with zeros
        int minimum = ACUdpServer.MinimumDatagramSize(ACServerProtocol.PositionUpdate);
        var datagram = new byte[minimum];
        datagram[0] = (byte)ACServerProtocol.PositionUpdate;
        var reader = new PacketReader(null, datagram.AsMemory(0, minimum));
        reader.Read<byte>();
        reader.Read<PositionUpdateIn>();
        Assert.That(reader.ReadPosition, Is.EqualTo(minimum));
    }
}
