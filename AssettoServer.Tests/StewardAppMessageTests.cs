using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Server;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Tests;

public class StewardAppPacketTests
{
    [Test]
    public void TheOnlineEventHasOneStringFieldAndTheACPitwallKey()
    {
        var info = OnlineEventGenerator.ParseClientMessage(typeof(StewardAppPacket));

        // the app declares { ac.StructItem.key('ACPitwall_steward'), frame = ac.StructItem.string(1000) }
        Assert.That(info.Structure, Is.EqualTo("char frame[1000];//ACPitwall_steward"));
        Assert.That(StewardAppPacket.PacketType, Is.EqualTo(info.PacketType));
        TestContext.Out.WriteLine($"ACPitwall_steward packet type 0x{info.PacketType:X8}");
    }

    [Test]
    public void APacketToTheAppIsALuaMessageFromTheServerWithTheFrameUnpadded()
    {
        var buffer = new byte[2048];
        var writer = new PacketWriter(buffer);
        var length = writer.WritePacket(new StewardAppPacket { Frame = "7.0.1:R 1 200 {}" });

        Assert.That(buffer[0], Is.EqualTo((byte)ACServerProtocol.Extended));
        Assert.That(buffer[2], Is.EqualTo(255), "sent by the server");
        Assert.That(BitConverter.ToUInt16(buffer, 3), Is.EqualTo((ushort)CSPClientMessageType.LuaMessage));
        Assert.That(BitConverter.ToUInt32(buffer, 5), Is.EqualTo(StewardAppPacket.PacketType));
        Assert.That(length, Is.EqualTo(9 + "7.0.1:R 1 200 {}".Length), "the last field is not padded");

        var reader = new PacketReader(null, buffer.AsMemory(9, length - 9));
        Assert.That(reader.ReadPacket<StewardAppPacket>().Frame, Is.EqualTo("7.0.1:R 1 200 {}"));
    }

    [Test]
    public void AFrameOfTheAppIsReadToItsNul()
    {
        // the app always sends the whole 1000 bytes
        var data = new byte[1000];
        Encoding.ASCII.GetBytes("3.0.1:Q 1 hello cutReports=1").CopyTo(data, 0);

        var reader = new PacketReader(null, data);
        Assert.That(reader.ReadPacket<StewardAppPacket>().Frame, Is.EqualTo("3.0.1:Q 1 hello cutReports=1"));
    }
}

public class StewardAppFrameTests
{
    [Test]
    public void SplitsLongMessagesAndParsesThemBack()
    {
        var message = new string('a', StewardAppFrames.MaxChunk * 2 + 10);
        var frames = StewardAppFrames.Split(65535, message);

        Assert.That(frames, Has.Count.EqualTo(3));
        Assert.That(frames.Max(f => f.Length), Is.LessThan(StewardAppFrames.FrameCapacity), "room for the NUL");

        var joined = new StringBuilder();
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.That(StewardAppFrames.TryParse(frames[i], out var msg, out var part, out var parts, out var data), Is.True);
            Assert.That((msg, part, parts), Is.EqualTo(((ushort)65535, i, 3)));
            joined.Append(data);
        }

        Assert.That(joined.ToString(), Is.EqualTo(message));
        Assert.That(StewardAppFrames.Split(1, ""), Is.EqualTo(new[] { "1.0.1:" }), "an empty message is one frame");
    }

    [TestCase("")]
    [TestCase("no header")]
    [TestCase("1.0:x")]
    [TestCase("1.1.1:x")]
    [TestCase("1.0.0:x")]
    [TestCase("1.0.256:x")]
    [TestCase("65536.0.1:x")]
    [TestCase("-1.0.1:x")]
    [TestCase("1.0.1:café")]
    [TestCase("1.0.1:line\nbreak")]
    public void RefusesMalformedFrames(string frame)
    {
        Assert.That(StewardAppFrames.TryParse(frame, out _, out _, out _, out _), Is.False);
    }

    [Test]
    public void RefusesAFrameWithMoreThanAChunk()
    {
        Assert.That(StewardAppFrames.TryParse("1.0.1:" + new string('x', StewardAppFrames.MaxChunk + 1), out _, out _, out _, out _), Is.False);
    }
}

