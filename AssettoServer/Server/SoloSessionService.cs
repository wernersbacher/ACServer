using System;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Applies solo sessions (<c>SoloSessions</c> in the extra configuration): while one runs, every car has collisions off
/// (<see cref="CollisionDisableReason.SoloSession"/>) and the other players' cars are invisible for every player.
/// </summary>
public class SoloSessionService : IHostedService
{
    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    // Session changes, players finishing loading and the AI handing over slots run on different threads. Every visibility
    // packet is sent under this lock and from the applied state, so the last packet a client gets for a car is the
    // current state
    private readonly Lock _lock = new();
    private bool _applied;
    private bool _started;

    public SoloSessionService(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_sessionManager.SoloSessionsEnabled) return Task.CompletedTask;

        _started = true;
        _sessionManager.SessionChanged += OnSessionChanged;
        _entryCarManager.ClientConnected += OnClientConnected;
        _entryCarManager.ClientDisconnected += OnClientDisconnected;
        foreach (var car in _entryCarManager.EntryCars)
        {
            car.AiControlChanged += OnAiControlChanged;
            // Clients that connected before this service started (unsubscribing first makes this idempotent)
            if (car.Client is { } client)
                OnClientConnected(client, EventArgs.Empty);
        }

        // The first session started before this service (SessionManager starts it in StartingAsync)
        Apply();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started) return Task.CompletedTask;

        _sessionManager.SessionChanged -= OnSessionChanged;
        _entryCarManager.ClientConnected -= OnClientConnected;
        _entryCarManager.ClientDisconnected -= OnClientDisconnected;
        foreach (var car in _entryCarManager.EntryCars)
            car.AiControlChanged -= OnAiControlChanged;
        return Task.CompletedTask;
    }

    private void OnSessionChanged(SessionManager sender, SessionChangedEventArgs args) => Apply();

    private void OnClientConnected(ACTcpClient client, EventArgs args)
    {
        client.FirstUpdateSent -= OnFirstUpdateSent;
        client.FirstUpdateSent += OnFirstUpdateSent;
    }

    private void OnClientDisconnected(ACTcpClient client, EventArgs args) => client.FirstUpdateSent -= OnFirstUpdateSent;

    /// <summary>
    /// True (and remembers the new state) when the session's solo state differs from the applied one. Two solo sessions in
    /// a row (e.g. a restarted qualifying) are no transition, so nothing is sent again.
    /// </summary>
    internal static bool IsTransition(ref bool applied, bool solo)
    {
        if (applied == solo) return false;
        applied = solo;
        return true;
    }

    /// <summary>
    /// Whether the AI drives a car, for HideAiCars. A slot whose player is still loading or waiting for the checksum is
    /// still AI-controlled, but it is that player's car.
    /// </summary>
    internal static bool IsAiDriven(bool aiControlled, bool hasClient) => aiControlled && !hasClient;

    private static bool IsAiDriven(EntryCar car) => IsAiDriven(car.AiControlled, car.Client != null);

    /// <summary>Switches every car to the state of the current session, when that differs from the applied one.</summary>
    private void Apply()
    {
        lock (_lock)
        {
            var solo = _sessionManager.IsSoloSession;
            if (!IsTransition(ref _applied, solo)) return;

            Log.Information(solo
                ? "Solo session: other cars are hidden and collisions are off"
                : "Solo session ended: other cars are visible and collisions are back on");

            // On every car, not only the occupied ones: whoever takes a slot during the session drives alone as well
            foreach (var car in _entryCarManager.EntryCars)
                car.SetCollisionsDisabled(CollisionDisableReason.SoloSession, solo);

            // Every slot, also empty ones: a player who left during a solo session stays hidden on the other clients
            // otherwise, and so would the next player in that slot
            foreach (var viewer in _entryCarManager.EntryCars)
            {
                if (viewer.Client is { HasSentFirstUpdate: true } client)
                    client.SendPacket(VisibilityOfOthers(viewer, solo));
            }
        }
    }

    /// <summary>The AI took over a slot or handed it to a player (replaces the HideAiCars broadcast of <see cref="EntryCar.SetAiControl"/>).</summary>
    private void OnAiControlChanged(EntryCar car)
    {
        lock (_lock)
        {
            if (_configuration.Extra.AiParams.HideAiCars || _applied)
                _entryCarManager.SendCarVisibility(car, IsAiDriven(car), _applied);
        }
    }

    /// <summary>A player finished loading: in a solo session they see nobody, and nobody sees them.</summary>
    private void OnFirstUpdateSent(ACTcpClient client, EventArgs args)
    {
        lock (_lock)
        {
            if (!_applied || client.EntryCar.Client != client) return;

            // After the first update batch, which shows the cars as HideAiCars wants
            client.SendPacket(VisibilityOfOthers(client.EntryCar, soloSession: true));
            if (client.EntryCar.IsSpectator) return;

            _entryCarManager.SendCarVisibility(client.EntryCar, aiDriven: false, soloSession: true);
            // The others get the collision state of cars only when their Lua scripts load, not for players joining later
            _entryCarManager.BroadcastPacket(new CollisionUpdatePacket
            {
                SessionId = client.SessionId,
                Enabled = client.EntryCar.EnableCollisions
            }, client);
        }
    }

    /// <summary>A spectator sees everybody, also in a solo session.</summary>
    private BatchedPacket VisibilityOfOthers(EntryCar viewer, bool soloSession)
    {
        var batched = new BatchedPacket();
        foreach (var car in _entryCarManager.EntryCars)
        {
            if (car == viewer) continue;

            batched.Packets.Add(new CSPCarVisibilityUpdate
            {
                SessionId = car.SessionId,
                Visible = SoloSessionPolicy.Visibility(ownCar: false, IsAiDriven(car),
                    _configuration.Extra.AiParams.HideAiCars, soloSession && !viewer.IsSpectator)
            });
        }

        return batched;
    }
}
