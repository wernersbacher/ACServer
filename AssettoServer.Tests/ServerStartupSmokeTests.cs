using System.Net;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Server.UserGroup;
using AssettoServer.Shared.Model;
using Autofac;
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
