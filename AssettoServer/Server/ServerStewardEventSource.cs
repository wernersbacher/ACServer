using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AssettoServer.Network.Tcp;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Builds the server events for ACPitwall (<see cref="StewardEvent"/>) from what the clients send and puts them into the
/// <see cref="StewardEventQueue"/>. It only reads values and queues: nothing here waits, so the game loop is never held
/// up, and kinds ACPitwall did not ask for are not even built. The kinds a client causes by what it sends go through a
/// limit per car (<see cref="StewardClientEventLimiter"/>), so one client cannot push the events of other cars out of
/// the bounded queue.
/// </summary>
internal sealed class ServerStewardEventSource
{
    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly Func<long> _wallClock;
    private readonly StewardClientEventLimiter _limiter = new(() => Environment.TickCount64);

    public ServerStewardEventSource(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager)
        : this(queue, sessionManager, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    {
        entryCarManager.ClientConnected += (client, _) => Attach(client);
        entryCarManager.ClientDisconnected += (client, _) => _limiter.Forget(client.SessionId, client.Guid);
        sessionManager.CarSentToPits += (client, reason) =>
        {
            // the client asks for the session itself (a SessionRequest packet), as often as it likes
            if (reason == StewardEventReasons.SessionRequest && !Allowed(StewardEventKinds.PitTeleport, client, () => _limiter.TrySessionRequest(client.SessionId, client.Guid)))
                return;
            Add(StewardEventKinds.PitTeleport, client, e => e.WithPosition(client.EntryCar.Status.Position) with { Reason = reason });
        };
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
        {
            var compound = args.Packet.CompoundName;
            if (Allowed(StewardEventKinds.TyreCompound, sender, () => _limiter.TryState(sender.SessionId, sender.Guid, _sessionManager.StewardSession, StewardEventKinds.TyreCompound, compound ?? "")))
                Add(StewardEventKinds.TyreCompound, sender, e => e with { Compound = compound });
        };
        client.MandatoryPitChanged += (sender, args) =>
        {
            var pending = args.MandatoryPit;
            if (Allowed(StewardEventKinds.MandatoryPit, sender, () => _limiter.TryState(sender.SessionId, sender.Guid, _sessionManager.StewardSession, StewardEventKinds.MandatoryPit, pending ? "1" : "0")))
                Add(StewardEventKinds.MandatoryPit, sender, e => e with { MandatoryPit = pending });
        };
        client.JumpStartPenalty += (sender, _) =>
        {
            if (Allowed(StewardEventKinds.JumpStart, sender, () => _limiter.TryTake(sender.SessionId, sender.Guid)))
                Add(StewardEventKinds.JumpStart, sender, e => e);
        };
        client.SectorSplit += (sender, args) =>
        {
            if (Allowed(StewardEventKinds.SectorSplit, sender, () => _limiter.TryTake(sender.SessionId, sender.Guid)))
                Add(StewardEventKinds.SectorSplit, sender, e => e with { SplitIndex = args.Packet.SplitIndex, SplitTimeMs = args.Packet.SplitTime, Cuts = args.Packet.Cuts });
        };
        client.Collision += (sender, args) =>
        {
            if (Allowed(StewardEventKinds.Collision, sender, () => _limiter.TryTake(sender.SessionId, sender.Guid)))
                Add(StewardEventKinds.Collision, sender, e => e.WithPosition(args.Position) with { OtherCarId = args.TargetCar?.SessionId, SpeedKmh = args.Speed });
        };
    }

    /// <summary>Asks the limiter only for kinds ACPitwall wants, so an unwanted kind takes nothing and records no state.</summary>
    private bool Allowed(string kind, ACTcpClient client, Func<bool> limit) =>
        _queue.IsWanted(kind) && client.Guid != 0 && limit();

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

/// <summary>
/// The limit per car for the server events a client causes by what it sends (tyre_compound, mandatory_pit, jump_start,
/// sector_split, collision and the pit_teleport of a SessionRequest): a token bucket per car (<see cref="Burst"/> at once,
/// <see cref="PerSecond"/> more per second), the state kinds (tyre_compound, mandatory_pit) only when the value changes
/// within the bridge session, and a pit_teleport of a SessionRequest at most every <see cref="SessionRequestIntervalMs"/>.
/// What it refuses is dropped and counted (debug log). Safe for concurrent use (every client has its own receive loop).
/// </summary>
internal sealed class StewardClientEventLimiter
{
    internal const double Burst = 32;
    internal const double PerSecond = 4;
    internal const long SessionRequestIntervalMs = 5000;

    private readonly object _lock = new();
    private readonly Dictionary<(int CarId, ulong Guid), State> _cars = new();
    private readonly Func<long> _clockMs;

    public StewardClientEventLimiter(Func<long> clockMs)
    {
        _clockMs = clockMs;
    }

    private sealed class State
    {
        public double Tokens = Burst;
        public long RefilledAt;
        public long? LastSessionRequest;
        public readonly Dictionary<string, (int Session, string Value)> Values = new(StringComparer.Ordinal);
        public long Refused;
    }

    /// <summary>The events refused since the start.</summary>
    public long Refused { get; private set; }

    /// <summary>Takes a token of the car; false when its bucket is empty.</summary>
    public bool TryTake(int carId, ulong guid)
    {
        lock (_lock)
            return Take(Get(carId, guid), "rate limit");
    }

    /// <summary>
    /// A state report (kind with value): false when the car reported the same value in the same bridge session before, or
    /// when its bucket is empty; otherwise the value is remembered.
    /// </summary>
    public bool TryState(int carId, ulong guid, int session, string kind, string value)
    {
        lock (_lock)
        {
            var state = Get(carId, guid);
            if (state.Values.TryGetValue(kind, out var last) && last.Session == session && last.Value == value)
                return false;
            if (!Take(state, "rate limit"))
                return false;
            state.Values[kind] = (session, value);
            return true;
        }
    }

    /// <summary>A pit_teleport caused by a SessionRequest of the client: at most one per interval, and a token.</summary>
    public bool TrySessionRequest(int carId, ulong guid)
    {
        lock (_lock)
        {
            var state = Get(carId, guid);
            var now = _clockMs();
            if (state.LastSessionRequest is { } last && now - last < SessionRequestIntervalMs)
                return Refuse(state, "session request interval");
            if (!Take(state, "rate limit"))
                return false;
            state.LastSessionRequest = now;
            return true;
        }
    }

    /// <summary>Forgets the car's state (its driver left).</summary>
    public void Forget(int carId, ulong guid)
    {
        lock (_lock)
            _cars.Remove((carId, guid));
    }

    private State Get(int carId, ulong guid)
    {
        if (!_cars.TryGetValue((carId, guid), out var state))
        {
            state = new State { RefilledAt = _clockMs() };
            _cars[(carId, guid)] = state;
        }

        return state;
    }

    private bool Take(State state, string why)
    {
        var now = _clockMs();
        state.Tokens = Math.Min(Burst, state.Tokens + Math.Max(0, now - state.RefilledAt) * PerSecond / 1000.0);
        state.RefilledAt = now;
        if (state.Tokens < 1)
            return Refuse(state, why);
        state.Tokens -= 1;
        return true;
    }

    private bool Refuse(State state, string why)
    {
        Refused++;
        // the first refusal of a car and then every hundredth, so a flooding client cannot flood the log
        if (state.Refused++ % 100 == 0)
            Log.Debug("ACPitwall server event of a client refused: {Reason}", why);
        return false;
    }
}
