using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AssettoServer.Server;

/// <summary>Turns failed requests to the Kunos lobby into one readable log line. Stack traces are only logged at debug level.</summary>
internal static class LobbyFailures
{
    private const int MaxReasonLength = 200;

    /// <summary>The short reason of a failed lobby request, always a single line.</summary>
    public static string Describe(Exception exception)
    {
        for (var ex = exception; ex != null; ex = ex.InnerException)
        {
            // HttpClient reports its own timeout as a canceled task
            if (ex is OperationCanceledException or TimeoutException)
                return "the request timed out";

            if (ex is HttpRequestException { StatusCode: { } status })
                return $"HTTP status {(int)status} ({status})";
        }

        var reason = string.Join(' ', exception.GetBaseException().Message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (reason.Length == 0)
            return exception.GetBaseException().GetType().Name;

        return reason.Length > MaxReasonLength ? reason[..MaxReasonLength] + "..." : reason;
    }

    /// <summary>True if the request got no usable answer (connection, HTTP status, timeout), false for a shutdown.</summary>
    public static bool IsUnreachable(Exception exception, CancellationToken stoppingToken)
        => !stoppingToken.IsCancellationRequested && exception is (HttpRequestException or OperationCanceledException);

    /// <summary>Gets the answer of a lobby server. One that takes longer than the timeout is canceled, which counts as unreachable.</summary>
    public static async Task<string> GetBodyAsync(HttpClient client, string url, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);

        using var response = await client.GetAsync(url, cts.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cts.Token);
    }

    /// <summary>Runs a request on the first lobby server and, if that one is unreachable, on the second.</summary>
    public static async Task WithFallbackAsync(Func<string, CancellationToken, Task> request, string firstUrl, string secondUrl,
        TimeSpan delay, ILogger logger, CancellationToken token)
    {
        try
        {
            await request(firstUrl, token);
        }
        catch (Exception ex) when (IsUnreachable(ex, token))
        {
            logger.Warning("First lobby server not reachable: {Reason}. Trying second server in {Delay} seconds...", Describe(ex), (int)delay.TotalSeconds);
            logger.Debug(ex, "Details of the failed lobby request");
            await Task.Delay(delay, token);
            await request(secondUrl, token);
        }
    }
}

/// <summary>Counts lobby updates that failed in a row, so that only a lasting problem is logged as an error.</summary>
internal class LobbyUpdateMonitor(ILogger logger)
{
    public const int ErrorThreshold = 3;

    private int _failures;

    public void Failed(Exception exception)
    {
        _failures++;
        var reason = LobbyFailures.Describe(exception);

        if (_failures >= ErrorThreshold)
            logger.Error("Lobby update failed {Failures} times in a row: {Reason}. The server keeps running, but may be missing from the public server list", _failures, reason);
        else
            logger.Warning("Lobby update failed ({Failures} in a row): {Reason}. Trying again in a minute", _failures, reason);

        logger.Debug(exception, "Details of the failed lobby update");
    }

    public void Succeeded()
    {
        if (_failures > 0)
            logger.Information("Lobby is reachable again after {Failures} failed updates", _failures);

        _failures = 0;
    }
}
