using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AssettoServer.Server;

namespace AssettoServer.Tests;

public class StewardCommandExecutorTests
{
    private const ulong Driver = 76561198000000001;
    private const string DriverGuid = "76561198000000001";

    private static StewardCommand Command(string type, string id = "c1", int? carId = 1, string? guid = DriverGuid) =>
        new(id, type, carId, guid);

    [Test]
    public async Task SendsACarToThePits()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("pit"));

        Assert.That(result, Is.EqualTo(new StewardCommandResult("c1", true)));
        Assert.That(target.Log, Is.EqualTo(new[] { "pit 1", "chat 1 You have been sent to the pits." }));
    }

    [Test]
    public async Task SetsBallastAndRestrictor()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(Command("ballast") with { BallastKg = 25 })).Ok, Is.True);
        Assert.That((await executor.ExecuteAsync(Command("ballast", "c2") with { Restrictor = 30 })).Ok, Is.True);
        Assert.That(target.Log, Is.EqualTo(new[] { "ballast 1 25 -", "ballast 1 - 30" }));
    }

    [TestCase(null, null)]
    [TestCase(-1f, null)]
    [TestCase(1001f, null)]
    [TestCase(null, 401)]
    [TestCase(null, -1)]
    public async Task RefusesBallastOutOfRange(float? ballast, int? restrictor)
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("ballast") with { BallastKg = ballast, Restrictor = restrictor });

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Log, Is.Empty);
    }

    [Test]
    public async Task MessagesOneDriverOrEverybody()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(Command("message") with { Message = "Blue flag" })).Ok, Is.True);
        Assert.That((await executor.ExecuteAsync(new StewardCommand("c2", "broadcast", Message: "Safety car"))).Ok, Is.True);
        Assert.That((await executor.ExecuteAsync(Command("message", "c3") with { Message = new string('x', 256) })).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(new StewardCommand("c4", "broadcast", Message: " "))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Log, Is.EqualTo(new[] { "chat 1 Blue flag", "broadcast Safety car" }));
    }

    [Test]
    public async Task SwitchesCollisionsOnlyWithCsp028()
    {
        var target = new FakeTarget { CollisionsSupported = false };
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(Command("collisions") with { Collisions = false })).Error, Is.EqualTo(StewardCommandErrors.Unsupported));

        target.CollisionsSupported = true;
        Assert.That((await executor.ExecuteAsync(Command("collisions", "c2"))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(Command("collisions", "c3") with { Collisions = false })).Ok, Is.True);
        Assert.That(target.Log, Is.EqualTo(new[] { "collisions 1 False" }));
    }

    [Test]
    public async Task KicksAndBans()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(Command("kick") with { Reason = " unsafe rejoin " })).Ok, Is.True);
        Assert.That((await executor.ExecuteAsync(Command("ban", "c2"))).Ok, Is.True);
        Assert.That(target.Log, Is.EqualTo(new[] { "kick 1 unsafe rejoin", "ban 1 -" }));
    }

    [Test]
    public async Task DisqualifiesWithoutKickByPitsAndGhosting()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("disqualify") with { Reason = "track limits" });

        Assert.That(result.Ok, Is.True);
        Assert.That(target.Log, Is.EqualTo(new[] { "chat 1 You are disqualified: track limits", "pit 1", "collisions 1 False" }));
    }

    [Test]
    public async Task DisqualifiesWithOldCspByPitsOnly()
    {
        var target = new FakeTarget { CollisionsSupported = false };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("disqualify"));

        Assert.That(result.Ok, Is.True);
        Assert.That(result.Detail, Does.Contain("collisions stay on"));
        Assert.That(target.Log, Is.EqualTo(new[] { "chat 1 You are disqualified.", "pit 1" }));
    }

    [Test]
    public async Task DisqualifiesWithKick()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("disqualify") with { Kick = true, Message = "DSQ" });

        Assert.That(result.Ok, Is.True);
        Assert.That(target.Log, Is.EqualTo(new[] { "chat 1 DSQ", "kick 1 disqualified" }));
    }

    [Test]
    public async Task RefusesAStaleCarId()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("pit", guid: "76561198000000002"));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.StaleCar));
        Assert.That(target.Log, Is.Empty);
    }

    [Test]
    public async Task RefusesACarThatChangesItsDriverWhileTheCommandRuns()
    {
        var target = new FakeTarget { DriverLeavesOnAction = true };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("pit"));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.StaleCar));
    }

    [Test]
    public async Task RefusesAnEmptyOrUnknownCar()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(Command("pit", carId: 0))).Error, Is.EqualTo(StewardCommandErrors.NotConnected));
        Assert.That((await executor.ExecuteAsync(Command("pit", "c2", carId: 9))).Error, Is.EqualTo(StewardCommandErrors.InvalidCar));
        Assert.That((await executor.ExecuteAsync(Command("pit", "c3", carId: null))).Error, Is.EqualTo(StewardCommandErrors.InvalidCar));
        Assert.That((await executor.ExecuteAsync(Command("pit", "c4", guid: "x"))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Log, Is.Empty);
    }

    [Test]
    public async Task RefusesUnknownTypesAndMissingIds()
    {
        var executor = new StewardCommandExecutor(new FakeTarget());

        Assert.That((await executor.ExecuteAsync(Command("teleport"))).Error, Is.EqualTo(StewardCommandErrors.UnknownType));
        Assert.That((await executor.ExecuteAsync(Command("pit", id: ""))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
    }

    [Test]
    public async Task RunsACommandOnlyOncePerId()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        var first = await executor.ExecuteAsync(Command("kick"));
        var again = await executor.ExecuteAsync(Command("kick"));

        Assert.That(again, Is.EqualTo(first));
        Assert.That(target.Log, Is.EqualTo(new[] { "kick 1 -" }));
    }

    [Test]
    public async Task ReportsAFailedCommand()
    {
        var target = new FakeTarget { Throw = true };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(Command("kick"));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Failed));
    }

    [Test]
    public void OffersTheSessionCommands()
    {
        Assert.That(StewardCommandTypes.All, Is.SupersetOf(new[] { "next_session", "restart_session", "set_session" }));
        Assert.That(StewardCommandTypes.Offered(false), Is.SupersetOf(new[] { "next_session", "restart_session", "set_session" }));
    }

    [Test]
    public async Task MovesToTheNextSession()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "next_session"));

        Assert.That(result, Is.EqualTo(new StewardCommandResult("c1", true)));
        Assert.That(target.Log, Is.EqualTo(new[] { "next_session 1" }));
    }

    [Test]
    public async Task RestartsTheSession()
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "restart_session"));

        Assert.That(result, Is.EqualTo(new StewardCommandResult("c1", true)));
        Assert.That(target.Log, Is.EqualTo(new[] { "restart_session 0" }));
    }

    [TestCase(0)]
    [TestCase(2)]
    public async Task SetsTheSession(int index)
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "set_session", SessionIndex: index));

        Assert.That(result, Is.EqualTo(new StewardCommandResult("c1", true)));
        Assert.That(target.Log, Is.EqualTo(new[] { $"set_session {index}" }));
    }

    [TestCase(null)]
    [TestCase(-1)]
    [TestCase(3)]
    [TestCase(int.MaxValue)]
    public async Task RefusesASessionIndexOutOfRange(int? index)
    {
        var target = new FakeTarget();
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "set_session", SessionIndex: index));

        Assert.That(result.Ok, Is.False);
        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(result.Detail, Is.EqualTo("sessionIndex must be 0 to 2"));
        Assert.That(target.Log, Is.Empty);
    }

    [TestCase("next_session", "next_session 1")]
    [TestCase("restart_session", "restart_session 0")]
    [TestCase("set_session", "set_session 1")]
    public async Task SessionCommandsIgnoreACar(string type, string entry)
    {
        // as broadcast: the session commands name no car, a carId or guid (even a wrong one) is ignored
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        var withStaleCar = await executor.ExecuteAsync(Command(type, "c1", carId: 1, guid: "76561198000000002") with { SessionIndex = 1 });
        var withBadCar = await executor.ExecuteAsync(Command(type, "c2", carId: 9, guid: "x") with { SessionIndex = 1 });

        Assert.That(withStaleCar.Ok, Is.True);
        Assert.That(withBadCar.Ok, Is.True);
        Assert.That(target.Log, Has.Count.EqualTo(2).And.Contains(entry));
    }

    [TestCase("next_session")]
    [TestCase("restart_session")]
    [TestCase("set_session")]
    public async Task ReportsABlockedSessionChangeAsFailed(string type)
    {
        var target = new FakeTarget { SessionChange = StewardSessionChange.Blocked };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", type, SessionIndex: 1));

        Assert.That(result.Ok, Is.False);
        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Failed));
        Assert.That(result.Detail, Does.Contain("still loading").And.Contain("nothing changed"));
        Assert.That(target.Log, Is.Empty);
    }

    [Test]
    public async Task RefusesNextSessionOnTheLastSessionWithoutStoppingTheServer()
    {
        var target = new FakeTarget { SessionChange = StewardSessionChange.NoNextSession };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "next_session"));

        Assert.That(result.Ok, Is.False);
        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Failed));
        Assert.That(result.Detail, Does.Contain("LOOP_MODE").And.Contain("keeps running"));
    }

    [Test]
    public async Task ReportsASessionCommandThatThrows()
    {
        var target = new FakeTarget { Throw = true };
        var result = await new StewardCommandExecutor(target).ExecuteAsync(new StewardCommand("c1", "next_session"));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Failed));
        Assert.That(result.Detail, Is.EqualTo(nameof(InvalidOperationException)));
    }

    [Test]
    public async Task ARedeliveredNextSessionDoesNotSkipASession()
    {
        var target = new FakeTarget();
        var executor = new StewardCommandExecutor(target);

        var first = await executor.ExecuteAsync(new StewardCommand("c1", "next_session"));
        var again = await executor.ExecuteAsync(new StewardCommand("c1", "next_session"));
        var other = await executor.ExecuteAsync(new StewardCommand("c2", "next_session"));

        Assert.That(again, Is.EqualTo(first));
        Assert.That(other.Ok, Is.True);
        Assert.That(target.Session, Is.EqualTo(2));
        Assert.That(target.Log, Is.EqualTo(new[] { "next_session 1", "next_session 2" }));
    }

    [Test]
    public async Task ARedeliveredFailedSessionCommandKeepsItsFirstResult()
    {
        // a refused next_session delivered again once the change would go through still answers the refusal, nothing runs
        var target = new FakeTarget { SessionChange = StewardSessionChange.Blocked };
        var executor = new StewardCommandExecutor(target);

        var first = await executor.ExecuteAsync(new StewardCommand("c1", "next_session"));
        target.SessionChange = StewardSessionChange.Changed;
        var again = await executor.ExecuteAsync(new StewardCommand("c1", "next_session"));

        Assert.That(again, Is.EqualTo(first));
        Assert.That(target.Log, Is.Empty);
    }

    internal sealed class FakeTarget : IStewardCommandTarget
    {
        public List<string> Log { get; } = [];
        public bool CollisionsSupported { get; set; } = true;
        public bool DriverLeavesOnAction { get; set; }
        public bool Throw { get; set; }

        // car 0 is empty, car 1 is driven by Driver
        public int CarCount => 3;
        public ulong? DriverGuid(int carId) => carId is 1 or 2 ? Driver : null;

        private bool Act(int carId, ulong guid, string entry)
        {
            if (Throw)
                throw new InvalidOperationException("boom");
            if (DriverLeavesOnAction || DriverGuid(carId) != guid)
                return false;
            Log.Add(entry);
            return true;
        }

        public bool TeleportToPits(int carId, ulong guid) => Act(carId, guid, $"pit {carId}");
        public bool SetBallast(int carId, ulong guid, float? ballastKg, int? restrictor) =>
            Act(carId, guid, $"ballast {carId} {ballastKg?.ToString() ?? "-"} {restrictor?.ToString() ?? "-"}");
        public bool SendChat(int carId, ulong guid, string message) => Act(carId, guid, $"chat {carId} {message}");
        public void Broadcast(string message) => Log.Add($"broadcast {message}");
        public bool SetCollisions(int carId, ulong guid, bool enabled) => Act(carId, guid, $"collisions {carId} {enabled}");
        public Task<bool> KickAsync(int carId, ulong guid, string? reason) => Task.FromResult(Act(carId, guid, $"kick {carId} {reason ?? "-"}"));
        public Task<bool> BanAsync(int carId, ulong guid, string? reason) => Task.FromResult(Act(carId, guid, $"ban {carId} {reason ?? "-"}"));

        // three sessions; Session is the current one, SessionChange what the next change does
        public int SessionCount => 3;
        public int Session { get; private set; }
        public StewardSessionChange SessionChange { get; set; } = StewardSessionChange.Changed;

        private StewardSessionChange Change(int session, string entry)
        {
            if (Throw)
                throw new InvalidOperationException("boom");
            if (SessionChange != StewardSessionChange.Changed)
                return SessionChange;
            Session = session;
            Log.Add(entry);
            return StewardSessionChange.Changed;
        }

        public StewardSessionChange NextSession() => Change(Session + 1, $"next_session {Session + 1}");
        public StewardSessionChange RestartSession() => Change(Session, $"restart_session {Session}");
        public StewardSessionChange SetSession(int sessionIndex) => Change(sessionIndex, $"set_session {sessionIndex}");
    }
}

