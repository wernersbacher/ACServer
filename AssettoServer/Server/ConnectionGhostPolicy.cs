using System;
using System.Numerics;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Server;

public enum ConnectionGhostCause
{
    None,
    /// <summary>No position update arrived within UpdateTimeoutMs.</summary>
    UpdateTimeout,
    /// <summary>The ping stayed above MaxPingMs for HighPingGraceMs.</summary>
    HighPing,
    /// <summary>More than MaxPacketLossPercent of the position updates were lost in the last PacketLossWindowMs, for PacketLossGraceMs.</summary>
    PacketLoss,
    /// <summary>Fewer than MinUpdateRatePercent of the expected position updates arrived in the last PacketLossWindowMs, for PacketLossGraceMs.</summary>
    LowUpdateRate
}

internal enum ConnectionGhostTransition
{
    None,
    GhostStarted,
    GhostEnded,
    /// <summary>The running ghost phase counts from now on: its high ping turned out to last.</summary>
    GhostCounted,
    /// <summary>A ghost phase started, or counts from now on, that exceeds MaxGhostEventsPerSession: the player has to be disconnected.</summary>
    Kick
}

/// <summary>
/// Decides per car when collisions are switched off because of a bad connection. Evaluated periodically with the current
/// connection data, it holds no reference to the car so it can be tested without a server.
/// </summary>
internal sealed class ConnectionGhostPolicy
{
    internal const int MinPlayersForSharedOutage = 3;
    /// <summary>A ghost phase longer than this is the player's own problem, not part of an outage that starts now.</summary>
    internal const int LastingGhostMs = 10_000;

    private readonly ConnectionGhostingConfiguration _configuration;
    private long _highPingSince = -1;
    private long _packetLossSince = -1;
    private long _lowRateSince = -1;
    private long _stableSince = -1;
    // A lasting high ping, judged by the slow ping: starts and ends like a ghost phase, but counts only once however often
    // the fast ping crosses the limit meanwhile
    private long _sustainedPingHighSince = -1;
    private long _sustainedPingOkSince = -1;
    private bool _isPingSustained;
    private bool _isSustainedPingCounted;

    public bool IsGhost { get; private set; }
    /// <summary>Cause of the current or, after it ended, the last ghost phase.</summary>
    public ConnectionGhostCause Cause { get; private set; }
    /// <summary>Start of the current or, after it ended, the last ghost phase.</summary>
    public long GhostSince { get; private set; }
    /// <summary>Counted ghost phases in the current session, including the current one if it is counted.</summary>
    public int EventCount { get; private set; }
    /// <summary>Whether the current or, after it ended, the last ghost phase counts towards MaxGhostEventsPerSession.</summary>
    public bool IsCounted { get; private set; }
    /// <summary>The ghost phase is part of a shared outage and never counts.</summary>
    public bool IsExcused { get; private set; }
    /// <summary>The next counted ghost phase disconnects the player.</summary>
    public bool IsNextEventKick => _configuration.MaxGhostEventsPerSession > 0 && EventCount >= _configuration.MaxGhostEventsPerSession;
    public bool IsKicked { get; private set; }
    /// <summary>The connection is stable again, but another car is too close to switch collisions back on.</summary>
    public bool IsWaitingForClearance { get; private set; }

    public ConnectionGhostPolicy(ConnectionGhostingConfiguration configuration)
    {
        _configuration = configuration;
    }

    /// <param name="now">Current server time in milliseconds</param>
    /// <param name="lastPositionUpdateTime">Server time of the last accepted position update, 0 if unknown</param>
    /// <param name="ping">Current ping in milliseconds</param>
    /// <param name="nearestOtherCarDistance">Distance to the nearest other car in meters, <see cref="float.PositiveInfinity"/> if there is none</param>
    public ConnectionGhostTransition Evaluate(long now, long lastPositionUpdateTime, int ping, float nearestOtherCarDistance)
        => Evaluate(now, lastPositionUpdateTime, ping, nearestOtherCarDistance, default);

