using AssettoServer.Network.Tcp;
using System;
using System.Numerics;
using System.Threading.Tasks;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace AssettoServer.Server;

public partial class EntryCar : IEntryCar<ACTcpClient>
{ 
    public ACTcpClient? Client { get; internal set; }
    public CarStatus Status { get; private set; } = new();
    public bool EnableCollisions => _collisions.Enabled;
    public CollisionDisableReason CollisionDisableReasons => _collisions.Reasons;

    public bool ForceLights { get; internal set; }

    public long LastActiveTime { get; internal set; }
    public bool HasUpdateToSend { get; internal set; }
    public int TimeOffset { get; internal set; }
    public byte SessionId { get; }
    public uint LastRemoteTimestamp { get; internal set; }
    public long LastPingTime { get; internal set; }
    public long LastPongTime { get; internal set; }
    /// <summary>
    /// Server time (ServerTimeMilliseconds) of the last accepted position update from this car's client, 0 if none since the last reset.
    /// </summary>
    public long LastPositionUpdateTime { get; internal set; }
    public ushort Ping { get; internal set; }
    /// <summary>
    /// Ping over the last few samples only (<see cref="ClockSync.RecentPing"/>), reacts within seconds where <see cref="Ping"/>
    /// takes half its window. 0 until the second sample.
    /// </summary>
    internal ushort RecentPing { get; set; }
    internal ClockSync ClockSync { get; private set; } = new();
    public DriverOptionsFlags DriverOptionsFlags { get; internal set; }
    public string LegalTyres { get; set; } = "";

    /// <summary>
    /// A spectator slot (<c>SPECTATOR_MODE=1</c> in the entry list, docs/spectator-slot.md): its client receives everything,
    /// but to the other players the slot looks empty, whoever is in it. Belongs to the slot, not to the driver.
    /// </summary>
    public bool IsSpectator => SpectatorMode != 0;
    /// <summary>Whether somebody who finished loading drives this car. Never true for a spectator slot.</summary>
    public bool HasDriverOnTrack => !IsSpectator && Client is { HasSentFirstUpdate: true };
    public string Model { get; set; }
    public string Skin { get; set; }
    public int SpectatorMode { get; internal set; }
    public float Ballast { get; internal set; }
    public int Restrictor { get; internal set; }
    public string? FixedSetup { get; internal set; }
        
    public float NetworkDistanceSquared { get; internal set; }
    public int OutsideNetworkBubbleUpdateRateMs { get; internal set; }

    internal long[] OtherCarsLastSentUpdateTime { get; }
    public EntryCar? TargetCar { get; set; }
    private long LastFallCheckTime { get; set; }

    /// <summary>
    /// Fires when a position update is received.
    /// </summary>
    public event EventHandlerIn<EntryCar, PositionUpdateIn>? PositionUpdateReceived;
    /// <summary>Fires after an accepted position update was applied to <see cref="Status"/> (ACPitwall's position checks, <see cref="ServerStewardPositionMonitor"/>).</summary>
    internal event Action<EntryCar>? PositionUpdateApplied;
    /// <summary>Fires when a position update was dropped as stale (ACPitwall's connection quality, <see cref="ServerStewardConnectionQualityMonitor"/>).</summary>
    internal event Action<EntryCar>? PositionUpdateRejected;
    /// <summary>Fires after an accepted ping sample updated <see cref="Ping"/> and <see cref="TimeOffset"/>, with its round trip time (<see cref="ServerStewardConnectionQualityMonitor"/>).</summary>
    internal event Action<EntryCar, int>? PingSampled;
        
    /// <summary>
    /// Fires when the state of this car is reset, usually when a new player connects.
    /// </summary>
    public event EventHandler<EntryCar, EventArgs>? ResetInvoked;

    public delegate EntryCar Factory(string model, string? skin, byte sessionId);

    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly PositionUpdateSequencer _positionUpdateSequencer = new();
    private readonly PositionUpdateLossTracker _positionUpdateLossTracker;
    private readonly CollisionState _collisions = new();
    private readonly System.Threading.Lock _collisionLock = new();
    private int _carResetGeneration;

