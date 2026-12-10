using System.Net;
using System.Net.Http;
using System.Text.Json;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Shared.Model;

namespace AssettoServer.Tests;

public class StewardAdjudicationBridgeTests
{
    [Test]
    public async Task SendsSessionAndLapFenceAndReceivesStewardDecisions()
    {
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finalize", "test-token", "2",
            new CallbackHandler(async request =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(request.Headers.Authorization?.ToString(), Is.EqualTo("Bearer test-token"));
                Assert.That(request.Headers.GetValues("X-ACPitwall-Steward-Protocol").Single(), Is.EqualTo("2"));
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.That(body.RootElement.GetProperty("session").GetInt32(), Is.EqualTo(4));
                Assert.That(body.RootElement.GetProperty("type").GetString(), Is.EqualTo("race"));
                Assert.That(body.RootElement.GetProperty("lapEvents").GetInt32(), Is.EqualTo(6));

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"penalties":[{"id":"7e797af0-7617-4e16-9e45-35f920c5a021","guid":"42","carModel":"abarth500","milliseconds":5000,"disqualified":false,"reason":"Track limits"}],
                         "laps":[{"guid":"42","carModel":"abarth500","lapTimeMilliseconds":90000,"cuts":2}]}
                        """)
                };
            }));

        var decisions = await bridge.FinalizeAsync(4, SessionType.Race, 6, CancellationToken.None);
        Assert.That(decisions?.Penalties?.Single().Milliseconds, Is.EqualTo(5000));
        Assert.That(decisions?.Laps?.Single().LapTimeMilliseconds, Is.EqualTo(90000));
    }

    [Test]
    public async Task RefusedFinalizationAllowsTheLegacyResultPath()
    {
        var requests = 0;
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finalize", "test-token", "2",
            new CallbackHandler(_ =>
            {
                requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
            }));

        Assert.That(await bridge.FinalizeAsync(4, SessionType.Race, 6, CancellationToken.None, (_, _) => Task.CompletedTask), Is.Null);
        Assert.That(requests, Is.EqualTo(1));
    }

    [Test]
    public async Task RetriesTheSameFinalizationAfterACPitwallRestarts()
    {
        var requests = new List<string>();
        var delays = new List<TimeSpan>();
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finish", "test-token", "2",
            new CallbackHandler(async request =>
            {
                requests.Add(await request.Content!.ReadAsStringAsync());
                return requests.Count switch
                {
                    1 => throw new HttpRequestException("connection refused"),
                    2 => new HttpResponseMessage(HttpStatusCode.NotFound),
                    3 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    _ => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"laps":[{"guid":"42","carModel":"abarth500","lapTimeMilliseconds":90000,"cuts":2}]}""")
                    }
                };
            }));

        var decisions = await bridge.FinalizeAsync(4, SessionType.Race, 6, CancellationToken.None,
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

        Assert.That(decisions?.Laps?.Single().LapTimeMilliseconds, Is.EqualTo(90_000));
        Assert.That(requests, Is.EqualTo(Enumerable.Repeat("""{"session":4,"type":"race","lapEvents":6}""", 4)));
        Assert.That(delays.Select(delay => delay.TotalSeconds), Is.EqualTo(new[] { 1, 2, 4 }));
    }

    [TestCase(false, 6)]
    [TestCase(true, 1)]
    public async Task FallsBackWhenRetriesAreExhaustedOrTheServerStops(bool cancel, int expectedRequests)
    {
        var requests = 0;
        using var stop = new CancellationTokenSource();
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finish", "test-token", "2",
            new CallbackHandler(_ =>
            {
                requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }));

        var decisions = await bridge.FinalizeAsync(4, SessionType.Race, 6, stop.Token, (_, token) =>
        {
            if (cancel)
                stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

        Assert.That(decisions, Is.Null);
        Assert.That(requests, Is.EqualTo(expectedRequests));
    }

    [TestCase("http://192.0.2.1:8082/finalize", "test-token")]
    [TestCase("http://127.0.0.1:8082/finalize", null)]
    public void RequiresALocalAuthenticatedSteward(string endpoint, string? token)
    {
        Assert.That(() => new StewardAdjudicationBridge(endpoint, token, "2"), Throws.TypeOf<ConfigurationException>());
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("1")]
    [TestCase("3")]
    public void RefusesToStartWithAnotherBridgeProtocol(string? protocol)
    {
        Assert.That(() => new StewardAdjudicationBridge("http://127.0.0.1:8082/finalize", "test-token", protocol),
            Throws.TypeOf<ConfigurationException>().With.Message.Contains("ACPITWALL_STEWARD_PROTOCOL"));
    }

    [Test]
    public void StaysDisabledWithoutStewardRegardlessOfProtocol()
    {
        using var bridge = new StewardAdjudicationBridge(null, null, "1");
        Assert.That(bridge.IsEnabled, Is.False);
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
