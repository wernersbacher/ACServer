using System.Collections.Concurrent;
using System.Diagnostics;

namespace AssettoServer.LoadTest;

internal enum GhostScenarioKind
{
    /// <summary>No position update for 2 s.</summary>
    Timeout,
    /// <summary>30 % of the position updates are lost.</summary>
    PacketLoss,
    /// <summary>Two of three position updates are never sent, without gaps in the sequence ids (low client frame rate).</summary>
    LowRate,
    /// <summary>Pings are answered 500 ms late.</summary>
    HighPing,
    /// <summary>Dropouts of 0.9 s, 10 % loss and a ping of 250 ms, each below the default limits: no ghost.</summary>
    BelowLimits,
    /// <summary>Like Timeout, but another car stands 3 m away until long after the connection is stable again.</summary>
    Clearance,
    /// <summary>Six dropouts of 1.3 s: five ghost phases, the sixth one disconnects.</summary>
    Kick,
    /// <summary>The dropouts of Kick for every driver at once, as when the server's line fails: ghosts, but nobody is disconnected.</summary>
    ServerOutage
}

internal enum PositionFate
{
    Send,
    /// <summary>Lost on the way: the sequence id is used up.</summary>
    Lose,
    /// <summary>Never sent by the client: the next update takes the sequence id.</summary>
    Skip
}

