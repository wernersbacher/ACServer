using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssettoServer.LoadTest;
using AssettoServer.Server;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Shared;

namespace AssettoServer.Tests;

/// <summary>
/// Plays scenarios of AssettoServer.LoadTest against the real server: both run as processes of their own, the server offline
/// with a UDP plugin and ACPitwall's steward bridge, for which this test listens.
/// </summary>
[Category("Server")]
public class ScenarioServerTests
{
    private const string RaceScenario = """
        {
          "circleRadiusM": 60,
          "drivers": [
            { "name": "Anna", "guid": "76561198000000001", "car": "loadtest_car", "skin": "blue", "steps": [
              { "do": "wait", "for": "session", "session": "race", "timeoutMs": 15000 },
              { "do": "laps", "count": 1, "timeMs": 90000, "driveMs": 1500, "cuts": 2 },
              { "do": "laps", "count": 1, "timeMs": 91000, "driveMs": 1500,
                "during": [{ "do": "collision", "atMs": 500, "with": "Ben", "speedKmh": 45, "stopMs": 150 }] },
              { "do": "laps", "count": 1, "timeMs": 110000, "sectorsMs": [30000, 30000, 50000], "driveMs": 3000,
                "pit": { "stopMs": 800, "tyre": "M" } },
              { "do": "laps", "count": 1, "timeMs": 89000, "driveMs": 1500 },
              { "do": "wait", "for": "results", "timeoutMs": 15000 }
            ] },
            { "name": "Ben", "guid": "76561198000000002", "car": "loadtest_car", "team": "Team B", "steps": [
              { "do": "chat", "text": "hello" },
              { "do": "tyre", "compound": "S" },
              { "do": "wait", "for": "session", "session": "race", "timeoutMs": 15000 },
              { "do": "laps", "count": 2, "timeMs": 92000, "driveMs": 1600 },
              { "do": "leave" },
              { "do": "join", "atMs": 300 },
              { "do": "laps", "until": "sessionEnd", "timeMs": 93000, "driveMs": 1600 },
              { "do": "wait", "for": "results", "timeoutMs": 15000 }
            ] },
            { "name": "Cara", "guid": "76561198000000003", "car": "loadtest_car", "steps": [
              { "do": "wait", "for": "app", "text": "H 1 ", "timeoutMs": 15000 },
              { "do": "app", "text": "Q 1 hello cutReports=1" },
              { "do": "wait", "for": "app", "text": "R 1 200", "timeoutMs": 5000 },
              { "do": "jumpStart", "from": "green" },
              { "do": "laps", "count": 1, "timeMs": 95000, "driveMs": 1700,
                "during": [{ "do": "collision", "atMs": 300, "with": "environment", "speedKmh": 80 }] },
              { "do": "drop", "afterLap": { "driver": "Anna", "lap": 2 } }
            ] }
          ]
        }
        """;

    private const string PracticeScenario = """
        {
          "circleRadiusM": 60,
          "drivers": [
            { "name": "Dora", "guid": "76561198000000004", "car": "loadtest_car", "steps": [
              { "do": "laps", "count": 2, "timeMs": 1200 },
              { "do": "chat", "text": "pit me" },
              { "do": "wait", "for": "chat", "text": "sent" },
              { "do": "jump", "spline": 0.5 },
              { "do": "outage", "ms": 500 },
              { "do": "wrongWay", "ms": 3500 },
              { "do": "chat", "text": "kick me" },
              { "do": "wait", "for": "disconnect", "text": "enough", "timeoutMs": 5000 },
              { "do": "join" },
              { "do": "collision", "with": "Emil", "speedKmh": 5 }
            ] },
            { "name": "Emil", "guid": "76561198000000005", "car": "loadtest_car", "steps": [
              { "do": "join", "afterLap": { "driver": "Dora", "lap": 1 } },
              { "do": "laps", "count": 2, "timeMs": 1200 }
            ] }
          ]
        }
        """;

    private const string UnknownCar = """
        {"drivers": [{"name": "Dora", "guid": "76561198000000004", "car": "other_car", "steps": []}]}
        """;

    // The laps go on until something ends the run
    private const string EndlessLaps = """
        {"drivers": [{"name": "Dora", "guid": "76561198000000004", "car": "loadtest_car",
          "steps": [{"do": "laps", "until": "sessionEnd", "timeMs": 1000}, {"do": "wait", "for": "chat"}]}]}
        """;

