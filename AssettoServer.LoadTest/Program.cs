using System.CommandLine;
using System.Net.Sockets;
using AssettoServer.LoadTest;

var httpPort = new Option<ushort>("--http-port") { DefaultValueFactory = _ => 8081, Description = "Local server HTTP port" };
var duration = new Option<int>("--duration") { DefaultValueFactory = _ => 300, Description = "Run duration in seconds" };
var content = new Option<DirectoryInfo>("--content") { DefaultValueFactory = _ => new DirectoryInfo("."), Description = "Local Assetto Corsa root containing content/ and system/" };
var car = new Option<string?>("--car") { Description = "Car model, defaults to the first model advertised by the server" };
var observePort = new Option<ushort?>("--observe-port") { Description = "Local UDP plugin destination port to verify positions" };
var command = new RootCommand("Run one simulated Assetto Corsa driver against a server on 127.0.0.1")
{
    httpPort, duration, content, car, observePort
};

command.Validators.Add(result =>
{
    if (result.GetValue(httpPort) == 0 || result.GetValue(observePort) == 0)
        result.AddError("Ports must be between 1 and 65535.");
    if (result.GetValue(duration) <= 0)
        result.AddError("Duration must be a positive number of seconds.");
    if (result.GetValue(content) is not { Exists: true })
        result.AddError("The local content root must exist.");
});

command.SetAction(async (result, cancellationToken) =>
{
    try
    {
        await LocalBot.RunAsync(result.GetValue(httpPort), TimeSpan.FromSeconds(result.GetValue(duration)),
            result.GetValue(content)!.FullName, result.GetValue(car), result.GetValue(observePort), cancellationToken);
        return 0;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return 130;
    }
    catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or OperationCanceledException)
    {
        Console.Error.WriteLine($"Local load test failed: {ex.Message}");
        return 1;
    }
});

return await command.Parse(args).InvokeAsync();