    private static readonly Prometheus.Counter RejectedPositionUpdatesCounter = Prometheus.Metrics.CreateCounter(
        "assettoserver_entrycar_positionupdates_rejected", "Position updates dropped because a newer update of the same car was already received");

    public ILogger Logger { get; }

    public class EntryCarLogEventEnricher : ILogEventEnricher
    {
        private readonly EntryCar _entryCar;

        public EntryCarLogEventEnricher(EntryCar entryCar)
        {
            _entryCar = entryCar;
        }
            
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("SessionId", _entryCar.SessionId));
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("CarModel", _entryCar.Model));
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("CarSkin", _entryCar.Skin));
        }
    }
        
    public EntryCar(string model, string? skin, byte sessionId, Func<EntryCar, AiState> aiStateFactory, SessionManager sessionManager, ACServerConfiguration configuration, EntryCarManager entryCarManager, AiSpline? spline = null)
    {
        Model = model;
        Skin = skin ?? "";
        SessionId = sessionId;
        _sessionManager = sessionManager;
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _spline = spline;
        _aiStateFactory = aiStateFactory;
        _positionUpdateLossTracker = new PositionUpdateLossTracker(configuration.Extra.Network.ConnectionGhosting.PacketLossWindowMs, configuration.Server.RefreshRateHz);
        OtherCarsLastSentUpdateTime = new long[entryCarManager.EntryCars.Length];

        AiPakSequenceIds = new byte[entryCarManager.EntryCars.Length];
        LastSeenAiState = new AiState[entryCarManager.EntryCars.Length];
        LastSeenAiSpawn = new byte[entryCarManager.EntryCars.Length];
        
        NetworkDistanceSquared = NetworkBubble.GetDistanceSquared(configuration.Extra.Mode, configuration.Extra.NetworkBubbleDistance);
        OutsideNetworkBubbleUpdateRateMs = NetworkBubble.GetOutsideUpdateIntervalMs(configuration.Extra.OutsideNetworkBubbleRefreshRateHz);
        
        Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.With(new EntryCarLogEventEnricher(this))
            .WriteTo.Logger(Log.Logger)
            .CreateLogger();
        
        _sessionManager.SessionChanged += OnSessionChanged;
        
        AiInit();
    }

    public void UpdateFromEntry(EntryList.Entry entry)
    {
        var driverOptions = CSPDriverOptions.Parse(entry.Skin);
        var aiMode = _configuration.Extra.EnableAi ? entry.AiMode : AiMode.None;
        
        Model = entry.Model;
        Skin = entry.Skin ?? "";
        SpectatorMode = entry.SpectatorMode;
        Ballast = entry.Ballast;
        Restrictor = entry.Restrictor;
        FixedSetup = entry.FixedSetup;
        DriverOptionsFlags = driverOptions;
        AiMode = aiMode;
        AiEnableColorChanges = driverOptions.HasFlag(DriverOptionsFlags.AllowColorChange);
        AiControlled = aiMode != AiMode.None;
        LegalTyres = entry.LegalTyres ?? _configuration.Server.LegalTyres;
    }

    private void OnSessionChanged(SessionManager sender, SessionChangedEventArgs args)
    {
        Status = new CarStatus
        {
            P2PCount = (short)(_configuration.Extra.EnableUnlimitedP2P ? 99 : 15),
            MandatoryPit = _configuration.Server.PitWindowStart < _configuration.Server.PitWindowEnd,
        };
        
        Client?.SendPacket(new P2PUpdate
        {
            P2PCount = Status.P2PCount,
            SessionId = SessionId
        });
            
        Client?.SendPacket(new MandatoryPitUpdate
        {
            MandatoryPit = Status.MandatoryPit,
            SessionId = SessionId
        });
    }

    /// <summary>
    /// Only call this function to do a clean reset of this EntryCar, e.g. when a player disconnects
    /// </summary>
    internal void Reset()
    {
        ResetInvoked?.Invoke(this, EventArgs.Empty);
        LastActiveTime = 0;
        HasUpdateToSend = false;
        TimeOffset = 0;
        LastRemoteTimestamp = 0;
        LastPositionUpdateTime = 0;
        _positionUpdateSequencer.Reset();
        _positionUpdateLossTracker.Reset();
        LastPingTime = 0;
        Ping = 0;
        RecentPing = 0;
        ClockSync = new ClockSync(_configuration.Extra.Network.ClockSyncWindowSize, _configuration.Extra.Network.ClockSyncMaxSlewMs);
        ForceLights = false;
        Status = new CarStatus
        {
            P2PCount = (short)(_configuration.Extra.EnableUnlimitedP2P ? 99 : 15),
            MandatoryPit = _configuration.Server.PitWindowStart < _configuration.Server.PitWindowEnd,
        };
        TargetCar = null;
        // Collisions were switched off for this driver (/noclip, a car reset, ACPitwall), not for whoever drives the car next
        SetCollisionsDisabled(CollisionDisableReason.Manual | CollisionDisableReason.CarReset | CollisionDisableReason.Steward, false);
    }

    /// <summary>Loss and rate of the position updates received over the last PacketLossWindowMs.</summary>
    internal PositionUpdateLossStats GetPositionUpdateLossStats(long now) => _positionUpdateLossTracker.GetStats(now);

    internal void OnPingSampled(int roundTripTimeMs) => PingSampled?.Invoke(this, roundTripTimeMs);

    internal void SetActive()
    {
        LastActiveTime = _sessionManager.ServerTimeMilliseconds;
    }

    internal void UpdatePosition(in PositionUpdateIn positionUpdate)
    {
        if (!positionUpdate.IsValid())
        {
            var client = Client;
            if (client == null) return;
            client.Logger.Debug("Invalid position update received from {ClientName} ({SessionId}), disconnecting", client.Name, client.SessionId);
            _ = client.DisconnectAsync();
            return;
        }

        long serverTime = _sessionManager.ServerTimeMilliseconds;
        // Before the sequencer: a late update the sequencer drops still arrived and takes back a lost one
        _positionUpdateLossTracker.Record(positionUpdate.PakSequenceId, positionUpdate.LastRemoteTimestamp, serverTime);
        if (!_positionUpdateSequencer.TryAccept(positionUpdate.PakSequenceId, positionUpdate.LastRemoteTimestamp, serverTime,
                _configuration.Extra.Network.RejectOutOfOrderUpdates))
        {
            RejectedPositionUpdatesCounter.Inc();
            PositionUpdateRejected?.Invoke(this);
            return;
        }

        if (!IsSpectator)
        {
            PositionUpdateReceived?.Invoke(this, in positionUpdate);
            HasUpdateToSend = true;
        }

        LastRemoteTimestamp = positionUpdate.LastRemoteTimestamp;
        LastPositionUpdateTime = serverTime;
        
        if (positionUpdate.StatusFlag != Status.StatusFlag
            || positionUpdate.Gas != Status.Gas
            || positionUpdate.SteerAngle != Status.SteerAngle)
        {
            SetActive();
        }
        
        if (Status.Velocity.Y < -75 && _sessionManager.ServerTimeMilliseconds - LastFallCheckTime > 1000)
        {
            LastFallCheckTime = _sessionManager.ServerTimeMilliseconds;
            if(Client != null)
                _sessionManager.SendCurrentSession(Client, StewardEventReasons.Fall);
        }

        /*if (!AiControlled && Status.StatusFlag != positionUpdate.StatusFlag)
        {
            Log.Debug("Status flag from {0:X} to {1:X}", Status.StatusFlag, positionUpdate.StatusFlag);
        }*/

        // A session change replaces Status on another thread
        var status = Status;
        status.BeginUpdate();
        status.Timestamp = _positionUpdateSequencer.SanitizeTimestamp(
            PositionUpdateSequencer.GetRawTimestamp(LastRemoteTimestamp, TimeOffset, ClockSync.HasEstimate, serverTime), serverTime);
        status.PakSequenceId = positionUpdate.PakSequenceId;
        status.Position = positionUpdate.Position;
        status.Rotation = positionUpdate.Rotation;
        status.Velocity = positionUpdate.Velocity;
        status.TyreAngularSpeed[0] = positionUpdate.TyreAngularSpeedFL;
        status.TyreAngularSpeed[1] = positionUpdate.TyreAngularSpeedFR;
        status.TyreAngularSpeed[2] = positionUpdate.TyreAngularSpeedRL;
        status.TyreAngularSpeed[3] = positionUpdate.TyreAngularSpeedRR;
        status.SteerAngle = positionUpdate.SteerAngle;
        status.WheelAngle = positionUpdate.WheelAngle;
        status.EngineRpm = positionUpdate.EngineRpm;
        status.Gear = positionUpdate.Gear;
        status.StatusFlag = positionUpdate.StatusFlag;
        status.PerformanceDelta = positionUpdate.PerformanceDelta;
        status.Gas = positionUpdate.Gas;
        status.NormalizedPosition = positionUpdate.NormalizedPosition;
        status.EndUpdate();

        if (!IsSpectator)
            PositionUpdateApplied?.Invoke(this);
    }

    public bool GetPositionUpdateForCar(EntryCar toCar, out PositionUpdateOut positionUpdateOut)
    {
        CarStatus targetCarStatus;
        var toTargetCar = toCar.TargetCar;
        if (toTargetCar != null)
        {
            if (toTargetCar.AiControlled && toTargetCar.LastSeenAiState[toCar.SessionId] != null)
            {
                targetCarStatus = toTargetCar.LastSeenAiState[toCar.SessionId]!.Status;
            }
            else
            {
                targetCarStatus = toTargetCar.Status;
            }
        }
        else
        {
            targetCarStatus = toCar.Status;
        }

        CarStatus status;
        AiState? aiState = null;
        if (AiControlled)
        {
            aiState = GetBestStateForPlayer(targetCarStatus);

            if (aiState == null)
            {
                positionUpdateOut = default;
                return false;
            }

            if (LastSeenAiState[toCar.SessionId] != aiState
                || LastSeenAiSpawn[toCar.SessionId] != aiState.SpawnCounter)
            {
                LastSeenAiState[toCar.SessionId] = aiState;
                LastSeenAiSpawn[toCar.SessionId] = aiState.SpawnCounter;

                if (AiEnableColorChanges)
                {
                    toCar.Client?.SendPacket(new CSPCarColorUpdate
                    {
                        SessionId = SessionId,
                        Color = aiState.Color
                    });
                }
            }

            status = aiState.Status;
        }
        else
        {
            status = Status;
        }

        float distanceSquared = Vector3.DistanceSquared(status.Position, targetCarStatus.Position);
        // A camera is not bound to a place on the track, it gets everything at the full rate
        if (!toCar.IsSpectator && NetworkBubble.IsReducedRate(TargetCar != null, distanceSquared, NetworkDistanceSquared))
        {
            if ((_sessionManager.ServerTimeMilliseconds - OtherCarsLastSentUpdateTime[toCar.SessionId]) < OutsideNetworkBubbleUpdateRateMs)
            {
                positionUpdateOut = default;
                return false;
            }

            OtherCarsLastSentUpdateTime[toCar.SessionId] = _sessionManager.ServerTimeMilliseconds;
        }

        if (aiState != null)
        {
            // AiBehavior teleports states on its own thread: copy the status of one position, not a mix of two
            lock (aiState.StatusLock)
            {
                positionUpdateOut = CreatePositionUpdate(toCar, status);
            }
        }
        else
        {
            positionUpdateOut = CreatePositionUpdate(toCar, status);
        }

        return true;
    }

    private PositionUpdateOut CreatePositionUpdate(EntryCar toCar, CarStatus status)
    {
        return new PositionUpdateOut(SessionId,
            AiControlled ? AiPakSequenceIds[toCar.SessionId]++ : status.PakSequenceId,
            (uint)(status.Timestamp - toCar.TimeOffset),
            Ping,
            status.Position,
            status.Rotation,
            status.Velocity,
            status.TyreAngularSpeed[0],
            status.TyreAngularSpeed[1],
            status.TyreAngularSpeed[2],
            status.TyreAngularSpeed[3],
            status.SteerAngle,
            status.WheelAngle,
            status.EngineRpm,
            status.Gear,
            (_configuration.Extra.ForceLights || ForceLights)
                ? status.StatusFlag | CarStatusFlags.LightsOn
                : status.StatusFlag,
            status.PerformanceDelta,
            status.Gas);
    }
    
    public bool IsInRange(EntryCar target, float range)
    {
        var targetPosition = target.TargetCar != null ? target.TargetCar.Status.Position : target.Status.Position;
        return Vector3.DistanceSquared(Status.Position, targetPosition) < range * range;
    }
    
    /// <summary>
    /// Switches collisions on or off for the reason <see cref="CollisionDisableReason.Manual"/>. Collisions stay off while
    /// another reason is active, and come back on when the driver leaves. This is broken on CSP &lt; 0.2.8
    /// </summary>
    /// <param name="enable">Enable collisions</param>
    public void SetCollisions(bool enable) => SetCollisionsDisabled(CollisionDisableReason.Manual, !enable);

    /// <summary>
    /// Sets or clears one or more reasons for disabled collisions. Collisions are on when no reason is active, the other players are
    /// only notified when that effective state changes. This is broken on CSP &lt; 0.2.8
    /// </summary>
    public void SetCollisionsDisabled(CollisionDisableReason reason, bool disabled)
    {
        lock (_collisionLock)
        {
            SetCollisionsDisabledLocked(reason, disabled);
        }
    }

    /// <summary>
    /// Tells one client whether collisions of this car are on, unless it knows already. Under the lock of the changes, so an
    /// outdated state can never follow a newer one in the client's queue.
    /// </summary>
    /// <param name="knownEnabled">The state the client knows</param>
    /// <returns>The state the client knows now</returns>
    internal bool SendCollisionState(ACTcpClient client, bool knownEnabled)
    {
        lock (_collisionLock)
        {
            if (_collisions.Enabled != knownEnabled)
                client.SendPacket(new CollisionUpdatePacket { SessionId = SessionId, Enabled = _collisions.Enabled });
            return _collisions.Enabled;
        }
    }

    private void SetCollisionsDisabledLocked(CollisionDisableReason reason, bool disabled)
    {
        if (!_collisions.Set(reason, disabled)) return;

        _entryCarManager.BroadcastPacket(new CollisionUpdatePacket
        {
            SessionId = SessionId,
            Enabled = _collisions.Enabled
        });
    }

    private void EndCarResetCollisionGrace(int generation)
    {
        lock (_collisionLock)
        {
            if (_carResetGeneration == generation)
                SetCollisionsDisabledLocked(CollisionDisableReason.CarReset, false);
        }
    }

    public bool TryResetPosition()
    {
        if (_spline == null)
        {
            Logger.Information("Failed reset position for {Player} ({SessionId})",Client?.Name, Client?.SessionId);
            return false;
        }

        if (_sessionManager.ServerTimeMilliseconds < _sessionManager.CurrentSession.StartTimeMilliseconds + 20_000 
            || (_sessionManager.ServerTimeMilliseconds > _sessionManager.CurrentSession.EndTimeMilliseconds
                && _sessionManager.CurrentSession.EndTimeMilliseconds > 0))
            return false;

        var before = Status.Position;
        var (splinePointId, _) = _spline.WorldToSpline(before);

        var splinePoint = _spline.Points[splinePointId];
        
        var position = splinePoint.Position;
        var direction = - _spline.Operations.GetForwardVector(splinePoint.NextId);
        
        var client = Client;
        int generation;
        lock (_collisionLock)
        {
            generation = ++_carResetGeneration;
            SetCollisionsDisabledLocked(CollisionDisableReason.CarReset, true);
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            // Not to the next driver, if this one left in the meantime
            if (Client == client)
                client?.SendTeleportCarPacket(position, direction);
            await Task.Delay(10000);
            EndCarResetCollisionGrace(generation);
        });
    
        Logger.Information("Reset position for {Player} ({SessionId})",Client?.Name, Client?.SessionId);
        _sessionManager.NotifyCarReset(this, before);
        return true;
    }
}
