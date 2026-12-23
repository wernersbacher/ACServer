using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Shared.Model;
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
    /// <summary>Ghost phases of this player in the current session that count towards MaxGhostEventsPerSession, including this one if it is counted.</summary>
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

    private const int PitTeleport = 1;
    private const int CarReset = 2;

    /// <summary>Connection data of a car at the current evaluation.</summary>
    private readonly record struct ConnectionSample(long LastPositionUpdateTime, int Ping, int SustainedPing, PositionUpdateLossStats LossStats);

    private readonly ConnectionGhostingConfiguration _configuration;
    private readonly ACServer _server;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly bool _enabled;

    private EntryCar[] _cars = [];
    private ConnectionGhostPolicy[] _policies = [];
    private ulong[] _guids = [];
    private int[] _resetRequested = [];
    private int[] _teleportAnnounced = [];
    private ConnectionSample[] _samples = [];
    private int _racingPlayers;
    private int _impairedPlayers;
    private ConnectionGhostProgress[] _progress = [];
    private float[] _deltasAtStart = [];
    private float[] _deltasScratch = [];
    /// <summary>Overtakes of the running ghost phase up to its last car reset, which clears the deltas.</summary>
    private int[] _overtakesBeforeReset = [];
    private readonly Dictionary<ulong, int> _eventsByGuid = new();
    private int _sessionChanged;
    // Not long.MinValue: now - long.MinValue overflows to a negative number, and the evaluation would never run.
    private long _lastEvaluation = NeverEvaluated;
    internal const long NeverEvaluated = long.MinValue / 2;

    private const string NextEventKickMessage = "Warning: one more connection drop this session will disconnect you.";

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
        _enabled = IsSupported(_configuration, configuration.CSPTrackOptions.MinimumCSPVersion, configuration.Extra.EnableClientMessages, out var warning);
        if (warning != null)
            Log.Warning(warning);
    }

    internal static bool IsSupported(ConnectionGhostingConfiguration configuration, uint? minimumCspVersion, bool enableClientMessages, out string? warning)
    {
        warning = null;
        if (!configuration.Enabled) return false;

        if (minimumCspVersion is null or < CSPVersion.V0_2_8)
        {
            warning = "Connection ghosting is disabled. Please set a minimum required CSP version of 0.2.8 (3424) or higher";
            return false;
        }

        if (!enableClientMessages)
        {
            warning = "Connection ghosting is disabled. It needs EnableClientMessages to switch collisions off";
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
        _teleportAnnounced = new int[count];
        _samples = new ConnectionSample[count];
        _progress = new ConnectionGhostProgress[count];
        _deltasAtStart = new float[count * count];
        _deltasScratch = new float[count];
        _overtakesBeforeReset = new int[count];

        for (int i = 0; i < count; i++)
        {
            _policies[i] = new ConnectionGhostPolicy(_configuration);
            _progress[i] = new ConnectionGhostProgress();
            _cars[i].ResetInvoked += OnResetInvoked;
        }

        _sessionManager.SessionChanged += OnSessionChanged;
        _sessionManager.CarSentToPits += OnCarSentToPits;
        _sessionManager.CarReset += OnCarReset;
        _server.Update += OnUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.CompletedTask;

        _server.Update -= OnUpdate;
        _sessionManager.SessionChanged -= OnSessionChanged;
        _sessionManager.CarSentToPits -= OnCarSentToPits;
        _sessionManager.CarReset -= OnCarReset;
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

    private void OnCarSentToPits(ACTcpClient client, string reason) => Interlocked.Or(ref _teleportAnnounced[client.SessionId], PitTeleport);

    private void OnCarReset(EntryCar car, Vector3 before) => Interlocked.Or(ref _teleportAnnounced[car.SessionId], CarReset);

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
            // Every car is put on the grid or into its box, the positions of the previous session say nothing anymore
            foreach (var progress in _progress)
                progress.ExpectTeleport();
            Array.Fill(_deltasAtStart, float.NaN);
        }

        for (int i = 0; i < _cars.Length; i++)
        {
            int announced = Interlocked.Exchange(ref _teleportAnnounced[i], 0);
            if (announced == 0) continue;

            // The car is put back on track only later, it still is where it drove to
            if (announced == CarReset && _policies[i].IsGhost)
                _overtakesBeforeReset[i] += CountOvertakes(i);

            if ((announced & PitTeleport) != 0)
                _progress[i].ExpectTeleport();
            else
                _progress[i].ExpectCarReset();
            ClearTrackDeltas(_deltasAtStart, i, _cars.Length);
        }

        SampleConnections(now);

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

    private void SampleConnections(long now)
    {
        _racingPlayers = 0;
        _impairedPlayers = 0;
        for (int i = 0; i < _cars.Length; i++)
        {
            var car = _cars[i];
            if (!IsRacingPlayer(car))
            {
                // The player may finish loading before Evaluate: no data yet, not that of the previous player
                _samples[i] = default;
                continue;
            }

            int ping = car.RecentPing;
            var sample = new ConnectionSample(car.LastPositionUpdateTime, ping, car.Ping, car.GetPositionUpdateLossStats(now));
            _samples[i] = sample;
            // One player who is a ghost all the time must not excuse every drop of the others
            if (_policies[i].IsLastingGhost(now)) continue;

            _racingPlayers++;
            if (ConnectionGhostPolicy.IsImpaired(_configuration, now, sample.LastPositionUpdateTime, sample.Ping, sample.LossStats))
                _impairedPlayers++;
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
            // Rejoined with the ghost phases of this session: the next one disconnects right away
            if (policy.IsNextEventKick)
                client.SendChatMessage(NextEventKickMessage);
        }

        var sample = _samples[i];
        // A session change replaces Status on another thread
        var status = car.Status;
        _progress[i].Update(status.Position, status.Velocity.Length(), sample.LastPositionUpdateTime);

        var transition = policy.Evaluate(now, sample.LastPositionUpdateTime, sample.Ping, NearestOtherCarDistance(i), sample.LossStats,
            ConnectionGhostPolicy.IsSharedOutage(_racingPlayers, _impairedPlayers), sample.SustainedPing);
        switch (transition)
        {
            case ConnectionGhostTransition.GhostCounted:
            case ConnectionGhostTransition.Kick when policy.GhostSince != now:
                CountGhost(i, client, transition == ConnectionGhostTransition.Kick);
                break;
            case ConnectionGhostTransition.GhostStarted:
            case ConnectionGhostTransition.Kick:
                StartGhost(i, client, now, transition == ConnectionGhostTransition.Kick, sample);
                break;
            case ConnectionGhostTransition.GhostEnded:
                EndGhost(i, client, now);
                break;
        }
    }

    private void StartGhost(int i, ACTcpClient client, long now, bool kick, in ConnectionSample sample)
    {
        var car = _cars[i];
        var policy = _policies[i];
        _eventsByGuid[client.Guid] = policy.EventCount;
        _progress[i].Start();
        _overtakesBeforeReset[i] = 0;
        FillTrackDeltas(i, _deltasAtStart.AsSpan(i * _cars.Length, _cars.Length));

        car.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, true);

        car.Logger.Information("{ClientName} ({SessionId}) is a ghost because of {Cause} at {Time}, position {Position}, normalized position {NormalizedPosition:F4}, ping {Ping} ms, packet loss {LossPercent:F0} %, update rate {UpdateRatePercent:F0} %{LossStatsNote}, ghost event {EventCount}/{MaxEvents} this session",
            client.Name, car.SessionId, policy.Cause, now, car.Status.Position, car.Status.NormalizedPosition, sample.Ping,
            sample.LossStats.LossPercent, sample.LossStats.UpdateRatePercent, sample.LossStats.IsValid ? "" : " (window not filled yet)", policy.EventCount, MaxEventsText);
        if (policy.IsExcused)
        {
            car.Logger.Information("This ghost phase of {ClientName} ({SessionId}) is not counted: {ImpairedPlayers} of {RacingPlayers} players have a bad connection at the same time",
                client.Name, car.SessionId, _impairedPlayers, _racingPlayers);
        }

        var args = CreateArgs(i, client, now, 0);
        GhostStarted?.Invoke(this, args);

        if (kick)
        {
            Kick(i, client);
            return;
        }

        client.SendChatMessage("Your connection is unstable, collisions are disabled for your car.");
        if (policy.IsCounted && policy.IsNextEventKick)
            client.SendChatMessage(NextEventKickMessage);
    }

    /// <summary>The running ghost phase was not counted when it started, and is now.</summary>
    private void CountGhost(int i, ACTcpClient client, bool kick)
    {
        var policy = _policies[i];
        _eventsByGuid[client.Guid] = policy.EventCount;
        _cars[i].Logger.Information("The high ping of {ClientName} ({SessionId}) lasts, ghost event {EventCount}/{MaxEvents} this session",
            client.Name, _cars[i].SessionId, policy.EventCount, MaxEventsText);

        if (kick)
            Kick(i, client);
        else if (policy.IsNextEventKick)
            client.SendChatMessage(NextEventKickMessage);
    }

    private void Kick(int i, ACTcpClient client)
    {
        var car = _cars[i];
        var policy = _policies[i];
        car.Logger.Warning("{ClientName} ({SessionId}) was a ghost {EventCount} times this session (limit {MaxEvents}), disconnecting",
            client.Name, car.SessionId, policy.EventCount, _configuration.MaxGhostEventsPerSession);
        _ = _entryCarManager.KickAsync(client, KickReason.Kicked,
            $"connection too unstable: {policy.EventCount} connection drops this session (limit {_configuration.MaxGhostEventsPerSession})",
            "You have been disconnected because your connection was too unstable to race safely against.",
            $"{client.Name} has been disconnected because of an unstable connection.");
    }

    private int CountOvertakes(int i)
    {
        var deltas = _deltasScratch.AsSpan();
        FillTrackDeltas(i, deltas);
        return ConnectionGhostAnalysis.CountOvertakes(_deltasAtStart.AsSpan(i * _cars.Length, _cars.Length), deltas);
    }

    private void EndGhost(int i, ACTcpClient client, long now)
    {
        var car = _cars[i];
        var policy = _policies[i];
        long since = policy.GhostSince;
        long duration = now - since;
        var cause = policy.Cause;

        car.SetCollisionsDisabled(CollisionDisableReason.ConnectionGhost, false);

        int overtakes = _overtakesBeforeReset[i] + CountOvertakes(i);
        var progress = _progress[i];
        float traveled = progress.TraveledMeters;
        float expected = ConnectionGhostAnalysis.ExpectedMeters(progress.HighestSpeed, progress.DurationMs);
        bool suspiciousProgress = ConnectionGhostAnalysis.IsSuspiciousProgress(traveled, progress.HighestSpeed, progress.DurationMs);

        car.Logger.Information("{ClientName} ({SessionId}) is no ghost anymore at {Time}, position {Position}, normalized position {NormalizedPosition:F4}, ghost since {GhostSince}, duration {Duration} ms, traveled {Traveled:F0} m",
            client.Name, car.SessionId, now, car.Status.Position, car.Status.NormalizedPosition, since, duration, traveled);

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
            TraveledMeters = traveled,
            ExpectedMeters = expected,
            SuspiciousProgress = suspiciousProgress
        };

        if (overtakes > 0 || suspiciousProgress)
        {
            car.Logger.Warning("Steward warning: {ClientName} ({SessionId}) overtook {Overtakes} car(s) and traveled {Traveled:F0} m (expected about {Expected:F0} m) while being a ghost from {GhostSince} for {Duration} ms",
                client.Name, car.SessionId, overtakes, traveled, expected, since, duration);
            SuspiciousGhostPhase?.Invoke(this, args);
        }

        GhostEnded?.Invoke(this, args);

        client.SendChatMessage("Your connection is stable again, collisions are enabled.");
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
        _progress[i].Reset();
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
        var own = _cars[i].Status;
        bool ownKnown = HasTrackPosition(i, own);
        for (int j = 0; j < _cars.Length; j++)
        {
            var other = _cars[j].Status;
            deltas[j] = ownKnown && j != i && IsRacingPlayer(_cars[j]) && HasTrackPosition(j, other)
                ? ConnectionGhostAnalysis.SignedTrackDelta(own.NormalizedPosition, other.NormalizedPosition)
                : float.NaN;
        }
    }

    /// <summary>False while the car is about to be teleported or has no position yet: comparing it would invent overtakes.</summary>
    private bool HasTrackPosition(int i, CarStatus status) =>
        !_progress[i].IsTeleportExpected && ConnectionGhostProgress.IsKnownPosition(status.Position);

    /// <summary>
    /// Forgets where <paramref name="car"/> was, in its own deltas (its row) and in those of the other cars (its column).
    /// </summary>
    internal static void ClearTrackDeltas(Span<float> deltas, int car, int carCount)
    {
        deltas.Slice(car * carCount, carCount).Fill(float.NaN);
        for (int i = car; i < deltas.Length; i += carCount)
            deltas[i] = float.NaN;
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
