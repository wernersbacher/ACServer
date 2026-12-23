using System.Net;
using System.Net.Sockets;
using AssettoServer.Server;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace AssettoServer.Tests;

public class LobbyFailuresTests
{
    private sealed class ListSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);

        public List<LogEvent> Visible => Events.Where(e => e.Level > LogEventLevel.Debug).ToList();
    }

    private ListSink _sink = null!;
    private Logger _logger = null!;

    [SetUp]
    public void SetUp()
    {
        _sink = new ListSink();
        _logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(_sink).CreateLogger();
    }

    [TearDown]
    public void TearDown() => _logger.Dispose();

    private static HttpRequestException ConnectionReset() => new("An error occurred while sending the request.",
        new IOException("Unable to read data from the transport connection", new SocketException((int)SocketError.ConnectionReset)));

    private static TaskCanceledException Timeout() => new("Canceled", new TimeoutException("Elapsed"));

    [Test]
    public void DescribesInnermostCause()
    {
        Assert.That(LobbyFailures.Describe(ConnectionReset()),
            Is.EqualTo(new SocketException((int)SocketError.ConnectionReset).Message));
    }

    [Test]
    public void DescribesHttpStatus()
    {
        Assert.That(LobbyFailures.Describe(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable)),
            Is.EqualTo("HTTP status 503 (ServiceUnavailable)"));
    }

    [Test]
    public void DescribesTimeout()
    {
        Assert.That(LobbyFailures.Describe(Timeout()), Is.EqualTo("the request timed out"));
    }

    [Test]
    public void DescribesLobbyAnswerInOneShortLine()
    {
        Assert.That(LobbyFailures.Describe(new KunosLobbyException("ERROR,\r\n  SOMETHING")), Is.EqualTo("ERROR, SOMETHING"));
        Assert.That(LobbyFailures.Describe(new KunosLobbyException(new string('x', 5000))), Has.Length.LessThan(250));
        Assert.That(LobbyFailures.Describe(new KunosLobbyException("")), Is.EqualTo("KunosLobbyException"));
    }

    [Test]
    public async Task FirstServerReachableLogsNothing()
    {
        var urls = await RunWithFallback(_ => null);

        Assert.That(urls, Is.EqualTo(new[] { "first" }));
        Assert.That(_sink.Events, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task UnreachableFirstServerWarnsAndUsesSecond(bool timeout)
    {
        var urls = await RunWithFallback(url => url == "first" ? timeout ? Timeout() : ConnectionReset() : null);

        Assert.That(urls, Is.EqualTo(new[] { "first", "second" }));
        Assert.That(_sink.Visible, Has.Count.EqualTo(1));
        Assert.That(_sink.Visible[0].Level, Is.EqualTo(LogEventLevel.Warning));
        Assert.That(_sink.Visible[0].Exception, Is.Null);
        Assert.That(_sink.Events.Single(e => e.Level == LogEventLevel.Debug).Exception, Is.Not.Null);
    }

    [Test]
    public async Task FailureOfBothServersReachesTheCaller()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => RunWithFallback(_ => ConnectionReset()));
    }

    [Test]
    public async Task RefusalOfTheLobbyDoesNotUseSecondServer()
    {
        await Assert.ThrowsAsync<KunosLobbyException>(() => RunWithFallback(_ => new KunosLobbyException("ERROR")));
        Assert.That(_sink.Events, Is.Empty);
    }

    [Test]
    public async Task ShutdownIsSilent()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => RunWithFallback(_ => new TaskCanceledException(), cts.Token));
        Assert.That(_sink.Events, Is.Empty);
    }

    [Test]
    public void RepeatedFailuresBecomeErrors()
    {
        var monitor = new LobbyUpdateMonitor(_logger);
        for (int i = 0; i < 4; i++)
            monitor.Failed(ConnectionReset());

        Assert.That(_sink.Visible.Select(e => e.Level), Is.EqualTo(new[]
            { LogEventLevel.Warning, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Error }));
        Assert.That(_sink.Visible.Select(e => e.Exception), Is.All.Null);
        Assert.That(_sink.Events.Count(e => e.Level == LogEventLevel.Debug && e.Exception != null), Is.EqualTo(4));
    }

    [Test]
    public void SuccessResetsTheCountAndIsLoggedOnce()
    {
        var monitor = new LobbyUpdateMonitor(_logger);
        monitor.Succeeded();
        Assert.That(_sink.Events, Is.Empty);

        for (int i = 0; i < 3; i++)
            monitor.Failed(Timeout());
        monitor.Succeeded();
        monitor.Succeeded();
        monitor.Failed(Timeout());

        Assert.That(_sink.Visible.Select(e => e.Level), Is.EqualTo(new[]
        {
            LogEventLevel.Warning, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Information, LogEventLevel.Warning
        }));
    }

    private sealed class StubHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
        }
    }

    [Test]
    public async Task ReturnsTheAnswerWithinTheTimeout()
    {
        using var client = new HttpClient(new StubHandler(TimeSpan.Zero));
        Assert.That(await LobbyFailures.GetBodyAsync(client, "http://lobby.test/", TimeSpan.FromSeconds(30), CancellationToken.None), Is.EqualTo("OK"));
    }

    [Test]
    public async Task SlowAnswerIsATimeoutAndNoShutdown()
    {
        using var client = new HttpClient(new StubHandler(System.Threading.Timeout.InfiniteTimeSpan));
        Exception? failure = null;
        try
        {
            await LobbyFailures.GetBodyAsync(client, "http://lobby.test/", TimeSpan.FromMilliseconds(50), CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        Assert.That(failure, Is.InstanceOf<OperationCanceledException>());
        Assert.That(LobbyFailures.IsUnreachable(failure!, CancellationToken.None), Is.True);
        Assert.That(LobbyFailures.Describe(failure!), Is.EqualTo("the request timed out"));
    }

    private async Task<List<string>> RunWithFallback(Func<string, Exception?> result, CancellationToken token = default)
    {
        var urls = new List<string>();
        await LobbyFailures.WithFallbackAsync((url, _) =>
        {
            urls.Add(url);
            return result(url) is { } ex ? Task.FromException(ex) : Task.CompletedTask;
        }, "first", "second", TimeSpan.Zero, _logger, token);
        return urls;
    }
}
