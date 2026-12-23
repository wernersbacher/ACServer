using System.Diagnostics;

namespace AssettoServer.LoadTest;

/// <summary>
/// How long position updates take from one driver through the server to the others. All drivers run in this process, so
/// both ends use the same clock. Contains the network and the scheduling of this process as well.
/// </summary>
internal sealed class ForwardLatency
{
    private const int BinsPerMs = 10;
    private const int MaxMs = 1000;
    private const int GroupStart = 3;

    // Send time per car and sequence id
    private readonly long[,] _sentAt = new long[256, 256];
    private readonly long[] _bins = new long[MaxMs * BinsPerMs + 1];
    private long _sent;
    private long _received;

    public void Sent(byte car, byte sequenceId)
    {
        Volatile.Write(ref _sentAt[car, sequenceId], Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _sent);
    }

    /// <summary>Takes a CSP custom update packet: packet id, message type, count, then the cars in groups of equal size.</summary>
    public void Received(ReadOnlySpan<byte> packet)
    {
        int count = packet[2];
        if (count == 0) return;

        long now = Stopwatch.GetTimestamp();
        int groupSize = (packet.Length - GroupStart) / count;
        for (int i = 0; i < count; i++)
        {
            int group = GroupStart + i * groupSize;
            long sentAt = Volatile.Read(ref _sentAt[packet[group], packet[group + 1]]);
            if (sentAt == 0) continue;

            double ms = (now - sentAt) * 1000d / Stopwatch.Frequency;
            Interlocked.Increment(ref _bins[(int)Math.Clamp(ms * BinsPerMs, 0, _bins.Length - 1)]);
            Interlocked.Increment(ref _received);
        }
    }

    /// <param name="receivers">Drivers each update is meant for</param>
    public void Print(int receivers)
    {
        if (_received == 0 || receivers == 0) return;

        Console.WriteLine($"Position updates driver to driver: median {Percentile(0.5):F1} ms, 95 % {Percentile(0.95):F1} ms, "
                          + $"99 % {Percentile(0.99):F1} ms, delivered {100d * _received / (_sent * receivers):F1} %.");
    }

    private double Percentile(double share)
    {
        long rank = (long)Math.Ceiling(_received * share);
        long seen = 0;
        for (int i = 0; i < _bins.Length; i++)
        {
            seen += _bins[i];
            if (seen >= rank) return (i + 0.5) / BinsPerMs;
        }

        return MaxMs;
    }
}
