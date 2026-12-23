using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using AssettoServer.Commands.Contexts;
using AssettoServer.Commands.Modules;
using AssettoServer.Network.ClientMessages;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing;
using Qmmands;

namespace AssettoServer.Tests;

/// <summary>
/// Who gets the ballast and restrictor of a car, and what of its collision state the next driver keeps. Real clients on loopback connections whose send loop is not started, so
/// the packets for a client stay in its outgoing queue.
/// </summary>
[NonParallelizable] // changes the working directory
public class BallastBroadcastTests
{
    private const int Present = 0;
    private const int Driver = 1;
    private const int Loading = 2;
    private const ulong DriverGuid = 76561198000000001;

    private string _previousDirectory = null!;
    private string _directory = null!;
    private readonly List<TcpClient> _connections = [];
    private EntryCarManager _entryCars = null!;
    private SessionManager _session = null!;
    private ACServerConfiguration _configuration = null!;

    [SetUp]
    public async Task StartWithThreeClients()
    {
        _previousDirectory = Directory.GetCurrentDirectory();
        _directory = Path.Join(Path.GetTempPath(), $"assettoserver-ballast-{Guid.NewGuid():N}");
        var cfg = Path.Join(_directory, "cfg");
        Directory.CreateDirectory(cfg);
        Directory.SetCurrentDirectory(_directory);

        File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), """
            [SERVER]
            NAME=Ballast Test
            TRACK=ks_vallelunga
            CONFIG_TRACK=club_circuit
            UDP_PORT=9600
            TCP_PORT=9600
            HTTP_PORT=8081
            CLIENT_SEND_INTERVAL_HZ=20
            MAX_CLIENTS=3
            WELCOME_MESSAGE=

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
            MODEL=car_a
            SKIN=a

            [CAR_1]
            MODEL=car_b
            SKIN=b
            BALLAST=20
            RESTRICTOR=15

            [CAR_2]
            MODEL=car_a
            SKIN=a
            """);
        File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), "Mode: Freeroam\n");

        _configuration = new ACServerConfiguration(null, ConfigurationLocations.FromOptions(null, Path.Join(cfg, "server_cfg.ini"), null), false, null, false);
        _entryCars = new EntryCarManager(_configuration,
            (model, skin, id) => new EntryCar(model, skin, id, _ => null!, _session, _configuration, _entryCars),
            null!, null!, new Lazy<OpenSlotFilterChain>(() => null!));
        _session = new SessionManager(_configuration, null!, _entryCars, null!, null!);
        await _entryCars.StartingAsync(CancellationToken.None);

        var checksums = new ChecksumManager(_configuration);
        Set(checksums, nameof(ChecksumManager.TrackChecksums), new Dictionary<string, byte[]>());
        Set(checksums, nameof(ChecksumManager.AdditionalCarChecksums), new Dictionary<string, byte[]>());
        Set(checksums, nameof(ChecksumManager.CarChecksums), new Dictionary<string, Dictionary<string, byte[]>>());

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        foreach (var car in _entryCars.EntryCars)
        {
            var remote = new TcpClient();
            _connections.Add(remote);
            await remote.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var local = await listener.AcceptTcpClientAsync();
            _connections.Add(local);

            car.Client = new ACTcpClient(local, null!, _session, null!, _configuration, _entryCars, null!, checksums, null!, null!, null!, null!, null!)
            {
                Name = $"Driver {car.SessionId}",
                SessionId = car.SessionId,
                EntryCar = car,
                Guid = DriverGuid - Driver + car.SessionId,
                IsConnected = true
            };
        }

        FinishLoading(Present);
    }

    [TearDown]
    public void Cleanup()
    {
        foreach (var connection in _connections) connection.Dispose();
        _session.Dispose();
        _connections.Clear();
        Directory.SetCurrentDirectory(_previousDirectory);
        Directory.Delete(_directory, true);
    }

    [Test]
    public void AJoiningCarIsToldToThePlayersOnTheTrack()
    {
        // the checksum packet of a client: one MD5 for the car data
        object reader = new PacketReader(null, new byte[1 + 16]);
        typeof(ACTcpClient).GetMethod("OnChecksum", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Client(Driver), [reader]);

        var packets = Sent(Present);
        Assert.That(packets.Select(p => p.GetType()), Is.EqualTo(new[] { typeof(CarConnected), typeof(BallastUpdate) }));
        AssertBallast(packets.OfType<BallastUpdate>(), 20, 15);
        // the joining player and others that are loading get all values with their own first update
        Assert.That(Sent(Driver), Is.Empty);
        Assert.That(Sent(Loading), Is.Empty);
    }

    [Test]
    public void ALiveChangeOfTheStewardIsToldToEverybody()
    {
        FinishLoading(Driver);
        var target = new ServerStewardCommandTarget(_entryCars, _session, _configuration, null!, []);

        Assert.That(target.SetBallast(Driver, DriverGuid, null, 30), Is.True);

        AssertBallast(Sent(Present).OfType<BallastUpdate>(), 20, 30);
        AssertBallast(Sent(Driver).OfType<BallastUpdate>(), 20, 30);
    }

    [Test]
    public void TheAdminCommandsAreToldToEverybody()
    {
        FinishLoading(Driver);
        var module = new AdminModule(null!, null!, _configuration, _session, _entryCars, null!);
        typeof(ModuleBase<BaseCommandContext>).GetProperty("Context", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(module, new SilentContext(_entryCars));

        module.Restrict(Client(Driver), 40);
        AssertBallast(Sent(Present).OfType<BallastUpdate>(), 20, 40);
        AssertBallast(Sent(Driver).OfType<BallastUpdate>(), 20, 40);

        module.Ballast(Client(Driver), 55);
        AssertBallast(Sent(Present).OfType<BallastUpdate>(), 55, 40);
        AssertBallast(Sent(Driver).OfType<BallastUpdate>(), 55, 40);
    }

    [Test]
    public void CollisionsSwitchedOffForADriverAreBackOnForTheNextOne()
    {
        var car = _entryCars.EntryCars[Driver];
        car.SetCollisions(false);
        car.SetCollisionsDisabled(CollisionDisableReason.CarReset, true);
        car.SetCollisionsDisabled(CollisionDisableReason.Steward, true);

        car.Reset();

        Assert.That(car.EnableCollisions, Is.True);
        Assert.That(Sent(Present).OfType<CollisionUpdatePacket>().Select(p => (p.SessionId, p.Enabled)),
            Is.EqualTo(new[] { ((byte)Driver, false), ((byte)Driver, true) }));
    }

    [Test]
    public void ASoloSessionKeepsCollisionsOffForTheNextDriver()
    {
        var car = _entryCars.EntryCars[Driver];
        car.SetCollisions(false);
        car.SetCollisionsDisabled(CollisionDisableReason.SoloSession, true);

        car.Reset();

        Assert.That(car.CollisionDisableReasons, Is.EqualTo(CollisionDisableReason.SoloSession));
    }

    [Test]
    public void ALoadingClientGetsTheCollisionSwitchesItMissed()
    {
        _entryCars.EntryCars[Present].SetCollisions(false);
        Client(Loading).FireLuaReady();
        Assert.That(CollisionStates(Loading), Is.EqualTo(new[] { ((byte)Present, false) }));

        // both change while the client loads and gets no broadcasts
        _entryCars.EntryCars[Present].SetCollisions(true);
        _entryCars.EntryCars[Driver].SetCollisions(false);
        Assert.That(CollisionStates(Loading), Is.Empty);

        FinishLoading(Loading);
        Client(Loading).SendMissedCollisionStates();
        Assert.That(CollisionStates(Loading), Is.EqualTo(new[] { ((byte)Present, true), ((byte)Driver, false) }));
    }

    [Test]
    public void AClientThatMissedNoCollisionSwitchGetsNothingAgain()
    {
        _entryCars.EntryCars[Present].SetCollisions(false);
        Client(Loading).FireLuaReady();
        Sent(Loading);

        Client(Loading).SendMissedCollisionStates();

        Assert.That(CollisionStates(Loading), Is.Empty);
    }

    [Test]
    public void CollisionStatesWaitForTheLuaScript()
    {
        _entryCars.EntryCars[Present].SetCollisions(false);
        FinishLoading(Loading);
        Client(Loading).SendMissedCollisionStates();
        Assert.That(CollisionStates(Loading), Is.Empty);

        Client(Loading).FireLuaReady();
        Assert.That(CollisionStates(Loading), Is.EqualTo(new[] { ((byte)Present, false) }));
    }

    private (byte, bool)[] CollisionStates(int car) =>
        Sent(car).OfType<CollisionUpdatePacket>().Select(p => (p.SessionId, p.Enabled)).ToArray();

    private ACTcpClient Client(int car) => _entryCars.EntryCars[car].Client!;

    private void FinishLoading(int car) => Set(Client(car), nameof(ACTcpClient.HasSentFirstUpdate), true);

    /// <summary>Takes the packets waiting for the client.</summary>
    private List<IOutgoingNetworkPacket> Sent(int car)
    {
        var channel = (Channel<IOutgoingNetworkPacket>)typeof(ACTcpClient)
            .GetProperty("OutgoingPacketChannel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Client(car))!;
        var packets = new List<IOutgoingNetworkPacket>();
        while (channel.Reader.TryRead(out var packet)) packets.Add(packet);
        return packets;
    }

    private static void AssertBallast(IEnumerable<BallastUpdate> updates, float ballastKg, float restrictor) =>
        Assert.That(updates.Select(u => ((int)u.SessionId, u.BallastKg, u.Restrictor)), Is.EqualTo(new[] { (Driver, ballastKg, restrictor) }));

    private static void Set(object target, string property, object value) =>
        target.GetType().GetProperty(property)!.SetValue(target, value);

    private sealed class SilentContext(EntryCarManager entryCars) : BaseCommandContext(entryCars)
    {
        public override void Reply(string message)
        {
        }
    }
}
