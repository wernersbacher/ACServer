using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Blacklist;
using AssettoServer.Server.GeoParams;
using AssettoServer.Server.Whitelist;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;
using Microsoft.Extensions.Hosting;
using Prometheus;
using Serilog;

namespace AssettoServer.Server;

public class ACServer : BackgroundLifecycleService
{
    private readonly ACServerConfiguration _configuration;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly GeoParamsManager _geoParamsManager;
    private readonly CSPFeatureManager _cspFeatureManager;
    private readonly IHostApplicationLifetime _applicationLifetime;

    /// <summary>
    /// Fires on each server tick in the main loop. Don't do resource intensive / long running stuff in here!
    /// </summary>
    public event EventHandler<ACServer, EventArgs>? Update;

    private RateDivider? _aiRate;
    private int[] _aiItems = [];

    /// <summary>
    /// Whether the AI cars of an entry list slot are updated and sent on the current tick. They run at <see cref="Configuration.Extra.AiParams.UpdateRateHz"/>,
    /// each slot on its own ticks. Only valid during <see cref="Update"/>.
    /// </summary>
    internal bool IsAiUpdateDue(int slot) => _aiRate == null || _aiRate.IsDue(_aiItems[slot]);

    public ACServer(
        ACServerConfiguration configuration,
        IBlacklistService blacklistService,
        IWhitelistService whitelistService,
        SessionManager sessionManager,
        EntryCarManager entryCarManager,
        GeoParamsManager geoParamsManager,
        CSPFeatureManager cspFeatureManager,
        CSPServerScriptProvider cspServerScriptProvider,
        IHostApplicationLifetime applicationLifetime,
        AiSpline? aiSpline = null)
    {
        Log.Information("Starting server");
            
        _configuration = configuration;
        _sessionManager = sessionManager;
        _entryCarManager = entryCarManager;
        _geoParamsManager = geoParamsManager;
        _cspFeatureManager = cspFeatureManager;
        _applicationLifetime = applicationLifetime;

        blacklistService.Changed += OnBlacklistChanged;
        whitelistService.Changed += OnWhitelistChanged;

        cspFeatureManager.Add(new CSPFeature { Name = "SPECTATING_AWARE" });
        cspFeatureManager.Add(new CSPFeature { Name = "LOWER_CLIENTS_SENDING_RATE" });
        cspFeatureManager.Add(new CSPFeature { Name = "EMOJI" });
        cspFeatureManager.Add(new CSPFeature { Name = "SLOT_INDEX" });

        if (_configuration.Extra.EnableClientMessages)
        {
            if (_configuration.CSPTrackOptions.MinimumCSPVersion < CSPVersion.V0_1_77)
            {
                throw new ConfigurationException("Client messages need a minimum required CSP version of 0.1.77 (1937)");
            }
            
            cspFeatureManager.Add(new CSPFeature { Name = "CLIENT_MESSAGES", Mandatory = true });
            CSPClientMessageOutgoing.ChatEncoded = false;
        }

        if (_configuration.Extra.EnableUdpClientMessages)
        {
            if (_configuration.CSPTrackOptions.MinimumCSPVersion < CSPVersion.V0_2_0)
            {
                throw new ConfigurationException("UDP Client messages need a minimum required CSP version of 0.2.0 (2651)");
            }
            
            cspFeatureManager.Add(new CSPFeature { Name = "CLIENT_UDP_MESSAGES" });
        }

        if (_configuration.Extra.EnableCustomUpdate)
        {
            cspFeatureManager.Add(new CSPFeature { Name = "CUSTOM_UPDATE" });
        }
        
        cspServerScriptProvider.AddScript(EmbeddedResources.Lua.Assettoserver.Lua.GetStream(), "assettoserver.lua");

        if (_configuration.Extra.EnableCarReset)
        {
            if (!_configuration.Extra.EnableClientMessages || _configuration.CSPTrackOptions.MinimumCSPVersion < CSPVersion.V0_2_8 || aiSpline == null)
            {
                throw new ConfigurationException(
                    "Reset car: Minimum required CSP version of 0.2.8 (3424); Requires enabled client messages; Requires working AI spline");
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.Information("CSP join requirements: WeatherFX {WeatherFxEnabled}, minimum CSP build {MinimumCspBuild}, required features {RequiredCspFeatures}, advertised features {AdvertisedCspFeatures}",
            _configuration.Extra.EnableWeatherFx, _configuration.CSPTrackOptions.MinimumCSPVersion,
            _cspFeatureManager.RequiredFeatures.ToArray(), _cspFeatureManager.Features.Keys.ToArray());
        Log.Information("Starting HTTP server on port {HttpPort}", _configuration.Server.HttpPort);
        
        var mainThread = new Thread(() => MainLoop(stoppingToken))
        {
            Name = "MainLoop",
            Priority = ThreadPriority.AboveNormal
        };
        mainThread.Start();
        
        return Task.CompletedTask;
    }

    private void OnBlacklistChanged(IBlacklistService sender, EventArgs args)
    {
        _ = Task.Run(async () =>
        {
            foreach (var client in _entryCarManager.ConnectedCars.Values.Select(c => c.Client))
            {
                if (client != null && await sender.IsBlacklistedAsync(client.Guid))
                {
                    client.Logger.Information("{ClientName} was banned after reloading blacklist", client.Name);
                    client.SendPacket(new KickCar { SessionId = client.SessionId, Reason = KickReason.VoteBlacklisted });
                    _ = client.DisconnectAsync();
                }
            }
        });
    }
    
    private void OnWhitelistChanged(IWhitelistService sender, EventArgs args)
    {
        _ = Task.Run(async () =>
        {
            foreach (var client in _entryCarManager.ConnectedCars.Values.Select(c => c.Client))
            {
                if (client != null && !await sender.IsWhitelistedAsync(client.Guid))
                {
                    _ = _entryCarManager.KickAsync(client, "not being whitelisted");
                }
            }
        });
    }

    private void MainLoop(CancellationToken stoppingToken)
    {
        int failedUpdateLoops = 0;
        int tickRateHz = TickScheduler.GetEffectiveRateHz(_configuration.Extra.Network.ServerTickRateHz, _configuration.Server.RefreshRateHz);
        var tickScheduler = TickScheduler.Create(tickRateHz);
        // AI slots are numbered on their own: every fourth slot being AI would put all of them on the same tick
        int aiSlots = 0;
        _aiItems = _entryCarManager.EntryCars.Select((car, slot) => car.AiMode != AiMode.None ? aiSlots++ : slot).ToArray();
        _aiRate = new RateDivider(tickRateHz, _configuration.Extra.AiParams.UpdateRateHz);
        Dictionary<EntryCar, List<PositionUpdateOut>> positionUpdates = new();
        foreach (var entryCar in _entryCarManager.EntryCars)
        {
            positionUpdates[entryCar] = new List<PositionUpdateOut>(_entryCarManager.EntryCars.Length);
        }

        Log.Information("Starting update loop with a tick rate of {TickRateHz}hz (client send rate {RefreshRateHz}hz)", tickRateHz, _configuration.Server.RefreshRateHz);

        var updateLoopTimer = Metrics.CreateSummary("assettoserver_acserver_updateasync", "ACServer.UpdateAsync Duration", MetricDefaults.DefaultQuantiles);

        var updateLoopLateCounter = Metrics.CreateCounter("assettoserver_acserver_updateasync_late", "Total number of milliseconds the server was running behind");
        updateLoopLateCounter.Inc(0);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using (updateLoopTimer.NewTimer())
                {
                    _aiRate.NextTick();
                    Update?.Invoke(this, EventArgs.Empty);

                    for (int i = 0; i < _entryCarManager.EntryCars.Length; i++)
                    {
                        var fromCar = _entryCarManager.EntryCars[i];
                        var fromClient = fromCar.Client;
                        if (fromClient != null && fromClient.HasSentFirstUpdate
                            && PingSchedule.IsPingDue(_sessionManager.ServerTimeMilliseconds, fromCar.LastPingTime,
                                PingSchedule.GetIntervalMs(_sessionManager.ServerTimeMilliseconds, _sessionManager.CurrentSession?.StartTimeMilliseconds,
                                    _configuration.Extra.Network.PingIntervalMs, _configuration.Extra.Network.SessionStartPingIntervalMs)))
                        {
                            fromCar.LastPingTime = _sessionManager.ServerTimeMilliseconds;
                            fromClient.SendPacketUdp(new PingRequest((uint)fromCar.LastPingTime, fromCar.Ping));

                            if (_sessionManager.ServerTimeMilliseconds - fromCar.LastPongTime > 15000)
                            {
                                fromClient.Logger.Information("{ClientName} has not sent a ping response for over 15 seconds", fromClient.Name);
                                _ = fromClient.DisconnectAsync();
                            }
                        }

                        if (fromCar.AiControlled ? IsAiUpdateDue(i) : fromCar.HasUpdateToSend)
                        {
                            fromCar.HasUpdateToSend = false;

                            for (int j = 0; j < _entryCarManager.EntryCars.Length; j++)
                            {
                                var toCar = _entryCarManager.EntryCars[j];
                                var toClient = toCar.Client;
                                if (toCar == fromCar 
                                    || toClient == null || !toClient.HasSentFirstUpdate || toClient.UdpEndpoint == null
                                    || !fromCar.GetPositionUpdateForCar(toCar, out var update)) continue;

                                if (toClient.SupportsCSPCustomUpdate || fromCar.AiControlled)
                                {
                                    positionUpdates[toCar].Add(update);
                                }
                                else
                                {
                                    toClient.SendPacketUdp(in update);
                                }
                            }
                        }
                    }

                    foreach (var (toCar, updates) in positionUpdates)
                    {
                        if (updates.Count == 0) continue;
                            
                        var toClient = toCar.Client;
                        if (toClient != null)
                        {
                            const int chunkSize = 20;
                            for (int i = 0; i < updates.Count; i += chunkSize)
                            {
                                if (toClient.SupportsCSPCustomUpdate)
                                {
                                    var packet = new CSPPositionUpdate(CollectionsMarshal.AsSpan(updates).Slice(i, Math.Min(chunkSize, updates.Count - i)));
                                    toClient.SendPacketUdp(in packet);
                                }
                                else
                                {
                                    var packet = new BatchedPositionUpdate((uint)(_sessionManager.ServerTimeMilliseconds - toCar.TimeOffset), toCar.Ping,
                                        CollectionsMarshal.AsSpan(updates).Slice(i, Math.Min(chunkSize, updates.Count - i)));
                                    toClient.SendPacketUdp(in packet);
                                }
                            }
                        }
                            
                        updates.Clear();
                    }
                }

                if (!_entryCarManager.ConnectedCars.IsEmpty)
                {
                    long late = tickScheduler.WaitForNextTick();
                    if (late > 0)
                    {
                        double lateMs = tickScheduler.ToMilliseconds(late);
                        if (lateMs > 1000)
                            Log.Warning("Server is running {TickDelta}ms behind", (long)lateMs);

                        updateLoopLateCounter.Inc(lateMs);
                    }
                }
                else
                {
                    Thread.Sleep(500);
                    tickScheduler.Reset();
                }

                failedUpdateLoops = 0;
            }
            catch (TaskCanceledException) { }
            catch (Exception ex)
            {
                if (failedUpdateLoops < 10)
                {
                    failedUpdateLoops++;
                    Log.Error(ex, "Something went wrong while trying to do a tick update");
                }
                else
                {
                    Log.Fatal(ex, "Cannot recover from update loop error, shutting down");
                    _applicationLifetime.StopApplication();
                    return;
                }
            }
        }
    }

    public override Task StartedAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_geoParamsManager.GeoParams.Ip))
        {
            Log.Information("Invite link: {ServerInviteLink}", $"https://acstuff.club/s/q:race/online/join?ip={_geoParamsManager.GeoParams.Ip}&httpPort={_configuration.Server.HttpPort}");
        }
        
        
        Log.Information("Server startup completed in {StartupSeconds:0.0} s", Stopwatch.GetElapsedTime(Program.ServerStartTimestamp).TotalSeconds);
        return Task.CompletedTask;
    }

    public override Task StoppingAsync(CancellationToken cancellationToken)
    {
        Log.Information("Server shutting down");
        _entryCarManager.BroadcastChat("*** Server shutting down ***");
        
        return Task.CompletedTask;
    }
}
