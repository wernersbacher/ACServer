using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Shared.Model;
using Serilog;

namespace AssettoServer.Server;

public class SessionState
{
    public SessionConfiguration Configuration { get; }
    public long EndTimeMilliseconds { get; set; }
    public long StartTimeMilliseconds { get; set; }
    internal long TimeLimitMilliseconds => Configuration.Time * 60_000L;
    public int TimeLeftMilliseconds
    {
        get
        {
            long duration = Configuration is { Type: SessionType.Race, IsTimedRace: false } ? 0 : TimeLimitMilliseconds;
            return (int)Math.Clamp(Configuration.Infinite ? duration : duration - SessionTimeMilliseconds, 0, int.MaxValue);
        }
    }
    public long SessionTimeMilliseconds => _getServerTime() - StartTimeMilliseconds;
    public uint TargetLap { get; set; } = 0;
    public uint LeaderLapCount { get; set; } = 0;
    public bool LeaderHasCompletedLastLap { get; set; } = false;
    public bool IsCutoffReached => SessionTimeMilliseconds >=
        (Configuration is { Type: SessionType.Race, IsOpen: IsOpenMode.CloseAtStart } ? -20_000 : 0);

    public bool SessionOverFlag => Configuration switch
    {
        { Type: SessionType.Practice, Infinite: true } => false,
        { Type: SessionType.Practice or SessionType.Qualifying } => SessionTimeMilliseconds >= TimeLimitMilliseconds,
        { Type: SessionType.Race, IsTimedRace: true } => SessionTimeMilliseconds >= TimeLimitMilliseconds &&
                                                         EndTimeMilliseconds == 0,
        _ => false
    };

    public long OverTimeMilliseconds { get; set; } = 0;
    public bool HasSentRaceOverPacket { get; set; } = false;
    public long LastRaceStartUpdateMilliseconds { get; set; }
    public Dictionary<byte, EntryCarResult>? Results { get; set; }
    public IEnumerable<IEntryCar<IClient>>? Grid { get; set; }
    public bool IsReversedGridRace { get; internal set; }
    internal KunosResultArchive ResultArchive { get; } = new();
    internal bool StewardPreapplied { get; set; }
    internal bool RaceStarted { get; set; }
    internal int InvertedGridSlots { get; set; }
    internal long ResultsSentAtMilliseconds { get; set; }

    private readonly Func<long> _getServerTime;

    public SessionState(SessionConfiguration configuration, SessionManager timeSource)
        : this(configuration, () => timeSource.ServerTimeMilliseconds) { }

    internal SessionState(SessionConfiguration configuration, Func<long> getServerTime)
    {
        Configuration = configuration;
        _getServerTime = getServerTime;
    }

    internal bool TryRecordLap(EntryCarResult result, uint lapTime, byte cuts, ushort ping, bool extraLap)
    {
        var now = _getServerTime();
        bool isRace = Configuration.Type == SessionType.Race;
        if (lapTime is 0 or >= EntryCarResult.NoLapTime || HasSentRaceOverPacket || result.HasCompletedLastLap || now < StartTimeMilliseconds)
            return false;

        if (!isRace && cuts != 0)
        {
            result.HasCompletedLastLap = SessionOverFlag;
            return true;
        }

        result.LastLap = lapTime;
        result.NumLaps++;
        result.TotalTime = (uint)Math.Clamp(now - StartTimeMilliseconds - ping / 2, 0, uint.MaxValue);
        result.BestLap = Math.Min(result.BestLap, lapTime);

        if (!isRace)
        {
            result.HasCompletedLastLap = SessionOverFlag;
            return true;
        }

        bool newLeaderLap = result.NumLaps > LeaderLapCount;
        LeaderLapCount = Math.Max(result.NumLaps, LeaderLapCount);

        if (EndTimeMilliseconds != 0)
        {
            result.HasCompletedLastLap = true;
        }
        else if (Configuration.IsTimedRace)
        {
            if (newLeaderLap && now - StartTimeMilliseconds >= TimeLimitMilliseconds)
            {
                if (extraLap && TargetLap == 0)
                    TargetLap = result.NumLaps + 1;
                else if (result.NumLaps >= TargetLap)
                    FinishRace(result, now);
            }
        }
        else if (result.NumLaps >= Configuration.Laps)
        {
            FinishRace(result, now);
        }

        return true;
    }

    private void FinishRace(EntryCarResult result, long now)
    {
        EndTimeMilliseconds = now;
        LeaderHasCompletedLastLap = true;
        result.HasCompletedLastLap = true;
    }

