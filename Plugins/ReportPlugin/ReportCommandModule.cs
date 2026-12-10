using AssettoServer.Commands;
using AssettoServer.Commands.Attributes;
using Qmmands;

namespace ReportPlugin;

public class ReportCommandModule : ACModuleBase
{
    private readonly ReportPlugin _plugin;

    public ReportCommandModule(ReportPlugin plugin)
    {
        _plugin = plugin;
    }

    [Command("report"), RequireConnectedPlayer]
    public async Task Report([Remainder] string reason)
    {
        var report = _plugin.GetLastReplay(Client!);

        if (report == null)
        {
            Reply("No replay submitted! Press Ctrl+Shift+S to send a replay (CSP 0.1.76+ required)");
        }
        else if (report.Submitted)
        {
            Reply("You have already submitted your last replay.");
        }
        else
        {
            if (!await _plugin.SubmitReport(Client!, report, reason))
            {
                Reply("Your last replay has expired. Press Ctrl+Shift+S to send a new replay.");
                return;
            }

            Reply("Your report has been submitted.");
            report.Submitted = true;
        }
    }
}