    /// <param name="now">Current server time in milliseconds</param>
    /// <param name="lastPositionUpdateTime">Server time of the last accepted position update, 0 if unknown</param>
    /// <param name="ping">Current ping in milliseconds</param>
    /// <param name="nearestOtherCarDistance">Distance to the nearest other car in meters, <see cref="float.PositiveInfinity"/> if there is none</param>
    /// <param name="lossStats">Position update loss and rate over the last PacketLossWindowMs, ignored while not valid</param>
    /// <param name="sharedOutage">The connections of most players are bad right now (<see cref="IsSharedOutage"/>): a ghost phase starting now is not counted</param>
    /// <param name="sustainedPing">Ping over a longer time. A ghost phase for high ping counts once this is above the limit too, so a jittery ping switches collisions off quickly but does not disconnect the player. null = same as <paramref name="ping"/></param>
    public ConnectionGhostTransition Evaluate(long now, long lastPositionUpdateTime, int ping, float nearestOtherCarDistance, PositionUpdateLossStats lossStats, bool sharedOutage = false, int? sustainedPing = null)
    {
        if (IsKicked) return ConnectionGhostTransition.None;

        bool hasUpdateTime = lastPositionUpdateTime > 0;
        long updateAge = hasUpdateTime ? Math.Max(0, now - lastPositionUpdateTime) : 0;
        bool timedOut = hasUpdateTime && updateAge >= _configuration.UpdateTimeoutMs;

        bool highPing = IsHighPing(_configuration, ping);
        if (!highPing)
            _highPingSince = -1;
        else if (_highPingSince < 0)
            _highPingSince = now;
        bool highPingExceeded = highPing && now - _highPingSince >= _configuration.HighPingGraceMs;

        bool packetLoss = IsPacketLoss(_configuration, lossStats);
        if (!packetLoss)
            _packetLossSince = -1;
        else if (_packetLossSince < 0)
            _packetLossSince = now;
        bool packetLossExceeded = packetLoss && now - _packetLossSince >= _configuration.PacketLossGraceMs;

        bool lowRate = IsLowRate(_configuration, lossStats);
        if (!lowRate)
            _lowRateSince = -1;
        else if (_lowRateSince < 0)
            _lowRateSince = now;
        bool lowRateExceeded = lowRate && now - _lowRateSince >= _configuration.PacketLossGraceMs;

        UpdateSustainedPing(now, sustainedPing ?? ping);

        if (!IsGhost)
        {
            if (!timedOut && !packetLossExceeded && !lowRateExceeded && !highPingExceeded) return ConnectionGhostTransition.None;

            IsGhost = true;
            Cause = timedOut ? ConnectionGhostCause.UpdateTimeout
                : packetLossExceeded ? ConnectionGhostCause.PacketLoss
                : lowRateExceeded ? ConnectionGhostCause.LowUpdateRate
                : ConnectionGhostCause.HighPing;
            GhostSince = now;
            _stableSince = -1;
            IsCounted = false;
            IsExcused = sharedOutage;
            return !IsExcused && (Cause != ConnectionGhostCause.HighPing || IsUncountedPingSustained)
                ? Count(ConnectionGhostTransition.GhostStarted)
                : ConnectionGhostTransition.GhostStarted;
        }

        if (!IsCounted && !IsExcused && Cause == ConnectionGhostCause.HighPing && IsUncountedPingSustained)
        {
            if (!sharedOutage) return Count(ConnectionGhostTransition.GhostCounted);
            IsExcused = true;
        }

        // A phase of another cause already counted for this connection problem
        if (IsCounted && _isPingSustained)
            _isSustainedPingCounted = true;

        // Stricter than the trigger condition, so a connection hovering around the timeout does not flap
        bool stable = !highPing && (!hasUpdateTime || updateAge <= StableUpdateAgeMs) && IsLossStable(lossStats);
        if (!stable)
        {
            _stableSince = -1;
            IsWaitingForClearance = false;
            return ConnectionGhostTransition.None;
        }

        if (_stableSince < 0)
            _stableSince = now;

        if (now - _stableSince < _configuration.RecoveryStableMs) return ConnectionGhostTransition.None;

        if (nearestOtherCarDistance < _configuration.ReenableClearanceMeters)
        {
            IsWaitingForClearance = true;
            return ConnectionGhostTransition.None;
        }

        IsGhost = false;
        IsWaitingForClearance = false;
        _stableSince = -1;
        return ConnectionGhostTransition.GhostEnded;
    }

