using System.Text.Json;
using AssettoServer.Server;
using ReplayPlugin;

namespace AssettoServer.Tests;

public class StewardReplayCommandTests
{
    private const string ReplayId = "0123456789abcdef0123456789abcdef";

    private sealed class ReplayTarget : IStewardCommandTarget
    {
        public bool Supported { get; set; } = true;
        public int BufferMs { get; set; } = 60_000;
        public StewardReplayStatus Status { get; set; } = StewardReplayStatus.Accepted;
        public List<StewardReplayRequest> Requests { get; } = [];

        public int CarCount => 4;
        public bool ReplaySaveSupported => Supported;
        public int ReplayBufferMilliseconds => BufferMs;

        public StewardReplayResponse SaveReplay(StewardReplayRequest request)
        {
            Requests.Add(request);
            return new StewardReplayResponse(Status);
        }

        // nobody drives any car: save_replay needs no driver
        public ulong? DriverGuid(int carId) => null;
        public bool CollisionsSupported => true;
        public bool TeleportToPits(int carId, ulong guid) => false;
        public bool SetBallast(int carId, ulong guid, float? ballastKg, int? restrictor) => false;
        public bool SendChat(int carId, ulong guid, string message) => false;
        public void Broadcast(string message) { }
        public bool SetCollisions(int carId, ulong guid, bool enabled) => false;
        public Task<bool> KickAsync(int carId, ulong guid, string? reason) => Task.FromResult(false);
        public Task<bool> BanAsync(int carId, ulong guid, string? reason) => Task.FromResult(false);
        public int SessionCount => 1;
        public StewardSessionChange NextSession() => StewardSessionChange.Blocked;
        public StewardSessionChange RestartSession() => StewardSessionChange.Blocked;
        public StewardSessionChange SetSession(int sessionIndex) => StewardSessionChange.Blocked;
    }

    private static StewardCommand Save(string id = "c1", string? replayId = ReplayId, int? carId = 2, int? before = 15_000, int? after = 10_000,
        long? at = 500_000, Dictionary<string, string>? names = null) =>
        new(id, "save_replay", carId, ReplayId: replayId, BeforeMs: before, AfterMs: after, AtMs: at, Names: names);

    [Test]
    public void ParsesTheCommandFromJson()
    {
        const string json = """{"id":"c1","type":"save_replay","replayId":"0123456789abcdef0123456789abcdef","carId":2,"beforeMs":15000,"afterMs":10000,"atMs":null,"names":{"0":"M. Wernersbach","3":"Max"}}""";

        var command = JsonSerializer.Deserialize<StewardCommand>(json, StewardCommandJson.Options)!;

        Assert.That(command.Type, Is.EqualTo("save_replay"));
        Assert.That((command.ReplayId, command.CarId, command.BeforeMs, command.AfterMs, command.AtMs), Is.EqualTo((ReplayId, 2, 15_000, 10_000, (long?)null)));
        Assert.That(command.Names, Is.EqualTo(new Dictionary<string, string> { ["0"] = "M. Wernersbach", ["3"] = "Max" }));
    }

    [Test]
    public async Task QueuesAValidRequestAndAnswersAtOnce()
    {
        var target = new ReplayTarget();

        var result = await new StewardCommandExecutor(target).ExecuteAsync(Save(names: new() { ["0"] = "M. Wernersbach", ["3"] = "" }));

        Assert.That(result, Is.EqualTo(new StewardCommandResult("c1", true)));
        var request = target.Requests.Single();
        Assert.That((request.ReplayId, request.CarId, request.BeforeMs, request.AfterMs, request.AtMs), Is.EqualTo((ReplayId, 2, 15_000, 10_000, (long?)500_000)));
        Assert.That(request.Names, Is.EqualTo(new Dictionary<int, string> { [0] = "M. Wernersbach" }), "an empty name means the driver's name");
    }

    [Test]
    public async Task AtMsMayBeNullForNow()
    {
        var target = new ReplayTarget();

        Assert.That((await new StewardCommandExecutor(target).ExecuteAsync(Save(at: null))).Ok, Is.True);
        Assert.That(target.Requests.Single().AtMs, Is.Null);
    }

