using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Http;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Server.GeoParams;
using AssettoServer.Server.TrackParams;
using AssettoServer.Server.UserGroup;
using AssettoServer.Shared.Model;
using Autofac;
using Autofac.Builder;
using FluentValidation;
using Microsoft.Extensions.Hosting;

namespace AssettoServer.Tests;

/// <summary>
/// Loads and validates the configuration the way Program.RunServerAsync does at startup: ConfigurationLocations.FromOptions
/// and the real ACServerConfiguration constructor (which ends in ValidateAndThrow), with the server's display name resolver
/// (installed for all tests by ProductionValidatorOptions). Stops before the host is built, so no ports, plugins or content.
/// </summary>
[NonParallelizable] // changes the working directory: the constructor writes the default cfg files relative to it
public class ServerStartupSmokeTests
{
    private string _previousDirectory = null!;
    private string _directory = null!;

    [SetUp]
    public void EnterTemporaryWorkingDirectory()
    {
        Assert.That(ValidatorOptions.Global.DisplayNameResolver, Is.EqualTo((Delegate)Program.ResolveDisplayName),
            "the server's display name resolver must be installed");

        _previousDirectory = Directory.GetCurrentDirectory();
        _directory = Path.Join(Path.GetTempPath(), $"assettoserver-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        Directory.SetCurrentDirectory(_directory);
    }

    [TearDown]
    public void LeaveTemporaryWorkingDirectory()
    {
        Directory.SetCurrentDirectory(_previousDirectory);
        Directory.Delete(_directory, true);
    }

    private static ACServerConfiguration Load(string? serverCfgPath = null, bool offline = false)
        => new(null, ConfigurationLocations.FromOptions(null, serverCfgPath, null), false, null, offline);

    [Test]
    public async Task FileBasedUserGroupsRemainAvailableUntilHostContainerDisposal()
    {
        const ulong adminGuid = 76561198000000000;
        var config = Load();
        File.WriteAllText(config.Extra.UserGroups[config.Extra.AdminUserGroup], $"{adminGuid}\n");
        var builder = new ContainerBuilder();
        builder.RegisterInstance(config);
        builder.RegisterType<SignalHandler>().SingleInstance();
        builder.RegisterType<FileBasedUserGroup>();
        builder.RegisterType<FileBasedUserGroupProvider>().As<IUserGroupProvider>().As<IHostedService>().SingleInstance();

        SignalHandler signalHandler;
        await using (var container = builder.Build())
        {
            signalHandler = container.Resolve<SignalHandler>();
            var hostedService = container.Resolve<IHostedService>();
            await hostedService.StartAsync(CancellationToken.None);
            var adminGroup = container.Resolve<IUserGroupProvider>().Resolve(config.Extra.AdminUserGroup)!;
            Assert.That(await adminGroup.ContainsAsync(adminGuid), Is.True);

            await hostedService.StopAsync(CancellationToken.None);

            Assert.That(await adminGroup.ContainsAsync(adminGuid), Is.True);
            Assert.That(signalHandler.Reloaded, Is.Not.Null);
        }

        Assert.That(signalHandler.Reloaded, Is.Null);
    }

    [Test]
    public void FirstStartWritesAndLoadsTheDefaultConfiguration()
    {
        var config = Load();

        Assert.That(File.Exists(Path.Join("cfg", "server_cfg.ini")));
        Assert.That(File.Exists(Path.Join("cfg", "entry_list.ini")));
        Assert.That(File.Exists(Path.Join("cfg", "extra_cfg.yml")));
        Assert.That(config.Sessions, Is.Not.Empty);
        Assert.That(config.EntryList.Cars, Is.Not.Empty);
        // schema and reference configuration cost seconds at startup: only generate-config writes them
        Assert.That(Directory.Exists(Path.Join("cfg", "schemas")), Is.False);
        Assert.That(Directory.Exists(Path.Join("cfg", "reference")), Is.False);
        Assert.That(File.ReadLines(Path.Join("cfg", "extra_cfg.yml")).First(),
            Does.Match(@"^# yaml-language-server: \$schema=schemas[/\\]extra_cfg\.schema\.json$"));
    }

    [Test]
    public void MinimalConfigurationLoads()
    {
        var cfg = WriteMinimalConfiguration();

        var config = Load(Path.Join(cfg, "server_cfg.ini"));

        Assert.That(config.Server.Name, Is.EqualTo("Smoke Test"));
        Assert.That(config.CSPTrackOptions.Track, Is.EqualTo("ks_vallelunga"));
        Assert.That(config.Server.TrackConfig, Is.EqualTo("club_circuit"));
        Assert.That(config.Sessions.Select(s => s.Type), Is.EqualTo(new[] { SessionType.Qualifying, SessionType.Race }));
        Assert.That(config.EntryList.Cars.Select(c => c.Model), Is.EqualTo(new[] { "ks_mazda_mx5_cup", "ks_mazda_mx5_cup" }));
        Assert.That(config.Server.MaxClients, Is.EqualTo(2));
        Assert.That(config.Extra.Mode, Is.EqualTo(ServerMode.Freeroam));
        Assert.That(config.Extra.Network.PingIntervalMs, Is.EqualTo(500));
    }

    [Test]
    public void OfflineConfigurationUsesLoopback()
    {
        var cfg = WriteMinimalConfiguration();
        File.AppendAllText(Path.Join(cfg, "extra_cfg.yml"), "\nUseSteamAuth: false\n");

        var config = Load(Path.Join(cfg, "server_cfg.ini"), offline: true);

        Assert.That(config.ListenAddress, Is.EqualTo(IPAddress.Loopback));
    }

    [TestCase("REGISTER_TO_LOBBY=1", "UseSteamAuth: false", "REGISTER_TO_LOBBY")]
    [TestCase("", "UseSteamAuth: true", "UseSteamAuth")]
    [TestCase("", "UseSteamAuth: false\nEnableUPnP: true", "UPnP")]
    [TestCase("", "UseSteamAuth: false\nEnablePlugins: [TestPlugin]", "EnablePlugins")]
    public void OfflineConfigurationRejectsInternetServices(string serverOverride, string extraOverride, string setting)
    {
        var cfg = WriteMinimalConfiguration(serverOverrides: serverOverride);
        File.AppendAllText(Path.Join(cfg, "extra_cfg.yml"), $"\n{extraOverride}\n");

        var error = Assert.Throws<ConfigurationException>(() => Load(Path.Join(cfg, "server_cfg.ini"), offline: true));

        Assert.That(error!.Message, Does.Contain(setting));
    }

    [Test]
    public void OfflineConfigurationAllowsPluginsWithoutConnections()
    {
        var cfg = WriteMinimalConfiguration();
        File.AppendAllText(Path.Join(cfg, "extra_cfg.yml"),
            "\nUseSteamAuth: false\nEnablePlugins: [AutoModerationPlugin, ReplayPlugin, ScheduledWeatherPlugin]\n");

        Assert.That(Load(Path.Join(cfg, "server_cfg.ini"), offline: true).Offline, Is.True);
    }

    [TestCase("LiveWeatherPlugin")]
    [TestCase("DiscordAuditPlugin")]
    [TestCase("ReplayPlugin, ReportPlugin")]
    public void OfflineConfigurationRejectsPluginsWithConnections(string plugins)
    {
        var cfg = WriteMinimalConfiguration();
        File.AppendAllText(Path.Join(cfg, "extra_cfg.yml"), $"\nUseSteamAuth: false\nEnablePlugins: [{plugins}]\n");

        Assert.That(() => Load(Path.Join(cfg, "server_cfg.ini"), offline: true),
            Throws.TypeOf<ConfigurationException>().With.Message.Contains("EnablePlugins"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void StewardBridgeIsAvailableWithALoopbackAddress(bool offline)
    {
        using var environment = new StewardEnvironment("http://127.0.0.1:8082/finish");

        Assert.That(BridgeIsEnabled(offline), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void StewardBridgeIsOffWithoutAnAddress(bool offline)
    {
        using var environment = new StewardEnvironment(null);

        Assert.That(BridgeIsEnabled(offline), Is.False);
    }

    [TestCase(true, "http://192.0.2.1:8082/finish")]
    [TestCase(true, "http://acpitwall.test:8082/finish")]
    [TestCase(false, "http://192.0.2.1:8082/finish")]
    public void StewardBridgeRefusesAnOutsideAddress(bool offline, string address)
    {
        using var environment = new StewardEnvironment(address);

        Assert.That(() => BridgeIsEnabled(offline),
            Throws.TypeOf<ConfigurationException>().With.Message.Contains("ACPITWALL_STEWARD_URL"));
    }

    [Test]
    public async Task OfflineServerAsksForNoGeolocationOrTrackParameters()
    {
        var config = LoadLocal(offline: true);
        var provider = new CountingGeoParamsProvider();
        using var listener = new ConnectionListener();

        await new GeoParamsManager(provider, config).StartingAsync(CancellationToken.None);
        await new IniTrackParamsProvider(config).InitializeAsync();

        Assert.That(provider.Calls, Is.Zero);
        Assert.That(listener.Connections, Is.Empty);
        Assert.That(File.Exists(Path.Join("cfg", "data_track_params.ini")), Is.False);

        // the listener does see requests
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.That(async () => await http.GetAsync("http://127.0.0.1:1/"), Throws.InstanceOf<HttpRequestException>());
        Assert.That(listener.Connections, Has.Some.StartsWith("RequestStart"));
    }

    [Test]
    public async Task OnlineServerStillAsksForItsGeolocation()
    {
        var config = LoadLocal(offline: false);
        var provider = new CountingGeoParamsProvider();

        await new GeoParamsManager(provider, config).StartingAsync(CancellationToken.None);

        Assert.That(provider.Calls, Is.EqualTo(1));
        Assert.That(config.ListenAddress, Is.EqualTo(IPAddress.Any));
    }

    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    [TestCase("1", true)]
    [TestCase("True", true)]
    public void OfflineEnvironmentVariable(string? value, bool offline)
    {
        Assert.That(OfflineMode.Parse(value), Is.EqualTo(offline));
    }

    [Test]
    public void UnclearOfflineEnvironmentVariableIsRefused()
    {
        Assert.That(() => OfflineMode.Parse("yes"), Throws.TypeOf<ConfigurationException>());
    }

    private ACServerConfiguration LoadLocal(bool offline)
    {
        var cfg = WriteMinimalConfiguration();
        File.AppendAllText(Path.Join(cfg, "extra_cfg.yml"), "\nUseSteamAuth: false\n");
        return Load(Path.Join(cfg, "server_cfg.ini"), offline);
    }

    /// <summary>What Startup registers as the bridge of the server.</summary>
    private bool BridgeIsEnabled(bool offline)
    {
        var builder = new ContainerBuilder();
        new Startup(LoadLocal(offline)).ConfigureContainer(builder);
        // Without the auto-activated services, which need the content of the track
        using var container = builder.Build(ContainerBuildOptions.IgnoreStartableComponents);
        return container.Resolve<StewardAdjudicationBridge>().IsEnabled;
    }

    /// <summary>The variables ACPitwall starts the server with, until disposal.</summary>
    private sealed class StewardEnvironment : IDisposable
    {
        private static readonly string[] Names = ["ACPITWALL_STEWARD_URL", "ACPITWALL_STEWARD_TOKEN", "ACPITWALL_STEWARD_PROTOCOL"];
        private readonly string?[] _previous = Names.Select(Environment.GetEnvironmentVariable).ToArray();

        public StewardEnvironment(string? address) => Set(address == null ? [null, null, null] : [address, "test-token", "2"]);

        public void Dispose() => Set(_previous);

        private static void Set(string?[] values)
        {
            for (var i = 0; i < Names.Length; i++)
                Environment.SetEnvironmentVariable(Names[i], values[i]);
        }
    }

    private sealed class CountingGeoParamsProvider : IGeoParamsProvider
    {
        public int Calls { get; private set; }

        public Task<GeoParams?> GetAsync()
        {
            Calls++;
            return Task.FromResult<GeoParams?>(null);
        }
    }

    /// <summary>Records every HTTP request, name lookup and TCP connection .NET starts in this process.</summary>
    private sealed class ConnectionListener : EventListener
    {
        public ConcurrentQueue<string> Connections { get; } = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.NameResolution" or "System.Net.Sockets")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName is "RequestStart" or "ResolutionStart" or "ConnectStart")
                Connections.Enqueue($"{e.EventName} {string.Join(' ', e.Payload ?? [])}");
        }
    }

    [Test]
    public void InvalidConfigurationIsReportedWithTheIniKey()
    {
        var cfg = WriteMinimalConfiguration(serverOverrides: "TIME_OF_DAY_MULT=-1");

        var ex = Assert.Throws<ValidationException>(() => Load(Path.Join(cfg, "server_cfg.ini")));

        // the resolver names the property by its IniField key
        Assert.That(ex!.Errors.Select(e => e.ErrorMessage), Has.Some.Contains("'TIME_OF_DAY_MULT'"));
    }

    [Test]
    public void WholeObjectRuleFailureIsReported()
    {
        // fails RuleFor(cfg => cfg), the rule whose missing member crashed v1.3.0
        var cfg = WriteMinimalConfiguration(clientSendIntervalHz: 1);

        var ex = Assert.Throws<ValidationException>(() => Load(Path.Join(cfg, "server_cfg.ini")));

        Assert.That(ex!.Errors.Select(e => e.PropertyName), Has.Some.EqualTo("Extra.Network.ConnectionGhosting.PacketLossWindowMs"));
    }

    private string WriteMinimalConfiguration(string serverOverrides = "", int clientSendIntervalHz = 18)
    {
        var cfg = Path.Join(_directory, "cfg");
        Directory.CreateDirectory(cfg);

        File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), $"""
            [SERVER]
            NAME=Smoke Test
            TRACK=ks_vallelunga
            CONFIG_TRACK=club_circuit
            UDP_PORT=9600
            TCP_PORT=9600
            HTTP_PORT=8081
            CLIENT_SEND_INTERVAL_HZ={clientSendIntervalHz}
            WELCOME_MESSAGE=
            {serverOverrides}

            [QUALIFY]
            TIME=10
            IS_OPEN=1

            [RACE]
            LAPS=5
            WAIT_TIME=60
            IS_OPEN=2

            [WEATHER_0]
            GRAPHICS=3_clear
            BASE_TEMPERATURE_AMBIENT=20
            BASE_TEMPERATURE_ROAD=8
            """);

        File.WriteAllText(Path.Join(cfg, "entry_list.ini"), """
            [CAR_0]
            MODEL=ks_mazda_mx5_cup
            SKIN=00_official

            [CAR_1]
            MODEL=ks_mazda_mx5_cup
            SKIN=00_official
            """);

        File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), """
            Mode: Freeroam
            Network:
              PingIntervalMs: 500
            """);

        return cfg;
    }
}