    internal long GetQualifyingOverTime(ushort percentage)
    {
        // A driver may still be on a first flying lap when the session expires.
        long fastestLap = Results!.Values.Select(result => result.BestLap).DefaultIfEmpty(EntryCarResult.NoLapTime).Min();
        if (fastestLap == EntryCarResult.NoLapTime)
            fastestLap = 60_000;

        return fastestLap * percentage / 100;
    }

    internal bool ApplyStewardPenalties(IReadOnlyCollection<StewardPenalty> decisions)
    {
        if (Configuration.Type != SessionType.Race)
            return decisions.Count == 0;

        var penaltiesByDriver = new Dictionary<(ulong Guid, string CarModel), List<EntryCarPenalty>>();
        var penaltyIds = new HashSet<Guid>();
        foreach (var decision in decisions)
        {
            if (decision is null || decision.Id == Guid.Empty || !penaltyIds.Add(decision.Id) ||
                string.IsNullOrEmpty(decision.CarModel) ||
                !ulong.TryParse(decision.Guid, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guid) || guid == 0)
            {
                return false;
            }

            var driver = (guid, decision.CarModel);
            if (!penaltiesByDriver.TryGetValue(driver, out var penalties))
                penaltiesByDriver[driver] = penalties = [];

            penalties.Add(new EntryCarPenalty(decision.Id, decision.Milliseconds, decision.Disqualified, decision.Reason));
        }

        var matchedDrivers = new HashSet<(ulong Guid, string CarModel)>();
        foreach (var (carModel, result) in ResultArchive.GetDrivers())
        {
            var driver = (result.Guid, carModel);
            if (penaltiesByDriver.TryGetValue(driver, out var penalties))
            {
                result.SetStewardPenalties(penalties);
                matchedDrivers.Add(driver);
            }
            else
            {
                result.SetStewardPenalties([]);
            }
        }

        if (matchedDrivers.Count != penaltiesByDriver.Count)
            Log.Warning("No result found for {UnmatchedDrivers} penalized driver(s)", penaltiesByDriver.Count - matchedDrivers.Count);

        uint position = 0;
        foreach (var entry in GetStandings())
            entry.Value.RacePos = position++;

        return true;
    }

    internal IEnumerable<KeyValuePair<byte, EntryCarResult>> GetStandings() => Configuration.Type == SessionType.Race
        ? Results!.OrderBy(entry => entry.Value.Disqualified)
            .ThenByDescending(entry => entry.Value.NumLaps)
            .ThenBy(entry => entry.Value.ClassifiedTime)
            .ThenBy(entry => entry.Key)
        : Results!.OrderBy(entry => entry.Value.BestLap).ThenBy(entry => entry.Key);

    internal void SetGrid(IEnumerable<IEntryCar<IClient>> entryCars, SessionState? previous, int reversedPositions)
    {
        // The protocol expects each slot exactly once, including empty slots.
        var cars = entryCars.ToDictionary(car => car.SessionId);
        var ranked = new List<IEntryCar<IClient>>();
        if (previous != null)
        {
            foreach (var (id, result) in previous.GetStandings())
            {
                var car = cars[id];
                if (!result.Disqualified && car is { Client: { } driver, IsSpectator: false } && driver.Guid == result.Guid
                    && (IsReversedGridRace ? result.HasCompletedLastLap : result.BestLap != EntryCarResult.NoLapTime))
                {
                    ranked.Add(car);
                    cars.Remove(id);
                }
            }
        }

        if (IsReversedGridRace)
        {
            InvertedGridSlots = reversedPositions == -1 ? ranked.Count : Math.Min(reversedPositions, ranked.Count);
            ranked.Reverse(0, InvertedGridSlots);

            foreach (var (id, result) in previous!.GetStandings())
            {
                if ((result.NumLaps > 0 || result.Disqualified) && cars.TryGetValue(id, out var car)
                    && car is { Client: { } driver, IsSpectator: false } && driver.Guid == result.Guid)
                {
                    ranked.Add(car);
                    cars.Remove(id);
                }
            }
        }

        ranked.AddRange(cars.Values.OrderBy(car => car.IsSpectator ? 2 : car.Client == null ? 1 : 0).ThenBy(car => car.SessionId));
        Grid = ranked;
    }

    internal byte GetGridPosition(byte sessionId)
    {
        byte position = 0;
        foreach (var car in Grid!)
        {
            if (car.SessionId == sessionId)
                return position;

            position++;
        }

        return sessionId;
    }
}