public class StewardCommandChannelTests
{
    private static StewardAdjudicationBridge Bridge(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(send));

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    [Test]
    public async Task PollsNextToFinishWithTokenProtocolResultsAndCapabilities()
    {
        using var bridge = Bridge(async request =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.RequestUri, Is.EqualTo(new Uri("http://127.0.0.1:8082/commands")));
            Assert.That(request.Headers.Authorization?.ToString(), Is.EqualTo("Bearer test-token"));
            Assert.That(request.Headers.GetValues("X-ACPitwall-Steward-Protocol").Single(), Is.EqualTo("2"));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.That(body.RootElement.GetProperty("results")[0].GetProperty("id").GetString(), Is.EqualTo("done"));
            Assert.That(body.RootElement.GetProperty("results")[0].GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(body.RootElement.GetProperty("results")[0].TryGetProperty("error", out _), Is.False);
            Assert.That(body.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()), Does.Contain("pit"));
            return Json("""{"commands":[{"id":"c1","type":"ballast","carId":2,"guid":"76561198000000001","ballastKg":12.5,"futureField":1}],"events":[]}""");
        });

        var poll = await bridge.PollCommandsAsync([new StewardCommandResult("done", true)], StewardCommandTypes.All, CancellationToken.None);

        Assert.That(poll.Status, Is.EqualTo(StewardPollStatus.Ok));
        Assert.That(poll.Commands.Single(), Is.EqualTo(new StewardCommand("c1", "ballast", 2, "76561198000000001", 12.5f)));
    }

    [Test]
    public async Task ReadsASessionCommandWithoutACar()
    {
        using var bridge = Bridge(_ => Task.FromResult(Json("""{"commands":[{"id":"c1","type":"set_session","sessionIndex":2}]}""")));

        var poll = await bridge.PollCommandsAsync([], StewardCommandTypes.All, CancellationToken.None);

        Assert.That(poll.Commands.Single(), Is.EqualTo(new StewardCommand("c1", "set_session", SessionIndex: 2)));
    }

    [TestCase(HttpStatusCode.NoContent, (int)StewardPollStatus.Ok)]
    [TestCase(HttpStatusCode.Conflict, (int)StewardPollStatus.ProtocolMismatch)]
    [TestCase(HttpStatusCode.Unauthorized, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.NotFound, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.MethodNotAllowed, (int)StewardPollStatus.Failed)]
    [TestCase(HttpStatusCode.BadGateway, (int)StewardPollStatus.Failed)]
    public async Task MapsTheAnswerOfAPoll(HttpStatusCode status, int expected)
    {
        using var bridge = Bridge(_ => Task.FromResult(new HttpResponseMessage(status)));

        var poll = await bridge.PollCommandsAsync([], StewardCommandTypes.All, CancellationToken.None);

        Assert.That((int)poll.Status, Is.EqualTo(expected));
        Assert.That(poll.Commands, Is.Empty);
    }

    [Test]
    public async Task ADisabledBridgeDoesNotPoll()
    {
        using var bridge = new StewardAdjudicationBridge(null, null, null);

        Assert.That((await bridge.PollCommandsAsync([], StewardCommandTypes.All, CancellationToken.None)).Status, Is.EqualTo(StewardPollStatus.Disabled));
    }

    [Test]
    public async Task RunsCommandsAndHandsTheResultsInWithTheNextPoll()
    {
        var polls = new List<string[]>();
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            polls.Add(body.RootElement.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("id").GetString() + ":" + (r.TryGetProperty("error", out var e) ? e.GetString() : "ok")).ToArray());
            switch (polls.Count)
            {
                case 1:
                    return Json("""{"commands":[{"id":"a","type":"pit","carId":1,"guid":"76561198000000001"},{"id":"b","type":"pit","carId":1,"guid":"1"}]}""");
                case 2:
                    // delivered again (the result was lost): answered, not run again
                    return Json("""{"commands":[{"id":"a","type":"pit","carId":1,"guid":"76561198000000001"}]}""");
                default:
                    stop.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        });
        var target = new StewardCommandExecutorTests.FakeTarget();
        var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(target), (_, _) => Task.CompletedTask);

        await channel.RunAsync(stop.Token);

        Assert.That(polls[0], Is.Empty);
        Assert.That(polls[1], Is.EqualTo(new[] { "a:ok", "b:stale_car" }));
        Assert.That(polls[2], Is.EqualTo(new[] { "a:ok" }));
        Assert.That(target.Log.Count(entry => entry.StartsWith("pit")), Is.EqualTo(1));
    }

    [Test]
    public async Task StopsOnAProtocolMismatch()
    {
        var polls = 0;
        using var bridge = Bridge(_ =>
        {
            polls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
        });
        var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(new StewardCommandExecutorTests.FakeTarget()), (_, _) => Task.CompletedTask);

        await channel.RunAsync(CancellationToken.None);

        Assert.That(polls, Is.EqualTo(1));
    }

    [TestCase(null)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.MethodNotAllowed)]
    public async Task RetriesAfterAFailureAndKeepsTheResults(HttpStatusCode? failure)
    {
        var polls = new List<int>();
        var delays = new List<TimeSpan>();
        using var stop = new CancellationTokenSource();
        using var bridge = Bridge(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            polls.Add(body.RootElement.GetProperty("results").GetArrayLength());
            switch (polls.Count)
            {
                case 1:
                    return Json("""{"commands":[{"id":"a","type":"kick","carId":1,"guid":"76561198000000001"}]}""");
                case 2:
                case 3:
                    if (failure is { } status)
                        return new HttpResponseMessage(status);
                    throw new HttpRequestException("connection refused");
                default:
                    stop.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        });
        var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(new StewardCommandExecutorTests.FakeTarget()),
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

        await channel.RunAsync(stop.Token);

        Assert.That(polls, Is.EqualTo(new[] { 0, 1, 1, 1 }));
        Assert.That(delays, Is.EqualTo(new[] { StewardCommandChannel.MinRetryDelay, StewardCommandChannel.MinRetryDelay * 2 }));
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
