using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.UdpPlugin;
using AssettoServer.Utils;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

public class SessionManager : BackgroundLifecycleService
{
    private readonly ACServerConfiguration _configuration;
    private readonly Func<SessionConfiguration, SessionState> _sessionStateFactory;
    private readonly Stopwatch _timeSource = new();
    private readonly Lock _sessionLock = new();
    private readonly EntryCarManager _entryCarManager;
    private readonly Lazy<WeatherManager> _weatherManager;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly StewardAdjudicationBridge? _stewardBridge;
    private volatile SessionState _currentSession = null!;
    private Task<StewardDecisions?>? _stewardFinalization;
    private int _sessionSequence;
    private int _lapEvents;
    private string? _resultFilename;
    private bool _resultAnnounced;
    private volatile bool _udpPluginReady;
    private readonly SoloSessionPolicy _soloSessions;

    public int CurrentSessionIndex => CurrentSession?.Configuration.Id ?? -1;
    public bool IsLastRaceInverted => CurrentSession?.IsReversedGridRace == true;
    public bool MustInvertGrid => IsLastRaceInverted;
    public SessionState CurrentSession => _currentSession;
    /// <summary>Whether solo sessions are configured and supported (<c>SoloSessions</c> in the extra configuration).</summary>
    internal bool SoloSessionsEnabled => _soloSessions.IsEnabled;
    /// <summary>
    /// Whether every driver drives alone in the current session: other players' cars are invisible and collisions are off
    /// (<c>SoloSessions</c> in the extra configuration).
    /// </summary>
    public bool IsSoloSession => CurrentSession is { } session && _soloSessions.IsSolo(session.Configuration.Type);

    public virtual long ServerTimeMilliseconds => _timeSource.ElapsedMilliseconds;
    private bool IsClientLoading => _entryCarManager.EntryCars.Any(c => c is { IsSpectator: false, Client.HasSentFirstUpdate: false });

    public bool IsOpen
    {
        get
        {
            var session = CurrentSession;
            return session.Configuration.IsOpen switch
            {
                IsOpenMode.Open => true,
                IsOpenMode.CloseAtStart => !session.IsCutoffReached,
                _ => false
            };
        }
    }

    /// <summary>
    /// Fires when a new session is started.
    /// </summary>
    public event EventHandler<SessionManager, SessionChangedEventArgs>? SessionChanged;
    internal event Action<string?>? SessionFinished;
    internal event Action<LapCompletedOutgoing>? LapRecorded;
    /// <summary>Fires when one client is sent the current session again (a teleport to its pit box), with the reason (<see cref="StewardEventReasons"/>).</summary>
    internal event Action<ACTcpClient, string>? CarSentToPits;
    /// <summary>Fires when a car was reset on track (<see cref="EntryCar.TryResetPosition"/>), with where it was before.</summary>
    internal event Action<EntryCar, System.Numerics.Vector3>? CarReset;

    /// <summary>The number of the running session for the ACPitwall bridge (the session of POST /finish and of the server events).</summary>
    internal int StewardSession => Volatile.Read(ref _sessionSequence);

    public SessionManager(ACServerConfiguration configuration,
        Func<SessionConfiguration, SessionState> sessionStateFactory,
        EntryCarManager entryCarManager,
        Lazy<WeatherManager> weatherManager,
        IHostApplicationLifetime applicationLifetime)
        : this(configuration, sessionStateFactory, entryCarManager, weatherManager, applicationLifetime, null) { }

