using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;
using Serilog;

namespace AssettoServer.Server;

/// <summary>
/// The bridge to ACPitwall (docs/acpitwall-bridge.md). AssettoServer opens every connection: POST /finish at the end of a
/// session, the command channel POST /commands (long poll), the server events POST /events and the car states POST /positions,
/// all on ACPitwall's loopback listener and authenticated with the per-run token. AssettoServer listens on nothing for it.
/// </summary>
public sealed class StewardAdjudicationBridge : IDisposable
{
    /// <summary>
    /// Version of the bridge protocol this build speaks (POST /finish and the command channel POST /commands); ACPitwall
    /// passes its own in ACPITWALL_STEWARD_PROTOCOL.
    /// </summary>
    internal const string Protocol = "2";
    internal const string ProtocolHeader = "X-ACPitwall-Steward-Protocol";

    /// <summary>How long a poll of the command channel may take: ACPitwall holds it open up to 20 s, plus the network.</summary>
    internal static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan FinishBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan[] FinishRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];
    /// <summary>How long a POST /events may take (ACPitwall answers at once).</summary>
    internal static readonly TimeSpan EventsTimeout = TimeSpan.FromSeconds(10);
    /// <summary>How long a POST /positions may take: the next batch waits for it and is worth more.</summary>
    internal static readonly TimeSpan PositionsTimeout = TimeSpan.FromSeconds(2);

    private readonly Uri? _endpoint;
    private readonly Uri? _commands;
    private readonly Uri? _events;
    private readonly Uri? _positions;
    private readonly string? _token;
    private readonly HttpClient? _http;

    internal bool IsEnabled => _endpoint != null;

    internal StewardAdjudicationBridge(string? endpoint, string? token, string? protocol, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrEmpty(endpoint) && string.IsNullOrEmpty(token))
            return;

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(address.Host, out var ip) || !IPAddress.IsLoopback(ip) ||
            address.UserInfo.Length != 0 || address.Fragment.Length != 0 || string.IsNullOrWhiteSpace(token))
        {
            throw new ConfigurationException("ACPITWALL_STEWARD_URL must be an HTTP loopback address and ACPITWALL_STEWARD_TOKEN must be set.");
        }

        if (protocol != Protocol)
        {
            throw new ConfigurationException(
                $"ACPitwall Steward bridge protocol mismatch: ACPITWALL_STEWARD_PROTOCOL is \"{protocol ?? "(not set)"}\", this AssettoServer build supports {Protocol}. Use an AssettoServer version that matches ACPitwall.");
        }

        _endpoint = address;
        // the command channel lives next to /finish on ACPitwall's listener
        _commands = new Uri(address, "commands");
        _events = new Uri(address, "events");
        _positions = new Uri(address, "positions");
        _token = token;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            // per request: FinishTimeout, PollTimeout
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    internal static StewardAdjudicationBridge FromEnvironment() => new(
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_URL"),
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_TOKEN"),
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_PROTOCOL"));

    internal async Task<StewardDecisions?> FinalizeAsync(int session, SessionType type, int lapEvents, CancellationToken stoppingToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (_http == null)
            return null;

        var finalization = new StewardFinalizationRequest(session, type.ToString().ToLowerInvariant(), lapEvents);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(FinishBudget);

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                budget.Token.ThrowIfCancellationRequested();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
                    {
                        Content = JsonContent.Create(finalization)
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                    request.Headers.Add(ProtocolHeader, Protocol);

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    timeout.CancelAfter(FinishTimeout);
                    using var response = await _http.SendAsync(request, timeout.Token);
                    if (response.StatusCode == HttpStatusCode.Conflict)
                    {
                        Log.Error("ACPitwall refused stewardship finalization for session {Session}: Steward bridge protocol {Protocol} does not match ACPitwall (HTTP 409). Results are published without Steward decisions; update AssettoServer or ACPitwall so their protocols match", session, Protocol);
                        return null;
                    }

                    if (response.IsSuccessStatusCode)
                    {
                        if (await response.Content.ReadFromJsonAsync<StewardDecisions>(timeout.Token) is { } decisions)
                            return decisions;
                        Log.Debug("ACPitwall returned no stewardship decisions for session {Session}", session);
                    }
                    else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                             or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    {
                        Log.Debug("ACPitwall stewardship finalization for session {Session} received HTTP {Status}", session, (int)response.StatusCode);
                    }
                    else
                    {
                        Log.Warning("ACPitwall declined stewardship finalization for session {Session}: HTTP {Status}", session, (int)response.StatusCode);
                        return null;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                           ex is OperationCanceledException && !budget.IsCancellationRequested)
                {
                    Log.Debug("ACPitwall stewardship finalization failed for session {Session}: {Error}", session, ex.GetType().Name);
                }

                if (attempt == FinishRetryDelays.Length)
                    break;

                await (delay ?? Task.Delay)(FinishRetryDelays[attempt], budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            if (stoppingToken.IsCancellationRequested)
                return null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ACPitwall stewardship finalization failed unexpectedly for session {Session}", session);
            return null;
        }

        Log.Warning("ACPitwall stewardship finalization for session {Session} did not succeed within the retry budget", session);
        return null;
    }

    /// <summary>
    /// One poll of the command channel: hands ACPitwall the results of the commands executed since the last poll and
    /// returns the commands it queued meanwhile. ACPitwall holds the request open until it has a command or its wait ends.
    /// </summary>
    /// <param name="eventCapabilities">The server event kinds this build reports.</param>
    /// <param name="events">The server event kinds it reports now (the last "events" ACPitwall named).</param>
    internal async Task<StewardPoll> PollCommandsAsync(IReadOnlyList<StewardCommandResult> results, IReadOnlyList<string> capabilities,
        CancellationToken stoppingToken, IReadOnlyList<string>? eventCapabilities = null, IReadOnlyList<string>? events = null)
    {
        if (_http == null)
            return new StewardPoll(StewardPollStatus.Disabled, []);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _commands)
            {
                Content = JsonContent.Create(new StewardPollRequest(results, capabilities, eventCapabilities ?? StewardEventKinds.All, events ?? []),
                    options: StewardCommandJson.Options)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Add(ProtocolHeader, Protocol);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(PollTimeout);
            using var response = await _http.SendAsync(request, timeout.Token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NoContent:
                    return new StewardPoll(StewardPollStatus.Ok, []);
                case HttpStatusCode.Conflict:
                    return new StewardPoll(StewardPollStatus.ProtocolMismatch, [], (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
                return new StewardPoll(StewardPollStatus.Failed, [], (int)response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<StewardPollResponse>(StewardCommandJson.Options, timeout.Token);
            return new StewardPoll(StewardPollStatus.Ok, body?.Commands?.OfType<StewardCommand>().ToArray() ?? [],
                Events: body?.Events);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return new StewardPoll(StewardPollStatus.Disabled, []);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            Log.Debug("ACPitwall command channel poll failed: {Error}", ex.GetType().Name);
            return new StewardPoll(StewardPollStatus.Failed, []);
        }
        catch (Exception ex)
        {
            // never let anything unexpected end the channel (and with it the host): poll again after a pause
            Log.Warning(ex, "ACPitwall command channel poll failed unexpectedly");
            return new StewardPoll(StewardPollStatus.Failed, []);
        }
    }

    /// <summary>
    /// Hands a batch of server events to ACPitwall (POST /events). dropped is the number of events the queue dropped since
    /// the last batch went out.
    /// </summary>
    internal Task<StewardEventsStatus> PostEventsAsync(IReadOnlyList<StewardEvent> events, int dropped, CancellationToken stoppingToken)
    {
        var encoded = new byte[events.Count][];
        for (var i = 0; i < events.Count; i++)
        {
            if (EncodeEvent(events[i]) is not { } bytes)
                return Task.FromResult(new StewardEventsStatus(StewardPollStatus.Rejected));
            encoded[i] = bytes;
        }

        return PostEncodedEventsAsync(encoded, dropped, stoppingToken);
    }

    /// <summary>The JSON of one event, null if it cannot be written (nothing of it goes out).</summary>
    internal static byte[]? EncodeEvent(StewardEvent evt)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(evt.Sanitized(), StewardCommandJson.Options);
        }
        catch (Exception ex)
        {
            Log.Warning("A server event for ACPitwall ({Kind}, car {CarId}) cannot be written as JSON and is dropped: {Error}", evt.Kind, evt.CarId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The body of POST /events from the JSON of the events.</summary>
    internal static byte[] EventsBody(IReadOnlyList<byte[]> events, int dropped)
    {
        var size = 32;
        foreach (var e in events)
            size += e.Length + 1;
        var body = new System.IO.MemoryStream(size);
        body.Write("{\"events\":["u8);
        for (var i = 0; i < events.Count; i++)
        {
            if (i > 0)
                body.WriteByte((byte)',');
            body.Write(events[i]);
        }
        body.Write("],\"dropped\":"u8);
        body.Write(System.Text.Encoding.ASCII.GetBytes(dropped.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        body.WriteByte((byte)'}');
        return body.ToArray();
    }

    /// <summary>The size of the body of POST /events without the events: the envelope and the dropped count.</summary>
    internal const int EventsEnvelopeBytes = 40;

    /// <summary>Like <see cref="PostEventsAsync"/> with the events already written as JSON (<see cref="EncodeEvent"/>).</summary>
    internal Task<StewardEventsStatus> PostEncodedEventsAsync(IReadOnlyList<byte[]> events, int dropped, CancellationToken stoppingToken) =>
        PostAsync(_events, EventsBody(events, dropped), new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" }, EventsTimeout, "server events", stoppingToken);

    /// <summary>Hands a batch of car states (<see cref="StewardCarStateBatch"/>) to ACPitwall (POST /positions).</summary>
    internal Task<StewardEventsStatus> PostPositionsAsync(byte[] batch, CancellationToken stoppingToken) =>
        PostAsync(_positions, batch, new MediaTypeHeaderValue("application/octet-stream"), PositionsTimeout, "car states", stoppingToken);

    private async Task<StewardEventsStatus> PostAsync(Uri? address, byte[] body, MediaTypeHeaderValue contentType, TimeSpan limit, string what,
        CancellationToken stoppingToken)
    {
        if (_http == null)
            return new StewardEventsStatus(StewardPollStatus.Disabled);

        try
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = contentType;
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = content
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Add(ProtocolHeader, Protocol);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(limit);
            using var response = await _http.SendAsync(request, timeout.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.Conflict => new StewardEventsStatus(StewardPollStatus.ProtocolMismatch, (int)response.StatusCode),
                // a batch ACPitwall cannot read would fail again: dropped, not retried
                HttpStatusCode.BadRequest => new StewardEventsStatus(StewardPollStatus.Rejected, (int)response.StatusCode),
                // too large for ACPitwall: sent again in smaller batches
                HttpStatusCode.RequestEntityTooLarge => new StewardEventsStatus(StewardPollStatus.TooLarge, (int)response.StatusCode),
                _ when response.IsSuccessStatusCode => new StewardEventsStatus(StewardPollStatus.Ok, (int)response.StatusCode),
                _ => new StewardEventsStatus(StewardPollStatus.Failed, (int)response.StatusCode)
            };
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return new StewardEventsStatus(StewardPollStatus.Disabled);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or NotSupportedException)
        {
            Log.Debug("Sending the {What} to ACPitwall failed: {Error}", what, ex.GetType().Name);
            return new StewardEventsStatus(StewardPollStatus.Failed);
        }
        catch (Exception ex)
        {
            // never let anything unexpected end the sender (and with it the host): try again after a pause
            Log.Warning(ex, "Sending the {What} to ACPitwall failed unexpectedly", what);
            return new StewardEventsStatus(StewardPollStatus.Failed);
        }
    }

    public void Dispose() => _http?.Dispose();

    private sealed record StewardFinalizationRequest(int Session, string Type, int LapEvents);

    private sealed record StewardPollRequest(IReadOnlyList<StewardCommandResult> Results, IReadOnlyList<string> Capabilities,
        IReadOnlyList<string> EventCapabilities, IReadOnlyList<string> Events);

    private sealed record StewardPollResponse(StewardCommand?[]? Commands, string[]? Events);
}

internal sealed record StewardDecisions(StewardPenalty[]? Penalties, StewardLapDecision[]? Laps);

internal enum StewardPollStatus
{
    /// <summary>The bridge is off or the server is stopping.</summary>
    Disabled,
    Ok,
    /// <summary>The network or ACPitwall failed: poll again after a pause.</summary>
    Failed,
    /// <summary>ACPitwall speaks another protocol (HTTP 409): the channel stops.</summary>
    ProtocolMismatch,
    /// <summary>ACPitwall could not read a batch of events (HTTP 400), or it could not be written: the batch is dropped, not retried.</summary>
    Rejected,
    /// <summary>The batch of events was too large for ACPitwall (HTTP 413): it is split and sent again.</summary>
    TooLarge
}

internal sealed record StewardEventsStatus(StewardPollStatus Status, int HttpStatus = 0);

/// <param name="Events">
/// The server event kinds ACPitwall asks for (POST /events): AssettoServer sends only the kinds named here. Null when the
/// answer named none (204, or an ACPitwall without events): the kinds stay as they are.
/// </param>
internal sealed record StewardPoll(StewardPollStatus Status, StewardCommand[] Commands, int HttpStatus = 0, string[]? Events = null);
