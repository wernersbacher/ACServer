using System;
using System.Collections.Generic;

namespace AssettoServer.Server;

/// <summary>
/// Turns what a replay plugin reports for a requested replay (<see cref="IStewardReplaySaver.Saved"/>) into server events
/// of the kind replay_saved (docs/acpitwall-bridge.md). carId is the camera car; guid is its driver at that moment, "0" when
/// nobody drives it. Like incident, the event is not tied to the driver being connected.
/// </summary>
internal sealed class ServerStewardReplayEvents
{
    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly Func<long> _wallClock;

    public ServerStewardReplayEvents(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager,
        IEnumerable<IStewardReplaySaver> savers)
        : this(queue, sessionManager, entryCarManager, savers, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    {
    }

    internal ServerStewardReplayEvents(StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager,
        IEnumerable<IStewardReplaySaver> savers, Func<long> wallClock)
    {
        _queue = queue;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _wallClock = wallClock;
        foreach (var saver in savers)
            saver.Saved += (_, saved) => OnSaved(saved);
    }

    private void OnSaved(StewardReplaySaved saved)
    {
        if (!_queue.IsWanted(StewardEventKinds.ReplaySaved))
            return;

        var cars = _entryCarManager.EntryCars;
        ulong guid = (uint)saved.CarId < (uint)cars.Length && cars[saved.CarId].Client is { } client ? client.Guid : 0;
        _queue.Add(ToEvent(saved, guid, _sessionManager.StewardSession, _sessionManager.CurrentSessionIndex,
            _sessionManager.ServerTimeMilliseconds, _wallClock()));
    }

    /// <summary>The server event of a saved (or failed) replay.</summary>
    internal static StewardEvent ToEvent(StewardReplaySaved saved, ulong guid, int session, int sessionIndex, long serverTimeMs, long wallTimeMs) =>
        ServerStewardEventSource.Event(StewardEventKinds.ReplaySaved, saved.CarId, guid, session, sessionIndex, serverTimeMs, wallTimeMs) with
        {
            ReplayId = saved.ReplayId,
            Ok = saved.Ok,
            File = saved.File,
            Size = saved.Size,
            Error = saved.Error,
            StartMs = saved.StartMs,
            EndMs = saved.EndMs
        };
}
