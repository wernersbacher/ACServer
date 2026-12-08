using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Sends the server events of <see cref="StewardEventQueue"/> to ACPitwall (POST /events, docs/acpitwall-bridge.md) in
/// batches: it waits for an event, collects for <see cref="BatchDelay"/> and sends up to <see cref="MaxBatch"/> at once. A
/// batch that fails (network, 5xx) is sent again after a growing pause (0.5 s doubling up to 10 s) while new events keep
/// queueing (the queue drops the oldest when full and counts them). A protocol mismatch (409) or a refusal (401, 404, 405)
/// stops the events for the run; a batch ACPitwall cannot read (400, 413) is dropped. The game loop never waits for it.
/// </summary>
internal sealed class StewardEventStream : BackgroundService
{
    internal const int MaxBatch = 64;
    internal static readonly TimeSpan BatchDelay = TimeSpan.FromMilliseconds(100);

    private readonly StewardAdjudicationBridge _bridge;
    private readonly StewardEventQueue _queue;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public StewardEventStream(StewardAdjudicationBridge bridge, StewardEventQueue queue)
        : this(bridge, queue, Task.Delay)
    {
    }

    internal StewardEventStream(StewardAdjudicationBridge bridge, StewardEventQueue queue, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _bridge = bridge;
        _queue = queue;
        _delay = delay;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        _bridge.IsEnabled ? RunAsync(stoppingToken) : Task.CompletedTask;

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var retryDelay = StewardCommandChannel.MinRetryDelay;
        StewardEvent[]? batch = null;
        var dropped = 0;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (batch == null)
                {
                    await _queue.WaitAsync(stoppingToken);
                    if (_queue.Count < MaxBatch)
                        await _delay(BatchDelay, stoppingToken);
                    (batch, dropped) = _queue.Take(MaxBatch);
                    if (batch.Length == 0 && dropped == 0)
                    {
                        batch = null;
                        continue;
                    }
                }

                var status = await _bridge.PostEventsAsync(batch, dropped, stoppingToken);
                switch (status.Status)
                {
                    case StewardPollStatus.Disabled:
                        return;
                    case StewardPollStatus.ProtocolMismatch:
                        Log.Error("ACPitwall refused the server events: Steward bridge protocol {Protocol} does not match ACPitwall (HTTP 409). Server events are off for this run",
                            StewardAdjudicationBridge.Protocol);
                        _queue.Stop();
                        return;
                    case StewardPollStatus.Refused:
                        Log.Error("ACPitwall refused the server events (HTTP {Status}). Server events are off for this run", status.HttpStatus);
                        _queue.Stop();
                        return;
                    case StewardPollStatus.Rejected:
                        Log.Warning("ACPitwall could not read {Count} server events (HTTP {Status}); they are dropped", batch.Length, status.HttpStatus);
                        break;
                    case StewardPollStatus.Failed:
                        // the same batch again after a pause; meanwhile the queue keeps (and bounds) what comes
                        await _delay(retryDelay, stoppingToken);
                        retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, StewardCommandChannel.MaxRetryDelay.Ticks));
                        continue;
                }

                if (dropped > 0)
                    Log.Warning("{Dropped} server events for ACPitwall were dropped (queue full)", dropped);
                retryDelay = StewardCommandChannel.MinRetryDelay;
                batch = null;
                dropped = 0;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