    public SessionManager(ACServerConfiguration configuration,
        Func<SessionConfiguration, SessionState> sessionStateFactory,
        EntryCarManager entryCarManager,
        Lazy<WeatherManager> weatherManager,
        IHostApplicationLifetime applicationLifetime,
        StewardAdjudicationBridge? stewardBridge)
    {
        _configuration = configuration;
        _sessionStateFactory = sessionStateFactory;
        _entryCarManager = entryCarManager;
        _weatherManager = weatherManager;
        _applicationLifetime = applicationLifetime;
        _stewardBridge = stewardBridge;
        _soloSessions = SoloSessionPolicy.Create(configuration.Extra.SoloSessions,
            configuration.CSPTrackOptions.MinimumCSPVersion, configuration.Extra.EnableClientMessages, out var soloWarning);
        if (soloWarning != null)
            Log.Warning(soloWarning);

        _entryCarManager.ClientConnected += OnClientConnected;
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));

        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                lock (_sessionLock)
                {
                    UpdateSession();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in session service update");
            }
        }
    }

    private void UpdateSession()
    {
        if (!_udpPluginReady && (_configuration.Extra.EnableLegacyPluginInterface || _stewardBridge?.IsEnabled == true))
            return;

        var session = CurrentSession;
        long now = ServerTimeMilliseconds;
        if (session.HasSentRaceOverPacket)
        {
            if (now - session.ResultsSentAtMilliseconds >= _configuration.Server.ResultScreenTime * 1000L)
            {
                AnnounceFinishedSession();
                AdvanceSession();
            }
        }
        else if (session.Configuration.Type == SessionType.Race)
        {
            if (session.EndTimeMilliseconds != 0)
                FinishSessionIfReady(session, now, _configuration.Server.RaceOverTime * 1000L);
            else if (!IsClientLoading && ShouldSkipRace(session))
                AdvanceSession(allowReversedGrid: false);
        }
        else if (session.Configuration.Type is SessionType.Practice or SessionType.Qualifying)
        {
            if (session.SessionOverFlag)
            {
                if (session.OverTimeMilliseconds == 0)
                {
                    session.EndTimeMilliseconds = session.StartTimeMilliseconds + session.TimeLimitMilliseconds;
                    session.OverTimeMilliseconds = session.GetQualifyingOverTime(_configuration.Server.QualifyMaxWait);
                }

                FinishSessionIfReady(session, now, session.OverTimeMilliseconds);
            }
        }
        else if (session.Configuration.Type == SessionType.Booking && session.TimeLeftMilliseconds == 0)
        {
            AdvanceSession();
        }

        SendSessionStart(CurrentSession);
    }

    private bool ShouldSkipRace(SessionState session)
    {
        if (session.Configuration.Infinite || session.SessionTimeMilliseconds < 0)
            return false;

        int connectedCount = _entryCarManager.EntryCars.Count(car => !car.IsSpectator && car.Client?.HasSentFirstUpdate == true);
        int minimumCount = session.RaceStarted || session.Configuration.IsOpen == IsOpenMode.Open ? 1 : 2;
        if (connectedCount >= minimumCount)
        {
            session.RaceStarted = true;
            return false;
        }

        Log.Information("Skipping race session: {PlayerCount}/{MinimumCount} required drivers connected", connectedCount, minimumCount);
        return true;
    }

    private void FinishSessionIfReady(SessionState session, long now, long overTime)
    {
        bool isRace = session.Configuration.Type == SessionType.Race;
        session.OverTimeMilliseconds = overTime;
        if (_stewardFinalization == null)
        {
            if (now - session.EndTimeMilliseconds < overTime &&
                _entryCarManager.EntryCars.Any(car => car is { IsSpectator: false, Client.HasSentFirstUpdate: true }
                    && !session.Results![car.SessionId].HasCompletedLastLap
                    && (isRace || car.Status.Velocity.LengthSquared() > 5)))
            {
                return;
            }

            if (_stewardBridge is { IsEnabled: true })
                _stewardFinalization = _stewardBridge.FinalizeAsync(_sessionSequence, session.Configuration.Type, _lapEvents,
                    _applicationLifetime.ApplicationStopping);
        }

        if (_stewardFinalization is { } finalization)
        {
            if (!finalization.IsCompleted)
                return;

            if (finalization.IsCompletedSuccessfully && finalization.Result is { } decisions &&
                (decisions.Laps == null || decisions.Laps.All(lap => lap != null)) &&
                (decisions.Penalties == null || decisions.Penalties.All(penalty => penalty != null)) &&
                session.ResultArchive.ApplyStewardLapDecisions(decisions.Laps ?? [], validateOnly: true) &&
                session.ApplyStewardPenalties(decisions.Penalties ?? []))
            {
                session.ResultArchive.ApplyStewardLapDecisions(decisions.Laps ?? []);
                session.StewardPreapplied = true;
                _entryCarManager.BroadcastPacket(CreateLapCompletedPacket(0xFF, 0, 0));
            }
            else
            {
                Log.Warning("Publishing unadjusted results for session {Session}. ACPitwall can review the exported result", _sessionSequence);
            }

            _stewardFinalization = null;
        }

        _resultFilename = KunosResultsWriter.Write(_configuration, session);
        session.ResultsSentAtMilliseconds = ServerTimeMilliseconds;
        session.HasSentRaceOverPacket = true;
        _entryCarManager.BroadcastPacket(new RaceOver
        {
            IsRace = isRace,
            PickupMode = true,
            Results = new(session.Results!)
        });
    }

    internal void NotifyUdpPluginReady() => _udpPluginReady = true;

    private void AnnounceFinishedSession()
    {
        if (_resultAnnounced || CurrentSession is not { HasSentRaceOverPacket: true } || _resultFilename == null)
            return;

        _resultAnnounced = true;
        SessionFinished?.Invoke(_resultFilename);
    }

    public bool OnLapCompleted(ACTcpClient client, LapCompletedIncoming lap)
    {
        lock (_sessionLock)
        {
            return RecordLap(client, lap);
        }
    }

    internal LapCompletedOutgoing? ReceiveLap(ACTcpClient client, LapCompletedIncoming lap)
    {
        lock (_sessionLock)
        {
            if (!RecordLap(client, lap))
                return null;

            var packet = CreateLapCompletedPacket(client.SessionId, lap.LapTime, lap.Cuts);
            _entryCarManager.BroadcastPacket(packet);
            _lapEvents++;
            LapRecorded?.Invoke(packet);
            return packet;
        }
    }

    private bool RecordLap(ACTcpClient client, LapCompletedIncoming lap)
    {
        var session = CurrentSession;
        if (_stewardFinalization != null || client.EntryCar.Client != client || client.EntryCar.IsSpectator ||
            !session.Results!.TryGetValue(client.SessionId, out var result) || result.Guid != client.Guid)
            return false;

        bool accepted = session.TryRecordLap(result, lap.LapTime, lap.Cuts, client.EntryCar.Ping, _configuration.Server.HasExtraLap);
        if (!accepted)
            return false;

        if (session.Configuration is not { Type: SessionType.Practice, Infinite: true })
            session.ResultArchive.RecordLap(client.EntryCar, result, lap, session.SessionTimeMilliseconds);
        _configuration.Server.DynamicTrack.TotalLapCount++;
        Log.Information("Lap completed by {ClientName}, {NumCuts} cuts, laptime {LapTime}",
            client.Name, lap.Cuts, TimeSpan.FromMilliseconds(lap.LapTime).ToString(@"mm\:ss\.ffff"));

        if (session.Configuration.Type == SessionType.Race)
            UpdateRacePositions(session);
        return true;
    }

    private static void UpdateRacePositions(SessionState session)
    {
        uint position = 0;
        foreach (var standing in session.GetStandings())
            standing.Value.RacePos = position++;
    }

    internal void SendLapStandings()
    {
        lock (_sessionLock)
        {
            _entryCarManager.BroadcastPacket(CreateLapCompletedPacket(0xFF, 0, 0));
        }
    }

    private LapCompletedOutgoing CreateLapCompletedPacket(byte sessionId, uint lapTime, byte cuts)
    {
        var session = CurrentSession;
        bool isRace = session.Configuration.Type == SessionType.Race;
        return new LapCompletedOutgoing
        {
            SessionId = sessionId,
            LapTime = lapTime,
            Cuts = cuts,
            TrackGrip = _weatherManager.Value.CurrentWeather.TrackGrip,
            Laps = session.GetStandings()
                .Select((result, index) => new LapCompletedOutgoing.CompletedLap
                {
                    SessionId = result.Key,
                    LapTime = isRace ? result.Value.WireRaceTime : result.Value.BestLap,
                    NumLaps = isRace ? result.Value.WireRaceLaps : (ushort)result.Value.NumLaps,
                    HasCompletedLastLap = (byte)(result.Value.HasCompletedLastLap ? 1 : 0),
                    RacePos = (byte)index,
                })
                .ToArray()
        };
    }

    internal Dictionary<byte, EntryCarResult> GetCarListResults()
    {
        lock (_sessionLock)
        {
            return new(CurrentSession.Results!);
        }
    }

    private void OnClientConnected(ACTcpClient client, EventArgs eventArgs)
    {
        lock (_sessionLock)
        {
            var session = CurrentSession;
            if (_stewardFinalization != null || session.HasSentRaceOverPacket || client.EntryCar.IsSpectator)
                return;

            var results = session.Results!;
            if (session.Configuration is { Type: SessionType.Practice, Infinite: true })
            {
                if (results[client.SessionId].Guid != client.Guid)
                    results[client.SessionId] = new EntryCarResult(client);
                return;
            }

            if (results[client.SessionId].Guid != client.Guid)
            {
                var previous = session.ResultArchive.FindDriver(client.Guid, client.EntryCar.Model);
                if (previous != null)
                {
                    byte? previousSlot = results.Where(pair => ReferenceEquals(pair.Value, previous))
                        .Select(pair => (byte?)pair.Key).FirstOrDefault();
                    if (previousSlot is { } slot)
                    {
                        if (_entryCarManager.EntryCars[slot].Client?.Guid == client.Guid)
                            previous = null;
                        else
                            results[slot] = new EntryCarResult(null);
                    }
                }

                results[client.SessionId] = previous ?? new EntryCarResult(client);
            }

            session.ResultArchive.ObserveDriver(client.EntryCar, results[client.SessionId]);
        }
    }

    public void SetSession(int sessionId)
    {
        lock (_sessionLock)
        {
            if (_stewardFinalization == null)
                SetSessionCore(sessionId);
        }
    }

    /// <summary>
    /// SetSession for ACPitwall's set_session: refused, like <see cref="RestartSession"/> and <see cref="NextSession"/>, while a
    /// client is loading or the session result is being finalized.
    /// </summary>
    internal bool TrySetSession(int sessionId)
    {
        lock (_sessionLock)
        {
            if (sessionId < 0 || sessionId >= _configuration.Sessions.Count || IsClientLoading || _stewardFinalization != null)
                return false;

            SetSessionCore(sessionId);
            return true;
        }
    }

    /// <summary>
    /// ACSP_SET_SESSION_INFO carries the session time in seconds (Kunos plugin protocol), while the session configuration
    /// holds minutes like TIME in server_cfg.ini. Rounds up so a partial minute is not cut off. Null when out of range.
    /// </summary>
    internal static int? PluginSessionTimeToMinutes(int seconds) =>
        seconds is < 0 || (seconds + 59L) / 60 > ushort.MaxValue ? null : (int)((seconds + 59L) / 60);

    internal bool UpdateSessionConfiguration(SetSessionInfo change)
    {
        lock (_sessionLock)
        {
            int? timeMinutes = PluginSessionTimeToMinutes(change.Time);
            if (change.SessionIndex >= _configuration.Sessions.Count ||
                change.SessionType is not (SessionType.Practice or SessionType.Qualifying or SessionType.Race) ||
                timeMinutes == null || change.Laps is < 0 or > ushort.MaxValue ||
                change.WaitTime > ushort.MaxValue || (change.SessionType == SessionType.Race && timeMinutes == 0 && change.Laps == 0))
            {
                return false;
            }

            bool isCurrent = change.SessionIndex == CurrentSessionIndex;
            if (isCurrent && (IsClientLoading || _stewardFinalization != null))
                return false;

            var old = _configuration.Sessions[change.SessionIndex];
            _configuration.UpdateSession(new SessionConfiguration
            {
                Id = old.Id,
                Name = change.SessionName,
                Type = change.SessionType,
                Laps = change.Laps,
                Time = timeMinutes.Value,
                WaitTime = change.WaitTime,
                IsOpen = old.IsOpen,
                Infinite = old.Infinite && change.SessionType == SessionType.Practice
            });

            if (isCurrent)
            {
                bool sameType = old.Type == change.SessionType;
                SetSessionCore(change.SessionIndex, sameType && CurrentSession.IsReversedGridRace, restart: sameType);
            }

            return true;
        }
    }

    private void SetSessionCore(int sessionId, bool reverseGrid = false, bool restart = false)
    {
        AnnounceFinishedSession();
        var previous = CurrentSession;
        var configuration = _configuration.Sessions[sessionId];
        var next = _sessionStateFactory(configuration);
        next.Results = _entryCarManager.EntryCars.ToDictionary(car => car.SessionId, car => new EntryCarResult(car.IsSpectator ? null : car.Client));
        if (configuration is not { Type: SessionType.Practice, Infinite: true })
        {
            foreach (var car in _entryCarManager.EntryCars.Where(car => car.Client != null))
                next.ResultArchive.ObserveDriver(car, next.Results[car.SessionId]);
        }
        next.StartTimeMilliseconds = ServerTimeMilliseconds;
        if (configuration.Type == SessionType.Race)
            next.StartTimeMilliseconds += configuration.WaitTime * 1000L;

        next.IsReversedGridRace = reverseGrid;
        if (restart)
        {
            next.Grid = previous.Grid;
            next.InvertedGridSlots = previous.InvertedGridSlots;
        }
        else
        {
            var gridSource = reverseGrid ||
                (configuration.Type == SessionType.Race && previous?.Configuration.Type is SessionType.Practice or SessionType.Qualifying)
                ? previous
                : null;
            next.SetGrid(_entryCarManager.EntryCars, gridSource, _configuration.Server.InvertedGridPositions);
        }

        _configuration.Server.DynamicTrack.TransferSession();
        Interlocked.Increment(ref _sessionSequence);
        _lapEvents = 0;
        _resultFilename = null;
        _resultAnnounced = false;
        _currentSession = next;

        var sessionLength = configuration switch
        {
            { Infinite: true } => "Infinite",
            { Type: SessionType.Race, IsTimedRace: false } => $"{configuration.Laps} laps",
            _ => $"{configuration.Time} minutes"
        };
        Log.Information("Next session: {SessionName} - Length: {Length}", configuration.Name, sessionLength);
        if (reverseGrid)
            Log.Information("Inverted {Slots} grid slots for the second race", next.InvertedGridSlots);

        SessionChanged?.Invoke(this, new SessionChangedEventArgs(previous, next, next.InvertedGridSlots));
        SendCurrentSession();
        Log.Information("Switching session to id {Id}", sessionId);
    }

    public bool RestartSession()
    {
        lock (_sessionLock)
        {
            if (IsClientLoading || _stewardFinalization != null)
                return false;

            SetSessionCore(CurrentSessionIndex, CurrentSession.IsReversedGridRace, restart: true);
            return true;
        }
    }

    public bool NextSession()
    {
        lock (_sessionLock)
        {
            return AdvanceSession();
        }
    }

    /// <summary>
    /// NextSession for ACPitwall's next_session, telling a refused change (a client loading, the session result being
    /// finalized) from the last session without LOOP_MODE. Unlike /next_session it never stops the server: on the last
    /// session it changes nothing (<see cref="StewardSessionChange.NoNextSession"/>), so a remote click cannot end the run.
    /// </summary>
    internal StewardSessionChange TryNextSession()
    {
        lock (_sessionLock)
        {
            if (IsClientLoading || _stewardFinalization != null)
                return StewardSessionChange.Blocked;
            if (NextSessionTarget(allowReversedGrid: true) is null)
                return StewardSessionChange.NoNextSession;

            return AdvanceSession() ? StewardSessionChange.Changed : StewardSessionChange.Blocked;
        }
    }

    internal void ApplySessionVote(SessionState? session, VoteType voteType)
    {
        lock (_sessionLock)
        {
            if (session != CurrentSession)
                return;

            if (voteType == VoteType.NextSession)
                AdvanceSession();
            else
                RestartSession();
        }
    }

    private bool AdvanceSession(bool allowReversedGrid = true)
    {
        if (IsClientLoading || _stewardFinalization != null)
            return false;

        if (NextSessionTarget(allowReversedGrid) is not { } next)
        {
            AnnounceFinishedSession();
            Log.Information("Set LOOP_MODE=1 in the server_cfg.ini to loop sessions");
            _applicationLifetime.StopApplication();
            return false;
        }

        SetSessionCore(next.Index, next.ReverseGrid);
        return true;
    }

    private (int Index, bool ReverseGrid)? NextSessionTarget(bool allowReversedGrid)
    {
        // A managed heat always uses the same durably published classification as ACPitwall.
        bool canReverse = _stewardBridge?.IsEnabled != true ||
            (CurrentSession is { StewardPreapplied: true } && _resultFilename != null);
        return GetNextSession(_configuration.Sessions.Count, CurrentSession,
            allowReversedGrid && canReverse && _configuration.Server.InvertedGridPositions != 0, _configuration.Server.Loop);
    }

    internal static (int Index, bool ReverseGrid)? GetNextSession(int sessionCount, SessionState? current, bool reverseGrid, bool loop)
    {
        int index = current?.Configuration.Id ?? -1;
        if (index + 1 < sessionCount)
            return (index + 1, false);

        if (reverseGrid && current is { Configuration.Type: SessionType.Race, IsReversedGridRace: false })
            return (index, true);

        return loop ? (0, false) : null;
    }

    /// <param name="reason">Why one target is sent the session again (it lands in its pit box), for ACPitwall's server events (<see cref="StewardEventReasons"/>).</param>
    public void SendCurrentSession(ACTcpClient? target = null, string? reason = null)
    {
        lock (_sessionLock)
        {
            if (target != null)
            {
                SendCurrentSessionTo(target);
                if (!target.EntryCar.IsSpectator)
                    CarSentToPits?.Invoke(target, reason ?? StewardEventReasons.Plugin);
                return;
            }

            foreach (var car in _entryCarManager.EntryCars)
            {
                if (car.Client is { HasSentFirstUpdate: true } client)
                    SendCurrentSessionTo(client);
            }
        }
    }

    internal void NotifyCarReset(EntryCar car, System.Numerics.Vector3 before)
    {
        if (!car.IsSpectator)
            CarReset?.Invoke(car, before);
    }

    private void SendCurrentSessionTo(ACTcpClient client)
    {
        var session = CurrentSession;
        client.SendPacket(new CurrentSessionUpdate
        {
            CurrentSession = session.Configuration,
            Grid = session.Grid,
            TrackGrip = _weatherManager.Value.CurrentWeather.TrackGrip,
            StartTime = session.StartTimeMilliseconds - client.EntryCar.TimeOffset
        });
    }

    private void SendSessionStart(SessionState session)
    {
        long now = ServerTimeMilliseconds;
        if (now >= session.StartTimeMilliseconds + 5000 && now - session.LastRaceStartUpdateMilliseconds <= 1000)
            return;

        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car.Client is { HasSentFirstUpdate: true } client)
            {
                client.SendPacketUdp(new RaceStart
                {
                    StartTime = (int)(session.StartTimeMilliseconds - car.TimeOffset),
                    TimeOffset = (uint)(now - car.TimeOffset),
                    Ping = car.Ping
                });
            }
        }

        session.LastRaceStartUpdateMilliseconds = now;
    }

    public override Task StartingAsync(CancellationToken cancellationToken)
    {
        _timeSource.Start();
        NextSession();
        return Task.CompletedTask;
    }

    public override Task StoppingAsync(CancellationToken cancellationToken)
    {
        lock (_sessionLock)
        {
            AnnounceFinishedSession();
        }

        return Task.CompletedTask;
    }
}
