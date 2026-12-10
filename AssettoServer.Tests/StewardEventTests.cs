using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AssettoServer.Server;

namespace AssettoServer.Tests;

public class StewardEventQueueTests
{
    private static StewardEvent Event(string kind, int carId = 1, long time = 1000) =>
        ServerStewardEventSource.Event(kind, carId, 76561198000000001, 2, 1, time, 1_733_670_000_000);

    [Test]
    public void QueuesOnlyTheKindsACPitwallAskedFor()
    {
        var queue = new StewardEventQueue();

        Assert.That(queue.Add(Event(StewardEventKinds.TyreCompound)), Is.False, "nothing is wanted before ACPitwall asks");

        queue.SetWanted(["tyre_compound", "no_such_kind", "car_reset"]);

        Assert.That(queue.Wanted, Is.EqualTo(new[] { "tyre_compound", "car_reset" }));
        Assert.That(queue.Add(Event(StewardEventKinds.TyreCompound)), Is.True);
        Assert.That(queue.Add(Event(StewardEventKinds.SectorSplit)), Is.False);
        Assert.That(queue.Count, Is.EqualTo(1));
    }

    [Test]
    public void DropsTheOldestWhenFullAndCountsThem()
    {
        var queue = new StewardEventQueue(capacity: 3);
        queue.SetWanted(StewardEventKinds.All);

        for (var i = 0; i < 5; i++)
            queue.Add(Event(StewardEventKinds.JumpStart, carId: i));

        var (events, dropped) = queue.Take(10);

        Assert.That(events.Select(e => e.CarId), Is.EqualTo(new[] { 2, 3, 4 }));
        Assert.That(dropped, Is.EqualTo(2));
        Assert.That(queue.Take(10).Dropped, Is.EqualTo(0), "the counter is handed over once");
    }

