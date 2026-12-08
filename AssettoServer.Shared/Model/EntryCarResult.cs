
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

    public EntryCarResult(IClient? client)
    {
        if (client == null) return;
        
        Guid = client.Guid;
        Name = client.Name ?? "";
        Team = client.Team ?? "";
        NationCode = client.NationCode ?? "";
    }
}