    private bool IsUncountedPingSustained => _isPingSustained && !_isSustainedPingCounted;

    private ConnectionGhostTransition Count(ConnectionGhostTransition transition)
    {
        IsCounted = true;
        _isSustainedPingCounted = _isPingSustained;
        EventCount++;
        if (_configuration.MaxGhostEventsPerSession <= 0 || EventCount <= _configuration.MaxGhostEventsPerSession) return transition;

        IsKicked = true;
        return ConnectionGhostTransition.Kick;
    }

    private void UpdateSustainedPing(long now, int ping)
    {
        if (IsHighPing(_configuration, ping))
        {
            _sustainedPingOkSince = -1;
            if (_sustainedPingHighSince < 0)
                _sustainedPingHighSince = now;
            if (now - _sustainedPingHighSince >= _configuration.HighPingGraceMs)
                _isPingSustained = true;
            return;
        }

        _sustainedPingHighSince = -1;
        if (_sustainedPingOkSince < 0)
            _sustainedPingOkSince = now;
        if (now - _sustainedPingOkSince >= _configuration.RecoveryStableMs)
        {
            _isPingSustained = false;
            _isSustainedPingCounted = false;
        }
    }

    /// <summary>Whether the player has been a ghost for so long that it says nothing about an outage starting now.</summary>
    public bool IsLastingGhost(long now) => IsGhost && now - GhostSince >= LastingGhostMs;

    private static bool IsHighPing(ConnectionGhostingConfiguration configuration, int ping) =>
        configuration.MaxPingMs > 0 && ping > configuration.MaxPingMs;

    private static bool IsPacketLoss(ConnectionGhostingConfiguration configuration, in PositionUpdateLossStats lossStats) =>
        configuration.MaxPacketLossPercent > 0 && lossStats.IsValid && lossStats.LossPercent > configuration.MaxPacketLossPercent;

    private static bool IsLowRate(ConnectionGhostingConfiguration configuration, in PositionUpdateLossStats lossStats) =>
        configuration.MinUpdateRatePercent > 0 && lossStats.IsValid && lossStats.UpdateRatePercent < configuration.MinUpdateRatePercent;

    /// <summary>
    /// Whether a connection is bad right now, before any grace time: no position update for half of UpdateTimeoutMs, or
    /// ping, packet loss or update rate beyond its limit.
    /// </summary>
    public static bool IsImpaired(ConnectionGhostingConfiguration configuration, long now, long lastPositionUpdateTime, int ping, in PositionUpdateLossStats lossStats) =>
        (lastPositionUpdateTime > 0 && (now - lastPositionUpdateTime) * 2 >= configuration.UpdateTimeoutMs)
        || IsHighPing(configuration, ping) || IsPacketLoss(configuration, lossStats) || IsLowRate(configuration, lossStats);

    /// <summary>
    /// Whether so many players have a bad connection at the same time that the cause is the server's side and not theirs:
    /// more than half of them, with at least <see cref="MinPlayersForSharedOutage"/> on track.
    /// </summary>
    public static bool IsSharedOutage(int racingPlayers, int impairedPlayers) =>
        racingPlayers >= MinPlayersForSharedOutage && impairedPlayers * 2 > racingPlayers;

    private long StableUpdateAgeMs => Math.Max(1, _configuration.UpdateTimeoutMs / 2);

    /// <summary>
    /// Loss at most half the limit and update rate at least halfway between the limit and 100 %, so a connection hovering
    /// around a limit does not flap. Stats that are not valid yet impose no constraint.
    /// </summary>
    private bool IsLossStable(in PositionUpdateLossStats lossStats)
    {
        if (!lossStats.IsValid) return true;

        if (_configuration.MaxPacketLossPercent > 0 && lossStats.LossPercent > _configuration.MaxPacketLossPercent / 2)
            return false;

        if (_configuration.MinUpdateRatePercent > 0
            && lossStats.UpdateRatePercent < _configuration.MinUpdateRatePercent + (100 - _configuration.MinUpdateRatePercent) / 2)
            return false;

        return true;
    }