    [Test]
    public void TakesAtMostABatchOldestFirst()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);

        for (var i = 0; i < 5; i++)
            queue.Add(Event(StewardEventKinds.CarReset, carId: i));

        Assert.That(queue.Take(2).Events.Select(e => e.CarId), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(queue.Count, Is.EqualTo(3));
    }

    [Test]
    public void KindsNoLongerWantedLeaveTheQueue()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);
        queue.Add(Event(StewardEventKinds.TyreCompound));
        queue.Add(Event(StewardEventKinds.Collision));

        queue.SetWanted([StewardEventKinds.TyreCompound]);

        Assert.That(queue.Take(10).Events.Select(e => e.Kind), Is.EqualTo(new[] { "tyre_compound" }));
    }

    [Test]
    public async Task WaitCompletesWhenAnEventComes()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);

        var wait = queue.WaitAsync(CancellationToken.None);
        Assert.That(wait.IsCompleted, Is.False);

        queue.Add(Event(StewardEventKinds.MandatoryPit));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(queue.WaitAsync(CancellationToken.None).IsCompleted, Is.True, "an event is waiting");
    }

    [Test]
    public void StopForgetsEverything()
    {
        var queue = new StewardEventQueue(capacity: 1);
        queue.SetWanted(StewardEventKinds.All);
        queue.Add(Event(StewardEventKinds.JumpStart));
        queue.Add(Event(StewardEventKinds.JumpStart));

        queue.Stop();

        Assert.That(queue.Wanted, Is.Empty);
        Assert.That(queue.Add(Event(StewardEventKinds.JumpStart)), Is.False);
        var (events, dropped) = queue.Take(10);
        Assert.That(events, Is.Empty);
        Assert.That(dropped, Is.EqualTo(0));
    }

    [Test]
    public void AnEventIsJsonWithTheCommonFieldsAndOnlyItsPayload()
    {
        var evt = Event(StewardEventKinds.TyreCompound) with { Compound = "SM" };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(evt, StewardCommandJson.Options));
        var root = json.RootElement;

        Assert.That(root.GetProperty("kind").GetString(), Is.EqualTo("tyre_compound"));
        Assert.That(root.GetProperty("carId").GetInt32(), Is.EqualTo(1));
        Assert.That(root.GetProperty("guid").GetString(), Is.EqualTo("76561198000000001"));
        Assert.That(root.GetProperty("session").GetInt32(), Is.EqualTo(2));
        Assert.That(root.GetProperty("sessionIndex").GetInt32(), Is.EqualTo(1));
        Assert.That(root.GetProperty("serverTimeMs").GetInt64(), Is.EqualTo(1000));
        Assert.That(root.GetProperty("wallTimeMs").GetInt64(), Is.EqualTo(1_733_670_000_000));
        Assert.That(root.GetProperty("compound").GetString(), Is.EqualTo("SM"));
        Assert.That(root.TryGetProperty("mandatoryPit", out _), Is.False);
        Assert.That(root.TryGetProperty("x", out _), Is.False);

        var reset = Event(StewardEventKinds.CarReset).WithPosition(new System.Numerics.Vector3(1, 2, 3)) with { Reason = StewardEventReasons.Reset };
        using var resetJson = JsonDocument.Parse(JsonSerializer.Serialize(reset, StewardCommandJson.Options));
        Assert.That(resetJson.RootElement.GetProperty("reason").GetString(), Is.EqualTo("reset"));
        Assert.That(resetJson.RootElement.GetProperty("z").GetSingle(), Is.EqualTo(3));
    }

    [Test]
    public void ThePositionEventsCarryTheirPayload()
    {
        var crossing = Event(StewardEventKinds.DrsCrossing) with { Zone = 1, Detection = 0.25f, AheadCarId = 3, GapMs = 612.5 };
        using var crossingJson = JsonDocument.Parse(JsonSerializer.Serialize(crossing, StewardCommandJson.Options));
        var root = crossingJson.RootElement;
        Assert.That(root.GetProperty("zone").GetInt32(), Is.EqualTo(1));
        Assert.That(root.GetProperty("detection").GetSingle(), Is.EqualTo(0.25f));
        Assert.That(root.GetProperty("aheadCarId").GetInt32(), Is.EqualTo(3));
        Assert.That(root.GetProperty("gapMs").GetDouble(), Is.EqualTo(612.5));

        var alone = Event(StewardEventKinds.DrsCrossing) with { Zone = 0, Detection = 0.5f };
        using var aloneJson = JsonDocument.Parse(JsonSerializer.Serialize(alone, StewardCommandJson.Options));
        Assert.That(aloneJson.RootElement.TryGetProperty("gapMs", out _), Is.False, "no car ahead: no gap");

        var jump = Event(StewardEventKinds.Jump).WithPosition(new System.Numerics.Vector3(1, 2, 3)) with
            { ToX = 4, ToY = 5, ToZ = 6, SpeedKmh = 120, SpeedAfterKmh = 0, StepMs = 50, Landing = StewardPositionTracker.LandingPits };
        using var jumpJson = JsonDocument.Parse(JsonSerializer.Serialize(jump, StewardCommandJson.Options));
        Assert.That(jumpJson.RootElement.GetProperty("toZ").GetSingle(), Is.EqualTo(6));
        Assert.That(jumpJson.RootElement.GetProperty("landing").GetString(), Is.EqualTo("pits"));
        Assert.That(jumpJson.RootElement.GetProperty("stepMs").GetInt64(), Is.EqualTo(50));

        var wrongWay = Event(StewardEventKinds.WrongWay) with { DurationMs = 3000, SpeedKmh = 40, Spline = 0.4f };
        using var wrongWayJson = JsonDocument.Parse(JsonSerializer.Serialize(wrongWay, StewardCommandJson.Options));
        Assert.That(wrongWayJson.RootElement.GetProperty("durationMs").GetInt64(), Is.EqualTo(3000));
    }
}

public class StewardEventStreamTests
{
    private static StewardAdjudicationBridge Bridge(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(send));