    [TestCase("abc")]
    [TestCase("0123456789ABCDEF0123456789abcdef")]
    [TestCase("0123456789abcdef0123456789abcde")]
    [TestCase("0123456789abcdef0123456789abcdef0")]
    [TestCase("0123456789abcdef-123456789abcdef")]
    [TestCase(null)]
    public async Task RefusesABadReplayId(string? replayId)
    {
        var target = new ReplayTarget();

        var result = await new StewardCommandExecutor(target).ExecuteAsync(Save(replayId: replayId));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Requests, Is.Empty);
    }

    [TestCase(null, 15_000, 10_000, 500_000L)]
    [TestCase(-1, 15_000, 10_000, 500_000L)]
    [TestCase(4, 15_000, 10_000, 500_000L)]
    [TestCase(2, 0, 10_000, 500_000L)]
    [TestCase(2, 15_000, 0, 500_000L)]
    [TestCase(2, -5, 10_000, 500_000L)]
    [TestCase(2, null, 10_000, 500_000L)]
    [TestCase(2, 15_000, null, 500_000L)]
    [TestCase(2, 50_000, 10_001, 500_000L, TestName = "RefusesAWindowLongerThanTheBuffer")]
    [TestCase(2, int.MaxValue, int.MaxValue, 500_000L, TestName = "RefusesAWindowThatOverflows")]
    [TestCase(2, 15_000, 10_000, -1L)]
    public async Task RefusesBadCarWindowOrTime(int? carId, int? before, int? after, long? at)
    {
        var target = new ReplayTarget();

        var result = await new StewardCommandExecutor(target).ExecuteAsync(Save(carId: carId, before: before, after: after, at: at));

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Requests, Is.Empty);
    }

    [Test]
    public async Task AcceptsAWindowExactlyAsLongAsTheBuffer()
    {
        var target = new ReplayTarget();

        Assert.That((await new StewardCommandExecutor(target).ExecuteAsync(Save(before: 50_000, after: 10_000))).Ok, Is.True);
    }

    [Test]
    public async Task ValidatesTheNames()
    {
        var target = new ReplayTarget();
        var executor = new StewardCommandExecutor(target);
        var tooMany = Enumerable.Range(0, 5).ToDictionary(i => i.ToString(), i => "n");

        Assert.That((await executor.ExecuteAsync(Save("a", names: new() { ["0"] = new string('x', 33) }))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(Save("b", names: new() { ["0"] = "line\nbreak" }))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(Save("c", names: new() { ["4"] = "Max" }))).Error, Is.EqualTo(StewardCommandErrors.Invalid), "car out of range");
        Assert.That((await executor.ExecuteAsync(Save("d", names: new() { ["x"] = "Max" }))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(Save("e", names: new() { ["-1"] = "Max" }))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(Save("f", names: tooMany))).Error, Is.EqualTo(StewardCommandErrors.Invalid), "more entries than cars");
        Assert.That(target.Requests, Is.Empty);

        Assert.That((await executor.ExecuteAsync(Save("g", names: new() { ["0"] = new string('x', 32), ["1"] = "Jörg Äpfel" }))).Ok, Is.True);
    }

    [Test]
    public async Task AnswersWithTheStatusOfTheSaver()
    {
        var target = new ReplayTarget();
        var executor = new StewardCommandExecutor(target);

        target.Status = StewardReplayStatus.Busy;
        Assert.That((await executor.ExecuteAsync(Save("a"))).Error, Is.EqualTo(StewardCommandErrors.Busy));
        target.Status = StewardReplayStatus.Failed;
        Assert.That((await executor.ExecuteAsync(Save("b"))).Error, Is.EqualTo(StewardCommandErrors.Failed));
        target.Status = StewardReplayStatus.Invalid;
        Assert.That((await executor.ExecuteAsync(Save("c"))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
    }

    [Test]
    public async Task WithoutAReplayPluginTheCommandIsUnsupported()
    {
        var target = new ReplayTarget { Supported = false };

        var result = await new StewardCommandExecutor(target).ExecuteAsync(Save());

        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Unsupported));
        Assert.That(target.Requests, Is.Empty);
    }

    [Test]
    public async Task ARepeatedCommandIsNotQueuedTwice()
    {
        var target = new ReplayTarget();
        var executor = new StewardCommandExecutor(target);

        await executor.ExecuteAsync(Save());
        await executor.ExecuteAsync(Save());

        Assert.That(target.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheCommandAndTheEventAreOfferedOnlyWithAReplayPlugin()
    {
        Assert.That(StewardCommandTypes.Offered(false), Does.Not.Contain("save_replay"));
        Assert.That(StewardCommandTypes.Offered(true), Does.Not.Contain("save_replay"));
        Assert.That(StewardCommandTypes.Offered(false, true), Does.Contain("save_replay").And.Not.Contain("app_message"));
        Assert.That(StewardCommandTypes.Offered(true, true), Does.Contain("save_replay").And.Contain("app_message"));
        Assert.That(StewardCommandTypes.All, Does.Not.Contain("save_replay"));

        Assert.That(StewardEventKinds.Reported(false), Does.Not.Contain("replay_saved"));
        Assert.That(StewardEventKinds.Reported(true), Does.Not.Contain("replay_saved"));
        Assert.That(StewardEventKinds.Reported(false, true), Does.Contain("replay_saved").And.Not.Contain("app_message"));
        Assert.That(StewardEventKinds.Reported(true, true), Does.Contain("replay_saved").And.Contain("app_message"));
        Assert.That(StewardEventKinds.Known, Does.Contain("replay_saved"));
    }

    [Test]
    public void TheExecutorKnowsWhetherReplaysAreSupported()
    {
        Assert.That(new StewardCommandExecutor(new ReplayTarget()).Replays, Is.True);
        Assert.That(new StewardCommandExecutor(new ReplayTarget { Supported = false }).Replays, Is.False);
    }
}

public class StewardReplayEventTests
{
    private static StewardReplaySaved Saved(bool ok = true) => ok
        ? new StewardReplaySaved("0123456789abcdef0123456789abcdef", 2, true, "replay_20261214T120000_2_0123456789abcdef0123456789abcdef.acreplay.zip", 1_234_567, null, 485_000, 510_000)
        : new StewardReplaySaved("0123456789abcdef0123456789abcdef", 2, false, null, null, "no replay segments present", 485_000, 510_000);

    private static JsonElement Encode(StewardEvent evt) => JsonDocument.Parse(StewardAdjudicationBridge.EncodeEvent(evt)!).RootElement;

    [Test]
    public void TheEventOfASavedReplayHasTheAgreedFields()
    {
        var json = Encode(ServerStewardReplayEvents.ToEvent(Saved(), 76561198000000001, 3, 1, 520_000, 1_733_670_000_000));

        Assert.That(json.GetProperty("kind").GetString(), Is.EqualTo("replay_saved"));
        Assert.That(json.GetProperty("carId").GetInt32(), Is.EqualTo(2));
        Assert.That(json.GetProperty("guid").GetString(), Is.EqualTo("76561198000000001"));
        Assert.That(json.GetProperty("session").GetInt32(), Is.EqualTo(3));
        Assert.That(json.GetProperty("sessionIndex").GetInt32(), Is.EqualTo(1));
        Assert.That(json.GetProperty("replayId").GetString(), Is.EqualTo("0123456789abcdef0123456789abcdef"));
        Assert.That(json.GetProperty("ok").GetBoolean(), Is.True);
        Assert.That(json.GetProperty("file").GetString(), Is.EqualTo("replay_20261214T120000_2_0123456789abcdef0123456789abcdef.acreplay.zip"));
        Assert.That(json.GetProperty("size").GetInt64(), Is.EqualTo(1_234_567));
        Assert.That(json.GetProperty("startMs").GetInt64(), Is.EqualTo(485_000));
        Assert.That(json.GetProperty("endMs").GetInt64(), Is.EqualTo(510_000));
        Assert.That(json.TryGetProperty("error", out _), Is.False);
    }

    [Test]
    public void AFailedReplayIsReportedWithOkFalseAndTheError()
    {
        var json = Encode(ServerStewardReplayEvents.ToEvent(Saved(false), 0, 3, 1, 520_000, 1_733_670_000_000));

        Assert.That(json.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(json.GetProperty("error").GetString(), Is.EqualTo("no replay segments present"));
        Assert.That(json.GetProperty("guid").GetString(), Is.EqualTo("0"));
        Assert.That(json.TryGetProperty("file", out _), Is.False);
        Assert.That(json.TryGetProperty("size", out _), Is.False);
    }

    private sealed class Saver : IStewardReplaySaver
    {
        public int BufferMilliseconds => 60_000;
        public StewardReplayResponse Request(StewardReplayRequest request) => new(StewardReplayStatus.Accepted);
        public event EventHandler<StewardReplaySaved>? Saved;
        public void Raise(StewardReplaySaved saved) => Saved?.Invoke(this, saved);
    }

    [Test]
    public void TheEventIsQueuedOnlyWhenAcpitwallAskedForTheKind()
    {
        var queue = new StewardEventQueue();
        queue.Add(ServerStewardReplayEvents.ToEvent(Saved(), 1, 1, 0, 0, 0));
        Assert.That(queue.Count, Is.Zero);

        queue.SetWanted(["replay_saved"]);
        queue.Add(ServerStewardReplayEvents.ToEvent(Saved(), 1, 1, 0, 0, 0));
        Assert.That(queue.Count, Is.EqualTo(1));
    }
}

public class ReplayDriverNameTests
{
    [TestCase("Markus Wernersbach", "M. Wernersbach")]
    [TestCase("Markus  Peter   Wernersbach", "M. Wernersbach")]
    [TestCase("  Max Mustermann ", "M. Mustermann")]
    [TestCase("Max", "Max")]
    [TestCase("", "")]
    [TestCase(null, "")]
    [TestCase("Élodie van der Berg", "É. Berg")]
    public void ShortensTheClientName(string? name, string expected) =>
        Assert.That(ReplayDriverNames.Shorten(name), Is.EqualTo(expected));

    [TestCase("Jörg Äpfel", "Jorg Apfel")]
    [TestCase("Straße", "Strasse")]
    [TestCase("山田", "??")]
    [TestCase("tab\there", "tab?here")]
    public void TheHeaderNameIsPlainAscii(string name, string expected) =>
        Assert.That(ReplayDriverNames.ToHeaderName(name), Is.EqualTo(expected));

    [Test]
    public void TheHeaderNameIsCutAtTheLimit() =>
        Assert.That(ReplayDriverNames.ToHeaderName(new string('x', 50)), Has.Length.EqualTo(ReplayDriverNames.MaxLength));

    [Test]
    public void AGivenNameWinsThenTheDriverThenTheEmptySlot()
    {
        Assert.That(ReplayDriverNames.ForSlot("M. W.", "Markus Wernersbach"), Is.EqualTo("M. W."));
        Assert.That(ReplayDriverNames.ForSlot(null, "Markus Wernersbach"), Is.EqualTo("M. Wernersbach"));
        Assert.That(ReplayDriverNames.ForSlot("", "Markus Wernersbach"), Is.EqualTo("M. Wernersbach"));
        Assert.That(ReplayDriverNames.ForSlot(null, null), Is.EqualTo(ReplayDriverNames.EmptySlot));
        Assert.That(ReplayDriverNames.ForSlot(null, "  "), Is.EqualTo("-"));
    }

    [TestCase("replay_20261214T120000_2_0123456789abcdef0123456789abcdef.acreplay.zip", true)]
    [TestCase("replay_20261214T120000_2.acreplay.zip", false)]
    [TestCase("replay_20261214T120000_2_3.acreplay.zip", false)]
    [TestCase("replay_20261214T120000_2_0123456789ABCDEF0123456789abcdef.acreplay.zip", false)]
    [TestCase("replay_20261214T120000_2_0123456789abcdef0123456789abcdef.acreplay.zip.tmp", false)]
    public void RecognisesTheFilesOfAcpitwall(string name, bool managed) =>
        Assert.That(ReplayDriverNames.IsManagedByAcpitwall(name), Is.EqualTo(managed));
}
