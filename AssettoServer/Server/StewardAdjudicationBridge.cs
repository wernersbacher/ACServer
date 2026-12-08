using System;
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

public sealed class StewardAdjudicationBridge : IDisposable
{
    /// <summary>Version of the /finish protocol this build speaks; ACPitwall passes its own in ACPITWALL_STEWARD_PROTOCOL.</summary>
    internal const string Protocol = "1";
    internal const string ProtocolHeader = "X-ACPitwall-Steward-Protocol";

    private readonly Uri? _endpoint;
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
        _token = token;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    internal static StewardAdjudicationBridge FromEnvironment() => new(
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_URL"),
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_TOKEN"),
        Environment.GetEnvironmentVariable("ACPITWALL_STEWARD_PROTOCOL"));

    internal async Task<StewardDecisions?> FinalizeAsync(int session, SessionType type, int lapEvents, CancellationToken stoppingToken)
    {
        if (_http == null)
            return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(new StewardFinalizationRequest(session, type.ToString().ToLowerInvariant(), lapEvents))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Add(ProtocolHeader, Protocol);

            using var response = await _http.SendAsync(request, stoppingToken);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                Log.Error("ACPitwall refused stewardship finalization for session {Session}: Steward bridge protocol {Protocol} does not match ACPitwall (HTTP 409). Results are published without Steward decisions; update AssettoServer or ACPitwall so their protocols match", session, Protocol);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("ACPitwall declined stewardship finalization for session {Session}: HTTP {Status}", session, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<StewardDecisions>(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            Log.Warning("ACPitwall stewardship finalization failed for session {Session}: {Error}", session, ex.GetType().Name);
            return null;
        }
    }

    public void Dispose() => _http?.Dispose();

    private sealed record StewardFinalizationRequest(int Session, string Type, int LapEvents);
}

internal sealed record StewardDecisions(StewardPenalty[]? Penalties, StewardLapDecision[]? Laps);
