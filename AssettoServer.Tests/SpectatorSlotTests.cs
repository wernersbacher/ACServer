using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Threading.Channels;
using AssettoServer.Network.Tcp;
using AssettoServer.Server;
using AssettoServer.Server.Admin;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

/// <summary>
/// A slot with SPECTATOR_MODE=1 receives everything and looks empty to the others (docs/spectator-slot.md). Like
/// <see cref="BallastBroadcastTests"/> with real clients whose packets stay in the outgoing queue; the way through the
/// network is in <see cref="ScenarioServerTests"/>.
/// </summary>
[NonParallelizable] // changes the working directory
public class SpectatorSlotTests
{
    private const int Camera = 0;
    private const int Driver = 1;
    private const int Other = 2;
    private const ulong CameraGuid = 76561198000000009;
    private const ulong DriverGuid = 76561198000000001;

    private string _previousDirectory = null!;
    private string _directory = null!;
    private readonly List<TcpClient> _connections = [];
    private TcpListener _listener = null!;
    private EntryCarManager _entryCars = null!;
    private SessionManager _session = null!;
    private ACServerConfiguration _configuration = null!;
    private ChecksumManager _checksums = null!;

    [SetUp]
    public async Task Start()
    {
        _previousDirectory = Directory.GetCurrentDirectory();
        _directory = Path.Join(Path.GetTempPath(), $"assettoserver-spectator-{Guid.NewGuid():N}");
        var cfg = Path.Join(_directory, "cfg");
        Directory.CreateDirectory(cfg);
        Directory.SetCurrentDirectory(_directory);

        File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), """
            [SERVER]
            NAME=Spectator Test
            TRACK=ks_vallelunga
            CONFIG_TRACK=club_circuit
            UDP_PORT=9600
            TCP_PORT=9600
            HTTP_PORT=8081
            CLIENT_SEND_INTERVAL_HZ=20
            MAX_CLIENTS=3
            VOTING_QUORUM=100
            VOTE_DURATION=0

            [PRACTICE]
            TIME=10

            [WEATHER_0]
            GRAPHICS=3_clear
            BASE_TEMPERATURE_AMBIENT=20
            BASE_TEMPERATURE_ROAD=8
            """);
        File.WriteAllText(Path.Join(cfg, "entry_list.ini"), $"""
            [CAR_0]
            MODEL=car_a
            SKIN=camera
            SPECTATOR_MODE=1
            GUID={CameraGuid}
            AI=fixed

            [CAR_1]
            MODEL=car_a
            SKIN=a

            [CAR_2]
            MODEL=car_b
            SKIN=b
            SPECTATOR_MODE=0
            """);
        File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), "Mode: Freeroam\n");

        _configuration = new ACServerConfiguration(null, ConfigurationLocations.FromOptions(null, Path.Join(cfg, "server_cfg.ini"), null), false, null, false);
        _entryCars = new EntryCarManager(_configuration,
            (model, skin, id) => new EntryCar(model, skin, id, _ => null!, _session, _configuration, _entryCars),
            null!, new NoAdmins(), new Lazy<OpenSlotFilterChain>(() => new OpenSlotFilterChain([new GuidSlotFilter()])));
        _session = new SessionManager(_configuration, null!, _entryCars, null!, null!);
        await _entryCars.StartingAsync(CancellationToken.None);

        _checksums = new ChecksumManager(_configuration);
        Set(_checksums, nameof(ChecksumManager.TrackChecksums), new Dictionary<string, byte[]>());
        Set(_checksums, nameof(ChecksumManager.AdditionalCarChecksums), new Dictionary<string, byte[]>());
        Set(_checksums, nameof(ChecksumManager.CarChecksums), new Dictionary<string, Dictionary<string, byte[]>>());
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
    }

    [TearDown]
    public void Cleanup()
    {
        foreach (var connection in _connections) connection.Dispose();
        _connections.Clear();
        _listener.Dispose();
        _session.Dispose();
        Directory.SetCurrentDirectory(_previousDirectory);
        Directory.Delete(_directory, true);
    }

    [Test]
    public void TheModeBelongsToTheSlotAndSurvivesAReset()
    {
        foreach (var car in _entryCars.EntryCars) car.Reset();

        Assert.That(_entryCars.EntryCars.Select(car => car.IsSpectator), Is.EqualTo(new[] { true, false, false }));
        Assert.That(_configuration.EntryList.Cars[Camera].AiMode, Is.EqualTo(AiMode.None), "no traffic in the slot");
    }

    [Test]
    public async Task PositionsOfASpectatorGoNowhere()
    {
        await ConnectAll();
        var reported = new List<byte>();
        foreach (var car in _entryCars.EntryCars)
        {
            car.PositionUpdateReceived += (EntryCar sender, in PositionUpdateIn _) => reported.Add(sender.SessionId);
            car.PositionUpdateApplied += sender => reported.Add(sender.SessionId);
            car.UpdatePosition(Position(new Vector3(10, 0, 0)));
        }

        Assert.That(_entryCars.EntryCars.Select(car => car.HasUpdateToSend), Is.EqualTo(new[] { false, true, true }));
        Assert.That(reported, Is.EqualTo(new[] { 1, 1, 2, 2 }));
        Assert.That(_entryCars.EntryCars[Camera].Status.Position.X, Is.EqualTo(10), "the network bubble and the traffic need it");
        Assert.That(_entryCars.EntryCars.Select(car => car.HasDriverOnTrack), Is.EqualTo(new[] { false, true, true }));
    }

    [Test]
    public async Task CarStatesAreTakenOfDriversOnlyAndWhileACPitwallAsks()
    {
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finish", "test-token", "2");
        var queue = new StewardEventQueue();
        using var states = new ServerStewardCarStates(bridge, queue, _session, _entryCars, _configuration);
        await ConnectAll();
        ((System.Diagnostics.Stopwatch)typeof(SessionManager).GetField("_timeSource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_session)!).Start();
        var connected = (Delegate)typeof(EntryCarManager).GetField(nameof(EntryCarManager.ClientConnected), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_entryCars)!;
        foreach (var handler in connected.GetInvocationList().Where(handler => handler.Target == states))
        foreach (var car in _entryCars.EntryCars)
            handler.DynamicInvoke(car.Client, EventArgs.Empty);

        byte sequence = 0;
        async Task<byte[]> Drive()
        {
            await Task.Delay(120); // the server time goes on
            sequence++;
            foreach (var car in _entryCars.EntryCars)
                car.UpdatePosition(new PositionUpdateIn(sequence, sequence, new Vector3(10, 0, 0), Vector3.Zero, Vector3.Zero, 0, 0, 0, 0, 127, 127, 0, 0, default, 0, 0, 0));
            var taken = new StewardCarState[StewardCarStateRecorder.Capacity];
            return taken[..states.Recorder!.Take(taken, 0, out _)].Select(s => s.Car).ToArray();
        }

        Assert.That(await Drive(), Is.Empty);
        queue.SetWanted([StewardEventKinds.CarStates]);
        Assert.That(await Drive(), Is.EqualTo(new byte[] { Driver, Other }));
        _entryCars.EntryCars[Other].Client = null;
        Assert.That(await Drive(), Is.EqualTo(new byte[] { Driver }), "nobody drives the other car");
        queue.SetWanted([StewardEventKinds.Collision]);
        Assert.That(await Drive(), Is.Empty);
        Assert.That(states.Recorder!.Enabled, Is.False);
    }

    [Test]
    public async Task ASpectatorGetsEveryCarAtTheFullRate()
    {
        await ConnectAll();
        var driver = _entryCars.EntryCars[Driver];
        driver.UpdatePosition(Position(new Vector3(5000, 0, 0)));

        int Updates(int viewer) => Enumerable.Range(0, 5).Count(_ => driver.GetPositionUpdateForCar(_entryCars.EntryCars[viewer], out var _));
        Assert.That(Updates(Camera), Is.EqualTo(5));
        Assert.That(Updates(Other), Is.LessThan(5), "outside the network bubble");
    }

    [Test]
    public async Task NobodyIsToldThatASpectatorJoined()
    {
        await ConnectAll();

        SendChecksum(Camera);
        Assert.That(Sent(Driver), Is.Empty);

        SendChecksum(Other);
        Assert.That(Sent(Driver).Select(p => p.GetType()), Is.EqualTo(new[] { typeof(CarConnected), typeof(BallastUpdate) }));
        Assert.That(Sent(Camera).OfType<CarConnected>().Count(), Is.EqualTo(1), "the spectator sees the others join");
    }

    [Test]
    public async Task ASpectatorIsNoPlayerForOutsiders()
    {
        await ConnectAll();

        Assert.That(_entryCars.ConnectedCars, Has.Count.EqualTo(3));
        Assert.That(_entryCars.DriverCount, Is.EqualTo(2));
        var cars = await _entryCars.GetEntryListAsync(0);
        Assert.That(cars.Select(car => car.IsConnected), Is.EqualTo(new[] { false, true, true }));
        Assert.That(cars.Select(car => car.DriverName), Is.EqualTo(new[] { null, "Driver 1", "Driver 2" }));
    }

    [Test]
    public async Task VotesCountDriversOnlyAndCannotTargetASpectator()
    {
        await ConnectAll();
        var votes = new VoteManager(_configuration, _entryCars, _session);

        await votes.SetVote(Driver, VoteType.NextSession, true);
        Assert.That(Sent(Other).OfType<VoteResponse>().Single().Quorum, Is.EqualTo(2));

        await votes.SetVote(Driver, VoteType.KickPlayer, true, Camera);
        Assert.That(Sent(Other).OfType<VoteResponse>(), Is.Empty);
    }

    [Test]
    public async Task OnlyItsOwnerGetsAReservedSpectatorSlot()
    {
        Assert.That(_entryCars.HasReservedSpectatorSlot(Request("car_a", CameraGuid)), Is.True);
        Assert.That(_entryCars.HasReservedSpectatorSlot(Request("car_a:0", CameraGuid)), Is.True);
        Assert.That(_entryCars.HasReservedSpectatorSlot(Request("car_b", CameraGuid)), Is.False);
        Assert.That(_entryCars.HasReservedSpectatorSlot(Request("car_a", DriverGuid)), Is.False);

        Assert.That(await Join("car_a:0", DriverGuid), Is.Null);
        Assert.That(await Join("car_a", DriverGuid), Is.EqualTo(Driver));
        Assert.That(await Join("car_a", DriverGuid + 1), Is.Null, "only the spectator slot is left");
        Assert.That(await Join("car_a", CameraGuid), Is.EqualTo(Camera));
    }

    [Test]
    public async Task AClosedSessionIsOpenForTheSpectatorSlotOnly()
    {
        Assert.That(await Join("car_a:1", CameraGuid, spectatorOnly: true), Is.Null);
        Assert.That(await Join("car_a", CameraGuid, spectatorOnly: true), Is.EqualTo(Camera));
        Assert.That(await Join("car_a", CameraGuid, spectatorOnly: true), Is.Null, "taken");
    }

    [Test]
    public async Task ASpectatorStartsBehindEverybodyOnTheGrid()
    {
        await Connect(Camera);
        await Connect(Other);
        var state = new SessionState(new SessionConfiguration { Type = SessionType.Race, Laps = 5 }, () => 0);

        state.SetGrid(_entryCars.EntryCars, null, 0);

        Assert.That(state.Grid!.Select(car => (int)car.SessionId), Is.EqualTo(new[] { Other, Driver, Camera }));
    }

    [Test]
    public void TheCarListTellsNobodyAboutTheMode()
    {
        var packet = new CarListResponse
        {
            EntryCarsCount = 1, EntryCars = [_entryCars.EntryCars[Camera]],
            CarResults = new Dictionary<byte, EntryCarResult> { [Camera] = new(null) }
        };
        var buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        writer.WritePacket(in packet);

        var reader = new PacketReader(null, buffer.AsMemory(3));
        Assert.That(reader.Read<byte>(), Is.EqualTo(Camera));
        Assert.That(reader.ReadUTF8String(), Is.EqualTo("car_a"));
        Assert.That(reader.ReadUTF8String(), Is.EqualTo("camera"));
        Assert.That(reader.ReadUTF8String() + reader.ReadUTF8String() + reader.ReadUTF8String(), Is.Empty);
        Assert.That(reader.Read<byte>(), Is.Zero);
    }

    [TestCase(ACServerProtocol.LapCompleted, true)]
    [TestCase(ACServerProtocol.ClientEvent, true)]
    [TestCase(ACServerProtocol.VoteKickUser, true)]
    [TestCase(ACServerProtocol.Chat, false)]
    [TestCase(ACServerProtocol.CarListRequest, false)]
    [TestCase(ACServerProtocol.Checksum, false)]
    [TestCase(ACServerProtocol.Extended, false)]
    [TestCase(ACServerProtocol.P2PUpdate, false)]
    [TestCase(ACServerProtocol.CleanExitDrive, false)]
    public void DropsWhatIsAboutTheOwnCar(ACServerProtocol packet, bool dropped) =>
        Assert.That(ACTcpClient.IsAboutOwnCar(packet), Is.EqualTo(dropped));

    [Test]
    public void ReadsTheReservationOfASpectatorSlot()
    {
        EntryList Read(string guid)
        {
            File.WriteAllText("list.ini", $"[CAR_0]\nMODEL=a\nSPECTATOR_MODE=1\nGUID={guid}\n");
            return EntryList.FromFile("list.ini");
        }

        Assert.That(Read("1; 2;").Cars[0].AllowedGuids, Is.EqualTo(new ulong[] { 1, 2 }));
        Assert.That(Read("").Cars[0].AllowedGuids, Is.Empty);
        // Other slots with a typo only get a warning (ReservedSlotTests)
        Assert.That(() => Read("7656x"), Throws.TypeOf<ConfigurationException>());
        Assert.That(() => Read("1;7656x"), Throws.TypeOf<ConfigurationException>());
    }

    private async Task ConnectAll()
    {
        for (int i = 0; i < _entryCars.EntryCars.Length; i++) await Connect(i);
    }

    private async Task Connect(int slot)
    {
        var car = _entryCars.EntryCars[slot];
        var client = await CreateClient();
        client.Name = $"Driver {slot}";
        client.SessionId = car.SessionId;
        client.EntryCar = car;
        client.Guid = slot == Camera ? CameraGuid : DriverGuid - Driver + (ulong)slot;
        client.IsConnected = true;
        Set(client, nameof(ACTcpClient.HasSentFirstUpdate), true);
        car.Client = client;
        _entryCars.ConnectedCars[slot] = car;
    }

    private async Task<ACTcpClient> CreateClient()
    {
        var remote = new TcpClient();
        _connections.Add(remote);
        await remote.ConnectAsync((IPEndPoint)_listener.LocalEndpoint);
        var local = await _listener.AcceptTcpClientAsync();
        _connections.Add(local);
        return new ACTcpClient(local, null!, _session, null!, _configuration, _entryCars, null!, _checksums, null!, null!, null!, null!, null!);
    }

    /// <summary>The slot the server gives the player, null for none.</summary>
    private async Task<int?> Join(string car, ulong guid, bool spectatorOnly = false)
    {
        var client = await CreateClient();
        // The session of the server does not run here, so the results know no drivers
        typeof(EntryCarManager).GetField(nameof(EntryCarManager.ClientConnected), BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_entryCars, null);
        return await _entryCars.TrySecureSlotAsync(client, Request(car, guid), spectatorOnly) ? client.SessionId : null;
    }

    private static HandshakeRequest Request(string car, ulong guid) => new() { RequestedCar = car, Guid = guid };

    private static PositionUpdateIn Position(Vector3 position) =>
        new(1, 1, position, Vector3.Zero, Vector3.Zero, 0, 0, 0, 0, 127, 127, 0, 0, default, 0, 0, 0);

    private void SendChecksum(int slot)
    {
        object reader = new PacketReader(null, new byte[1 + 16]);
        typeof(ACTcpClient).GetMethod("OnChecksum", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_entryCars.EntryCars[slot].Client, [reader]);
    }

    /// <summary>Takes the packets waiting for the client.</summary>
    private List<IOutgoingNetworkPacket> Sent(int slot)
    {
        var channel = (Channel<IOutgoingNetworkPacket>)typeof(ACTcpClient)
            .GetProperty("OutgoingPacketChannel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_entryCars.EntryCars[slot].Client)!;
        var packets = new List<IOutgoingNetworkPacket>();
        while (channel.Reader.TryRead(out var packet)) packets.Add(packet);
        return packets;
    }

    private static void Set(object target, string property, object value) =>
        target.GetType().GetProperty(property)!.SetValue(target, value);

    private sealed class NoAdmins : IAdminService
    {
        public Task<bool> IsAdminAsync(ulong guid) => Task.FromResult(false);
    }
}
