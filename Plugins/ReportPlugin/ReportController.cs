using System.Net;
using AssettoServer.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ReportPlugin;

[ApiController]
public class ReportController : ControllerBase
{
    private readonly ReportPlugin _plugin;
    private readonly EntryCarManager _entryCarManager;

    public ReportController(ReportPlugin plugin, EntryCarManager entryCarManager)
    {
        _plugin = plugin;
        _entryCarManager = entryCarManager;
    }

    [HttpPost("/report")]
    public async Task<ActionResult> PostReport(Guid key, [FromHeader(Name = "X-Car-Index")] int sessionId)
    {
        var reporterClient = _entryCarManager.EntryCars[sessionId].Client ?? throw new InvalidOperationException("Client not connected");
        var lastReport = _plugin.GetLastReplay(reporterClient);

        if (_plugin.Key != key
            || !(IPAddress.IsLoopback(Request.HttpContext.Connection.RemoteIpAddress!) || Equals((reporterClient.TcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address, Request.HttpContext.Connection.RemoteIpAddress)))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (lastReport?.AuditLog.Timestamp > DateTime.UtcNow - TimeSpan.FromSeconds(30))
        {
            reporterClient.SendChatMessage("Please wait a moment before submitting another replay.");
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }
        
        var report = await _plugin.StoreReplayAsync(Request.Body, DateTime.UtcNow, HttpContext.RequestAborted);
        _plugin.SetLastReplay(reporterClient, report);

        reporterClient.Logger.Information("Replay received from {ClientName} ({SessionId}), ID: {Id}", reporterClient.Name, reporterClient.SessionId, report.Guid);
        reporterClient.SendChatMessage("Replay received.\nUse /report <reason> to submit this replay to moderators.");
        
        return Ok();
    }
}
