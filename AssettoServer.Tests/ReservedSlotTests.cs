using System.Net;
using System.Net.Sockets;
using System.Reflection;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Shared.Network.Packets.Incoming;

namespace AssettoServer.Tests;

/// <summary>GUID in the entry list reserves a slot. The way through the network is in <see cref="ScenarioServerTests"/>.</summary>
[NonParallelizable] // changes the working directory
public class ReservedSlotTests
{
    private const ulong Anna = 76561198000000001;
    private const ulong Ben = 76561198000000002;
    private const ulong Stranger = 76561198000000003;
    private const ulong Admin = 76561198000000004;

    private string _previousDirectory = null!;
    private string _directory = null!;
    private readonly List<TcpClient> _connections = [];

    [SetUp]
    public void Start()
    {
        _previousDirectory = Directory.GetCurrentDirectory();
        _directory = Directory.CreateTempSubdirectory("assettoserver-reserved-").FullName;
        Directory.SetCurrentDirectory(_directory);
    }

    [TearDown]
    public void Cleanup()
    {
        foreach (var connection in _connections) connection.Dispose();
        _connections.Clear();
        Directory.SetCurrentDirectory(_previousDirectory);
        Directory.Delete(_directory, true);
    }

    [TestCase("", false, new ulong[0])]
    [TestCase("  ", false, new ulong[0])]
    [TestCase("1", true, new ulong[] { 1 })]
    [TestCase("1;2", true, new ulong[] { 1, 2 })]
    [TestCase(" 1;; 2; ", true, new ulong[] { 1, 2 })]
    [TestCase("1 ;2", true, new ulong[] { 1 })] // a comment like in every other field
    [TestCase("1;7656x", true, new ulong[] { 1 })]
    [TestCase("7656x", true, new ulong[0])]
    [TestCase("-1;0;99999999999999999999999", true, new ulong[0])]
    [TestCase(";", true, new ulong[0])]
    public void ReadsTheGuidsOfASlot(string guid, bool reserved, ulong[] allowed)
    {
        File.WriteAllText("list.ini", $"[CAR_0]\nMODEL=a\nGUID={guid}\n\n[CAR_1]\nMODEL=a\n");
        var cars = EntryList.FromFile("list.ini").Cars;

        Assert.That(cars[0].IsReserved, Is.EqualTo(reserved));
        Assert.That(cars[0].AllowedGuids, Is.EqualTo(allowed));
        Assert.That(cars[0].Allows(Stranger), Is.EqualTo(!reserved));
        Assert.That(allowed.All(cars[0].Allows), Is.True);
        Assert.That(cars[1].IsReserved, Is.False);
    }

    [Test]
    public async Task OnlyTheListedDriversGetAReservedSlot()
    {
        var server = await Server("GUID=" + Anna, $"GUID={Anna};{Ben}", "GUID=typo", "");

        Assert.That(await server.Join("car", Anna), Is.Zero, "the slot nobody else can take, not the shared one");
        Assert.That(await server.Join("car:1", Stranger), Is.Null);
        Assert.That(await server.Join("car", Stranger), Is.EqualTo(3), "the open slot");
        Assert.That(await server.Join("car", Stranger + 10), Is.Null);
        Assert.That(await server.Join("car", Ben), Is.EqualTo(1));
    }

    [Test]
    public async Task AnAdminHasNoRightToAReservedSlot()
    {
        var server = await Server("GUID=" + Anna, "GUID=typo", "AI=fixed");

        Assert.That(await server.Join("car:0", Admin), Is.Null);
        Assert.That(await server.Join("car:1", Admin), Is.Null);
        Assert.That(await server.Join("car", Admin), Is.EqualTo(2), "past the other filters as before");
    }

    [Test]
    public async Task ADriverGetsTheOwnCarBeforeTheOwnSpectatorSlot()
    {
        var server = await Server($"SPECTATOR_MODE=1\nGUID={Anna}", $"GUID={Anna};{Ben}", "");

        Assert.That(await server.Join("car", Anna, spectatorOnly: true), Is.Zero, "the session is closed");
        Assert.That(await server.Join("car", Anna), Is.EqualTo(1));
        Assert.That(await server.Join("car", Ben, spectatorOnly: true), Is.Null, "a closed session stays closed for drivers");
    }

    [Test]
    public async Task TheEntryListShowsWhichSlotsAPlayerCanTake()
    {
        var server = await Server("GUID=" + Anna, "", "GUID=typo");
        async Task<bool[]> Open(ulong guid) => (await server.Cars.GetEntryListAsync(guid)).Select(car => car.IsEntryList).ToArray();

        Assert.That(await Open(0), Is.EqualTo(new[] { false, true, false }));
        Assert.That(await Open(Anna), Is.EqualTo(new[] { true, true, false }));
        Assert.That(await Open(Admin), Is.EqualTo(new[] { false, true, false }));
    }

    private async Task<TestServer> Server(params string[] slots)
    {
        var cfg = Directory.CreateDirectory(Path.Join(_directory, "cfg")).FullName;
        File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), $"""
            [SERVER]
            NAME=Reserved Test
            TRACK=ks_vallelunga
            UDP_PORT=9600
            TCP_PORT=9600
            HTTP_PORT=8081
            MAX_CLIENTS={slots.Length}

            [PRACTICE]
            TIME=10

            [WEATHER_0]
            GRAPHICS=3_clear
            BASE_TEMPERATURE_AMBIENT=20
            BASE_TEMPERATURE_ROAD=8
            """);
        File.WriteAllText(Path.Join(cfg, "entry_list.ini"), string.Join("\n\n", slots.Select((slot, i) => $"[CAR_{i}]\nMODEL=car\nSKIN=s\n{slot}")));
        File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), "Mode: Race\n");
        var configuration = new ACServerConfiguration(null, ConfigurationLocations.FromOptions(null, Path.Join(cfg, "server_cfg.ini"), null), false, null, false);

        SessionManager session = null!;
        EntryCarManager cars = null!;
        cars = new EntryCarManager(configuration, (model, skin, id) => new EntryCar(model, skin, id, _ => null!, session, configuration, cars),
            null!, new OneAdmin(), new Lazy<OpenSlotFilterChain>(() => new OpenSlotFilterChain([new GuidSlotFilter(), new AiSlotFilter(cars, configuration)])));
        session = new SessionManager(configuration, null!, cars, null!, null!);
        await cars.StartingAsync(CancellationToken.None);
        // The session of the server does not run here, so the results know no drivers
        typeof(EntryCarManager).GetField(nameof(EntryCarManager.ClientConnected), BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(cars, null);
        return new TestServer(this, configuration, cars, session);
    }

    private sealed record TestServer(ReservedSlotTests Test, ACServerConfiguration Configuration, EntryCarManager Cars, SessionManager Session)
    {
        /// <summary>The slot the server gives the player, null for none.</summary>
        public async Task<int?> Join(string car, ulong guid, bool spectatorOnly = false)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var remote = new TcpClient();
            Test._connections.Add(remote);
            await remote.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var local = await listener.AcceptTcpClientAsync();
            Test._connections.Add(local);
            var client = new ACTcpClient(local, null!, Session, null!, Configuration, Cars, null!, null!, null!, null!, null!, null!, null!);
            return await Cars.TrySecureSlotAsync(client, new HandshakeRequest { RequestedCar = car, Guid = guid }, spectatorOnly) ? client.SessionId : null;
        }
    }

    private sealed class OneAdmin : IAdminService
    {
        public Task<bool> IsAdminAsync(ulong guid) => Task.FromResult(guid == Admin);
    }
}
