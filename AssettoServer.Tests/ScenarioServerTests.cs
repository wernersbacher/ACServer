using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssettoServer.Shared.Network.Packets;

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
        public ConcurrentQueue<string> RefusedRequests { get; } = new();
        /// <summary>The car, and how many cars have sent their first update.</summary>
        public Action<byte, int>? OnFirstUpdate { get; set; }
        public Action<JsonNode>? OnEvent { get; set; }

        private TestServer(bool carData)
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
                CLIENT_SEND_INTERVAL_HZ=18
                MAX_CLIENTS=3
                RESULT_SCREEN_TIME=1
                RACE_OVER_TIME=5

                [PRACTICE]
                INFINITE=1

                [RACE]
                LAPS=4
                WAIT_TIME=1
                IS_OPEN=1

                [WEATHER_0]
                GRAPHICS=3_clear
                BASE_TEMPERATURE_AMBIENT=18
                BASE_TEMPERATURE_ROAD=6
                """);
            File.WriteAllText(Path.Join(cfg, "entry_list.ini"), """
                [CAR_0]
                MODEL=loadtest_car
                SKIN=red

                [CAR_1]
                MODEL=loadtest_car
                SKIN=blue

                [CAR_2]
                MODEL=loadtest_car
                SKIN=green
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

        public static async Task<TestServer> StartAsync(CancellationToken token, bool carData = true)
        {
            var server = new TestServer(carData);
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

        private ProcessStartInfo StartInfo(string program, params string[] arguments) =>
            new("dotnet", [Path.Join(TestContext.CurrentContext.TestDirectory, program), .. arguments])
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
                var body = await JsonNode.ParseAsync(context.Request.InputStream);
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
                        events = new[] { "tyre_compound", "jump_start", "sector_split", "collision", "wrong_way", "jump", "incident", "app_message" }
                    };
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
