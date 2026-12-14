using AssettoServer.Commands;
using AssettoServer.Commands.Attributes;
using AssettoServer.Network.Tcp;
using Qmmands;

namespace ReplayPlugin;

[RequireAdmin]
public class ReplayCommandModule : ACModuleBase
{
    /// <summary>The default of <see cref="ReplayConfiguration.DefaultSaveSeconds"/>.</summary>
    public const int DefaultReplaySeconds = 30;

    private readonly ReplayService _replayService;
    private readonly ReplayConfiguration _configuration;

    public ReplayCommandModule(ReplayService replayService, ReplayConfiguration configuration)
    {
        _replayService = replayService;
        _configuration = configuration;
    }

    [Command("replay")]
    public Task SaveReplayAsync() => SaveReplayAsync(_configuration.DefaultSaveSeconds);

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
