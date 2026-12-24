using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// The command channel of the ACPitwall bridge (docs/acpitwall-bridge.md): polls ACPitwall for commands, runs them one by
/// one and hands the results in with the next poll. Runs only while the bridge is enabled. A protocol mismatch (409)
/// stops the channel for the run. Network errors and HTTP refusals are retried with a growing pause.
/// Every poll also negotiates the server events: it names the kinds this build reports and those it reports now, and an
/// answer naming "events" sets the kinds ACPitwall wants (<see cref="StewardEventQueue.SetWanted"/>).
/// </summary>
internal sealed class StewardCommandChannel : BackgroundService
{
    internal static readonly TimeSpan MinRetryDelay = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly StewardAdjudicationBridge _bridge;
    private readonly StewardCommandExecutor _executor;
    private readonly StewardEventQueue _events;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public StewardCommandChannel(StewardAdjudicationBridge bridge, IStewardCommandTarget target, StewardEventQueue events)
        : this(bridge, new StewardCommandExecutor(target), Task.Delay, events)
    {
    }

    internal StewardCommandChannel(StewardAdjudicationBridge bridge, StewardCommandExecutor executor, Func<TimeSpan, CancellationToken, Task> delay,
        StewardEventQueue? events = null)
    {
        _bridge = bridge;
        _executor = executor;
        _delay = delay;
        _events = events ?? new StewardEventQueue();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        _bridge.IsEnabled ? RunAsync(stoppingToken) : Task.CompletedTask;

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var results = new List<StewardCommandResult>();
        var retryDelay = MinRetryDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var appMessages = _executor.AppMessages;
                var replays = _executor.Replays;
                // once the events are stopped for the run (ACPitwall refused them) this build reports no kinds, so
                // ACPitwall does not ask for them again (it answers at once while the kinds differ)
                IReadOnlyList<string> eventKinds = _events.Stopped ? [] : _events.Offered(StewardEventKinds.Reported(appMessages, replays));
                var poll = await _bridge.PollCommandsAsync(results, StewardCommandTypes.Offered(appMessages, replays), stoppingToken,
                    eventKinds, _events.Wanted);
                switch (poll.Status)
                {
                    case StewardPollStatus.Disabled:
                        return;
                    case StewardPollStatus.ProtocolMismatch:
                        Log.Error("ACPitwall refused the command channel: Steward bridge protocol {Protocol} does not match ACPitwall (HTTP 409). Live commands are off for this run; update AssettoServer or ACPitwall so their protocols match",
                            StewardAdjudicationBridge.Protocol);
                        return;
                    case StewardPollStatus.Failed:
                        if (poll.HttpStatus != 0)
                            Log.Debug("ACPitwall command poll failed (HTTP {Status}); retrying in {Delay}", poll.HttpStatus, retryDelay);
                        // the results are handed in again with the next poll; ACPitwall ignores those it already has
                        await _delay(retryDelay, stoppingToken);
                        retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
                        continue;
                }

                retryDelay = MinRetryDelay;
                if (poll.Events != null)
                {
                    _events.SetWanted(poll.Events);
                    Log.Debug("ACPitwall asks for the server events {Events}", string.Join(", ", _events.Wanted));
                }

                var next = new List<StewardCommandResult>(poll.Commands.Length);
                foreach (var command in poll.Commands)
                    next.Add(await _executor.ExecuteAsync(command));
                results = next;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // never let the channel die (an exception here would stop the host): poll again after a pause; a command
                // ACPitwall sends again gets the result the executor remembers
                Log.Error(ex, "ACPitwall command channel failed unexpectedly");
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
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }
    }
}
