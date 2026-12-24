using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Blacklist;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Shared.Network.Http.Responses;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Shared.Network.Packets.Shared;
using AssettoServer.Utils;
using Serilog;

namespace AssettoServer.Server;

public class EntryCarManager : HostedLifecycleService
{
    public EntryCar[] EntryCars { get; protected set; } = [];
    /// <summary>Every occupied slot, also spectator slots.</summary>
    public ConcurrentDictionary<int, EntryCar> ConnectedCars { get; } = new();
    /// <summary>The connected players without those in spectator slots, for everything that counts players.</summary>
    public int DriverCount => ConnectedCars.Values.Count(car => !car.IsSpectator);

    private readonly ACServerConfiguration _configuration;
    private readonly IBlacklistService _blacklist;
    private readonly EntryCar.Factory _entryCarFactory;
    private readonly IAdminService _adminService;
    private readonly SemaphoreSlim _connectSemaphore = new(1, 1);
    private readonly Lazy<OpenSlotFilterChain> _openSlotFilterChain;

    /// <summary>
    /// Fires when a client has secured a slot and established a TCP connection.
    /// </summary>
    public event EventHandler<ACTcpClient, EventArgs>? ClientConnected;
    
    /// <summary>
    /// Fires when a client has been kicked.
    /// </summary>
    public event EventHandler<ACTcpClient, ClientAuditEventArgs>? ClientKicked;
        
    /// <summary>
    /// Fires when a client has been banned.
    /// </summary>
    public event EventHandler<ACTcpClient, ClientAuditEventArgs>? ClientBanned;
    
    /// <summary>
    /// Fires when a player has disconnected.
    /// </summary>
    public event EventHandler<ACTcpClient, EventArgs>? ClientDisconnected;

    public EntryCarManager(ACServerConfiguration configuration, EntryCar.Factory entryCarFactory, IBlacklistService blacklist, IAdminService adminService, Lazy<OpenSlotFilterChain> openSlotFilterChain)
    {
        _configuration = configuration;
        _entryCarFactory = entryCarFactory;
        _blacklist = blacklist;
        _adminService = adminService;
        _openSlotFilterChain = openSlotFilterChain;
    }

    public async Task KickAsync(ACTcpClient? client, string? reason = null, ACTcpClient? admin = null)
    {
        if (client == null) return;
        
        string? clientReason = reason != null ? $"You have been kicked for {reason}" : null;
        string broadcastReason = reason != null ? $"{client.Name} has been kicked from the server for {reason}." : $"{client.Name} has been kicked from the server.";

        await KickAsync(client, KickReason.Kicked, reason, clientReason, broadcastReason, admin);
    }
    
    public async Task BanAsync(ACTcpClient? client, string? reason = null, ACTcpClient? admin = null)
    {
        if (client == null) return;
        
        string clientReason = reason != null ? $"You have been banned for {reason}" : "You have been banned from the server";
        string broadcastReason = reason != null ? $"{client.Name} has been banned from the server for {reason}." : $"{client.Name} has been banned from the server.";

        await KickAsync(client, KickReason.VoteBlacklisted, reason, clientReason, broadcastReason, admin);
        await _blacklist.AddAsync(client.Guid);
        if (client.OwnerGuid.HasValue && client.Guid != client.OwnerGuid)
        {
            await _blacklist.AddAsync(client.OwnerGuid.Value);
        }
    }

    public async Task KickAsync(ACTcpClient? client, KickReason reason, string? auditReason = null, string? clientReason = null, string? broadcastReason = null, ACTcpClient? admin = null)
    {
        if (client != null && !client.IsDisconnectRequested)
        {
            if (broadcastReason != null)
            {
                BroadcastChat(broadcastReason);
            }

            if (clientReason != null)
            {
                client.SendPacket(new CSPKickBanMessageOverride { Message = clientReason });
            }
            
            client.SendPacket(new KickCar { SessionId = client.SessionId, Reason = reason });
            
            var args = new ClientAuditEventArgs
            {
                Reason = reason,
                ReasonStr = broadcastReason,
                Admin = admin
            };
            if (reason is KickReason.Kicked or KickReason.VoteKicked)
            {
                client.Logger.Information("{ClientName} was kicked. Reason: {Reason}", client.Name, auditReason ?? "No reason given.");
                ClientKicked?.Invoke(client, args);
            }
            else if (reason is KickReason.VoteBanned or KickReason.VoteBlacklisted)
            {
                client.Logger.Information("{ClientName} was banned. Reason: {Reason}", client.Name, auditReason ?? "No reason given.");
                ClientBanned?.Invoke(client, args);
            }

            await client.DisconnectAsync();
        }
    }

