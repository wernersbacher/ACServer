using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Server;

public static class NetworkBubble
{
    /// <summary>
    /// Squared distance beyond which other cars are sent at the reduced rate. Infinite outside of Freeroam mode, so that
    /// in a race every car on track is sent at the full rate.
    /// </summary>
    public static float GetDistanceSquared(ServerMode mode, float bubbleDistance)
        => mode == ServerMode.Freeroam ? bubbleDistance * bubbleDistance : float.PositiveInfinity;

    public static int GetOutsideUpdateIntervalMs(int outsideRefreshRateHz) => 1000 / outsideRefreshRateHz;

    /// <summary>
    /// A spectating car is not on track, so its updates are always sent at the reduced rate.
    /// </summary>
    public static bool IsReducedRate(bool isSpectating, float distanceSquared, float networkDistanceSquared)
        => isSpectating || distanceSquared > networkDistanceSquared;
}
