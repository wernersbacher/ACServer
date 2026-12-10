using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Shared.Network.Packets.Incoming;

public class CSPHandshakeOut : IIncomingNetworkPacket, IOutgoingNetworkPacket
{
    public uint Version;
    public bool IsWeatherFxActive;
    public InputMethod InputMethod;
    public bool IsRainFxActive;
    public ulong UniqueKey;
    
    public void FromReader(PacketReader reader)
    {
        Version = reader.Read<uint>();
        IsWeatherFxActive = reader.Read<bool>();
        InputMethod = reader.Read<InputMethod>();
        IsRainFxActive = reader.Read<bool>();
        reader.Read<byte>(); // Padding
        UniqueKey = reader.Read<ulong>();
    }

    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.Extended);
        writer.Write(CSPMessageTypeTcp.ClientMessage);
        writer.Write(CSPClientMessageType.HandshakeOut);
        writer.Write(Version);
        writer.Write(IsWeatherFxActive);
        writer.Write(InputMethod);
        writer.Write(IsRainFxActive);
        writer.Write((byte)0);
        writer.Write(UniqueKey);
    }
}