    internal async Task DisconnectClientAsync(ACTcpClient client)
    {
        await _connectSemaphore.WaitAsync();
        try
        {
            if (client.IsConnected && client.EntryCar.Client == client && ConnectedCars.TryRemove(client.SessionId, out _))
            {
                client.Logger.Information("{ClientName} has disconnected", client.Name);
                client.EntryCar.Client = null;
                client.IsConnected = false;

                if (client.ChecksumStatus == ChecksumStatus.Succeeded && !client.EntryCar.IsSpectator)
                    BroadcastPacket(new CarDisconnected { SessionId = client.SessionId });

                client.EntryCar.Reset();
                ClientDisconnected?.Invoke(client, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            client.Logger.Error(ex, "Error disconnecting {ClientName}", client.Name);
        }
        finally
        {
            _connectSemaphore.Release();
        }
    }

    public void BroadcastPacket<TPacket>(TPacket packet, ACTcpClient? sender = null) where TPacket : IOutgoingNetworkPacket
    {
        foreach (var car in EntryCars)
        {
            if (car.Client is { HasSentFirstUpdate: true } && car.Client != sender)
            {
                car.Client?.SendPacket(packet);
            }
        }
    }

    /// <summary>
    /// Tells every client that finished loading the ballast and restrictor of <paramref name="car"/>. A client that is
    /// still loading gets the current values of all cars with its first update.
    /// </summary>
    internal void BroadcastBallast(EntryCar car, ACTcpClient? sender = null) =>
        BroadcastPacket(new BallastUpdate { SessionId = car.SessionId, BallastKg = car.Ballast, Restrictor = car.Restrictor }, sender);

    /// <summary>
    /// Tells every client that finished loading how to show <paramref name="target"/> (<see cref="SoloSessionPolicy.Visibility"/>):
    /// per client, because a player always sees their own car.
    /// </summary>
    /// <param name="aiDriven">Whether the AI drives <paramref name="target"/>, so that HideAiCars decides</param>
    internal void SendCarVisibility(EntryCar target, bool aiDriven, bool soloSession)
    {
        foreach (var viewer in EntryCars)
        {
            if (viewer.Client is { HasSentFirstUpdate: true } client)
            {
                client.SendPacket(new CSPCarVisibilityUpdate
                {
                    SessionId = target.SessionId,
                    Visible = SoloSessionPolicy.Visibility(viewer == target, aiDriven,
                        _configuration.Extra.AiParams.HideAiCars, soloSession && !viewer.IsSpectator)
                });
            }
        }
    }

    public void BroadcastChat(string message, byte senderId = 255) => BroadcastPacket(new ChatMessage { SessionId = senderId, Message = message });
        
    public void BroadcastPacketUdp<TPacket>(in TPacket packet, ACTcpClient? sender = null, float? range = null, bool skipSender = true) where TPacket : IOutgoingNetworkPacket
    {
        foreach (var car in EntryCars)
        {
            if (car.Client is { HasSentFirstUpdate: true, UdpEndpoint: not null } 
                && (!skipSender || car.Client != sender)
                && (!range.HasValue || (sender != null && sender.EntryCar.IsInRange(car, range.Value))))
            {
                car.Client?.SendPacketUdp(in packet);
            }
        }
    }

    /// <summary>
    /// Whether the entry list reserves a spectator slot with the requested car for this player. A spectator takes no part in
    /// the session, so such a slot can be joined while the session is closed.
    /// </summary>
    internal bool HasReservedSpectatorSlot(HandshakeRequest request)
    {
        var model = request.RequestedCar.Split(':')[0];
        return EntryCars.Any(car => car.Model == model && car.IsSpectator && IsReservedFor(car, request.Guid));
    }

    private bool IsReservedFor(EntryCar car, ulong guid) => _configuration.EntryList.Cars[car.SessionId].AllowedGuids.Contains(guid);

    internal async Task<bool> TrySecureSlotAsync(ACTcpClient client, HandshakeRequest handshakeRequest, bool spectatorOnly = false)
    {
        await _connectSemaphore.WaitAsync();
        try
        {
            if (client.IsDisconnectRequested || ConnectedCars.Count >= _configuration.Server.MaxClients)
                return false;

            var isAdmin = await _adminService.IsAdminAsync(handshakeRequest.Guid);
            var entryCar = await TrySecureSlotInternalAsync(handshakeRequest, isAdmin, spectatorOnly);
            if (entryCar != null)
            {
                entryCar.Reset();
                entryCar.Client = client;
                client.EntryCar = entryCar;
                client.SessionId = entryCar.SessionId;
                client.IsConnected = true;
                client.IsAdministrator = isAdmin;
                client.Guid = handshakeRequest.Guid;

                ConnectedCars[client.SessionId] = entryCar;
                ClientConnected?.Invoke(client, EventArgs.Empty);
                return true;
            }
        }
        catch (Exception ex)
        {
            client.Logger.Error(ex, "Error securing slot for {ClientName}", client.Name);
        }
        finally
        {
            _connectSemaphore.Release();
        }

        return false;
    }

    protected virtual async Task<EntryCar?> TrySecureSlotInternalAsync(HandshakeRequest handshakeRequest, bool isAdmin, bool reservedSpectatorSlotOnly)
    {
        IEnumerable<EntryCar> candidates;

        // Support for SLOT_INDEX CSP feature. CSP sends "car_model:n" where n is the specific slot index the user wants to connect to.
        var slotIndexSeparator = handshakeRequest.RequestedCar.IndexOf(':');
        if (slotIndexSeparator >= 0)
        {
            var requestedSlotIndex = int.Parse(handshakeRequest.RequestedCar.AsSpan(slotIndexSeparator + 1));
            var requestedCarName = handshakeRequest.RequestedCar[..slotIndexSeparator];
            var candidate = EntryCars.Where(c => c.Model == requestedCarName).ElementAtOrDefault(requestedSlotIndex);

            if (candidate == null)
            {
                return null;
            }
            
            candidates = [candidate];
        }
        else
        {
            candidates = EntryCars.Where(c => c.Model == handshakeRequest.RequestedCar);
        }
        
        if (reservedSpectatorSlotOnly)
            candidates = candidates.Where(ec => ec.IsSpectator && IsReservedFor(ec, handshakeRequest.Guid));

        // First the slots reserved for the player, those shared with fewer others first. Nobody who wants to drive should end
        // up in a spectator slot of the same model
        foreach (var entryCar in candidates.OrderByDescending(ec => IsReservedFor(ec, handshakeRequest.Guid))
                     .ThenBy(ec => ec.IsSpectator)
                     .ThenBy(ec => _configuration.EntryList.Cars[ec.SessionId].AllowedGuids.Count))
        {
            if (entryCar.Client == null && await IsSlotOpenAsync(entryCar, handshakeRequest.Guid, isAdmin))
            {
                return entryCar;
            }
        }

        return null;
    }
    
    // Admins get past every filter but the reservation of a slot for somebody else
    private async ValueTask<bool> IsSlotOpenAsync(EntryCar car, ulong guid, bool isAdmin)
    {
        var entry = _configuration.EntryList.Cars[car.SessionId];
        return isAdmin ? entry.Allows(guid) : await _openSlotFilterChain.Value.IsSlotOpenAsync(entry, guid);
    }

    public virtual async Task<List<DetailResponseCar>> GetEntryListAsync(ulong guid)
    {
        bool isAdmin = guid != 0 && await _adminService.IsAdminAsync(guid);
        var cars = new List<DetailResponseCar>();
        foreach (var ec in EntryCars)
        {
            var driver = ec.IsSpectator ? null : ec.Client;
            cars.Add(new DetailResponseCar
            {
                Model = ec.Model,
                Skin = ec.Skin,
                IsEntryList = await IsSlotOpenAsync(ec, guid, isAdmin),
                DriverName = driver?.Name,
                DriverTeam = driver?.Team,
                DriverNation = driver?.NationCode,
                IsConnected = driver != null,
                ID = driver?.HashedGuid
            });
        }

        return cars;
    }

    public override Task StartingAsync(CancellationToken token)
    {
        EntryCars = new EntryCar[Math.Min(_configuration.Server.MaxClients, _configuration.EntryList.Cars.Count)];
        Log.Information("Loaded {Count} cars", EntryCars.Length);
        if (_configuration.Extra.Mode == ServerMode.Freeroam)
        {
            Log.Information("Server mode {Mode}: cars further away than {NetworkBubbleDistance}m are sent at {OutsideNetworkBubbleRefreshRateHz}hz",
                _configuration.Extra.Mode, _configuration.Extra.NetworkBubbleDistance, _configuration.Extra.OutsideNetworkBubbleRefreshRateHz);
        }
        else
        {
            Log.Information("Server mode {Mode}: every car on track is sent at the full rate", _configuration.Extra.Mode);
        }
        for (int i = 0; i < EntryCars.Length; i++)
        {
            var entry = _configuration.EntryList.Cars[i];
            var car = _entryCarFactory(entry.Model, entry.Skin, (byte)i);
            car.UpdateFromEntry(entry);
            EntryCars[i] = car;
        }

        return Task.CompletedTask;
    }
}
