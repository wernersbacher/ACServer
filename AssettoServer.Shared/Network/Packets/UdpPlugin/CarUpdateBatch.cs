namespace AssettoServer.Shared.Network.Packets.UdpPlugin;

/// <summary>
/// Fork extension of the UDP plugin protocol: <c>u8 type (0x5A), u8 count</c>, then <c>count</c> entries that are each
/// exactly a <see cref="CarUpdate"/> without its type byte. Sent instead of one <see cref="CarUpdate"/> per car once the
/// plugin asked for it with <see cref="UdpPluginProtocol.EnableCarUpdateBatch"/>.
/// </summary>
/// <remarks>
/// Fills a caller owned buffer without allocating: <see cref="Add"/> entries until it reports the batch full, then
/// <see cref="Complete"/> writes the header, returns the datagram length and starts the next batch.
/// </remarks>
public struct CarUpdateBatch
{
    public const int HeaderSize = 2;
    /// <summary>u8 carId, 3 x f32 position, 3 x f32 velocity, u8 gear, u16 engineRpm, f32 normalizedSplinePosition</summary>
    public const int EntrySize = 32;
    /// <summary>Keeps a datagram below the 1024 bytes the receiver reads: 2 + 31 * 32 = 994.</summary>
    public const int MaxEntries = 31;
    public const int MaxSize = HeaderSize + MaxEntries * EntrySize;

    private readonly byte[] _buffer;

    public int Count { get; private set; }

    public CarUpdateBatch(byte[] buffer)
    {
        if (buffer.Length < MaxSize)
            throw new ArgumentException($"Buffer needs at least {MaxSize} bytes", nameof(buffer));
        _buffer = buffer;
        Count = 0;
    }

    /// <summary>Adds an entry; true when the batch is full and must be completed before the next one.</summary>
    public bool Add(in CarUpdate update)
    {
        if (Count >= MaxEntries)
            throw new InvalidOperationException("Car update batch is full");

        var writer = new PacketWriter(_buffer.AsMemory(HeaderSize + Count * EntrySize, EntrySize));
        update.WriteBody(ref writer);
        Count++;
        return Count == MaxEntries;
    }

    /// <summary>Writes the header and returns the datagram length (0 for an empty batch); the next batch starts empty.</summary>
    public int Complete()
    {
        if (Count == 0)
            return 0;

        _buffer[0] = (byte)UdpPluginProtocol.CarUpdateBatch;
        _buffer[1] = (byte)Count;
        int length = HeaderSize + Count * EntrySize;
        Count = 0;
        return length;
    }
}
