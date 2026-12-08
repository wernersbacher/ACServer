using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Incoming;

namespace AssettoServer.Server;

internal sealed record StewardLapDecision(string Guid, string CarModel, uint LapTimeMilliseconds, int Cuts,
    bool VoidedByLateCut = false);

internal sealed class KunosResultArchive
{
    private readonly Dictionary<EntryCarResult, KunosResultEntrant> _entrants = new();
    private readonly HashSet<byte> _observedSlots = new();
    private readonly List<KunosResultLap> _laps = new();
    private int _nextHistoricalCarId = byte.MaxValue + 1;

    internal IEnumerable<KunosResultEntrant> Entrants => _entrants.Values;
    internal IReadOnlyList<KunosResultLap> Laps => _laps;

    internal void ObserveDriver(EntryCar car, EntryCarResult result)
    {
        if (car.Client != null && !car.IsSpectator)
            ObserveDriver(car.SessionId, car.Model, car.Skin, car.Ballast, car.Restrictor, result);
    }

    internal void ObserveDriver(byte sessionId, string model, string skin, float ballast, int restrictor, EntryCarResult result)
    {
        if (_entrants.ContainsKey(result))
            return;

        // The game can reuse a slot while the old driver's laps still belong to the result.
        int carId = _observedSlots.Add(sessionId) ? sessionId : _nextHistoricalCarId++;
        _entrants.Add(result, new KunosResultEntrant(carId, model, skin, (int)ballast, restrictor, result));
    }

    internal IEnumerable<(string CarModel, EntryCarResult Result)> GetDrivers() =>
        _entrants.Values.Select(entrant => (entrant.Model, entrant.Result));

    internal EntryCarResult? FindDriver(ulong guid, string carModel) => _entrants.Values
        .FirstOrDefault(entrant => entrant.Result.Guid == guid && entrant.Model == carModel)?.Result;

    internal void RecordLap(EntryCar car, EntryCarResult result, LapCompletedIncoming lap, long sessionMilliseconds)
    {
        ObserveDriver(car.SessionId, car.Model, car.Skin, car.Ballast, car.Restrictor, result);
        RecordLap(result, lap, sessionMilliseconds, car.Status.CurrentTyreCompound);
    }

    internal void RecordLap(EntryCarResult result, LapCompletedIncoming lap, long sessionMilliseconds, string? tyre)
    {
        _laps.Add(new KunosResultLap(_entrants[result], lap.LapTime, lap.Cuts, lap.Splits?.ToArray() ?? [],
            Math.Max(0, sessionMilliseconds), tyre ?? string.Empty));
    }

    internal bool ApplyStewardLapDecisions(IReadOnlyCollection<StewardLapDecision> decisions, bool validateOnly = false)
    {
        if (decisions.Count == 0)
            return true;

        var lapsByTime = _laps
            .GroupBy(lap => (lap.Entrant.DriverGuid, lap.Entrant.Model, lap.LapTime))
            .ToDictionary(group => group.Key, group => new Queue<KunosResultLap>(group));
        var updates = new List<(KunosResultLap Lap, StewardLapDecision Decision)>(decisions.Count);
        var changed = new HashSet<KunosResultEntrant>();

        foreach (var decision in decisions)
        {
            if (decision.Cuts < 0 || decision.VoidedByLateCut && decision.Cuts == 0 ||
                !lapsByTime.TryGetValue((decision.Guid, decision.CarModel, decision.LapTimeMilliseconds), out var laps) ||
                !laps.TryDequeue(out var lap))
                return false;

            updates.Add((lap, decision));
            changed.Add(lap.Entrant);
        }

        if (validateOnly)
            return true;

        foreach (var (lap, decision) in updates)
        {
            lap.Cuts = decision.Cuts;
            lap.VoidedByLateCut = decision.VoidedByLateCut;
        }

        foreach (var entrant in changed)
            entrant.Result.BestLap = EntryCarResult.NoLapTime;

        foreach (var lap in _laps)
        {
            if (lap.Cuts == 0 && changed.Contains(lap.Entrant))
                lap.Entrant.Result.BestLap = Math.Min(lap.Entrant.Result.BestLap, lap.LapTime);
        }
        return true;
    }
}

internal sealed record KunosResultEntrant(int CarId, string Model, string Skin, int BallastKG, int Restrictor, EntryCarResult Result)
{
    internal string DriverGuid { get; } = Result.Guid.ToString(CultureInfo.InvariantCulture);
}

internal sealed class KunosResultLap(KunosResultEntrant entrant, uint lapTime, int cuts, uint[] sectors, long timestamp, string tyre)
{
    internal KunosResultEntrant Entrant { get; } = entrant;
    internal uint LapTime { get; } = lapTime;
    internal int Cuts { get; set; } = cuts;
    internal uint[] Sectors { get; } = sectors;
    internal long Timestamp { get; } = timestamp;
    internal string Tyre { get; } = tyre;
    internal bool VoidedByLateCut { get; set; }
}