public class StewardAppInboxTests
{
    private const ulong Driver = 76561198000000001;

    [Test]
    public void PutsTheFramesOfAMessageTogether()
    {
        var inbox = new StewardAppInbox(() => 0);

        Assert.That(inbox.Add(1, Driver, "4.0.2:Q 1 heart"), Is.Null);
        Assert.That(inbox.Add(1, Driver, "4.1.2:beat token=x"), Is.EqualTo("Q 1 heartbeat token=x"));
        Assert.That(inbox.Add(1, Driver, "5.0.1:Q 2 cut"), Is.EqualTo("Q 2 cut"));
    }

    [Test]
    public void KeepsTheMessagesOfCarsApart()
    {
        var inbox = new StewardAppInbox(() => 0);

        inbox.Add(1, Driver, "4.0.2:car one ");
        inbox.Add(2, Driver + 1, "9.0.2:car two ");

        Assert.That(inbox.Add(1, Driver, "4.1.2:done"), Is.EqualTo("car one done"));
        Assert.That(inbox.Add(2, Driver + 1, "9.1.2:done"), Is.EqualTo("car two done"));
    }

    [Test]
    public void AFrameOutOfOrderDropsTheMessage()
    {
        var inbox = new StewardAppInbox(() => 0);

        inbox.Add(1, Driver, "4.0.3:a");
        Assert.That(inbox.Add(1, Driver, "4.2.3:c"), Is.Null, "part 1 is missing");
        Assert.That(inbox.Add(1, Driver, "4.1.3:b"), Is.Null, "the message was dropped");
        Assert.That(inbox.Add(1, Driver, "5.1.2:x"), Is.Null, "no message started");
        Assert.That(inbox.Refused, Is.EqualTo(3));
        Assert.That(inbox.Add(1, Driver, "6.0.1:fresh"), Is.EqualTo("fresh"), "a new message starts over");
    }

    [Test]
    public void RefusesMessagesAboveTheLimit()
    {
        var inbox = new StewardAppInbox(() => 0);
        var frames = StewardAppFrames.Split(1, new string('x', StewardAppInbox.MaxMessage + 1));

        Assert.That(frames.Select(f => inbox.Add(1, Driver, f)).All(m => m == null), Is.True);
        Assert.That(inbox.Refused, Is.EqualTo(1));
    }

    [Test]
    public void LimitsTheFramesOfACar()
    {
        var now = 0L;
        var inbox = new StewardAppInbox(() => now);

        var accepted = Enumerable.Range(0, 100).Count(i => inbox.Add(1, Driver, $"{i}.0.1:m") != null);
        Assert.That(accepted, Is.EqualTo((int)StewardAppInbox.BurstFrames));
        Assert.That(inbox.Add(2, Driver + 1, "1.0.1:other car"), Is.Not.Null, "another car has its own budget");

        now += 1000;
        accepted = Enumerable.Range(0, 100).Count(i => inbox.Add(1, Driver, $"{i}.0.1:m") != null);
        Assert.That(accepted, Is.EqualTo((int)StewardAppInbox.FramesPerSecond), "a second later the refill");
    }

    [Test]
    public void ForgetsTheStateOfADriverWhoLeft()
    {
        var inbox = new StewardAppInbox(() => 0);

        inbox.Add(1, Driver, "4.0.2:half");
        inbox.Forget(1, Driver);

        Assert.That(inbox.Add(1, Driver, "4.1.2:rest"), Is.Null);
    }
}

public class StewardAppMessagesTests
{
    private const ulong Driver = 76561198000000001;

    private static (StewardAppMessages Messages, StewardEventQueue Queue) Create(bool enabled = true, bool wanted = true)
    {
        var queue = new StewardEventQueue();
        if (wanted)
            queue.SetWanted([StewardEventKinds.AppMessage]);
        return (new StewardAppMessages(queue, null, enabled, () => 0), queue);
    }