    private static StewardEventQueue Queue(params string[] kinds)
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(kinds.Length == 0 ? StewardEventKinds.All : kinds);
        return queue;
    }

    private static StewardEvent Event(int carId, string kind = StewardEventKinds.TyreCompound) =>
        ServerStewardEventSource.Event(kind, carId, 76561198000000001, 1, 0, carId * 10, 0);

    private static async Task<(string[] Kinds, int[] Cars, int Dropped)> Read(HttpRequestMessage request)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        var events = body.RootElement.GetProperty("events").EnumerateArray().ToArray();
        return (events.Select(e => e.GetProperty("kind").GetString()!).ToArray(), events.Select(e => e.GetProperty("carId").GetInt32()).ToArray(),
            body.RootElement.GetProperty("dropped").GetInt32());
    }

    [Test]
    public async Task PostsEventsNextToFinishWithTokenAndProtocol()
    {
        using var bridge = Bridge(async request =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.RequestUri, Is.EqualTo(new Uri("http://127.0.0.1:8082/events")));
            Assert.That(request.Headers.Authorization?.ToString(), Is.EqualTo("Bearer test-token"));
            Assert.That(request.Headers.GetValues("X-ACPitwall-Steward-Protocol").Single(), Is.EqualTo("2"));
            var (kinds, cars, dropped) = await Read(request);
            Assert.That(kinds, Is.EqualTo(new[] { "tyre_compound" }));
            Assert.That(cars, Is.EqualTo(new[] { 3 }));
            Assert.That(dropped, Is.EqualTo(7));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var status = await bridge.PostEventsAsync([Event(3)], 7, CancellationToken.None);

        Assert.That(status.Status, Is.EqualTo(StewardPollStatus.Ok));
    }

    [TestCase(HttpStatusCode.OK, (int)StewardPollStatus.Ok)]
    [TestCase(HttpStatusCode.Conflict, (int)StewardPollStatus.ProtocolMismatch)]
    [TestCase(HttpStatusCode.Unauthorized, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.NotFound, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.MethodNotAllowed, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.BadRequest, (int)StewardPollStatus.Rejected)]
    [TestCase(HttpStatusCode.ServiceUnavailable, (int)StewardPollStatus.Failed)]
    public async Task MapsTheAnswerToEvents(HttpStatusCode code, int expected)
    {
        using var bridge = Bridge(_ => Task.FromResult(new HttpResponseMessage(code)));

        Assert.That((int)(await bridge.PostEventsAsync([Event(1)], 0, CancellationToken.None)).Status, Is.EqualTo(expected));
    }

    [Test]
    public async Task SendsWaitingEventsInOneBatch()
    {
        var batches = new List<int[]>();
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(async request =>
        {
            batches.Add((await Read(request)).Cars);
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var queue = Queue();
        for (var i = 0; i < 3; i++)
            queue.Add(Event(i));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(batches, Has.Count.EqualTo(1));
        Assert.That(batches[0], Is.EqualTo(new[] { 0, 1, 2 }));
    }

    [Test]
    public async Task BoundsABatch()
    {
        var batches = new List<int>();
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(async request =>
        {
            batches.Add((await Read(request)).Cars.Length);
            if (batches.Count == 2)
                stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var queue = Queue();
        for (var i = 0; i < StewardEventStream.MaxBatch + 5; i++)
            queue.Add(Event(i % 200));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(batches, Is.EqualTo(new[] { StewardEventStream.MaxBatch, 5 }));
    }

    [TestCase(HttpStatusCode.BadGateway)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.MethodNotAllowed)]
    public async Task RetriesAFailedBatchWithAGrowingPauseAndCountsWhatTheQueueDropped(HttpStatusCode failure)
    {
        var posts = new List<(int[] Cars, int Dropped)>();
        var delays = new List<TimeSpan>();
        using var stop = new CancellationTokenSource();
        var queue = new StewardEventQueue(capacity: 2);
        queue.SetWanted(StewardEventKinds.All);
        using var bridge = Bridge(async request =>
        {
            var (_, cars, dropped) = await Read(request);
            posts.Add((cars, dropped));
            switch (posts.Count)
            {
                case 1:
                    // while ACPitwall is away, three more events come: the queue keeps the newest two
                    queue.Add(Event(10));
                    queue.Add(Event(11));
                    queue.Add(Event(12));
                    throw new HttpRequestException("connection refused");
                case 2:
                    return new HttpResponseMessage(failure);
                case 3:
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    stop.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        });
        queue.Add(Event(1));

        await new StewardEventStream(bridge, queue, (delay, _) =>
        {
            if (delay != StewardEventStream.BatchDelay)
                delays.Add(delay);
            return Task.CompletedTask;
        }).RunAsync(stop.Token);

        Assert.That(posts.Select(p => string.Join(",", p.Cars)), Is.EqualTo(new[] { "1", "1", "1", "11,12" }));
        Assert.That(posts[3].Dropped, Is.EqualTo(1));
        Assert.That(delays, Is.EqualTo(new[] { StewardCommandChannel.MinRetryDelay, StewardCommandChannel.MinRetryDelay * 2 }));
    }

    [Test]
    public async Task StopsTheEventsOnAProtocolMismatch()
    {
        var posts = 0;
        using var bridge = Bridge(_ =>
        {
            posts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
        });
        var queue = Queue();
        queue.Add(Event(1));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(CancellationToken.None);

        Assert.That(posts, Is.EqualTo(1));
        Assert.That(queue.Wanted, Is.Empty);
        Assert.That(queue.Add(Event(2)), Is.False);
    }

    [Test]
    public async Task DropsABatchACPitwallCannotRead()
    {
        var posts = new List<int[]>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(async request =>
        {
            posts.Add((await Read(request)).Cars);
            if (posts.Count == 1)
            {
                queue.Add(Event(2));
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        queue.Add(Event(1));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(posts.Select(p => string.Join(",", p)), Is.EqualTo(new[] { "1", "2" }));
    }

    [Test]
    public async Task ADisabledBridgeSendsNothing()
    {
        using var bridge = new StewardAdjudicationBridge(null, null, null);
        var stream = new StewardEventStream(bridge, Queue());

        await stream.StartAsync(CancellationToken.None);
        await stream.StopAsync(CancellationToken.None);

        Assert.That((await bridge.PostEventsAsync([Event(1)], 0, CancellationToken.None)).Status, Is.EqualTo(StewardPollStatus.Disabled));
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}

public class StewardEventNegotiationTests
{
    private static StewardAdjudicationBridge Bridge(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(send));

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    [Test]
    public async Task EveryPollNamesTheEventKindsAndTheAnswerSetsThem()
    {
        var polls = new List<(string[] Capabilities, string[] Events)>();
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            polls.Add((body.RootElement.GetProperty("eventCapabilities").EnumerateArray().Select(e => e.GetString()!).ToArray(),
                body.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToArray()));
            switch (polls.Count)
            {
                case 1:
                    return Json("""{"commands":[],"events":["tyre_compound","jump_start","from_the_future"]}""");
                case 2:
                    // 204: no change
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case 3:
                    // an answer without "events" (an older ACPitwall) keeps them as well
                    return Json("""{"commands":[]}""");
                case 4:
                    return Json("""{"commands":[],"events":[]}""");
                default:
                    stop.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        });
        var queue = new StewardEventQueue();
        var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(new StewardCommandExecutorTests.FakeTarget()),
            (_, _) => Task.CompletedTask, queue);

        await channel.RunAsync(stop.Token);

        Assert.That(polls[0].Capabilities, Is.EqualTo(StewardEventKinds.All));
        Assert.That(polls.Select(p => string.Join(",", p.Events)), Is.EqualTo(new[]
        {
            "", "tyre_compound,jump_start", "tyre_compound,jump_start", "tyre_compound,jump_start", ""
        }));
        Assert.That(queue.Wanted, Is.Empty);
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
