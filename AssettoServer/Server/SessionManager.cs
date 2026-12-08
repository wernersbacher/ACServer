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
    private volatile SessionState _currentSession = null!;

    public int CurrentSessionIndex => CurrentSession?.Configuration.Id ?? -1;
    public bool IsLastRaceInverted => CurrentSession?.IsReversedGridRace == true;
    public bool MustInvertGrid => IsLastRaceInverted;
    public SessionState CurrentSession => _currentSession;

    public long ServerTimeMilliseconds => _timeSource.ElapsedMilliseconds;
    private bool IsClientLoading => _entryCarManager.EntryCars.Any(c => c.Client is { HasSentFirstUpdate: false });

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
    internal event Action? SessionFinished;

    public SessionManager(ACServerConfiguration configuration,
        Func<SessionConfiguration, SessionState> sessionStateFactory,
        EntryCarManager entryCarManager,
        Lazy<WeatherManager> weatherManager,
        IHostApplicationLifetime applicationLifetime)
    {
        _configuration = configuration;
        _sessionStateFactory = sessionStateFactory;
        _entryCarManager = entryCarManager;
        _weatherManager = weatherManager;
        _applicationLifetime = applicationLifetime;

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
        var session = CurrentSession;
        long now = ServerTimeMilliseconds;
        if (session.HasSentRaceOverPacket)
        {
            if (now - session.ResultsSentAtMilliseconds >= _configuration.Server.ResultScreenTime * 1000L)
                AdvanceSession();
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
        if (now - session.EndTimeMilliseconds < overTime &&
            _entryCarManager.EntryCars.Any(car => car is { IsSpectator: false, Client.HasSentFirstUpdate: true }
                && !session.Results![car.SessionId].HasCompletedLastLap
                && (isRace || car.Status.Velocity.LengthSquared() > 5)))
        {
            return;
        }

        session.ResultsSentAtMilliseconds = now;
        session.HasSentRaceOverPacket = true;
        _entryCarManager.BroadcastPacket(new RaceOver
        {
            IsRace = isRace,
            PickupMode = true,
            Results = new(session.Results!)
        });
        SessionFinished?.Invoke();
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
            return packet;
        }
    }

    private bool RecordLap(ACTcpClient client, LapCompletedIncoming lap)
    {
        var session = CurrentSession;
        if (client.EntryCar.Client != client || client.EntryCar.IsSpectator ||
            !session.Results!.TryGetValue(client.SessionId, out var result) || result.Guid != client.Guid)
            return false;

        bool accepted = session.TryRecordLap(result, lap.LapTime, lap.Cuts, client.EntryCar.Ping, _configuration.Server.HasExtraLap);
        if (!accepted)
            return false;

        _configuration.Server.DynamicTrack.TotalLapCount++;
        Log.Information("Lap completed by {ClientName}, {NumCuts} cuts, laptime {LapTime}",
            client.Name, lap.Cuts, TimeSpan.FromMilliseconds(lap.LapTime).ToString(@"mm\:ss\.ffff"));

        if (session.Configuration.Type == SessionType.Race)
        {
            uint position = 0;
            foreach (var standing in session.GetStandings())
                standing.Value.RacePos = position++;
        }
        return true;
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
                    LapTime = isRace ? result.Value.TotalTime : result.Value.BestLap,
                    NumLaps = (ushort)result.Value.NumLaps,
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
            var results = CurrentSession.Results!;
            if (results[client.SessionId].Guid != client.Guid)
                results[client.SessionId] = new EntryCarResult(client);
        }
    }

    public void SetSession(int sessionId)
    {
        lock (_sessionLock)
        {
            SetSessionCore(sessionId);
        }
    }

    internal bool UpdateSessionConfiguration(SetSessionInfo change)
    {
        lock (_sessionLock)
        {
            if (change.SessionIndex >= _configuration.Sessions.Count ||
                change.SessionType is not (SessionType.Practice or SessionType.Qualifying or SessionType.Race) ||
                change.Time is < 0 or > ushort.MaxValue || change.Laps is < 0 or > ushort.MaxValue ||
                change.WaitTime > ushort.MaxValue || (change.SessionType == SessionType.Race && change.Time == 0 && change.Laps == 0))
            {
                return false;
            }

            bool isCurrent = change.SessionIndex == CurrentSessionIndex;
            if (isCurrent && IsClientLoading)
                return false;

            var old = _configuration.Sessions[change.SessionIndex];
            _configuration.UpdateSession(new SessionConfiguration
            {
                Id = old.Id,
                Name = change.SessionName,
                Type = change.SessionType,
                Laps = change.Laps,
                Time = change.Time,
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
        var previous = CurrentSession;
        var configuration = _configuration.Sessions[sessionId];
        var next = _sessionStateFactory(configuration);
        next.Results = _entryCarManager.EntryCars.ToDictionary(car => car.SessionId, car => new EntryCarResult(car.Client));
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
            if (IsClientLoading)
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
        if (IsClientLoading)
            return false;

        var target = GetNextSession(_configuration.Sessions.Count, CurrentSession,
            allowReversedGrid && _configuration.Server.InvertedGridPositions != 0, _configuration.Server.Loop);
        if (target is not { } next)
        {
            Log.Information("Set LOOP_MODE=1 in the server_cfg.ini to loop sessions");
            _applicationLifetime.StopApplication();
            return false;
        }

        SetSessionCore(next.Index, next.ReverseGrid);
        return true;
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

    public void SendCurrentSession(ACTcpClient? target = null)
    {
        lock (_sessionLock)
        {
            if (target != null)
            {
                SendCurrentSessionTo(target);
                return;
            }

            foreach (var car in _entryCarManager.EntryCars)
            {
                if (car.Client is { HasSentFirstUpdate: true } client)
                    SendCurrentSessionTo(client);
            }
        }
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
}
