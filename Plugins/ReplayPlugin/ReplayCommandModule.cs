using AssettoServer.Commands;
using AssettoServer.Commands.Attributes;
using AssettoServer.Network.Tcp;
using Qmmands;

namespace ReplayPlugin;

[RequireAdmin]
public class ReplayCommandModule : ACModuleBase
{
    public const int DefaultReplaySeconds = 30;

    private readonly ReplayService _replayService;

    public ReplayCommandModule(ReplayService replayService)
    {
        _replayService = replayService;
    }

    [Command("replay")]
    public Task SaveReplayAsync() => SaveReplayAsync(DefaultReplaySeconds);

    [Command("replay")]
    public async Task SaveReplayAsync(int seconds, [Remainder] ACTcpClient? client = null)
    {
        var sessionId = client?.SessionId ?? Client?.SessionId;
        
        if (sessionId == null)
        {
            Reply("No target player specified");
            return;
        }
        
        await SaveReplayIdAsync(seconds, sessionId.Value);
    }

    [Command("replay_id")]
    public async Task SaveReplayIdAsync(int seconds, byte sessionId)
    {
        var archive = await _replayService.SaveCommandReplayAsync(seconds, sessionId);
        Reply($"Saved replay {archive}");
    }
}