    [Test]
    public void ACompleteMessageGoesToACPitwallWithTheCarAndDriverOfTheConnection()
    {
        var (messages, queue) = Create();

        Assert.That(messages.Receive(3, Driver, "1.0.1:Q 1 hello guid=76561198999999999&cutReports=1"), Is.True);

        var evt = queue.Take(10).Events.Single();
        Assert.That(evt.Kind, Is.EqualTo("app_message"));
        Assert.That(evt.CarId, Is.EqualTo(3));
        Assert.That(evt.Guid, Is.EqualTo("76561198000000001"), "the SteamID of the session, not of the message");
        Assert.That(evt.Payload, Is.EqualTo("Q 1 hello guid=76561198999999999&cutReports=1"));

        var json = JsonSerializer.Serialize(evt, StewardCommandJson.Options);
        Assert.That(json, Does.Contain("\"payload\":\"Q 1 hello"));
        Assert.That(json, Does.Not.Contain("compound"));
    }

    [Test]
    public void NothingGoesWithoutTheBridgeAWishOrADriver()
    {
        var (disabled, disabledQueue) = Create(enabled: false);
        Assert.That(disabled.Receive(3, Driver, "1.0.1:x"), Is.False);
        Assert.That(disabledQueue.Count, Is.Zero);

        var (unwanted, unwantedQueue) = Create(wanted: false);
        Assert.That(unwanted.Receive(3, Driver, "1.0.1:x"), Is.False, "ACPitwall did not ask for app messages");
        Assert.That(unwantedQueue.Count, Is.Zero);

        var (messages, queue) = Create();
        Assert.That(messages.Receive(3, 0, "1.0.1:x"), Is.False, "no SteamID yet");
        Assert.That(messages.Receive(3, Driver, null), Is.False);
        Assert.That(queue.Count, Is.Zero);
    }

    [Test]
    public void FramesForTheAppAreNumberedAndOnlyPrintableAscii()
    {
        var (messages, _) = Create();

        var first = messages.Frames("R 1 200 {}")!;
        var second = messages.Frames(new string('x', 2000))!;

        Assert.That(first, Is.EqualTo(new[] { "0.0.1:R 1 200 {}" }));
        Assert.That(second, Has.Count.EqualTo(3));
        Assert.That(second[0], Does.StartWith("1.0.3:"));
        Assert.That(messages.Frames("café"), Is.Null);
        Assert.That(messages.Frames(new string('x', StewardAppMessages.MaxOutgoing + 1)), Is.Null);
    }

    [Test]
    public void FramesGoOnlyWhereTheOutgoingQueueHasRoomForAllOfThem()
    {
        var (messages, _) = Create();
        var sent = new List<string>();
        var largest = new string('x', StewardAppMessages.MaxOutgoing);
        var frames = (StewardAppMessages.MaxOutgoing + StewardAppFrames.MaxChunk - 1) / StewardAppFrames.MaxChunk;

        Assert.That(messages.Send(() => 0, sent.Add, largest), Is.EqualTo(StewardAppSendResult.Sent), "the largest message fits into an idle queue");
        Assert.That(sent, Has.Count.EqualTo(frames));
        Assert.That(frames, Is.LessThanOrEqualTo(StewardAppMessages.MaxQueuedWithFrames));

        sent.Clear();
        Assert.That(messages.Send(() => StewardAppMessages.MaxQueuedWithFrames - frames + 1, sent.Add, largest), Is.EqualTo(StewardAppSendResult.Busy),
            "a slow client is not disconnected by a full queue: nothing is sent");
        Assert.That(sent, Is.Empty);

        Assert.That(messages.Send(() => StewardAppMessages.MaxQueuedWithFrames - 1, sent.Add, "R 1 200 {}"), Is.EqualTo(StewardAppSendResult.Sent));
        Assert.That(messages.Send(() => StewardAppMessages.MaxQueuedWithFrames, sent.Add, "R 1 200 {}"), Is.EqualTo(StewardAppSendResult.Busy));
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(StewardAppMessages.MaxQueuedWithFrames, Is.LessThan(AssettoServer.Network.Tcp.ACTcpClient.OutgoingPacketCapacity),
            "room stays for the game's packets");

        var (disabled, _) = Create(enabled: false);
        Assert.That(disabled.Send(() => 0, sent.Add, "x"), Is.EqualTo(StewardAppSendResult.Stale));
    }
}

public class StewardAppMessageCommandTests
{
    private const ulong Driver = 76561198000000001;

