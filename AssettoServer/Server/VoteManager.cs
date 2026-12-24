using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Network.Tcp;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Server;

public class VoteManager
{
    private readonly ACServerConfiguration _configuration;
    private readonly EntryCarManager _entryCarManager;
    private readonly SessionManager _sessionManager;
    private readonly Lock _voteLock = new();

    private VoteState? _state;
    
    public VoteManager(ACServerConfiguration configuration, EntryCarManager entryCarManager, SessionManager sessionManager)
    {
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _sessionManager = sessionManager;

        _entryCarManager.ClientDisconnected += OnClientDisconnected;
    }
    

    private void OnClientDisconnected(ACTcpClient sender, EventArgs args)
    {
        lock (_voteLock)
        {
            _state?.Votes.Remove(sender.SessionId);
        }
    }
    
    public async Task SetVote(byte sessionId, VoteType voteType, bool voteValue, byte target = 0)
    {
        VoteState state;
        bool newVote;
        lock (_voteLock)
        {
            if (!_entryCarManager.ConnectedCars.ContainsKey(sessionId))
                return;

            newVote = _state == null;
            if (newVote)
            {
                if (!voteValue)
                    return;

                ACTcpClient? targetClient = null;
                if (voteType == VoteType.KickPlayer)
                {
                    if (!_entryCarManager.ConnectedCars.TryGetValue(target, out var car) ||
                        car.IsSpectator || car.Client is not { IsAdministrator: false } candidate || target == sessionId)
                        return;

                    targetClient = candidate;
                }

                _state = new VoteState
                {
                    Type = voteType,
                    Target = target,
                    TargetClient = targetClient,
                    Session = _sessionManager.CurrentSession,
                    End = DateTime.UtcNow.AddSeconds(_configuration.Server.VoteDuration)
                };
            }

            state = _state!;
            if (voteType != state.Type || (voteType == VoteType.KickPlayer && (state.Target != target || target == sessionId)))
                return;

            state.Votes[sessionId] = voteValue;
            state.LastVoter = sessionId;
            state.LastVote = voteValue;

            _entryCarManager.BroadcastPacket(new VoteResponse
            {
                Protocol = (byte)state.Type,
                Target = state.Target,
                Quorum = GetQuorum(state.Type),
                VoteCount = (byte)state.Votes.Count(v => v.Value),
                Time = (uint)Math.Max(0, (state.End - DateTime.UtcNow).TotalMilliseconds),
                LastVoter = state.LastVoter,
                LastVote = state.LastVote
            });
        }

        if (newVote)
            await FinishVoteAsync(state);
    }

    private async Task FinishVoteAsync(VoteState state)
    {
        await Task.Delay(_configuration.Server.VoteDuration * 1000);

        lock (_voteLock)
        {
            _state = null;
            if (!HasReachedQuorum(state.Votes.Values, GetQuorum(state.Type)))
            {
                _entryCarManager.BroadcastPacket(new VoteQuorumNotReached());
                return;
            }
        }

        switch (state.Type)
        {
            case VoteType.KickPlayer:
                if (state.TargetClient is { IsConnected: true, IsAdministrator: false } client)
                    await _entryCarManager.KickAsync(client, KickReason.VoteKicked, "Kicked through vote",
                        "You have been kicked through vote",
                        $"{client.Name} has been kicked from the server through vote.");
                break;
            case VoteType.NextSession:
            case VoteType.RestartSession:
                _sessionManager.ApplySessionVote(state.Session, state.Type);
                break;
        }
    }

    internal static bool HasReachedQuorum(IEnumerable<bool> votes, int quorum) => votes.Count(v => v) >= Math.Max(1, quorum);

    private byte GetQuorum(VoteType voteType)
    {
        return voteType switch
        {
            VoteType.KickPlayer => (byte)Math.Ceiling(_configuration.Server.KickQuorum / 100.0 * Math.Max(0, _entryCarManager.DriverCount - 1)),
            _ => (byte)Math.Ceiling(_configuration.Server.VotingQuorum / 100f * _entryCarManager.DriverCount),
        };
    }
}

public enum VoteType : byte
{
    NextSession = 0x64,
    RestartSession = 0x65,
    KickPlayer = 0x66
}

public class VoteState
{
    public byte LastVoter { get; set; }
    public bool LastVote { get; set; }
    public Dictionary<byte, bool> Votes { get; set; } = [];
    public VoteType Type { get; set; }
    public byte Target { get; set; }
    public DateTime End { get; set; }
    internal ACTcpClient? TargetClient { get; init; }
    internal SessionState? Session { get; init; }
}
