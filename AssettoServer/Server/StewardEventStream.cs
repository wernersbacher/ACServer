using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// Sends the server events of <see cref="StewardEventQueue"/> to ACPitwall (POST /events, docs/acpitwall-bridge.md) in
/// batches: it waits for an event, collects for <see cref="BatchDelay"/> and sends up to <see cref="MaxBatch"/> events and
/// at most <see cref="MaxBatchBytes"/> at once. A batch that fails (network, 5xx) is sent again after a growing pause
/// (0.5 s doubling up to 10 s) while new events keep queueing (the queue drops the oldest when full and counts them). A
/// protocol mismatch (409) or a refusal (401, 404, 405) stops the events for the run; a batch ACPitwall cannot read (400)
/// is dropped, a batch too large for it (413) is split and sent again. Every event lost on the way (queue full, a batch
/// dropped, an event that cannot be written) is counted in "dropped" of the next batch that goes out. Nothing unexpected
/// ends the sender (it would stop the host), and the game loop never waits for it.
/// </summary>
internal sealed class StewardEventStream : BackgroundService
{
    internal const int MaxBatch = 64;
    /// <summary>The largest body of one POST /events, well below ACPitwall's limit (about 1.3 MB).</summary>
    internal const int MaxBatchBytes = 512 * 1024;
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
        // the JSON of the events taken from the queue and not yet delivered, oldest first
        var pending = new List<byte[]>();
        // the events lost since the last batch ACPitwall took
        var dropped = 0;
        // events per batch: halved after a 413, doubled back after a delivered batch
        var limit = MaxBatch;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (pending.Count == 0)
                {
                    await _queue.WaitAsync(stoppingToken);
                    if (_queue.Count < MaxBatch)
                        await _delay(BatchDelay, stoppingToken);
                    var (events, queueDropped) = _queue.Take(MaxBatch);
                    dropped += queueDropped;
                    foreach (var evt in events)
                    {
                        if (StewardAdjudicationBridge.EncodeEvent(evt) is { } json && json.Length + StewardAdjudicationBridge.EventsEnvelopeBytes <= MaxBatchBytes)
                            pending.Add(json);
                        else
                            dropped++;
                    }

                    if (pending.Count == 0 && dropped == 0)
                        continue;
                }

                var count = BatchSize(pending, limit);
                var batch = pending.GetRange(0, count);
                var status = await _bridge.PostEncodedEventsAsync(batch, dropped, stoppingToken);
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
                    case StewardPollStatus.TooLarge when count > 1:
                        // the same events again in smaller batches
                        limit = Math.Max(1, count / 2);
                        Log.Debug("ACPitwall found {Count} server events too large (HTTP 413); sending at most {Limit} at once", count, limit);
                        continue;
                    case StewardPollStatus.TooLarge or StewardPollStatus.Rejected when count > 0:
                        Log.Warning("ACPitwall could not take {Count} server events (HTTP {Status}); they are dropped", count, status.HttpStatus);
                        pending.RemoveRange(0, count);
                        dropped += count;
                        retryDelay = StewardCommandChannel.MinRetryDelay;
                        continue;
                    case StewardPollStatus.TooLarge or StewardPollStatus.Rejected:
                        // a body with only the dropped count that ACPitwall cannot take: the count is lost
                        Log.Warning("ACPitwall could not take the count of {Dropped} dropped server events (HTTP {Status})", dropped, status.HttpStatus);
                        dropped = 0;
                        continue;
                    case StewardPollStatus.Failed:
                        // the same batch again after a pause; meanwhile the queue keeps (and bounds) what comes
                        await _delay(retryDelay, stoppingToken);
                        retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, StewardCommandChannel.MaxRetryDelay.Ticks));
                        continue;
                }

                if (dropped > 0)
                    Log.Warning("{Dropped} server events for ACPitwall were dropped (queue full or not deliverable)", dropped);
                pending.RemoveRange(0, count);
                dropped = 0;
                retryDelay = StewardCommandChannel.MinRetryDelay;
                limit = Math.Min(MaxBatch, limit * 2);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // never let the sender die (an exception here would stop the host): drop what waits, count it, go on
                Log.Error(ex, "Sending the server events to ACPitwall failed unexpectedly; {Count} waiting events are dropped", pending.Count);
                dropped += pending.Count;
                pending.Clear();
                try
                {
                    await _delay(retryDelay, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // the pause itself failed: go on without it
                }
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, StewardCommandChannel.MaxRetryDelay.Ticks));
            }
        }
    }

    /// <summary>How many of the waiting events go into the next batch: at most limit and <see cref="MaxBatchBytes"/>, at least one.</summary>
    internal static int BatchSize(IReadOnlyList<byte[]> pending, int limit)
    {
        var bytes = StewardAdjudicationBridge.EventsEnvelopeBytes;
        var count = 0;
        while (count < pending.Count && count < limit)
        {
            var next = bytes + pending[count].Length + (count > 0 ? 1 : 0);
            if (count > 0 && next > MaxBatchBytes)
                break;
            bytes = next;
            count++;
        }

        return count;
    }
}
