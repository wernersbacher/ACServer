using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace AssettoServer.Server;

/// <summary>Sends a spectator who drives back to the pits (<see cref="SpectatorStandstill"/>).</summary>
internal sealed class SpectatorStandstillService(EntryCarManager entryCarManager, SessionManager sessionManager, ACServer server) : IHostedService
{
    private const long IntervalMs = 250;

    private (EntryCar Car, SpectatorStandstill Rule)[] _spectators = [];
    private long _lastCheck;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _spectators = entryCarManager.EntryCars.Where(car => car.IsSpectator).Select(car => (car, new SpectatorStandstill())).ToArray();
        if (_spectators.Length > 0)
            server.Update += OnUpdate;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        server.Update -= OnUpdate;
        return Task.CompletedTask;
    }

    private void OnUpdate(ACServer sender, EventArgs args)
    {
        long now = sessionManager.ServerTimeMilliseconds;
        if (now - _lastCheck < IntervalMs) return;
        _lastCheck = now;

        foreach (var (car, rule) in _spectators)
        {
            var client = car.Client is { HasSentFirstUpdate: true } loaded ? loaded : null;
            var status = car.Status;
            if (!rule.HasLeft(now, client, sessionManager.CurrentSession, status.Position, status.Velocity, car.LastPositionUpdateTime) || client == null)
                continue;

            client.Logger.Information("Spectator {ClientName} ({SessionId}) drives and is sent back to the pits", client.Name, client.SessionId);
            sessionManager.SendCurrentSession(client);
            client.SendChatMessage("Spectators do not drive. You have been sent back to the pits.");
        }
    }
}
