using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;

namespace AssettoServer.Server;

/// <summary>Runs ACPitwall's commands on the running server, as the admin commands do (AdminModule).</summary>
internal sealed class ServerStewardCommandTarget : IStewardCommandTarget
{
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly ACServerConfiguration _configuration;
    private readonly StewardAppMessages? _appMessages;
    private readonly IStewardReplaySaver? _replaySaver;

    public ServerStewardCommandTarget(EntryCarManager entryCarManager, SessionManager sessionManager, ACServerConfiguration configuration,
        StewardAppMessages appMessages, IEnumerable<IStewardReplaySaver> replaySavers)
    {
        _replaySaver = replaySavers.FirstOrDefault();
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;
        _configuration = configuration;
        _appMessages = appMessages;
    }

    public int CarCount => _entryCarManager.EntryCars.Length;

    public bool CollisionsSupported => _configuration.CSPTrackOptions.MinimumCSPVersion is >= CSPVersion.V0_2_8;

    public ulong? DriverGuid(int carId) => Client(carId)?.Guid;

    private ACTcpClient? Client(int carId)
    {
        var cars = _entryCarManager.EntryCars;
        return carId >= 0 && carId < cars.Length && cars[carId].Client is { IsDisconnectRequested: false } client ? client : null;
    }

    private ACTcpClient? Client(int carId, ulong guid) => Client(carId) is { } client && client.Guid == guid ? client : null;

    public bool TeleportToPits(int carId, ulong guid)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        _sessionManager.SendCurrentSession(client, StewardEventReasons.Steward);
        return true;
    }

    public bool SetBallast(int carId, ulong guid, float? ballastKg, int? restrictor)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        if (ballastKg is { } kg)
            client.EntryCar.Ballast = kg;
        if (restrictor is { } value)
            client.EntryCar.Restrictor = value;
        client.SendPacket(new BallastUpdate { SessionId = client.SessionId, BallastKg = client.EntryCar.Ballast, Restrictor = client.EntryCar.Restrictor });
        return true;
    }

    public bool SendChat(int carId, ulong guid, string message)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        client.SendChatMessage(message);
        return true;
    }

    public void Broadcast(string message) => _entryCarManager.BroadcastChat(message);

    public bool SetCollisions(int carId, ulong guid, bool enabled)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        client.EntryCar.SetCollisionsDisabled(CollisionDisableReason.Steward, !enabled);
        return true;
    }

    public async Task<bool> KickAsync(int carId, ulong guid, string? reason)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        await _entryCarManager.KickAsync(client, reason);
        return true;
    }

    public int SessionCount => _configuration.Sessions.Count;

    public StewardSessionChange NextSession() => _sessionManager.TryNextSession();

    public StewardSessionChange RestartSession() =>
        _sessionManager.RestartSession() ? StewardSessionChange.Changed : StewardSessionChange.Blocked;

    public StewardSessionChange SetSession(int sessionIndex) =>
        _sessionManager.TrySetSession(sessionIndex) ? StewardSessionChange.Changed : StewardSessionChange.Blocked;

    public bool AppMessagesSupported => _appMessages is { Enabled: true };

    public StewardAppSendResult SendAppMessage(int carId, ulong guid, string payload) =>
        Client(carId, guid) is { } client && _appMessages != null ? _appMessages.Send(client, payload) : StewardAppSendResult.Stale;

    public bool ReplaySaveSupported => _replaySaver != null;

    public int ReplayBufferMilliseconds => _replaySaver?.BufferMilliseconds ?? 0;

    public StewardReplayResponse SaveReplay(StewardReplayRequest request) =>
        _replaySaver?.Request(request) ?? new StewardReplayResponse(StewardReplayStatus.Invalid, "no replay plugin");

    public async Task<bool> BanAsync(int carId, ulong guid, string? reason)
    {
        if (Client(carId, guid) is not { } client)
            return false;
        await _entryCarManager.BanAsync(client, reason);
        return true;
    }
}
