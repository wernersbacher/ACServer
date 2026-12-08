
namespace AssettoServer.Shared.Model;

public class EntryCarResult
{
    public const uint NoLapTime = 999999999;

    public ulong Guid { get; set; } = 0;
    public string Name { get; set; } = "";
    public string Team { get; set; } = "";
    public string NationCode { get; set; } = "";
    public uint BestLap { get; set; } = NoLapTime;
    public uint NumLaps { get; set; } = 0;
    public uint TotalTime { get; set; } = 0;
    public uint LastLap { get; set; } = NoLapTime;
    public bool HasCompletedLastLap { get; set; } = false;
    public uint RacePos { get; set; } = 0;
    public IReadOnlyList<EntryCarPenalty> StewardPenalties { get; private set; } = [];
    public ulong PenaltyMilliseconds { get; private set; }
    public bool Disqualified { get; private set; }
    public ulong ClassifiedTime => Disqualified || NumLaps == 0 ? TotalTime : TotalTime + PenaltyMilliseconds;
    public uint WireRaceTime => Disqualified ? uint.MaxValue : (uint)Math.Min(ClassifiedTime, uint.MaxValue);
    public ushort WireRaceLaps => Disqualified ? (ushort)0 : (ushort)Math.Min(NumLaps, ushort.MaxValue);

    public EntryCarResult(IClient? client)
    {
        if (client == null) return;
        
        Guid = client.Guid;
        Name = client.Name ?? "";
        Team = client.Team ?? "";
        NationCode = client.NationCode ?? "";
    }

    public void SetStewardPenalties(IReadOnlyList<EntryCarPenalty> penalties)
    {
        StewardPenalties = penalties;
        PenaltyMilliseconds = 0;
        Disqualified = false;

        foreach (var penalty in penalties)
        {
            PenaltyMilliseconds += penalty.Milliseconds;
            Disqualified |= penalty.Disqualified;
        }
    }
}