    private sealed class AppTarget : IStewardCommandTarget
    {
        public List<string> Sent { get; } = [];
        public bool Supported { get; set; } = true;

        public int CarCount => 3;
        public ulong? DriverGuid(int carId) => carId == 1 ? Driver : null;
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
        public bool AppMessagesSupported => Supported;

        public StewardAppSendResult Result { get; set; } = StewardAppSendResult.Sent;

        public StewardAppSendResult SendAppMessage(int carId, ulong guid, string payload)
        {
            if (Result == StewardAppSendResult.Sent)
                Sent.Add($"{carId} {guid} {payload}");
            return Result;
        }
    }

    [Test]
    public async Task AFullOutgoingQueueIsBusyNotOk()
    {
        var target = new AppTarget { Result = StewardAppSendResult.Busy };
        var executor = new StewardCommandExecutor(target);

        var result = await executor.ExecuteAsync(AppMessage("b1", "R 1 200 {}"));

        Assert.That(result.Ok, Is.False);
        Assert.That(result.Error, Is.EqualTo(StewardCommandErrors.Busy));
        Assert.That(target.Sent, Is.Empty);
    }

    private static StewardCommand AppMessage(string id, string? payload, int carId = 1, ulong guid = Driver) =>
        new(id, StewardCommandTypes.AppMessage, carId, guid.ToString(), Payload: payload);

    [Test]
    public async Task DeliversTheMessageToTheCarOfTheDriver()
    {
        var target = new AppTarget();
        var executor = new StewardCommandExecutor(target);

        var result = await executor.ExecuteAsync(AppMessage("a1", "R 1 200 {\"carId\":1}"));

        Assert.That(result.Ok, Is.True, result.Detail);
        Assert.That(target.Sent, Is.EqualTo(new[] { $"1 {Driver} R 1 200 {{\"carId\":1}}" }));
    }

    [Test]
    public async Task RefusesOtherDriversBadPayloadsAndBuildsWithoutAppMessages()
    {
        var target = new AppTarget();
        var executor = new StewardCommandExecutor(target);

        Assert.That((await executor.ExecuteAsync(AppMessage("s", "x", guid: Driver + 1))).Error, Is.EqualTo(StewardCommandErrors.StaleCar));
        Assert.That((await executor.ExecuteAsync(AppMessage("n", "x", carId: 2))).Error, Is.EqualTo(StewardCommandErrors.NotConnected));
        Assert.That((await executor.ExecuteAsync(AppMessage("e", ""))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(AppMessage("u", "café"))).Error, Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That((await executor.ExecuteAsync(AppMessage("l", new string('x', StewardAppMessages.MaxOutgoing + 1)))).Error,
            Is.EqualTo(StewardCommandErrors.Invalid));
        Assert.That(target.Sent, Is.Empty);

        target.Supported = false;
        Assert.That((await executor.ExecuteAsync(AppMessage("off", "x"))).Error, Is.EqualTo(StewardCommandErrors.UnknownType));
    }

    [Test]
    public async Task AppMessagesAreOfferedOnlyWhileTheyAreOn()
    {
        foreach (var supported in new[] { true, false })
        {
            var polls = new List<(string[] Commands, string[] Events)>();
            using var stop = new CancellationTokenSource();
            using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                polls.Add((body.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()!).ToArray(),
                    body.RootElement.GetProperty("eventCapabilities").EnumerateArray().Select(e => e.GetString()!).ToArray()));
                if (polls.Count == 1)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"commands":[],"events":["app_message","tyre_compound"]}""", Encoding.UTF8, "application/json")
                    };
                stop.Cancel();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }));
            var queue = new StewardEventQueue();
            var channel = new StewardCommandChannel(bridge, new StewardCommandExecutor(new AppTarget { Supported = supported }),
                (_, _) => Task.CompletedTask, queue);

            await channel.RunAsync(stop.Token);

            Assert.That(polls[0].Commands.Contains("app_message"), Is.EqualTo(supported));
            Assert.That(polls[0].Events.Contains("app_message"), Is.EqualTo(supported));
            Assert.That(queue.IsWanted("app_message"), Is.True, "the wish is kept; without app messages nothing is ever queued");
        }
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
