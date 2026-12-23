using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AssettoServer.LoadTest;

const string loopbackAddress = "127.0.0.1";
var server = new Option<string>("--server") { DefaultValueFactory = _ => loopbackAddress, Description = "IPv4 address of your AssettoServer instance" };
var httpPort = new Option<ushort?>("--http-port") { Description = "Server HTTP port (loopback default: 8081)" };
var tcpPort = new Option<ushort?>("--tcp-port") { Description = "Server game TCP port (loopback default: /INFO)" };
var udpPort = new Option<ushort?>("--udp-port") { Description = "Server game UDP port (loopback default: /INFO)" };
var bots = new Option<int?>("--bots") { DefaultValueFactory = _ => 1, Description = "Number of simulated drivers (1–63)" };
var duration = new Option<int?>("--duration") { DefaultValueFactory = _ => 60, Description = "Run duration in seconds after all drivers connect" };
var content = new Option<DirectoryInfo>("--content") { DefaultValueFactory = _ => new DirectoryInfo("."), Description = "Local Assetto Corsa root containing content/ and system/" };
var car = new Option<string?>("--car") { Description = "Only use open slots of this car model" };
var password = new Option<string?>("--password") { Description = "Server join password (or set ASSETTOSERVER_LOADTEST_PASSWORD)" };
var observePort = new Option<ushort?>("--observe-port") { Description = "Local UDP plugin destination port to verify positions" };
var drive = new Option<bool>("--drive") { Description = "Drive along the track's ai/fast_lane.ai instead of standing still" };
var spread = new Option<bool>("--spread") { Description = "Place stationary drivers in groups along the track's AI splines (ai/fast_lane.ai or fast_lane.aip), e.g. for freeroam maps" };
var roam = new Option<bool>("--roam") { Description = "Drive in groups along the track's AI spline network (fast_lane.aip), following ConnectEnd links and junctions like server traffic" };
var ghost = new Option<GhostScenarioKind?>("--ghost") { Description = "Give the first driver (ServerOutage: every driver) a connection problem and check when the others see its collisions switched off and on (default ConnectionGhosting settings, sets the duration)" };
var scenarioFile = new Option<FileInfo?>("--scenario") { Description = "JSON file with drivers and what they do, for tests against a server on this machine; writes JSON lines, exit code 1 if a step failed" };
var stopWithStdin = new Option<bool>("--stop-with-stdin") { Description = "With --scenario: end the run when the standard input is closed" };
var command = new RootCommand("Run simulated Assetto Corsa drivers against one AssettoServer instance you operate")
{
    server, httpPort, tcpPort, udpPort, bots, duration, content, car, password, observePort, drive, spread, roam, ghost, scenarioFile, stopWithStdin
};

