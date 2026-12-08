using System;
using System.Globalization;
using System.Numerics;
using AssettoServer.Network.Tcp;

namespace AssettoServer.Server;

/// <summary>
/// Builds the server events for ACPitwall (<see cref="StewardEvent"/>) from what the clients send and puts them into the
/// <see cref="StewardEventQueue"/>. It only reads values and queues: nothing here waits, so the game loop is never held
/// up, and kinds ACPitwall did not ask for are not even built.
/// </summary>
internal sealed class ServerStewardEventSource
{
    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly Func<long> _wallClock;

    public ServerStewardEventSource(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager)
        : this(queue, sessionManager, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    {
        entryCarManager.ClientConnected += (client, _) => Attach(client);
        sessionManager.CarSentToPits += (client, reason) =>
            Add(StewardEventKinds.PitTeleport, client, e => e.WithPosition(client.EntryCar.Status.Position) with { Reason = reason });
        sessionManager.CarReset += (car, position) =>
        {
            if (car.Client is { } client)
                Add(StewardEventKinds.CarReset, client, e => e.WithPosition(position) with { Reason = StewardEventReasons.Reset });
        };
    }

    private ServerStewardEventSource(StewardEventQueue queue, SessionManager sessionManager, Func<long> wallClock)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        _wallClock = wallClock;
    }

    private void Attach(ACTcpClient client)
    {
        client.TyreCompoundChange += (sender, args) =>
            Add(StewardEventKinds.TyreCompound, sender, e => e with { Compound = args.Packet.CompoundName });
        client.MandatoryPitChanged += (sender, args) =>
            Add(StewardEventKinds.MandatoryPit, sender, e => e with { MandatoryPit = args.MandatoryPit });
        client.JumpStartPenalty += (sender, _) => Add(StewardEventKinds.JumpStart, sender, e => e);
        client.SectorSplit += (sender, args) =>
            Add(StewardEventKinds.SectorSplit, sender, e => e with { SplitIndex = args.Packet.SplitIndex, SplitTimeMs = args.Packet.SplitTime, Cuts = args.Packet.Cuts });
        client.Collision += (sender, args) =>
            Add(StewardEventKinds.Collision, sender, e => e.WithPosition(args.Position) with { OtherCarId = args.TargetCar?.SessionId, SpeedKmh = args.Speed });
    }

    private void Add(string kind, ACTcpClient client, Func<StewardEvent, StewardEvent> payload)
    {
        if (!_queue.IsWanted(kind) || client.Guid == 0)
            return;

        _queue.Add(payload(Event(kind, client.SessionId, client.Guid, _sessionManager.StewardSession, _sessionManager.CurrentSessionIndex,
            _sessionManager.ServerTimeMilliseconds, _wallClock())));
    }

    /// <summary>The fields every event has.</summary>
    internal static StewardEvent Event(string kind, int carId, ulong guid, int session, int sessionIndex, long serverTimeMs, long wallTimeMs) =>
        new(kind, carId, guid.ToString(CultureInfo.InvariantCulture), session, sessionIndex, serverTimeMs, wallTimeMs);
}
