using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

public class ConnectionGhostEventArgs : EventArgs
{
    public required EntryCar EntryCar { get; init; }
    public required ACTcpClient Client { get; init; }
    public required ConnectionGhostCause Cause { get; init; }
    /// <summary>Ghost phases of this player in the current session, including this one.</summary>
    public required int EventCount { get; init; }
    public required long StartTimeMilliseconds { get; init; }
    /// <summary>0 while the ghost phase is still running.</summary>
    public long DurationMilliseconds { get; init; }
    public Vector3 Position { get; init; }
    public float NormalizedPosition { get; init; }
    /// <summary>Cars that were just ahead at the start of the ghost phase and just behind at its end.</summary>
    public int Overtakes { get; init; }
    public float TraveledMeters { get; init; }
    public float ExpectedMeters { get; init; }
    public bool SuspiciousProgress { get; init; }
}

/// <summary>
/// Switches collisions off for players whose connection is too bad to race safely against, and disconnects players who
/// become a ghost so often that it looks like a tool.
/// </summary>
public class ConnectionGhostService : IHostedService
{
    internal const int EvaluationIntervalMs = 100;
    internal const int ChatCooldownMs = 30_000;

    private readonly ConnectionGhostingConfiguration _configuration;
    private readonly ACServer _server;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly bool _enabled;

    private EntryCar[] _cars = [];
    private ConnectionGhostPolicy[] _policies = [];
    private ulong[] _guids = [];
    private int[] _resetRequested = [];
    private long[] _lastChatTime = [];
    private bool[] _notified = [];
    private Vector3[] _lastPosition = [];
    private float[] _traveledMeters = [];
    private float[] _startSpeed = [];
    private float[] _deltasAtStart = [];
    private float[] _deltasScratch = [];
    private readonly Dictionary<ulong, int> _eventsByGuid = new();
    private int _sessionChanged;
    // Not long.MinValue: now - long.MinValue overflows to a negative number, and the evaluation would never run.
    private long _lastEvaluation = NeverEvaluated;
    internal const long NeverEvaluated = long.MinValue / 2;

    public event EventHandler<ConnectionGhostService, ConnectionGhostEventArgs>? GhostStarted;
    public event EventHandler<ConnectionGhostService, ConnectionGhostEventArgs>? GhostEnded;
    /// <summary>
    /// Fires when a player covered suspiciously much distance or overtook cars while being a ghost. Meant for the stewards.
    /// </summary>
    public event EventHandler<ConnectionGhostService, ConnectionGhostEventArgs>? SuspiciousGhostPhase;

    public bool IsEnabled => _enabled;

    public ConnectionGhostService(ACServerConfiguration configuration, ACServer server, EntryCarManager entryCarManager, SessionManager sessionManager)
    {
        _configuration = configuration.Extra.Network.ConnectionGhosting;
        _server = server;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _enabled = IsSupported(_configuration, configuration.CSPTrackOptions.MinimumCSPVersion, out var warning);
        if (warning != null)
            Log.Warning(warning);
    }

    internal static bool IsSupported(ConnectionGhostingConfiguration configuration, uint? minimumCspVersion, out string? warning)
    {
        warning = null;
        if (!configuration.Enabled) return false;

        if (minimumCspVersion is null or < CSPVersion.V0_2_8)
        {
            warning = "Connection ghosting is disabled. Please set a minimum required CSP version of 0.2.8 (3424) or higher";
            return false;
        }

        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.CompletedTask;

        _cars = _entryCarManager.EntryCars;
        int count = _cars.Length;
        _policies = new ConnectionGhostPolicy[count];
        _guids = new ulong[count];
        _resetRequested = new int[count];
        _lastChatTime = new long[count];
        _notified = new bool[count];
        _lastPosition = new Vector3[count];
        _traveledMeters = new float[count];
        _startSpeed = new float[count];
        _deltasAtStart = new float[count * count];
        _deltasScratch = new float[count];

        for (int i = 0; i < count; i++)
        {
            _policies[i] = new ConnectionGhostPolicy(_configuration);
            _lastChatTime[i] = long.MinValue / 2;
            _cars[i].ResetInvoked += OnResetInvoked;
        }

        _sessionManager.SessionChanged += OnSessionChanged;
        _server.Update += OnUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.CompletedTask;

        _server.Update -= OnUpdate;
        _sessionManager.SessionChanged -= OnSessionChanged;
        foreach (var car in _cars)
            car.ResetInvoked -= OnResetInvoked;

        return Task.CompletedTask;
    }