command.Validators.Add(result =>
{
    if (result.GetValue(httpPort) == 0 || result.GetValue(tcpPort) == 0 || result.GetValue(udpPort) == 0 || result.GetValue(observePort) == 0)
        result.AddError("Ports must be between 1 and 65535.");
    if (!IPAddress.TryParse(result.GetValue(server) ?? loopbackAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork
        || address.GetAddressBytes()[0] is 0 or >= 224)
        result.AddError("--server must be a unicast IPv4 address.");
    else if (!IPAddress.IsLoopback(address) && (result.GetValue(httpPort) == null || result.GetValue(tcpPort) == null || result.GetValue(udpPort) == null))
        result.AddError("Set --http-port, --tcp-port and --udp-port explicitly for a remote server.");
    int count = result.GetValue(bots) ?? 1;
    if (count is < 1 or > 63)
        result.AddError("--bots must be between 1 and 63.");
    if (result.GetValue(drive) && result.GetValue(spread))
        result.AddError("--drive and --spread cannot be combined.");
    if (result.GetValue(roam) && (result.GetValue(drive) || result.GetValue(spread)))
        result.AddError("--roam cannot be combined with --drive or --spread.");
    if (result.GetValue(observePort).HasValue && (count != 1 || address == null || !IPAddress.IsLoopback(address)))
        result.AddError("--observe-port is for the single-driver loopback test.");
    if (result.GetValue(scenarioFile) is { } file)
    {
        if (!file.Exists)
            result.AddError($"The scenario file {file.FullName} does not exist.");
        // A scenario makes up laps and penalties, which must not end up in the results of anybody else's server
        if (address != null && !IPAddress.IsLoopback(address))
            result.AddError("--scenario only works with a server on this machine (--server 127.0.0.1).");
        Option[] others = [bots, duration, car, observePort, drive, spread, roam, ghost];
        foreach (var other in others.Where(option => result.GetResult(option) is { Implicit: false }))
            result.AddError($"{other.Name} cannot be combined with --scenario.");
    }
    else if (result.GetValue(stopWithStdin))
        result.AddError("--stop-with-stdin needs --scenario.");
    if (result.GetValue(ghost) is { } kind)
    {
        if (kind == GhostScenarioKind.ServerOutage && count < 3)
            result.AddError("--ghost ServerOutage needs at least 3 drivers.");
        if (count < 2)
            result.AddError("--ghost needs at least 2 drivers, the others watch the first one.");
        if (result.GetResult(duration) is { Implicit: false })
            result.AddError("--ghost has a fixed timeline, it cannot be combined with --duration.");
        if (kind == GhostScenarioKind.Clearance && (result.GetValue(drive) || result.GetValue(spread) || result.GetValue(roam)))
            result.AddError("--ghost Clearance places the cars itself, it cannot be combined with --drive, --spread or --roam.");
    }
    if ((result.GetValue(duration) ?? 60) <= 0)
        result.AddError("Duration must be a positive number of seconds.");
    if (result.GetValue(content) is { Exists: false })
        result.AddError("The local content root must exist.");
});

command.SetAction(async (result, cancellationToken) =>
{
    try
    {
        var target = new IPEndPoint(IPAddress.Parse(result.GetValue(server) ?? loopbackAddress), result.GetValue(httpPort) ?? 8081);
        string joinPassword = result.GetValue(password) ?? Environment.GetEnvironmentVariable("ASSETTOSERVER_LOADTEST_PASSWORD") ?? "";
        string contentRoot = result.GetValue(content)?.FullName ?? Environment.CurrentDirectory;
        if (result.GetValue(scenarioFile) is { } file)
        {
            var options = new ScenarioOptions(target, result.GetValue(tcpPort), result.GetValue(udpPort), contentRoot, joinPassword);
            return await RunScenarioAsync(file, options, result.GetValue(stopWithStdin), cancellationToken);
        }

        var scenario = result.GetValue(ghost) is { } ghostKind ? GhostScenario.Create(ghostKind) : null;
        var runOptions = new RunOptions(target, result.GetValue(tcpPort), result.GetValue(udpPort), result.GetValue(bots) ?? 1,
            TimeSpan.FromSeconds(scenario?.Duration ?? result.GetValue(duration) ?? 60), contentRoot, result.GetValue(car),
            joinPassword, result.GetValue(observePort),
            result.GetValue(drive), result.GetValue(spread), result.GetValue(roam), scenario);
        await LoadTestRun.RunAsync(runOptions, cancellationToken);
        return 0;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return 130;
    }
    catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or JsonException or OperationCanceledException)
    {
        Console.Error.WriteLine($"Load test failed: {ex.Message}");
        return 1;
    }
});

return await command.Parse(args).InvokeAsync();

static async Task<int> RunScenarioAsync(FileInfo file, ScenarioOptions options, bool stopWithStdin, CancellationToken cancellationToken)
{
    Scenario scenario;
    try
    {
        scenario = Scenario.Parse(await File.ReadAllTextAsync(file.FullName, cancellationToken));
    }
    catch (ScenarioException ex)
    {
        Console.Error.WriteLine($"Invalid scenario {file.FullName}:{Environment.NewLine}{ex.Message}");
        return 2;
    }

    using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    if (stopWithStdin)
    {
        // A thread of its own: a read of the console cannot be cancelled
        new Thread(() =>
        {
            while (Console.In.Read() >= 0) { }
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run is already over
            }
        }) { IsBackground = true }.Start();
    }

    return await new ScenarioRun(scenario, options, Console.Out).RunAsync(stop.Token) ? 0 : 1;
}
