using System;
using System.Collections.Generic;

namespace AssettoServer.Server;

/// <summary>
/// The extension point behind ACPitwall's save_replay command (docs/acpitwall-bridge.md): a plugin that records replays
/// (ReplayPlugin) registers it, so the core does not reference the plugin. Without a registered saver the command is
/// not offered and answers "unsupported".
/// </summary>
public interface IStewardReplaySaver
{
    /// <summary>How much the replay buffer holds, in milliseconds: a requested window (before + after) may not be longer.</summary>
    int BufferMilliseconds { get; }

    /// <summary>
    /// Accepts or refuses a save at once; it never waits for the window to end. An accepted request is saved after server
    /// time reached the end of its window, and <see cref="Saved"/> is raised once for it, also when the save fails.
    /// </summary>
    StewardReplayResponse Request(StewardReplayRequest request);

    /// <summary>A requested replay was written or failed. May be raised from any thread.</summary>
    event EventHandler<StewardReplaySaved>? Saved;
}

/// <summary>A validated save_replay command.</summary>
/// <param name="ReplayId">32 lowercase hex characters, ends up in the file name.</param>
/// <param name="CarId">The car the camera follows (also in the file name).</param>
/// <param name="BeforeMs">How much of the time before <paramref name="AtMs"/> is saved.</param>
/// <param name="AfterMs">How much of the time after <paramref name="AtMs"/> is saved.</param>
/// <param name="AtMs">Server time of the event in milliseconds, null: now.</param>
/// <param name="Names">Short driver names by car id for the replay header; cars not in it get the name of their driver.</param>
public sealed record StewardReplayRequest(string ReplayId, int CarId, int BeforeMs, int AfterMs, long? AtMs, IReadOnlyDictionary<int, string> Names);

public enum StewardReplayStatus
{
    /// <summary>Queued: it is saved once the window ended.</summary>
    Accepted,
    /// <summary>The request is not valid (also: the replayId is in use).</summary>
    Invalid,
    /// <summary>The start of the window is no longer in the buffer.</summary>
    Failed,
    /// <summary>Too many replays wait to be saved.</summary>
    Busy
}

public sealed record StewardReplayResponse(StewardReplayStatus Status, string? Detail = null);

/// <summary>The outcome of a requested replay: the window [StartMs, EndMs) in server time, and the file (name only) with its size, or the error.</summary>
public sealed record StewardReplaySaved(string ReplayId, int CarId, bool Ok, string? File, long? Size, string? Error, long StartMs, long EndMs);