    private void OnResetInvoked(EntryCar sender, EventArgs args)
    {
        sender.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, false);
        Volatile.Write(ref _resetRequested[sender.SessionId], 1);
    }

    private void OnSessionChanged(SessionManager sender, SessionChangedEventArgs args)
    {
        Volatile.Write(ref _sessionChanged, 1);
    }

    /// <summary>True (and remembers now) when at least <see cref="EvaluationIntervalMs"/> passed since the last evaluation.</summary>
    internal static bool IsEvaluationDue(long now, ref long lastEvaluation)
    {
        if (now - lastEvaluation < EvaluationIntervalMs) return false;
        lastEvaluation = now;
        return true;
    }

    private void OnUpdate(ACServer sender, EventArgs args)
    {
        long now = _sessionManager.ServerTimeMilliseconds;
        if (!IsEvaluationDue(now, ref _lastEvaluation)) return;

        if (Interlocked.Exchange(ref _sessionChanged, 0) == 1)
        {
            _eventsByGuid.Clear();
            foreach (var policy in _policies)
                policy.ResetEventCount();
        }

        for (int i = 0; i < _cars.Length; i++)
        {
            try
            {
                Evaluate(i, now);
            }
            catch (Exception ex)
            {
                _cars[i].Logger.Error(ex, "Error evaluating connection ghosting");
            }
        }
    }

    private void Evaluate(int i, long now)
    {
        var car = _cars[i];
        var policy = _policies[i];
        var client = car.Client;

        if (Interlocked.Exchange(ref _resetRequested[i], 0) == 1)
        {
            EndForReset(i, now);
            _guids[i] = 0;
        }

        if (client == null || car.AiControlled || car.IsSpectator || !client.HasSentFirstUpdate)
        {
            if (policy.IsGhost)
                EndForReset(i, now);
            return;
        }

        if (_guids[i] != client.Guid)
        {
            EndForReset(i, now);
            _guids[i] = client.Guid;
            policy.Reset(_eventsByGuid.GetValueOrDefault(client.Guid));
        }

        if (policy.IsGhost)
        {
            _traveledMeters[i] += Vector3.Distance(_lastPosition[i], car.Status.Position);
            _lastPosition[i] = car.Status.Position;
        }

        var lossStats = car.GetPositionUpdateLossStats(now);
        var transition = policy.Evaluate(now, car.LastPositionUpdateTime, car.Ping, NearestOtherCarDistance(i), lossStats);
        switch (transition)
        {
            case ConnectionGhostTransition.GhostStarted:
            case ConnectionGhostTransition.Kick:
                StartGhost(i, client, now, transition == ConnectionGhostTransition.Kick, lossStats);
                break;
            case ConnectionGhostTransition.GhostEnded:
                EndGhost(i, client, now);
                break;
        }
    }

    private void StartGhost(int i, ACTcpClient client, long now, bool kick, PositionUpdateLossStats lossStats)
    {
        var car = _cars[i];
        var policy = _policies[i];
        _eventsByGuid[client.Guid] = policy.EventCount;
        _lastPosition[i] = car.Status.Position;
        _traveledMeters[i] = 0;
        _startSpeed[i] = car.Status.Velocity.Length();
        FillTrackDeltas(i, _deltasAtStart.AsSpan(i * _cars.Length, _cars.Length));

        car.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, true);

        car.Logger.Information("{ClientName} ({SessionId}) is a ghost because of {Cause} at {Time}, position {Position}, normalized position {NormalizedPosition:F4}, ping {Ping} ms, packet loss {LossPercent:F0} %, update rate {UpdateRatePercent:F0} %{LossStatsNote}, ghost event {EventCount}/{MaxEvents} this session",
            client.Name, car.SessionId, policy.Cause, now, car.Status.Position, car.Status.NormalizedPosition, car.Ping,
            lossStats.LossPercent, lossStats.UpdateRatePercent, lossStats.IsValid ? "" : " (window not filled yet)", policy.EventCount, MaxEventsText);

        var args = CreateArgs(i, client, now, 0);
        GhostStarted?.Invoke(this, args);

        if (kick)
        {
            car.Logger.Warning("{ClientName} ({SessionId}) was a ghost {EventCount} times this session (limit {MaxEvents}), disconnecting",
                client.Name, car.SessionId, policy.EventCount, _configuration.MaxGhostEventsPerSession);
            _ = _entryCarManager.KickAsync(client, KickReason.Kicked,
                $"connection too unstable: {policy.EventCount} connection drops this session (limit {_configuration.MaxGhostEventsPerSession})",
                "You have been disconnected because your connection was too unstable to race safely against.",
                $"{client.Name} has been disconnected because of an unstable connection.");
            return;
        }

        if (now - _lastChatTime[i] >= ChatCooldownMs)
        {
            _lastChatTime[i] = now;
            _notified[i] = true;
            client.SendChatMessage("Your connection is unstable, collisions are disabled for your car.");
        }

        if (_configuration.MaxGhostEventsPerSession > 0 && policy.EventCount == _configuration.MaxGhostEventsPerSession)
        {
            client.SendChatMessage("Warning: one more connection drop this session will disconnect you.");
        }
    }

    private void EndGhost(int i, ACTcpClient client, long now)
    {
        var car = _cars[i];
        var policy = _policies[i];
        long since = policy.GhostSince;
        long duration = now - since;
        var cause = policy.Cause;

        car.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, false);

        var deltasAtEnd = _deltasScratch.AsSpan();
        FillTrackDeltas(i, deltasAtEnd);
        int overtakes = ConnectionGhostAnalysis.CountOvertakes(_deltasAtStart.AsSpan(i * _cars.Length, _cars.Length), deltasAtEnd);
        float endSpeed = car.Status.Velocity.Length();
        float expected = MathF.Max(_startSpeed[i], endSpeed) * duration / 1000f;
        bool suspiciousProgress = ConnectionGhostAnalysis.IsSuspiciousProgress(_traveledMeters[i], _startSpeed[i], endSpeed, duration);

        car.Logger.Information("{ClientName} ({SessionId}) is no ghost anymore at {Time}, position {Position}, normalized position {NormalizedPosition:F4}, ghost since {GhostSince}, duration {Duration} ms, traveled {Traveled:F0} m",
            client.Name, car.SessionId, now, car.Status.Position, car.Status.NormalizedPosition, since, duration, _traveledMeters[i]);

        var args = new ConnectionGhostEventArgs
        {
            EntryCar = car,
            Client = client,
            Cause = cause,
            EventCount = policy.EventCount,
            StartTimeMilliseconds = since,
            DurationMilliseconds = duration,
            Position = car.Status.Position,
            NormalizedPosition = car.Status.NormalizedPosition,
            Overtakes = overtakes,
            TraveledMeters = _traveledMeters[i],
            ExpectedMeters = expected,
            SuspiciousProgress = suspiciousProgress
        };

        if (overtakes > 0 || suspiciousProgress)
        {
            car.Logger.Warning("Steward warning: {ClientName} ({SessionId}) overtook {Overtakes} car(s) and traveled {Traveled:F0} m (expected about {Expected:F0} m) while being a ghost from {GhostSince} for {Duration} ms",
                client.Name, car.SessionId, overtakes, _traveledMeters[i], expected, since, duration);
            SuspiciousGhostPhase?.Invoke(this, args);
        }

        GhostEnded?.Invoke(this, args);

        if (_notified[i])
        {
            _notified[i] = false;
            client.SendChatMessage("Your connection is stable again, collisions are enabled.");
        }
    }

    private void EndForReset(int i, long now)
    {
        var policy = _policies[i];
        var car = _cars[i];
        if (policy.IsGhost)
        {
            car.Logger.Information("Ghost phase of car {SessionId} ended by a reset at {Time}, ghost since {GhostSince}, duration {Duration} ms",
                car.SessionId, now, policy.GhostSince, now - policy.GhostSince);
        }

        car.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, false);
        policy.Reset();
        _notified[i] = false;
        _lastChatTime[i] = long.MinValue / 2;
    }

    private ConnectionGhostEventArgs CreateArgs(int i, ACTcpClient client, long start, long duration)
    {
        var car = _cars[i];
        return new ConnectionGhostEventArgs
        {
            EntryCar = car,
            Client = client,
            Cause = _policies[i].Cause,
            EventCount = _policies[i].EventCount,
            StartTimeMilliseconds = start,
            DurationMilliseconds = duration,
            Position = car.Status.Position,
            NormalizedPosition = car.Status.NormalizedPosition
        };
    }

    private string MaxEventsText => _configuration.MaxGhostEventsPerSession > 0 ? _configuration.MaxGhostEventsPerSession.ToString() : "unlimited";

    private static bool IsRacingPlayer(EntryCar car) =>
        car.Client is { HasSentFirstUpdate: true } && !car.AiControlled && !car.IsSpectator;

    private void FillTrackDeltas(int i, Span<float> deltas)
    {
        float own = _cars[i].Status.NormalizedPosition;
        for (int j = 0; j < _cars.Length; j++)
        {
            var other = _cars[j];
            deltas[j] = j != i && IsRacingPlayer(other)
                ? ConnectionGhostAnalysis.SignedTrackDelta(own, other.Status.NormalizedPosition)
                : float.NaN;
        }
    }

    /// <summary>
    /// Distance to the nearest other car, reduced by the speed difference times ReenableClearanceSeconds
    /// (see <see cref="ConnectionGhostAnalysis.EffectiveClearance"/>)
    /// </summary>
    private float NearestOtherCarDistance(int i)
    {
        var position = _cars[i].Status.Position;
        var velocity = _cars[i].Status.Velocity;
        float clearanceSeconds = _configuration.ReenableClearanceSeconds;
        float minEffectiveDistance = float.PositiveInfinity;
        for (int j = 0; j < _cars.Length; j++)
        {
            if (j == i) continue;

            var other = _cars[j];
            float distanceSquared;
            Vector3 otherVelocity;
            if (other.AiControlled)
            {
                (var aiState, distanceSquared) = other.GetClosestAiState(position);
                if (aiState == null) continue;
                otherVelocity = aiState.Status.Velocity;
            }
            else if (IsRacingPlayer(other))
            {
                distanceSquared = Vector3.DistanceSquared(position, other.Status.Position);
                otherVelocity = other.Status.Velocity;
            }
            else
            {
                continue;
            }

            float effectiveDistance = ConnectionGhostAnalysis.EffectiveClearance(MathF.Sqrt(distanceSquared), velocity, otherVelocity, clearanceSeconds);
            if (effectiveDistance < minEffectiveDistance)
                minEffectiveDistance = effectiveDistance;
        }

        return minEffectiveDistance;
    }
}
