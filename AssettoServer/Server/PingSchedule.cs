using System;

namespace AssettoServer.Server;

public static class PingSchedule
{
    public const int MinIntervalMs = 50;
    public const int SessionStartWindowBeforeMs = 15_000;
    public const int SessionStartWindowAfterMs = 5_000;

    /// <summary>
    /// Ping interval to use at the given server time. The faster session start interval applies from
    /// <see cref="SessionStartWindowBeforeMs"/> before until <see cref="SessionStartWindowAfterMs"/> after the session start.
    /// </summary>
    public static int GetIntervalMs(long now, long? sessionStartTime, int pingIntervalMs, int sessionStartPingIntervalMs)
    {
        int interval = Math.Max(MinIntervalMs, pingIntervalMs);
        if (sessionStartTime is { } start
            && sessionStartPingIntervalMs > 0
            && now >= start - SessionStartWindowBeforeMs
            && now <= start + SessionStartWindowAfterMs)
        {
            interval = Math.Min(interval, Math.Max(MinIntervalMs, sessionStartPingIntervalMs));
        }

        return interval;
    }

    public static bool IsPingDue(long now, long lastPingTime, int intervalMs) => now - lastPingTime >= intervalMs;
}
