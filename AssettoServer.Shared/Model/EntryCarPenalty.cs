namespace AssettoServer.Shared.Model;

public sealed record EntryCarPenalty(Guid Id, uint Milliseconds, bool Disqualified, string? Reason);