    /// <summary>
    /// Forgets everything, e.g. when the car gets a new player. A reconnecting player keeps the ghost phases of the session.
    /// </summary>
    public void Reset(int eventCount = 0)
    {
        IsGhost = false;
        IsKicked = false;
        IsCounted = false;
        IsExcused = false;
        IsWaitingForClearance = false;
        Cause = ConnectionGhostCause.None;
        GhostSince = 0;
        EventCount = eventCount;
        _highPingSince = -1;
        _packetLossSince = -1;
        _lowRateSince = -1;
        _stableSince = -1;
        _sustainedPingHighSince = -1;
        _sustainedPingOkSince = -1;
        _isPingSustained = false;
        _isSustainedPingCounted = false;
    }

    /// <summary>
    /// Starts counting ghost phases anew for a new session. A running ghost phase continues but is not counted again.
    /// </summary>
    public void ResetEventCount()
    {
        EventCount = 0;
    }
}

/// <summary>
/// Plausibility checks of what a car did while it was a ghost, as hints for the stewards.
/// </summary>
internal static class ConnectionGhostAnalysis
{
    /// <summary>Only cars within this share of a lap at the start of a ghost phase are checked for overtakes.</summary>
    internal const float OvertakeWindow = 0.1f;
    internal const float ProgressToleranceFactor = 1.3f;
    internal const float ProgressToleranceMeters = 30f;

    /// <summary>
    /// Distance to another car minus the speed difference times <paramref name="clearanceSeconds"/>. Compared against
    /// ReenableClearanceMeters, so a car with a different speed needs more room before collisions come back on.
    /// Invalid inputs count as no clearance.
    /// </summary>
    internal static float EffectiveClearance(float distance, Vector3 velocity, Vector3 otherVelocity, float clearanceSeconds)
    {
        if (float.IsNaN(distance)) return 0;
        if (float.IsPositiveInfinity(distance)) return distance;

        float relativeSpeed = Vector3.Distance(velocity, otherVelocity);
        if (!float.IsFinite(relativeSpeed)) return 0;

        return distance - relativeSpeed * Math.Max(0, clearanceSeconds);
    }

    /// <summary>
    /// Signed distance along the track from <paramref name="from"/> to <paramref name="to"/>, as a share of a lap in
    /// (-0.5, 0.5]. Positive means <paramref name="to"/> is ahead. Handles the start/finish line.
    /// </summary>
    internal static float SignedTrackDelta(float from, float to)
    {
        float delta = to - from;
        delta -= MathF.Floor(delta);
        return delta > 0.5f ? delta - 1 : delta;
    }

    /// <summary>
    /// Counts cars that were just ahead at the start of a ghost phase and just behind at its end. A delta is
    /// <see cref="SignedTrackDelta"/> from the ghost to the other car, NaN for cars that were not on track.
    /// </summary>
    internal static int CountOvertakes(ReadOnlySpan<float> deltasAtStart, ReadOnlySpan<float> deltasAtEnd)
    {
        int count = 0;
        for (int i = 0; i < deltasAtStart.Length && i < deltasAtEnd.Length; i++)
        {
            float start = deltasAtStart[i];
            float end = deltasAtEnd[i];
            if (float.IsNaN(start) || float.IsNaN(end)) continue;

            if (start > 0 && start <= OvertakeWindow && end < 0 && end >= -OvertakeWindow)
                count++;
        }

        return count;
    }

    /// <summary>
    /// The farthest a car can have driven in <paramref name="durationMs"/> at the highest speed it was seen with.
    /// </summary>
    internal static float ExpectedMeters(float highestSpeed, long durationMs) => highestSpeed * durationMs / 1000f;

    /// <summary>
    /// Whether a car covered clearly more distance than possible at the highest speed it was seen with.
    /// </summary>
    internal static bool IsSuspiciousProgress(float traveledMeters, float highestSpeed, long durationMs)
    {
        return traveledMeters > ExpectedMeters(highestSpeed, durationMs) * ProgressToleranceFactor + ProgressToleranceMeters;
    }
}
