namespace AssettoServer.Server;

internal sealed record StewardPenalty(string Guid, string CarModel, uint Milliseconds, bool Disqualified, string? Reason, System.Guid Id);