    [Test, CancelAfter(90_000)]
    public async Task PlaysAShortRace(CancellationToken token)
    {
        using var server = await TestServer.StartAsync(token);
        // Like ACPitwall: talk to the app of a driver, start the race when everybody is there
        server.OnFirstUpdate = (car, count) =>
        {
            if (car == 2)
                server.SendCommand(new { type = "app_message", carId = 2, guid = "76561198000000003", payload = "H 1 http://127.0.0.1/hello" });
            if (count == 3)
                server.SendCommand(new { type = "next_session" });
        };
        server.OnEvent = e =>
        {
            if (Text(e, "kind") == "app_message" && Text(e, "payload")!.StartsWith("Q 1 hello", StringComparison.Ordinal))
                server.SendCommand(new { type = "app_message", carId = (int)e["carId"]!, guid = Text(e, "guid"), payload = "R 1 200 {}" });
        };

        var (exitCode, output, errors) = await server.PlayAsync(RaceScenario, token);

        Assert.That(exitCode, Is.Zero, string.Join('\n', output.Select(o => o.ToJsonString())) + errors);
        Assert.That(output[^1].ToJsonString(), Does.Contain("\"ok\":true,\"stopped\":false"));

        // The tool: every accepted lap
        Assert.That(output.Where(o => Text(o, "event") == "lap" && Text(o, "driver") == "Anna").Select(o => (int)o["timeMs"]!),
            Is.EqualTo(new[] { 90000, 91000, 110000, 89000 }));
        Assert.That(output.Where(o => Text(o, "event") == "joined" && Text(o, "driver") == "Ben").Select(o => (int)o["carId"]!).Distinct(),
            Has.Exactly(1).Items, "back in the same slot");
        Assert.That(Text(output.Single(o => Text(o, "event") == "joined" && Text(o, "driver") == "Anna"), "skin"), Is.EqualTo("blue"));

        // The incident clip and the end of the session follow the results
        while (server.Events.All(e => Text(e, "kind") != "incident") || server.Feed.All(p => p[0] != (byte)UdpPluginProtocol.EndSession))
            await Task.Delay(50, token);

        // The results file
        using var results = JsonDocument.Parse(await File.ReadAllTextAsync(Directory.GetFiles(Path.Join(server.Folder, "results"), "*_RACE.json").Single(), token));
        var laps = results.RootElement.GetProperty("Laps").EnumerateArray().ToArray();
        var anna = laps.Where(l => l.GetProperty("DriverGuid").GetString() == "76561198000000001").ToArray();
        Assert.That(anna.Select(l => l.GetProperty("LapTime").GetInt32()), Is.EqualTo(new[] { 90000, 91000, 110000, 89000 }));
        Assert.That(anna.Select(l => l.GetProperty("Cuts").GetInt32()), Is.EqualTo(new[] { 2, 0, 0, 0 }));
        Assert.That(anna[2].GetProperty("Sectors").EnumerateArray().Select(s => s.GetInt32()), Is.EqualTo(new[] { 30000, 30000, 50000 }));
        Assert.That(anna[3].GetProperty("Tyre").GetString(), Is.EqualTo("M"));
        Assert.That(laps.Count(l => l.GetProperty("DriverGuid").GetString() == "76561198000000002"), Is.GreaterThanOrEqualTo(3), "before and after the rejoin");
        Assert.That(results.RootElement.GetProperty("Result")[0].GetProperty("DriverName").GetString(), Is.EqualTo("Ben"), "the first to complete four laps");

        // The UDP plugin feed
        var feed = server.Feed.ToArray();
        Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.NewConnection), Is.EqualTo(4), "three drivers and a rejoin");
        Assert.That(feed.Where(p => p[0] == (byte)UdpPluginProtocol.LapCompleted && p[1] == 1)
            .Select(p => (BitConverter.ToInt32(p, 2), p[6])), Is.EqualTo(new[] { (90000, (byte)2), (91000, (byte)0), (110000, (byte)0), (89000, (byte)0) }));
        Assert.That(feed.Any(p => p[0] == (byte)UdpPluginProtocol.CarUpdate && p[1] == 1 && Speed(p) > 100), "a moving car");
        Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.ClientEvent), Is.GreaterThanOrEqualTo(2));

        // The bridge
        Assert.That(server.RefusedRequests, Is.Empty);
        var events = server.Events.ToArray();
        string?[] Kinds(int car) => events.Where(e => (int)e["carId"]! == car).Select(e => Text(e, "kind")).ToArray();
        var contact = events.First(e => Text(e, "kind") == "collision" && (int)e["carId"]! == 1);
        Assert.That(((int?)contact["otherCarId"], (float)contact["speedKmh"]!), Is.EqualTo(((int?)0, 45f)));
        Assert.That(events.Where(e => Text(e, "kind") == "tyre_compound").Select(e => ((int)e["carId"]!, Text(e, "compound"))),
            Is.SupersetOf(new[] { (0, "S"), (1, "M") }));
        Assert.That(Kinds(2), Does.Contain("jump_start").And.Contain("app_message").And.Contain("collision"));
        Assert.That(Kinds(1), Does.Contain("sector_split").And.Contain("incident"));
        Assert.That(events.Select(e => Text(e, "kind")), Has.None.EqualTo("jump").And.None.EqualTo("wrong_way"), "the cars move like cars");
    }

    [Test, CancelAfter(60_000)]
    public async Task ReportsWhatTheServerDoesToADriver(CancellationToken token)
    {
        // Like the test content of ACPitwall, whose cars have no data.acd
        using var server = await TestServer.StartAsync(token, carData: false);

        var (exitCode, output, _) = await server.PlayAsync(PracticeScenario, token, (o, _) =>
        {
            if (Text(o, "event") == "lap" && Text(o, "driver") == "Emil" && (int)o["lap"]! == 1)
                server.SendCommand(new { type = "pit", carId = 1, guid = "76561198000000005" });
            if (Text(o, "event") != "chat" || Text(o, "driver") != "Dora")
                return;
            if (Text(o, "text") == "pit me")
            {
                server.SendCommand(new { type = "pit", carId = 0, guid = "76561198000000004" });
                server.SendCommand(new { type = "message", carId = 0, guid = "76561198000000004", message = "sent" });
            }
            else if (Text(o, "text") == "kick me")
                server.SendCommand(new { type = "kick", carId = 0, guid = "76561198000000004", reason = "enough" });
        });

        Assert.That(exitCode, Is.Zero);
        string?[] Reported(string driver) => output.Where(o => Text(o, "driver") == driver).Select(o => Text(o, "event"))
            .Where(e => e is "lap" or "sentToPits" or "disconnected" or "session").ToArray();
        Assert.That(Reported("Dora"), Is.EqualTo(new[] { "session", "lap", "lap", "sentToPits", "disconnected", "session" }));
        Assert.That(Reported("Emil"), Is.EqualTo(new[] { "session", "lap", "sentToPits", "lap" }), "the lap starts again in the pits");
        Assert.That((bool)output.Single(o => Text(o, "event") == "disconnected")["kicked"]!, Is.True);
        var kinds = server.Events.Select(e => Text(e, "kind")).ToArray();
        Assert.That(kinds, Does.Contain("jump").And.Contain("wrong_way"));
    }

    [Test, CancelAfter(60_000)]
    public async Task FailsWithTheReasonAndEndsOnRequest(CancellationToken token)
    {
        using var server = await TestServer.StartAsync(token);

        var (exitCode, output, _) = await server.PlayAsync(UnknownCar, token);
        Assert.That(exitCode, Is.EqualTo(1));
        var failure = output.Single(o => Text(o, "event") == "failed");
        Assert.That((Text(failure, "driver"), Text(failure, "do")), Is.EqualTo(("Dora", "join")));

        // Closing the standard input is how another program ends the run
        (exitCode, output, _) = await server.PlayAsync(EndlessLaps, token, (o, bot) =>
        {
            if (Text(o, "event") == "lap")
                bot.StandardInput.Close();
        });
        Assert.That(exitCode, Is.Zero);
        Assert.That((bool)output.Last()["stopped"]!, Is.True);

        // The laps end with the server, the step after them cannot be done any more
        (exitCode, output, _) = await server.PlayAsync(EndlessLaps, token, (o, _) =>
        {
            if (Text(o, "event") == "lap")
                server.Stop();
        });
        Assert.That(exitCode, Is.EqualTo(1));
        Assert.That(Text(output.Single(o => Text(o, "event") == "step"), "do"), Is.EqualTo("laps"));
        Assert.That(Text(output.Single(o => Text(o, "event") == "failed"), "reason"), Does.Contain("connection was lost"));
    }

    [Test, CancelAfter(60_000)]
    public async Task OnlyTheListedDriversGetAReservedSlot(CancellationToken token)
    {
        const ulong anna = 76561198000000001;
        using var server = await TestServer.StartAsync(token, reservedFor: $"{anna};76561198000000009");
        using var http = LoadTestRun.CreateHttp(server.Http);
        var info = await LoadTestRun.ReadServerAsync(http, null, null, "", token);
        async Task<BotClient> JoinAsync(ulong guid, string car)
        {
            var client = new BotClient(1, new CollisionLog(), new ForwardLatency(), null, new BotDriver("Bot", guid, "", "", false, TestContext.Out.WriteLine, (_, _) => { }));
            await client.ConnectAsync(server.Http.Address, info.TcpPort, info.UdpPort, car, new LocalContent(server.Folder), "", info.Features, true, token);
            return client;
        }

        var refused = await Assert.ThrowsAsync<JoinRejectedException>(() => JoinAsync(anna + 1, "loadtest_car:2"));
        Assert.That(refused!.Answer, Is.EqualTo(ACServerProtocol.NoSlotsAvailable));
        using var driver = await JoinAsync(anna, "loadtest_car");
        Assert.That(driver.SessionId, Is.EqualTo(2), "her slot, not the first free one");
        using var other = await JoinAsync(anna + 1, "loadtest_car");
        Assert.That(other.SessionId, Is.Zero);

        var open = JsonNode.Parse(await http.GetStringAsync($"JSON|{anna + 1}", token))!["Cars"]!.AsArray().Select(car => (bool)car!["IsEntryList"]!);
        Assert.That(open, Is.EqualTo(new[] { true, true, false }));
    }

    /// <summary>A driver and a player in a spectator slot (docs/spectator-slot.md), who joins while the race is closed.</summary>
    [Test, CancelAfter(60_000)]
    public async Task ASpectatorReceivesEverythingAndNobodyNoticesIt(CancellationToken token)
    {
        const byte camera = 1;
        const ulong cameraGuid = 76561198000000009;
        using var server = await TestServer.StartAsync(token, spectator: cameraGuid);
        using var http = LoadTestRun.CreateHttp(server.Http);
        var info = await LoadTestRun.ReadServerAsync(http, null, null, "", token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new List<Task>();
        async Task<(BotClient Client, ConcurrentQueue<(ACServerProtocol Id, byte First, string? Chat)> Received)> JoinAsync(string name, ulong guid, Task? loaded = null)
        {
            var received = new ConcurrentQueue<(ACServerProtocol, byte, string?)>();
            var client = new BotClient(running.Count + 1, new CollisionLog(), new ForwardLatency(), null,
                new BotDriver(name, guid, "", "", false, TestContext.Out.WriteLine, (id, reader) =>
                {
                    if (id == ACServerProtocol.Chat)
                    {
                        var chat = reader.ReadPacket<ChatMessage>();
                        received.Enqueue((id, chat.SessionId, chat.Message));
                    }
                    else
                        received.Enqueue((id, reader.Buffer.Length > reader.ReadPosition ? reader.Read<byte>() : (byte)0, null));
                }));
            await client.ConnectAsync(server.Http.Address, info.TcpPort, info.UdpPort, "loadtest_car", new LocalContent(server.Folder), "", info.Features, true, token);
            var sample = new LapSample(new Vector3(10 + 10 * running.Count, 0, 0), Vector3.UnitX, 20, 1, 0, 0, 0.1f);
            running.Add(client.RunAsync(() => loaded is { IsCompleted: false } ? null : new CarPose(sample, sample, 20), stop.Token));
            return (client, received);
        }

        var anna = await JoinAsync("Anna", 76561198000000001);
        var ben = await JoinAsync("Ben", 76561198000000002);
        using (anna.Client)
        using (ben.Client)
        {
            Assert.That(new[] { anna.Client.SessionId, ben.Client.SessionId }, Is.EqualTo(new[] { 0, 2 }), "not the spectator slot of the same car");
            await Until(() => anna.Client.PositionsFrom(2) > 0 && ben.Client.PositionsFrom(0) > 0);

            // Nobody waits for a spectator to load, who then gets the session that started meanwhile
            var loaded = new TaskCompletionSource();
            var loading = await JoinAsync("Cam", cameraGuid, loaded.Task);
            using (loading.Client)
            {
                server.SendCommand(new { type = "next_session" });
                await Until(() => anna.Received.Any(p => p.Id == ACServerProtocol.CurrentSessionUpdate));
                Assert.That(loading.Received.Any(p => p.Id == ACServerProtocol.CurrentSessionUpdate), Is.False);
                loaded.SetResult();
                await Until(() => loading.Received.Any(p => p.Id == ACServerProtocol.CurrentSessionUpdate));
                await loading.Client.SendCleanExitAsync(token);
                await Until(() => server.Feed.Count(p => p[0] == (byte)UdpPluginProtocol.ClosedConnection) == 1);
            }

            await Task.Delay(1500, token); // the start of the race closes it
            var closed = await Assert.ThrowsAsync<JoinRejectedException>(() => JoinAsync("Late", 76561198000000003));
            Assert.That(closed!.Answer, Is.EqualTo(ACServerProtocol.SessionClosed));

            var cam = await JoinAsync("Cam", cameraGuid);
            using (cam.Client)
            {
                Assert.That(cam.Client.SessionId, Is.EqualTo(camera));
                await Until(() => cam.Client.PositionsFrom(0) > 20 && cam.Client.PositionsFrom(2) > 20);
                await cam.Client.SendAsync(new CollisionPacket(0, 50, Vector3.Zero), token);
                await cam.Client.SendAsync(new JumpStartPacket(), token);
                await cam.Client.SendAsync(new TyrePacket("S"), token);
                await cam.Client.SendAsync(new SectorPacket(0, 30000, 0), token);
                await cam.Client.SendAsync(new LapPacket(0, 90000, [30000, 30000, 30000], 0, 1), token);
                await cam.Client.SendAsync(new ChatMessage { Message = "hello" }, token);
                await Until(() => anna.Received.Any(p => p.Chat == "Cam: hello" && p.First == 255));
                await Until(() => cam.Received.Any(p => p.Chat == "hello" && p.First == camera));
                await anna.Client.SendAsync(new CollisionPacket(2, 50, Vector3.Zero), token);
                await Until(() => server.Events.Any(e => Text(e, "kind") == "collision"));
                Assert.That((int)JsonNode.Parse(await http.GetStringAsync("INFO", token))!["clients"]!, Is.EqualTo(2));
                await Task.Delay(1500, token); // a round of car updates for the UDP plugin
                await cam.Client.SendCleanExitAsync(token);
                await Until(() => server.Feed.Count(p => p[0] == (byte)UdpPluginProtocol.ClosedConnection) == 2);
                Assert.That(cam.Received.Any(p => p.Id == ACServerProtocol.LapCompleted && p.First == camera), Is.False);
            }

            await Task.Delay(300, token);
            Assert.That(anna.Client.PositionsFrom(camera) + ben.Client.PositionsFrom(camera), Is.Zero);
            Assert.That(anna.Received.Where(p => p.First == camera && p.Id is ACServerProtocol.CarConnected or ACServerProtocol.CarDisconnected
                or ACServerProtocol.SectorSplit or ACServerProtocol.LapCompleted or ACServerProtocol.TyreCompoundChange), Is.Empty);
            Assert.That(server.Events.Where(e => (int)e["carId"]! == camera), Is.Empty);
            Assert.That(server.Positions.SelectMany(p => CarStateSample.Read(p.Body)).Select(s => s.Car).Distinct(), Is.EquivalentTo(new[] { 0, 2 }), "car states");
            var feed = server.Feed.Where(p => p.Length > 1).ToArray();
            Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.CarUpdate && p[1] == camera), Is.Zero);
            Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.CarUpdate && p[1] == 0), Is.GreaterThan(0));
            Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.ClientFirstUpdate && p[1] == camera), Is.EqualTo(2));
            Assert.That(feed.Count(p => p[0] == (byte)UdpPluginProtocol.NewConnection), Is.EqualTo(4), "ACPitwall knows the spectator");

            stop.Cancel();
        }

        await Task.WhenAll(running.Select(task => task.ContinueWith(_ => { }, CancellationToken.None)));

        async Task Until(Func<bool> condition)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!condition())
                await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>The spectator drives, the game puts the car back into its box, and it stays there.</summary>
    [Test, CancelAfter(60_000)]
    public async Task ASpectatorIsSentBackToThePits(CancellationToken token)
    {
        const ulong cameraGuid = 76561198000000009;
        using var server = await TestServer.StartAsync(token, spectator: cameraGuid);
        using var http = LoadTestRun.CreateHttp(server.Http);
        var info = await LoadTestRun.ReadServerAsync(http, null, null, "", token);
        float x = 5, speed = 0;
        int sentToPits = 0;
        var chats = new ConcurrentQueue<string>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var client = new BotClient(1, new CollisionLog(), new ForwardLatency(), null,
            new BotDriver("Cam", cameraGuid, "", "", false, TestContext.Out.WriteLine, (id, reader) =>
            {
                if (id == ACServerProtocol.Chat)
                    chats.Enqueue(reader.ReadPacket<ChatMessage>().Message);
                else if (id == ACServerProtocol.CurrentSessionUpdate)
                {
                    Interlocked.Increment(ref sentToPits);
                    Volatile.Write(ref speed, 0);
                    Volatile.Write(ref x, 5);
                }
            }));
        await client.ConnectAsync(server.Http.Address, info.TcpPort, info.UdpPort, "loadtest_car", new LocalContent(server.Folder), "", info.Features, true, token);
        var run = client.RunAsync(() =>
        {
            // Called for every position update
            float driving = Volatile.Read(ref speed);
            Volatile.Write(ref x, x + driving / 18);
            var sample = new LapSample(new Vector3(Volatile.Read(ref x), 0, 50), Vector3.UnitX, driving, 1, 0, 0, 0.1f);
            return new CarPose(sample, sample, driving);
        }, stop.Token);

        await Task.Delay((int)SpectatorStandstill.SettleMs + 1000, token);
        int before = sentToPits;
        Volatile.Write(ref speed, 10);
        while (sentToPits == before)
            await Task.Delay(50, token);
        while (!chats.Any(chat => chat.Contains("back to the pits")))
            await Task.Delay(50, token);
        await Task.Delay((int)SpectatorStandstill.SettleMs + 1000, token);
        Assert.That(sentToPits, Is.EqualTo(before + 1), "quiet in the pits");
        Assert.That(server.Events.Where(e => Text(e, "kind") is "pit_teleport" or "jump"), Is.Empty);

        await stop.CancelAsync();
        await run.ContinueWith(_ => { }, CancellationToken.None);
    }

    private const string DrivingScenario = """
        {
          "circleRadiusM": 300,
          "drivers": [
            { "name": "Anna", "guid": "76561198000000001", "car": "loadtest_car", "steps": [
              { "do": "laps", "count": 1, "timeMs": 90000, "driveMs": 24000, "pit": { "stopMs": 2000 } },
              { "do": "jump", "spline": 0.5 },
              { "do": "wrongWay", "ms": 1500 }
            ] },
            { "name": "Ben", "guid": "76561198000000002", "car": "loadtest_car", "steps": [
              { "do": "laps", "count": 1, "timeMs": 90000, "driveMs": 20000 },
              { "do": "leave" },
              { "do": "join", "atMs": 300 },
              { "do": "laps", "count": 1, "timeMs": 90000, "driveMs": 5000 }
            ] }
          ]
        }
        """;

    /// <summary>The car states for ACPitwall's 3D view (docs/acpitwall-bridge.md, "Car states"), from clients that send faster than 20 Hz.</summary>
    [Test, CancelAfter(90_000)]
    public async Task SendsTheMovementOfTheCars(CancellationToken token)
    {
        using var server = await TestServer.StartAsync(token, sendRateHz: 30);

        var (exitCode, _, errors) = await server.PlayAsync(DrivingScenario, token);

        Assert.That(exitCode, Is.Zero, errors);
        Assert.That(server.RefusedRequests, Is.Empty);
        var batches = server.Positions.ToArray();
        var cars = batches.SelectMany(b => CarStateSample.Read(b.Body)).GroupBy(s => s.Car).ToDictionary(g => g.Key, g => g.ToArray());
        Assert.That(cars.Keys, Is.EquivalentTo(new[] { 0, 1 }));
        double interval = (batches[^1].At - batches[0].At) / (batches.Length - 1d);
        TestContext.Out.WriteLine($"{batches.Length} batches, one every {interval:F0} ms, {batches.Average(b => b.Body.Length):F0} bytes on average");
        Assert.That(interval, Is.InRange(80, 160));
        Assert.That(batches.Select(b => BitConverter.ToUInt32(b.Body, 4)).Distinct(), Has.Exactly(1).Items, "one session");

        foreach (var (car, samples) in cars)
        {
            var steps = samples.Zip(samples.Skip(1), (from, to) => (From: from, To: to)).ToArray();
            Assert.That(steps.All(s => s.To.TimeMs > s.From.TimeMs), "rising sample times");
            var drives = samples.GroupBy(s => s.Motion).Select(g => g.ToArray()).ToArray();
            Assert.That(drives, Has.Length.EqualTo(2), $"car {car}: one drive before and one after the jump or rejoin");

            var first = drives[0];
            double rate = (first.Length - 1) * 1000d / (first[^1].TimeMs - first[0].TimeMs);
            var moving = drives.SelectMany(d => d.Zip(d.Skip(1), (from, to) => (From: from, To: to)))
                .Where(s => s.From.Velocity.Length() > 5 && s.To.Velocity.Length() > 5 && s.To.TimeMs - s.From.TimeMs < 200).ToArray();
            // the heading of the game: 0 looks along +z, the direction is (-sin, cos)
            var headingErrors = moving.Select(s =>
            {
                var way = Vector3.Normalize(s.To.Position - s.From.Position) * (s.From.Gear == 0 ? -1 : 1);
                var looks = new Vector3(-MathF.Sin(s.From.Rotation.X) - MathF.Sin(s.To.Rotation.X), 0, MathF.Cos(s.From.Rotation.X) + MathF.Cos(s.To.Rotation.X));
                return Math.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(looks), way), -1, 1)) * 180 / Math.PI;
            }).ToArray();
            var speedErrors = moving.Select(s => Math.Abs(Vector3.Distance(s.From.Position, s.To.Position) * 1000 / (s.To.TimeMs - s.From.TimeMs)
                / ((s.From.Velocity.Length() + s.To.Velocity.Length()) / 2) - 1)).Order().ToArray();
            TestContext.Out.WriteLine($"car {car}: {samples.Length} samples, {rate:F2} Hz, steps {steps.Min(s => s.To.TimeMs - s.From.TimeMs)} to {steps.Max(s => s.To.TimeMs - s.From.TimeMs)} ms, "
                + $"heading off by at most {headingErrors.Max():F2} degrees, speed off by {speedErrors[speedErrors.Length / 2]:P1} (median), steer {samples.Min(s => s.Steer)} to {samples.Max(s => s.Steer)}");
            Assert.That(rate, Is.InRange(17.5, 20.3));
            Assert.That(headingErrors.Max(), Is.LessThan(3));
            Assert.That(speedErrors[speedErrors.Length / 2], Is.LessThan(0.05));
            // from the pits to the finish line and the lap turn to the same side on the circle (against the sun seen from above: the wheel to the right)
            Assert.That(moving.Average(s => s.From.Steer - 127d), Is.InRange(5, 15), "about 8 degrees of the wheel for a radius of 300 m");
            Assert.That(moving.All(s => Math.Abs(s.From.WheelSpeed * 0.33 - s.From.Velocity.Length() * (s.From.Gear == 0 ? -1 : 1)) < s.From.Velocity.Length() * 0.2 + 1), "wheels");
            Assert.That(samples.Where(s => s.Velocity.Length() == 0).All(s => s is { WheelSpeed: 0, Gear: 1 }));
        }

        Assert.That(cars[0].Any(s => s.Gear == 0) || cars[1].Any(s => s.Gear == 0), "backwards in the reverse gear");
        Assert.That(cars.Values.All(c => c.Any(s => s.Velocity.Length() == 0)), "stands in the pits");
    }

    [Test, CancelAfter(60_000)]
    public async Task SendsNoMovementWhileNobodyAsks(CancellationToken token)
    {
        using var server = await TestServer.StartAsync(token);
        int before = 0, after = 0;

        var (exitCode, _, _) = await server.PlayAsync(EndlessLaps, token, (o, bot) =>
        {
            if (Text(o, "event") != "lap" || (int)o["lap"]! is not (2 or 5 or 6))
                return;
            switch ((int)o["lap"]!)
            {
                case 2:
                    server.WantsPositions = false;
                    break;
                case 5: // the poll is answered within a second
                    before = server.Positions.Count;
                    break;
                case 6:
                    after = server.Positions.Count;
                    bot.StandardInput.Close();
                    break;
            }
        });

        Assert.That(exitCode, Is.Zero);
        Assert.That(before, Is.GreaterThan(5));
        Assert.That(after, Is.EqualTo(before));
    }

    /// <summary>An entry of POST /positions, read independently of the server's code.</summary>
    private readonly record struct CarStateSample(int Car, int Flags, int Motion, long TimeMs, Vector3 Position, Vector3 Rotation, Vector3 Velocity,
        double WheelSpeed, int Steer, int Gear, int Gas, int Rpm, float Spline)
    {
        public static IEnumerable<CarStateSample> Read(byte[] body)
        {
            int count = BitConverter.ToUInt16(body, 2);
            Assert.That((body[0], body[1], body.Length), Is.EqualTo((1, 0, 24 + 44 * count)));
            long serverTime = BitConverter.ToInt64(body, 8);
            Assert.That(Math.Abs(BitConverter.ToInt64(body, 16) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), Is.LessThan(90_000));
            for (int i = 0; i < count; i++)
            {
                int at = 24 + 44 * i;
                float F32(int offset) => BitConverter.ToSingle(body, at + offset);
                float F16(int offset) => (float)BitConverter.ToHalf(body, at + offset);
                int wheel = body[at + 30] - 100;
                yield return new CarStateSample(body[at], body[at + 1], BitConverter.ToUInt16(body, at + 2), serverTime + BitConverter.ToInt16(body, at + 4),
                    new Vector3(F32(6), F32(10), F32(14)), new Vector3(F16(18), F16(20), F16(22)), new Vector3(F16(24), F16(26), F16(28)),
                    (Math.Pow(10, Math.Abs(wheel) / 20d) - 1) * Math.Sign(wheel), body[at + 34], body[at + 35], body[at + 36],
                    BitConverter.ToUInt16(body, at + 38), F32(40));
            }
        }
    }

    private static string? Text(JsonNode node, string property) => (string?)node[property];

    private static double Speed(byte[] carUpdate) =>
        Math.Sqrt(Enumerable.Range(0, 3).Sum(i => Math.Pow(BitConverter.ToSingle(carUpdate, 14 + 4 * i), 2)));

    /// <summary>The server with a synthetic car and track, and what it sends to its UDP plugin and to ACPitwall.</summary>
    private sealed class TestServer : IDisposable
    {
        private const string Token = "scenario-test-token";

        private readonly HttpListener _bridge = new();
        private readonly UdpClient _plugin = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly ConcurrentQueue<object> _commands = new();
        private readonly StringBuilder _log = new();
        private readonly int _httpPort;
        private Process? _process;
        private readonly TaskCompletionSource _bridgeReady = new();
        private int _polls;
        private int _firstUpdates;
        private int _commandId;

        public string Folder { get; } = Directory.CreateTempSubdirectory("assettoserver-scenario-").FullName;
        public ConcurrentQueue<byte[]> Feed { get; } = new();
        public ConcurrentQueue<JsonNode> Events { get; } = new();
        /// <summary>The batches of POST /positions and when they arrived.</summary>
        public ConcurrentQueue<(long At, byte[] Body)> Positions { get; } = new();
        /// <summary>Whether the bridge asks for car_states.</summary>
        public volatile bool WantsPositions = true;
        public ConcurrentQueue<string> RefusedRequests { get; } = new();
        /// <summary>The car, and how many cars have sent their first update.</summary>
        public Action<byte, int>? OnFirstUpdate { get; set; }
        public Action<JsonNode>? OnEvent { get; set; }

        private TestServer(bool carData, ulong? spectator, string reservedFor, int sendRateHz)
        {
            int gamePort = FreePort(), pluginPort = FreePort(), bridgePort = FreePort();
            _httpPort = FreePort();
            string cfg = Directory.CreateDirectory(Path.Join(Folder, "cfg")).FullName;
            File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), $"""
                [SERVER]
                NAME=Scenario test
                TRACK=loadtest
                TCP_PORT={gamePort}
                UDP_PORT={gamePort}
                HTTP_PORT={_httpPort}
                UDP_PLUGIN_LOCAL_PORT={pluginPort}
                UDP_PLUGIN_ADDRESS=127.0.0.1:{((IPEndPoint)_plugin.Client.LocalEndPoint!).Port}
                REGISTER_TO_LOBBY=0
                CLIENT_SEND_INTERVAL_HZ={sendRateHz}
                MAX_CLIENTS=3
                RESULT_SCREEN_TIME=1
                RACE_OVER_TIME=5

                [PRACTICE]
                INFINITE=1

                [RACE]
                LAPS=4
                WAIT_TIME=1
                IS_OPEN={(spectator == null ? 1 : 0)}

                [WEATHER_0]
                GRAPHICS=3_clear
                BASE_TEMPERATURE_AMBIENT=18
                BASE_TEMPERATURE_ROAD=6
                """);
            File.WriteAllText(Path.Join(cfg, "entry_list.ini"), $"""
                [CAR_0]
                MODEL=loadtest_car
                SKIN=red

                [CAR_1]
                MODEL=loadtest_car
                SKIN=blue
                {(spectator == null ? "" : $"SPECTATOR_MODE=1\nGUID={spectator}")}

                [CAR_2]
                MODEL=loadtest_car
                SKIN=green
                GUID={reservedFor}
                """);
            File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), """
                UseSteamAuth: false
                EnableServerDetails: false
                EnableWeatherFx: false
                MinimumCSPVersion: 3424
                EnableClientMessages: true
                EnableLegacyPluginInterface: true
                IgnoreConfigurationErrors:
                  MissingTrackParams: true
                  MissingCarChecksums: true
                """);
            Write("content/tracks/loadtest/data/surfaces.ini", "\n[SURFACE_0]\nKEY=ROAD");
            Write("content/cars/loadtest_car/ui/ui_car.json", "{}");
            if (carData)
                Write("content/cars/loadtest_car/data.acd", "car");

            _bridge.Prefixes.Add($"http://127.0.0.1:{bridgePort}/");
            _bridge.Start();
            BridgeUrl = $"http://127.0.0.1:{bridgePort}/finish";
        }

        private string BridgeUrl { get; }
        public IPEndPoint Http => new(IPAddress.Loopback, _httpPort);

        public static async Task<TestServer> StartAsync(CancellationToken token, bool carData = true, ulong? spectator = null, string reservedFor = "", int sendRateHz = 18)
        {
            var server = new TestServer(carData, spectator, reservedFor, sendRateHz);
            try
            {
                _ = server.ReceiveFeedAsync();
                _ = server.AnswerBridgeAsync();
                server.Start();
                using var http = new HttpClient();
                while (true)
                {
                    if (server._process!.HasExited)
                        throw new IOException("The server did not start.");
                    try
                    {
                        await http.GetStringAsync($"http://127.0.0.1:{server._httpPort}/INFO", token);
                        await server._bridgeReady.Task.WaitAsync(token);
                        return server;
                    }
                    catch (HttpRequestException)
                    {
                        await Task.Delay(100, token);
                    }
                }
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }

        private void Start()
        {
            var start = StartInfo("AssettoServer.dll", "--offline");
            foreach (string name in new[] { "STATE", "CONFIGURATION", "CACHE", "LOGS" })
                start.Environment[$"{name}_DIRECTORY"] = name switch { "STATE" => Folder, "CONFIGURATION" => Path.Join(Folder, "cfg"), _ => Path.Join(Folder, name) };
            start.Environment["ACPITWALL_STEWARD_URL"] = BridgeUrl;
            start.Environment["ACPITWALL_STEWARD_TOKEN"] = Token;
            start.Environment["ACPITWALL_STEWARD_PROTOCOL"] = "2";
            _process = Process.Start(start)!;
            _process.StandardInput.Close();
            _process.OutputDataReceived += (_, line) => Log(line.Data);
            _process.ErrorDataReceived += (_, line) => Log(line.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        /// <summary>Runs the scenario to its end.</summary>
        public async Task<(int ExitCode, List<JsonObject> Output, string Errors)> PlayAsync(string scenario, CancellationToken token,
            Action<JsonObject, Process>? onOutput = null)
        {
            string file = Path.Join(Folder, "scenario.json");
            await File.WriteAllTextAsync(file, scenario, token);
            using var bots = Process.Start(StartInfo("AssettoServer.LoadTest.dll", "--scenario", file, "--stop-with-stdin",
                "--http-port", _httpPort.ToString(), "--content", Folder))!;
            try
            {
                var errors = bots.StandardError.ReadToEndAsync(token);
                var output = new List<JsonObject>();
                while (await bots.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    TestContext.Out.WriteLine(line);
                    output.Add(JsonNode.Parse(line)!.AsObject());
                    onOutput?.Invoke(output[^1], bots);
                }

                await bots.WaitForExitAsync(token);
                return (bots.ExitCode, output, await errors);
            }
            finally
            {
                if (!bots.HasExited)
                    bots.Kill();
            }
        }

        // With the runtime of the tests: the Release build of the server is self-contained, but its runtime is not copied here
        private ProcessStartInfo StartInfo(string program, params string[] arguments) =>
            new("dotnet", ["exec",
                "--runtimeconfig", Path.Join(TestContext.CurrentContext.TestDirectory, "AssettoServer.Tests.runtimeconfig.json"),
                "--depsfile", Path.Join(TestContext.CurrentContext.TestDirectory, "AssettoServer.Tests.deps.json"),
                Path.Join(TestContext.CurrentContext.TestDirectory, program), .. arguments])
            {
                WorkingDirectory = Folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

        public void SendCommand(object command)
        {
            var node = JsonSerializer.SerializeToNode(command)!;
            node["id"] = $"command-{Interlocked.Increment(ref _commandId)}";
            _commands.Enqueue(node);
        }

        private async Task ReceiveFeedAsync()
        {
            try
            {
                while (true)
                {
                    byte[] packet = (await _plugin.ReceiveAsync()).Buffer;
                    Feed.Enqueue(packet);
                    if (packet[0] == (byte)UdpPluginProtocol.ClientFirstUpdate)
                        OnFirstUpdate?.Invoke(packet[1], ++_firstUpdates);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // The test is over
            }
        }

        private async Task AnswerBridgeAsync()
        {
            try
            {
                while (true)
                    _ = AnswerAsync(await _bridge.GetContextAsync());
            }
            catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException)
            {
                // The test is over
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            try
            {
                string path = context.Request.Url!.AbsolutePath;
                var content = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(content);
                var body = path == "/positions" ? null : JsonNode.Parse(content.ToArray());
                object answer = new { };
                if (context.Request.Headers["Authorization"] != $"Bearer {Token}" || context.Request.Headers["X-ACPitwall-Steward-Protocol"] != "2")
                {
                    RefusedRequests.Enqueue(path);
                    context.Response.StatusCode = 401;
                }
                else if (path == "/commands")
                {
                    // The first answer tells the server the events, the second poll that it knows them
                    if (Interlocked.Increment(ref _polls) == 2)
                        _bridgeReady.SetResult();
                    for (int i = 0; i < 20 && _polls > 1 && _commands.IsEmpty; i++)
                        await Task.Delay(50);
                    var commands = new List<object>();
                    while (_commands.TryDequeue(out var command))
                        commands.Add(command);
                    answer = new
                    {
                        commands,
                        events = new[] { "tyre_compound", "jump_start", "sector_split", "collision", "wrong_way", "jump", "incident", "app_message", WantsPositions ? "car_states" : "" }
                    };
                }
                else if (path == "/positions")
                {
                    if (context.Request.ContentType != "application/octet-stream")
                        RefusedRequests.Enqueue($"{path} {context.Request.ContentType}");
                    Positions.Enqueue((Environment.TickCount64, content.ToArray()));
                    context.Response.StatusCode = 204;
                }
                else if (path == "/events")
                {
                    foreach (var e in body!["events"]!.AsArray())
                    {
                        Events.Enqueue(e!);
                        OnEvent?.Invoke(e!);
                    }

                    context.Response.StatusCode = 204;
                }

                if (context.Response.StatusCode == 200)
                    context.Response.OutputStream.Write(JsonSerializer.SerializeToUtf8Bytes(answer));
                context.Response.Close();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException)
            {
                // The server or the test ended meanwhile
            }
        }

        private void Log(string? line)
        {
            lock (_log)
                _log.AppendLine(line);
        }

        private void Write(string path, string text)
        {
            string file = Path.Join(Folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        // Windows reserves port ranges for TCP and UDP separately, and the game port is used for both
        private static int FreePort()
        {
            while (true)
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var address = (IPEndPoint)listener.LocalEndpoint;
                try
                {
                    using var udp = new UdpClient(address);
                    return address.Port;
                }
                catch (SocketException)
                {
                    // Try the next one
                }
            }
        }

        public void Stop()
        {
            if (_process is { HasExited: false })
                _process.Kill();
            _process?.WaitForExit();
        }

        public void Dispose()
        {
            Stop();
            _process?.Dispose();
            _bridge.Close();
            _plugin.Dispose();
            lock (_log)
            {
                if (TestContext.CurrentContext.Result.Outcome.Status != NUnit.Framework.Interfaces.TestStatus.Passed)
                    TestContext.Out.WriteLine(_log);
            }

            Directory.Delete(Folder, true);
        }
    }
}
