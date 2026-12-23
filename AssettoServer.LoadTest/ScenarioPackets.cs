using System.Globalization;
using System.Numerics;
using System.Text;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.LoadTest;

internal readonly record struct SectorPacket(byte Index, uint TimeMs, byte Cuts) : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.SectorSplit);
        writer.Write(Index);
        writer.Write(TimeMs);
        writer.Write(Cuts);
    }
}

internal readonly record struct LapPacket(uint Timestamp, uint TimeMs, int[] SectorsMs, byte Cuts, byte Lap) : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.LapCompleted);
        writer.Write(Timestamp);
        writer.Write(TimeMs);
        writer.Write((byte)SectorsMs.Length);
        foreach (int sector in SectorsMs)
            writer.Write((uint)sector);
        writer.Write(Cuts);
        writer.Write(Lap);
    }
}

/// <summary>A collision (<paramref name="OtherCar"/> null: with the environment).</summary>
internal readonly record struct CollisionPacket(byte? OtherCar, float SpeedKmh, Vector3 Position) : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.ClientEvent);
        writer.Write((short)1);
        writer.Write(OtherCar.HasValue ? ClientEventType.CollisionWithCar : ClientEventType.CollisionWithEnv);
        if (OtherCar is { } car)
            writer.Write(car);
        writer.Write(SpeedKmh);
        writer.Write(Position);
        writer.Write(Vector3.Zero);
    }
}

internal readonly record struct JumpStartPacket : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.ClientEvent);
        writer.Write((short)1);
        writer.Write(ClientEventType.JumpStartPenalty);
    }
}

internal readonly record struct TyrePacket(string Compound) : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.TyreCompoundChange);
        writer.WriteUTF8String(Compound);
    }
}

/// <summary>One frame of the CSP online event of ACPitwall's Steward app.</summary>
internal readonly record struct AppMessageFrame(string Frame) : IOutgoingNetworkPacket
{
    public void ToWriter(ref PacketWriter writer)
    {
        writer.Write(ACServerProtocol.Extended);
        writer.Write(CSPMessageTypeTcp.ClientMessage);
        writer.Write(CSPClientMessageType.LuaMessage);
        writer.Write(AppMessageFrames.EventType);
        writer.WriteStringFixed(Frame, Encoding.UTF8, AppMessageFrames.FrameCapacity, false);
    }
}

/// <summary>
/// The client side of the app messages (docs/acpitwall-bridge.md, "The online event"): splits messages into frames and puts
/// received frames together again.
/// </summary>
internal sealed class AppMessageFrames
{
    /// <summary>Type of the online event ACPitwall_steward.</summary>
    public const uint EventType = 0x34C2128F;
    public const int FrameCapacity = 1000;
    /// <summary>The longest message the server takes from a client.</summary>
    public const int MaxMessage = 16 * 1024;
    private const int MaxChunk = 960;

    private readonly StringBuilder _message = new();
    private int _nextPart;

    public static bool IsText(string text) => text.All(c => c is >= ' ' and <= '~');

    public static IEnumerable<string> Split(ushort number, string message)
    {
        int parts = Math.Max(1, (message.Length + MaxChunk - 1) / MaxChunk);
        for (int part = 0; part < parts; part++)
        {
            int start = part * MaxChunk;
            yield return string.Create(CultureInfo.InvariantCulture,
                $"{number}.{part}.{parts}:{message.AsSpan(start, Math.Min(MaxChunk, message.Length - start))}");
        }
    }

    /// <summary>Takes the next frame and returns the message once it is complete. Frames arrive in order (TCP).</summary>
    public string? Add(string frame)
    {
        int colon = frame.IndexOf(':');
        string[] header = colon < 0 ? [] : frame[..colon].Split('.');
        if (header.Length != 3 || !int.TryParse(header[1], out int part) || !int.TryParse(header[2], out int parts))
            throw new IOException($"The server sent an invalid app message frame: {frame}");

        if (part == 0)
            _message.Clear();
        else if (part != _nextPart)
            throw new IOException($"The server sent app message frame {part} instead of {_nextPart}.");
        _message.Append(frame, colon + 1, frame.Length - colon - 1);
        _nextPart = part + 1;
        return _nextPart == parts ? _message.ToString() : null;
    }
}
