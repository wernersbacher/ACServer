using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using AssettoServer.Shared.Network.Http.Responses;

namespace AssettoServer.LoadTest;

internal sealed record RunOptions(IPEndPoint Http, ushort? TcpPort, ushort? UdpPort, int Bots, TimeSpan Duration,
    string ContentRoot, string? Car, string Password, ushort? ObserverPort, bool Drive, bool Spread, bool Roam, GhostScenario? Ghost);

/// <summary>What the server says about itself over HTTP, and the client features to join with.</summary>
internal sealed record ServerInfo(InfoResponse Info, EntryListResponse Entries, ushort TcpPort, ushort UdpPort, string Features);

internal static class LoadTestRun
{
    public static async Task RunAsync(RunOptions options, CancellationToken token)
    {
        using var http = CreateHttp(options.Http);
        var (info, entries, tcpPort, udpPort, features) = await ReadServerAsync(http, options.TcpPort, options.UdpPort, options.Password, token);

        string[] cars = (entries.Cars ?? []).Where(slot => slot.IsEntryList && !slot.IsConnected
                && (options.Car == null || slot.Model == options.Car))
            .Select(slot => slot.Model).Take(options.Bots).ToArray();
        int free = Math.Min(cars.Length, info.MaxClients - info.Clients);
        if (free < options.Bots)
            throw new IOException($"Only {Math.Max(0, free)} open slots match the request for {options.Bots} drivers.");
        if (cars.Any(model => !LocalContent.IsFileName(model) || Encoding.UTF8.GetByteCount(model) > byte.MaxValue))
            throw new IOException("The server advertised an invalid car model identifier.");

        Console.WriteLine($"Target {info.Name}: HTTP {options.Http}, TCP {tcpPort}, UDP {udpPort}, {options.Bots} driver(s).");

        using var observer = options.ObserverPort is ushort port ? new UdpClient(new IPEndPoint(IPAddress.Loopback, port)) : null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var content = new LocalContent(options.ContentRoot);
        var drivers = new List<BotClient>(options.Bots);
        var collisions = new CollisionLog();
        var latency = new ForwardLatency();
        try
        {
            TrackLap? lap = null;
            IDrivePath[]? routes = null;
            SpawnPose[]? spawns = null;
            for (int i = 0; i < cars.Length; i++)
            {
                var driver = new BotClient(i + 1, collisions, latency, options.Ghost?.Affects(i + 1) == true ? options.Ghost : null);
                drivers.Add(driver);
                await driver.ConnectAsync(options.Http.Address, tcpPort, udpPort, cars[i], content,
                    options.Password, features, options.UdpPort == null, stop.Token);
                if (options.Drive)
                {
                    lap ??= TrackLap.Load(options.ContentRoot, driver.TrackName, driver.TrackConfig);
                    driver.UsePath(lap, (i + 0.5) / cars.Length * lap.Length);
                }
                else if (options.Roam)
                {
                    if (routes == null)
                    {
                        var network = RoamNetwork.Load(options.ContentRoot, driver.TrackName, driver.TrackConfig);
                        routes = network.BuildRoutes(cars.Length);
                        Console.WriteLine($"Roam network: {network.SplineCount} splines, {network.PointCount} points, "
                                          + $"{network.JunctionCount} junctions.");
                    }

                    driver.UsePath(routes[i], 0d);
                }
                else if (options.Spread)
                {
                    spawns ??= SpawnField.Build(options.ContentRoot, driver.TrackName, driver.TrackConfig, cars.Length);
                    driver.UseSpawn(spawns[i]);
                }
            }

            if (spawns is { Length: > 0 })
            {
                float minX = spawns.Min(p => p.Position.X), maxX = spawns.Max(p => p.Position.X);
                float minZ = spawns.Min(p => p.Position.Z), maxZ = spawns.Max(p => p.Position.Z);
                Console.WriteLine($"Spawn field: {spawns.Length} drivers between X {minX:F0}..{maxX:F0} and Z {minZ:F0}..{maxZ:F0}.");
            }

            if (options.Ghost?.Kind == GhostScenarioKind.Clearance)
            {
                var ghost = drivers[0].Position;
                drivers[1].UseStops(ghost + new Vector3(0, 0, 3), GhostScenario.ClearanceUntil, ghost + new Vector3(0, 0, 100));
            }

            collisions.Start();
            await Task.WhenAll(drivers.Select(driver => DriveAsync(driver, options, observer, stop)));

            latency.Print(drivers.Count - 1);
            collisions.Print();
            if (options.Ghost is { } scenario)
            {
                var errors = drivers.Where(ghost => scenario.Affects(ghost.Number)).SelectMany(ghost =>
                    scenario.Verify(collisions, ghost.SessionId, drivers.Where(d => d != ghost).Select(d => d.Number).ToArray(), ghost.KickedAt)).ToList();
                if (errors.Count > 0)
                    throw new IOException($"Ghost scenario {scenario.Kind}: {string.Join("; ", errors)}.");
                Console.WriteLine($"Ghost scenario {scenario.Kind}: as expected for all {drivers.Count - 1} other driver(s).");
            }
        }
        finally
        {
            foreach (var driver in drivers)
                driver.Dispose();
        }
    }

    internal static HttpClient CreateHttp(IPEndPoint server) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri($"http://{server}/"),
        Timeout = TimeSpan.FromSeconds(10)
    };

    internal static async Task<ServerInfo> ReadServerAsync(HttpClient http, ushort? requestedTcpPort, ushort? requestedUdpPort, string password,
        CancellationToken token)
    {
        var info = await http.GetFromJsonAsync<InfoResponse>("INFO", token)
            ?? throw new IOException("/INFO returned no server information.");
        ushort tcpPort = requestedTcpPort ?? info.TPort;
        ushort udpPort = requestedUdpPort ?? info.Port;
        if (tcpPort == 0 || udpPort == 0)
            throw new IOException("Set the game TCP and UDP ports explicitly or use a server that advertises them in /INFO.");

        var entries = await http.GetFromJsonAsync<EntryListResponse>("JSON%7C0", token)
            ?? throw new IOException("The server returned no entry list.");
        if (entries.Features?.Contains("STEAM_TICKET") == true)
            throw new IOException("This server requires Steam authentication. This test client supports server-password and open joins.");
        if (info.Pass && string.IsNullOrEmpty(password))
            throw new IOException("The server requires a join password. Set ASSETTOSERVER_LOADTEST_PASSWORD or --password.");
        if (Encoding.UTF8.GetByteCount(password) > byte.MaxValue)
            throw new IOException("The server join password exceeds the protocol's 255-byte limit.");

        string features = entries.Features?.Contains("WEATHERFX_V1") == true
            ? $"CLIENT_MESSAGES,CUSTOM_UPDATE,WEATHERFX_V1,{BotClient.CspVersion}"
            : $"CLIENT_MESSAGES,CUSTOM_UPDATE,{BotClient.CspVersion}";
        return new ServerInfo(info, entries, tcpPort, udpPort, features);
    }

    private static async Task DriveAsync(BotClient driver, RunOptions options, UdpClient? observer, CancellationTokenSource stop)
    {
        try
        {
            await driver.DriveAsync(options.Duration, options.Bots, observer, stop.Token);
        }
        catch (IOException ex) when (options.Ghost?.Kind == GhostScenarioKind.Kick && driver.KickedAt != null)
        {
            Console.WriteLine($"Load Test {driver.Number:D2}: {ex.Message}");
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }
}
