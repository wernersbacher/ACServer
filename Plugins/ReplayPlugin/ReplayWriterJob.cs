namespace ReplayPlugin;

public class ReplayWriterJob
{
    public string Path { get; }
    public long StartTime { get; }
    public long EndTime { get; }
    public byte TargetSessionId { get; }
    /// <summary>Header names by car id that win over the names of the drivers (a save_replay of ACPitwall); null: the drivers' names.</summary>
    public IReadOnlyDictionary<int, string>? Names { get; }
    
    public readonly TaskCompletionSource TaskCompletionSource = new();
    
    public ReplayWriterJob(string path, long startTime, long endTime, byte targetSessionId, IReadOnlyDictionary<int, string>? names = null)
    {
        Names = names;
        Path = path;
        StartTime = startTime;
        EndTime = endTime;
        TargetSessionId = targetSessionId;
    }
}
