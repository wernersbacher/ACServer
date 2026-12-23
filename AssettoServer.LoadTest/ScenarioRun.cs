using System.Diagnostics;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;

namespace AssettoServer.LoadTest;

internal sealed record ScenarioOptions(IPEndPoint Http, ushort? TcpPort, ushort? UdpPort, string ContentRoot, string Password);

/// <summary>Runs a scenario against a server on this machine and reports it as JSON lines on <paramref name="output"/>.</summary>
internal sealed class ScenarioRun(Scenario scenario, ScenarioOptions options, TextWriter output)
{
    private static readonly JsonSerializerOptions OutputOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Lock _outputLock = new();
    private readonly CancellationTokenSource _failed = new();
    private readonly Dictionary<string, ScenarioBot> _bots = [];
    private DrivingLine? _line;
    private bool _hasFailed;

    public ScenarioOptions Options => options;
    public HttpClient Http { get; } = LoadTestRun.CreateHttp(options.Http);
    public ServerInfo Server { get; private set; } = null!;
    public DrivingLine Line => _line ?? throw new InvalidOperationException("No driver has joined yet.");
    public double Now => Stopwatch.GetElapsedTime(_started).TotalMilliseconds;

    public ScenarioBot Bot(string name) => _bots[name];

    /// <returns>True if no step failed.</returns>
    public async Task<bool> RunAsync(CancellationToken stopRequested)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopRequested, _failed.Token);
        for (int i = 0; i < scenario.Drivers.Count; i++)
            _bots.Add(scenario.Drivers[i].Name, new ScenarioBot(this, scenario.Drivers[i], i + 1));

        try
        {
            Server = await LoadTestRun.ReadServerAsync(Http, options.TcpPort, options.UdpPort, options.Password, stop.Token);
            Report(null, "server", ("name", Server.Info.Name), ("tcpPort", Server.TcpPort), ("udpPort", Server.UdpPort));
            // One after the other, so that the slots are the same in every run
            foreach (var bot in _bots.Values.Where(b => b.Driver.Steps.FirstOrDefault() is not JoinStep))
            {
                try
                {
                    await bot.JoinAsync(60_000, stop.Token);
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    Fail(bot.Driver.Name, null, "join", ex.Message);
                    break;
                }
            }

            stop.Token.ThrowIfCancellationRequested();
            await Task.WhenAll(_bots.Values.Select(b => b.PlayAsync(stop.Token)));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // A step failed or the caller wants the run to end
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            Fail(null, null, null, $"The server at {options.Http} does not answer as expected: {ex.Message}");
        }
        finally
        {
            await Task.WhenAll(_bots.Values.Select(b => b.LeaveAsync()));
            Http.Dispose();
        }

        Report(null, "result", ("ok", !_hasFailed), ("stopped", !_hasFailed && stopRequested.IsCancellationRequested), ("durationMs", Math.Round(Now)));
        return !_hasFailed;
    }

    /// <summary>Reports a failed step and ends the run. What fails after that is only a consequence.</summary>
    public void Fail(string? driver, int? step, string? what, string reason)
    {
        lock (_outputLock)
        {
            if (_hasFailed)
                return;
            _hasFailed = true;
        }

        Report(driver, "failed", ("step", step), ("do", what), ("reason", reason));
        _failed.Cancel();
    }

    /// <summary>Takes the track of the first driver who joins; all others are on the same one.</summary>
    public void UseTrack(HandshakeResponse handshake)
    {
        if (_line != null)
            return;

        var aiLine = TrackLap.TryLoad(options.ContentRoot, handshake.TrackName, handshake.TrackConfig);
        var lap = aiLine ?? TrackLap.Circle(scenario.CircleRadiusM);
        _line = new DrivingLine(lap, Server.Entries.Cars?.Count() ?? 1);
        Report(null, "track", ("track", handshake.TrackName), ("layout", handshake.TrackConfig), ("line", aiLine != null ? "ai" : "circle"),
            ("lengthM", Math.Round(lap.Length)));
    }

    /// <summary>Writes one line; fields without a value are left out.</summary>
    public void Report(string? driver, string what, params (string Name, object? Value)[] fields)
    {
        var line = new Dictionary<string, object?> { ["t"] = Math.Round(Now), ["event"] = what };
        if (driver != null)
            line["driver"] = driver;
        foreach (var (name, value) in fields)
        {
            if (value != null)
                line[name] = value;
        }

        lock (_outputLock)
        {
            output.WriteLine(JsonSerializer.Serialize(line, OutputOptions));
            output.Flush();
        }
    }

    public static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);
}