/// <summary>
/// A connection problem of the first driver (ServerOutage: of all drivers) on a fixed timeline, and what the other drivers have to see of it with the
/// default ConnectionGhosting configuration. Times are seconds since the drivers started sending.
/// </summary>
internal sealed record GhostScenario(GhostScenarioKind Kind, double FaultStart, double FaultEnd, double Duration,
    double GhostAfterMin, double GhostAfterMax, double RecoverAfterMin, double RecoverAfterMax)
{
    public const double ClearanceUntil = 18;
    private const double KickPeriod = 8;
    private const double KickOutage = 1.3;
    private const int KickOutages = 6;

    public int PongDelayMs => Kind switch
    {
        GhostScenarioKind.HighPing => 500,
        GhostScenarioKind.BelowLimits => 250,
        _ => 0
    };

    public static GhostScenario Create(GhostScenarioKind kind) => kind switch
    {
        GhostScenarioKind.Timeout => new(kind, 5, 7, 18, 0.9, 1.5, 3, 7),
        GhostScenarioKind.PacketLoss => new(kind, 5, 15, 26, 2, 5, 3, 7),
        GhostScenarioKind.LowRate => new(kind, 5, 15, 26, 2, 5, 3, 7),
        GhostScenarioKind.HighPing => new(kind, 5, 25, 36, 4, 8, 4, 8),
        GhostScenarioKind.BelowLimits => new(kind, 5, 35, 40, 0, 0, 0, 0),
        GhostScenarioKind.Clearance => new(kind, 5, 7, 24, 0.9, 1.5, ClearanceUntil - 7, ClearanceUntil - 7 + 1),
        GhostScenarioKind.Kick or GhostScenarioKind.ServerOutage => new(kind, 5, 5 + KickOutages * KickPeriod, 5 + KickOutages * KickPeriod, 0, 0, 0, 0),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public bool Affects(int driver) => driver == 1 || Kind == GhostScenarioKind.ServerOutage;

    private bool IsActive(double time) => time >= FaultStart && time < FaultEnd;

    public PositionFate Fate(double time, int tick)
    {
        if (!IsActive(time)) return PositionFate.Send;

        double sinceStart = time - FaultStart;
        return Kind switch
        {
            GhostScenarioKind.Timeout or GhostScenarioKind.Clearance => PositionFate.Lose,
            GhostScenarioKind.PacketLoss => tick % 10 < 3 ? PositionFate.Lose : PositionFate.Send,
            GhostScenarioKind.LowRate => tick % 3 == 0 ? PositionFate.Send : PositionFate.Skip,
            // First the dropouts far apart, then steady loss, so that each stays below its limit
            GhostScenarioKind.BelowLimits when sinceStart < 15 => sinceStart % 5 < 0.9 ? PositionFate.Lose : PositionFate.Send,
            GhostScenarioKind.BelowLimits => tick % 10 == 0 ? PositionFate.Lose : PositionFate.Send,
            GhostScenarioKind.Kick or GhostScenarioKind.ServerOutage => sinceStart % KickPeriod < KickOutage ? PositionFate.Lose : PositionFate.Send,
            _ => PositionFate.Send
        };
    }

    public int PongDelay(double time) => IsActive(time) ? PongDelayMs : 0;

    /// <returns>What did not go as expected, empty if everything did</returns>
    public List<string> Verify(CollisionLog log, byte ghostSlot, IReadOnlyCollection<int> observers, double? kickedAt)
    {
        var errors = new List<string>();
        foreach (int observer in observers)
        {
            var seen = log.Entries.Where(e => e.Observer == observer && e.Slot == ghostSlot).OrderBy(e => e.Time).ToArray();
            var off = seen.Where(e => !e.Enabled).Select(e => e.Time).ToArray();
            var on = seen.Where(e => e.Enabled).Select(e => e.Time).ToArray();

            if (Kind == GhostScenarioKind.Kick)
            {
                if (off.Length != KickOutages)
                    errors.Add($"driver {observer} saw {off.Length} ghost phases instead of {KickOutages}");
                continue;
            }

            if (Kind == GhostScenarioKind.ServerOutage)
            {
                if (off.Length != KickOutages || on.Length != KickOutages)
                    errors.Add($"driver {observer} saw slot {ghostSlot} switched off {off.Length} and on {on.Length} times instead of {KickOutages} times each");
                continue;
            }

            if (Kind == GhostScenarioKind.BelowLimits)
            {
                if (seen.Length != 0)
                    errors.Add($"driver {observer} saw a ghost at {seen[0].Time:F1} s although every value was below its limit");
                continue;
            }

            if (off.Length != 1 || on.Length != 1)
            {
                errors.Add($"driver {observer} saw collisions switched off {off.Length} and on {on.Length} times instead of once each");
                continue;
            }

            double ghostAfter = off[0] - FaultStart, recoverAfter = on[0] - FaultEnd;
            if (ghostAfter < GhostAfterMin || ghostAfter > GhostAfterMax)
                errors.Add($"driver {observer}: ghost {ghostAfter:F1} s after the problem started, expected {GhostAfterMin:F1} to {GhostAfterMax:F1} s");
            if (recoverAfter < RecoverAfterMin || recoverAfter > RecoverAfterMax)
                errors.Add($"driver {observer}: collisions back {recoverAfter:F1} s after the problem ended, expected {RecoverAfterMin:F1} to {RecoverAfterMax:F1} s");
        }

        if (Kind == GhostScenarioKind.Kick && kickedAt == null)
            errors.Add("the first driver was not disconnected");
        if (Kind != GhostScenarioKind.Kick && kickedAt != null)
            errors.Add($"the first driver was disconnected at {kickedAt:F1} s");
        return errors;
    }
}

internal readonly record struct CollisionEntry(double Time, int Observer, byte Slot, bool Enabled);

/// <summary>Collision switches (AS_CollisionUpdate) as the drivers received them.</summary>
internal sealed class CollisionLog
{
    private long _started = Stopwatch.GetTimestamp();

    public ConcurrentQueue<CollisionEntry> Entries { get; } = new();
    public double Now => Stopwatch.GetElapsedTime(_started).TotalSeconds;

    public void Start() => _started = Stopwatch.GetTimestamp();

    public void Add(int observer, byte slot, bool enabled) => Entries.Enqueue(new CollisionEntry(Now, observer, slot, enabled));

    /// <summary>One line per switch: the first time any driver saw it and how many did.</summary>
    public void Print()
    {
        foreach (var slot in Entries.GroupBy(e => e.Slot).OrderBy(g => g.Key))
        {
            // The n-th switch a driver saw of a car is the same one for every driver
            var switches = slot.GroupBy(e => e.Observer)
                .SelectMany(g => g.OrderBy(e => e.Time).Select((e, index) => (Entry: e, Index: index)))
                .GroupBy(s => (s.Index, s.Entry.Enabled))
                .OrderBy(g => g.Min(s => s.Entry.Time));
            foreach (var group in switches)
                Console.WriteLine($"Slot {slot.Key}: collisions {(group.Key.Enabled ? "on" : "off")} at {group.Min(s => s.Entry.Time):F2} s, seen by {group.Count()} driver(s).");
        }
    }
}
