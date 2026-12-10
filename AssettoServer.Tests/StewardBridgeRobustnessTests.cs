using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AssettoServer.Server;

namespace AssettoServer.Tests;

/// <summary>What clients can send must neither stop the bridge (and with it the host) nor push other cars' events out.</summary>
public class StewardBridgeRobustnessTests
{
    private const ulong Driver = 76561198000000001;

    private static StewardAdjudicationBridge Bridge(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(send));

    private static StewardEvent Event(int carId, string kind = StewardEventKinds.TyreCompound) =>
        ServerStewardEventSource.Event(kind, carId, Driver, 1, 0, carId * 10, 0);

    private static StewardEventQueue Queue()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.Known);
        return queue;
    }

    private static async Task<(int[] Cars, int Dropped, int Bytes)> Read(HttpRequestMessage request)
    {
        var bytes = await request.Content!.ReadAsByteArrayAsync();
        using var body = JsonDocument.Parse(bytes);
        return (body.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("carId").GetInt32()).ToArray(),
            body.RootElement.GetProperty("dropped").GetInt32(), bytes.Length);
    }

    [Test]
    public void NonFiniteNumbersOfAClientAreLeftOut()
    {
        var queue = Queue();
        var collision = Event(1, StewardEventKinds.Collision).WithPosition(new System.Numerics.Vector3(float.NaN, 2, float.PositiveInfinity)) with
        {
            SpeedKmh = float.NegativeInfinity, OtherCarId = 2
        };
        var jump = Event(2, StewardEventKinds.Jump) with { ToX = float.NaN, ToY = 1, GapMs = double.NaN, SpeedAfterKmh = float.PositiveInfinity, Spline = float.NaN };

        Assert.That(queue.Add(collision), Is.True);
        Assert.That(queue.Add(jump), Is.True);
        var (events, _) = queue.Take(10);

        Assert.That(events[0].X, Is.Null);
        Assert.That(events[0].Y, Is.EqualTo(2));
        Assert.That(events[0].Z, Is.Null);
        Assert.That(events[0].SpeedKmh, Is.Null);
        Assert.That(events[0].OtherCarId, Is.EqualTo(2));
        Assert.That(events[1].ToX, Is.Null);
        Assert.That(events[1].ToY, Is.EqualTo(1));
        Assert.That(events[1].GapMs, Is.Null);
        Assert.That(events[1].SpeedAfterKmh, Is.Null);
        Assert.That(events[1].Spline, Is.Null);
        foreach (var evt in events)
            Assert.DoesNotThrow(() => JsonSerializer.Serialize(evt, StewardCommandJson.Options));

        // an event that did not pass the queue is cleaned when it is written as well
        Assert.That(StewardAdjudicationBridge.EncodeEvent(collision), Is.Not.Null);
    }

    [Test]
    public async Task ABatchWithNonFiniteNumbersStillGoesOut()
    {
        var posts = 0;
        using var bridge = Bridge(async request =>
        {
            posts++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.That(body.RootElement.GetProperty("events")[0].TryGetProperty("speedKmh", out _), Is.False);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var status = await bridge.PostEventsAsync([Event(1, StewardEventKinds.Collision) with { SpeedKmh = float.NaN }], 0, CancellationToken.None);

        Assert.That(status.Status, Is.EqualTo(StewardPollStatus.Ok));
        Assert.That(posts, Is.EqualTo(1));
    }

    [Test]
    public async Task TheStreamSurvivesAnUnexpectedException()
    {
        var posts = new List<(int[] Cars, int Dropped)>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(async request =>
        {
            var (cars, dropped, _) = await Read(request);
            posts.Add((cars, dropped));
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        queue.Add(Event(1));
        var batchDelays = 0;

        await new StewardEventStream(bridge, queue, (delay, _) =>
        {
            if (delay == StewardEventStream.BatchDelay && ++batchDelays == 1)
            {
                // something nobody expected while collecting; the next event comes meanwhile
                queue.Add(Event(2));
                throw new InvalidOperationException("boom");
            }
            return Task.CompletedTask;
        }).RunAsync(stop.Token);

        Assert.That(posts, Has.Count.EqualTo(1), "the sender went on");
        Assert.That(posts[0].Cars, Is.EqualTo(new[] { 1, 2 }));
    }

    [Test]
    public async Task TheStreamSurvivesAnExceptionOfTheBridgeHandler()
    {
        var posts = 0;
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(request =>
        {
            if (++posts == 1)
                throw new InvalidOperationException("boom");
            stop.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        queue.Add(Event(1));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(posts, Is.EqualTo(2), "an unexpected exception is a failed post, sent again");
    }

    [Test]
    public async Task ARejectedBatchIsCountedInTheNextBatch()
    {
        var posts = new List<(int[] Cars, int Dropped)>();
        using var stop = new CancellationTokenSource();
        var queue = new StewardEventQueue(capacity: 3);
        queue.SetWanted(StewardEventKinds.All);
        using var bridge = Bridge(async request =>
        {
            var (cars, dropped, _) = await Read(request);
            posts.Add((cars, dropped));
            if (posts.Count == 1)
            {
                // meanwhile the queue overflows by one
                for (var i = 10; i < 14; i++)
                    queue.Add(Event(i));
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        queue.Add(Event(1));
        queue.Add(Event(2));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(posts[1].Cars, Is.EqualTo(new[] { 11, 12, 13 }));
        Assert.That(posts[1].Dropped, Is.EqualTo(3), "the two rejected events and the one the queue dropped");
    }

    [Test]
    public async Task ABatchTooLargeForACPitwallIsSplitNotDropped()
    {
        var posts = new List<int[]>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(async request =>
        {
            var (cars, dropped, _) = await Read(request);
            posts.Add(cars);
            Assert.That(dropped, Is.Zero);
            if (cars.Length > 2)
                return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);
            if (posts.Sum(p => p.Length <= 2 ? p.Length : 0) == 5)
                stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        for (var i = 1; i <= 5; i++)
            queue.Add(Event(i));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(posts.Where(p => p.Length <= 2).SelectMany(p => p), Is.EqualTo(new[] { 1, 2, 3, 4, 5 }), "every event delivered once, in order");
    }

    [Test]
    public async Task ASingleEventTooLargeForACPitwallIsDroppedAndCounted()
    {
        var posts = new List<(int[] Cars, int Dropped)>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(async request =>
        {
            var (cars, dropped, _) = await Read(request);
            posts.Add((cars, dropped));
            if (cars.Contains(1))
            {
                queue.Add(Event(2));
                return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);
            }
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        queue.Add(Event(1));

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(posts, Has.Count.EqualTo(2));
        Assert.That(posts[1].Cars, Is.EqualTo(new[] { 2 }));
        Assert.That(posts[1].Dropped, Is.EqualTo(1));
    }

    [Test]
    public void AppPayloadsAreNotInflatedByHtmlEscaping()
    {
        var payload = new string('&', 4000) + new string('+', 4000) + "<>'`";
        var evt = Event(1, StewardEventKinds.AppMessage) with { Payload = payload };

        var json = StewardAdjudicationBridge.EncodeEvent(evt)!;

        Assert.That(json.Length, Is.LessThan(payload.Length + 200), "& + < > ' ` stay one byte each");
        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("payload").GetString(), Is.EqualTo(payload));
        var quoted = StewardAdjudicationBridge.EncodeEvent(evt with { Payload = "a\"b\\c" })!;
        Assert.That(Encoding.UTF8.GetString(quoted), Does.Contain("\"a\\\"b\\\\c\""), "JSON's own escaping stays");
    }

    [Test]
    public async Task BatchesStayBelowTheByteLimit()
    {
        var bodies = new List<(int Events, int Bytes)>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var bridge = Bridge(async request =>
        {
            var (cars, _, bytes) = await Read(request);
            bodies.Add((cars.Length, bytes));
            if (bodies.Sum(b => b.Events) == StewardEventStream.MaxBatch)
                stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        // 64 of the largest app messages, full of what the default encoder would escape (6 bytes per character)
        var payload = string.Concat(Enumerable.Repeat("a=1&b=2+3", StewardAppInbox.MaxMessage / 9));
        for (var i = 0; i < StewardEventStream.MaxBatch; i++)
            queue.Add(Event(i, StewardEventKinds.AppMessage) with { Payload = payload });

        await new StewardEventStream(bridge, queue, (_, _) => Task.CompletedTask).RunAsync(stop.Token);

        Assert.That(bodies.Sum(b => b.Events), Is.EqualTo(StewardEventStream.MaxBatch));
        Assert.That(bodies, Has.Count.GreaterThan(1), "split by size");
        Assert.That(bodies.Max(b => b.Bytes), Is.LessThanOrEqualTo(StewardEventStream.MaxBatchBytes));
        Assert.That(StewardEventStream.MaxBatchBytes, Is.LessThan(1024 * 1024));
    }

    [Test]
    public void AStoppedQueueIgnoresLaterWishes()
    {
        var queue = Queue();
        queue.Stop();

        queue.SetWanted(StewardEventKinds.All);

        Assert.That(queue.Stopped, Is.True);
        Assert.That(queue.Wanted, Is.Empty);
        Assert.That(queue.Add(Event(1)), Is.False);
    }

    [Test]
    public async Task AfterAProtocolMismatchThePollsReportNoEventKinds()
    {
        var polls = new List<string[]>();
        using var stop = new CancellationTokenSource();
        var queue = Queue();
        using var events = Bridge(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)));
        queue.Add(Event(1));
        await new StewardEventStream(events, queue, (_, _) => Task.CompletedTask).RunAsync(CancellationToken.None);

        using var commands = Bridge(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            polls.Add(body.RootElement.GetProperty("eventCapabilities").EnumerateArray().Select(e => e.GetString()!).ToArray());
            if (polls.Count == 2)
                stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"commands":[],"events":["tyre_compound"]}""", Encoding.UTF8, "application/json")
            };
        });
        var channel = new StewardCommandChannel(commands, new StewardCommandExecutor(new StewardCommandExecutorTests.FakeTarget()),
            (_, _) => Task.CompletedTask, queue);

        await channel.RunAsync(stop.Token);

        Assert.That(polls, Has.All.Empty, "ACPitwall is not asked to want events nobody sends");
        Assert.That(queue.Wanted, Is.Empty);
    }

    [Test]
    public async Task ThePollSurvivesAnUnexpectedException()
    {
        var polls = 0;
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(_ =>
        {
            if (++polls == 1)
                throw new InvalidOperationException("boom");
            if (polls == 3)
                stop.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var delays = 0;
        var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(new StewardCommandExecutorTests.FakeTarget()), (_, _) =>
        {
            // the pause after the failed poll fails as well
            if (++delays == 1)
                throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        });

        await channel.RunAsync(stop.Token);

        Assert.That(polls, Is.EqualTo(3), "the channel went on polling");
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}

public class StewardClientEventLimiterTests
{
    private const ulong Driver = 76561198000000001;

    [Test]
    public void ACarHasABurstAndThenARefill()
    {
        long now = 0;
        var limiter = new StewardClientEventLimiter(() => now);

        var accepted = Enumerable.Range(0, 100).Count(_ => limiter.TryTake(1, Driver));
        Assert.That(accepted, Is.EqualTo((int)StewardClientEventLimiter.Burst));
        Assert.That(limiter.TryTake(2, Driver + 1), Is.True, "another car has its own bucket");

        now += 1000;
        accepted = Enumerable.Range(0, 100).Count(_ => limiter.TryTake(1, Driver));
        Assert.That(accepted, Is.EqualTo((int)StewardClientEventLimiter.PerSecond));
        Assert.That(limiter.Refused, Is.GreaterThan(0));

        limiter.Forget(1, Driver);
        Assert.That(limiter.TryTake(1, Driver), Is.True, "a new driver starts afresh");
    }

    [Test]
    public void AStateGoesOnlyWhenItChanges()
    {
        var limiter = new StewardClientEventLimiter(() => 0);

        Assert.That(limiter.TryState(1, Driver, 1, StewardEventKinds.TyreCompound, "SM"), Is.True);
        Assert.That(limiter.TryState(1, Driver, 1, StewardEventKinds.TyreCompound, "SM"), Is.False);
        Assert.That(limiter.TryState(1, Driver, 1, StewardEventKinds.MandatoryPit, "SM"), Is.True, "per kind");
        Assert.That(limiter.TryState(1, Driver, 1, StewardEventKinds.TyreCompound, "H"), Is.True);
        Assert.That(limiter.TryState(1, Driver, 1, StewardEventKinds.TyreCompound, "SM"), Is.True);
        Assert.That(limiter.TryState(1, Driver, 2, StewardEventKinds.TyreCompound, "SM"), Is.True, "again in a new session");
        Assert.That(limiter.TryState(2, Driver + 1, 2, StewardEventKinds.TyreCompound, "SM"), Is.True, "another car");
    }

    [Test]
    public void AFloodOfStateChangesIsLimitedToo()
    {
        var limiter = new StewardClientEventLimiter(() => 0);

        var accepted = Enumerable.Range(0, 100).Count(i => limiter.TryState(1, Driver, 1, StewardEventKinds.TyreCompound, i % 2 == 0 ? "SM" : "H"));

        Assert.That(accepted, Is.EqualTo((int)StewardClientEventLimiter.Burst));
    }

    [Test]
    public void SessionRequestsOfAClientAreSpacedOut()
    {
        long now = 0;
        var limiter = new StewardClientEventLimiter(() => now);

        Assert.That(limiter.TrySessionRequest(1, Driver), Is.True);
        Assert.That(limiter.TrySessionRequest(1, Driver), Is.False);
        now += StewardClientEventLimiter.SessionRequestIntervalMs - 1;
        Assert.That(limiter.TrySessionRequest(1, Driver), Is.False);
        Assert.That(limiter.TrySessionRequest(2, Driver + 1), Is.True, "per client");
        now += 1;
        Assert.That(limiter.TrySessionRequest(1, Driver), Is.True);
    }
}
