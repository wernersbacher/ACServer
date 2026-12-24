using System;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Feeds the accepted position updates of the connected cars into a <see cref="StewardCarStateRecorder"/> while ACPitwall
/// asks for car_states (its 3D live view) and sends them with POST /positions (docs/acpitwall-bridge.md, "Car states").
/// While they are not wanted an update costs one version check and the sender sleeps. A spectator slot fires no
/// <see cref="EntryCar.PositionUpdateApplied"/>, so its car is never in a batch.
/// </summary>
internal sealed class ServerStewardCarStates : BackgroundService
{
    private readonly StewardEventQueue _queue;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly ACServerConfiguration _configuration;
    private readonly StewardAdjudicationBridge _bridge;
    private readonly Lock _lock = new();
    private volatile StewardCarStateRecorder? _recorder;
    private bool[] _subscribed = [];
    private int _wantedVersion = -1;

    public ServerStewardCarStates(StewardAdjudicationBridge bridge, StewardEventQueue queue, SessionManager sessionManager, EntryCarManager entryCarManager,
        ACServerConfiguration configuration)
    {
        _bridge = bridge;
        _queue = queue;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _configuration = configuration;
        if (bridge.IsEnabled)
            entryCarManager.ClientConnected += (client, _) => Attach(client.EntryCar);
    }

    /// <summary>Null before the first driver connected.</summary>
    internal StewardCarStateRecorder? Recorder => _recorder;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => _bridge.IsEnabled
        ? new StewardCarStateStream(_bridge, _queue, () => _recorder, () => _sessionManager.ServerTimeMilliseconds, Task.Delay).RunAsync(stoppingToken)
        : Task.CompletedTask;

    private void Attach(EntryCar car)
    {
        lock (_lock)
        {
            if (_recorder == null)
            {
                // the entry cars exist once the server started, the first connection comes after that
                _subscribed = new bool[_entryCarManager.EntryCars.Length];
                _recorder = new StewardCarStateRecorder(_entryCarManager.EntryCars.Length);
            }

            if (_subscribed[car.SessionId])
                return;
            _subscribed[car.SessionId] = true;
            car.PositionUpdateApplied += OnPositionUpdate;
        }
    }

    private void OnPositionUpdate(EntryCar car)
    {
        var recorder = _recorder!;
        var version = _queue.WantedVersion;
        if (version != Volatile.Read(ref _wantedVersion))
        {
            recorder.Enabled = _queue.IsWanted(StewardEventKinds.CarStates);
            Volatile.Write(ref _wantedVersion, version);
        }

        if (!recorder.Enabled || car.Client is not { Guid: not 0 })
            return;

        // a session change replaces the status on another thread: the new one has no position yet and gives no sample
        var status = car.Status;
        if (StewardCarState.TryCreate(car.SessionId, status, car.ForceLights || _configuration.Extra.ForceLights, _sessionManager.ServerTimeMilliseconds, out var state))
            recorder.Add(status, in state, _sessionManager.StewardSession);
    }
}

/// <summary>
/// Sends the car states in batches: one request at a time, about every <see cref="BatchInterval"/>, nothing without a
/// sample. A batch that fails is lost, since old positions are worthless; only the pause to the next one grows. While a
/// request hangs the recorder keeps the newest samples.
/// </summary>
internal sealed class StewardCarStateStream(StewardAdjudicationBridge bridge, StewardEventQueue queue, Func<StewardCarStateRecorder?> recorder,
    Func<long> serverTimeMs, Func<TimeSpan, CancellationToken, Task> delay)
{
    internal static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);
    /// <summary>Samples that waited longer (ms) for a slow request are not sent any more.</summary>
    internal const long MaxWaitMs = 1000;

    private StewardCarState[] _states = [];

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var pause = BatchInterval;
        var failing = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await queue.WaitWantedAsync(StewardEventKinds.CarStates, stoppingToken);
                await delay(pause, stoppingToken);
                if (!queue.IsWanted(StewardEventKinds.CarStates) || TakeBatch() is not { } batch)
                    continue;

                var start = TimeProvider.System.GetTimestamp();
                var status = await bridge.PostPositionsAsync(batch, stoppingToken);
                switch (status.Status)
                {
                    case StewardPollStatus.Disabled:
                        return;
                    case StewardPollStatus.ProtocolMismatch:
                        Log.Error("ACPitwall refused the car states: Steward bridge protocol {Protocol} does not match ACPitwall (HTTP 409). They are off for this run",
                            StewardAdjudicationBridge.Protocol);
                        queue.Refuse(StewardEventKinds.CarStates);
                        return;
                    case StewardPollStatus.Ok:
                        failing = false;
                        var rest = BatchInterval - TimeProvider.System.GetElapsedTime(start);
                        pause = rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
                        continue;
                }

                // logged once until a batch gets through again
                if (!failing)
                    Log.Warning("ACPitwall did not take the car states (HTTP {Status}); batches are dropped until it does", status.HttpStatus);
                failing = true;
                pause = Longer(pause);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // never let the sender die (an exception here would stop the host)
                Log.Error(ex, "Sending the car states to ACPitwall failed unexpectedly");
                pause = Longer(pause);
            }
        }
    }

    private static TimeSpan Longer(TimeSpan pause) =>
        TimeSpan.FromTicks(Math.Clamp(pause.Ticks * 2, BatchInterval.Ticks, MaxRetryDelay.Ticks));

    private byte[]? TakeBatch()
    {
        if (recorder() is not { } source)
            return null;
        if (_states.Length == 0)
            _states = new StewardCarState[StewardCarStateRecorder.Capacity];
        var count = source.Take(_states, serverTimeMs() - MaxWaitMs, out var session);
        // read after the samples were taken, so none of them is of a later moment
        return count == 0 ? null : StewardCarStateBatch.Encode(_states.AsSpan(0, count), session, serverTimeMs(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
}
