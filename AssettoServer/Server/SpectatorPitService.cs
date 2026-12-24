using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>Sends a spectator who leaves the pit lane back to the pits (<see cref="SpectatorPitRule"/>), if the track has a <c>pit_lane.ai</c>.</summary>
internal sealed class SpectatorPitService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager, ACServer server) : IHostedService
{
    private const long IntervalMs = 250;

    private (EntryCar Car, SpectatorPitRule Rule)[] _spectators = [];
    private long _lastCheck;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var cars = entryCarManager.EntryCars.Where(car => car.IsSpectator).ToArray();
        if (cars.Length == 0 || LoadPitLane() is not { } pitLane) return Task.CompletedTask;

        _spectators = cars.Select(car => (car, new SpectatorPitRule(pitLane))).ToArray();
        server.Update += OnUpdate;
        Log.Information("Spectators who leave the pit lane are sent back to the pits");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        server.Update -= OnUpdate;
        return Task.CompletedTask;
    }

    private Vector3[]? LoadPitLane()
    {
        string path = Path.Join(AiSplineLocator.ResolveAiFolder(AiSplineLocator.ResolveContentPath(null), configuration.CSPTrackOptions.Track,
            configuration.Server.TrackConfig), "pit_lane.ai");
        try
        {
            if (File.Exists(path))
                return ReadLine(path);
            Log.Warning("Spectators are not kept in the pit lane: the track has no {Path}", path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Spectators are not kept in the pit lane: {Path} cannot be read", path);
        }

        return null;
    }

    internal static Vector3[] ReadLine(string path)
    {
        var points = new FastLaneParser().FromFile(path).Points.Select(point => point.Position).ToArray();
        return points.Length > 1 ? points : throw new InvalidDataException("The line has less than two points");
    }

    private void OnUpdate(ACServer sender, EventArgs args)
    {
        long now = sessionManager.ServerTimeMilliseconds;
        if (now - _lastCheck < IntervalMs) return;
        _lastCheck = now;

        var session = sessionManager.CurrentSession;
        long? raceStart = session.Configuration.Type == SessionType.Race ? session.StartTimeMilliseconds : null;
        foreach (var (car, rule) in _spectators)
        {
            var client = car.Client is { HasSentFirstUpdate: true } loaded ? loaded : null;
            var action = rule.Update(now, client, session, raceStart, car.Status.Position, car.LastPositionUpdateTime);
            if (client == null) continue;

            switch (action)
            {
                case SpectatorPitAction.SendToPits:
                    client.Logger.Information("Spectator {ClientName} ({SessionId}) left the pit lane and is sent back to the pits", client.Name, client.SessionId);
                    sessionManager.SendCurrentSession(client);
                    client.SendChatMessage("Spectators have to stay in the pit lane. You have been sent back to the pits.");
                    break;
                case SpectatorPitAction.GiveUp:
                    client.Logger.Warning("Spectator {ClientName} ({SessionId}) is away from the line of pit_lane.ai and is not sent back to the pits (any more): "
                                          + "the line does not fit the pit boxes, or the client does not go there", client.Name, client.SessionId);
                    break;
            }
        }
    }
}
