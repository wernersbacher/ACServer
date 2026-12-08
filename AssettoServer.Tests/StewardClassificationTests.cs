using AssettoServer.Server;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

public class StewardClassificationTests
{
    private const string CarModel = "abarth500";

    [Test]
    public void StewardTimePenaltyChangesWinnerAndReverseGridButPreservesRawTime()
    {
        var a = new TestCar(0, new(1));
        var b = new TestCar(1, new(2));
        var session = CreateRace();
        var firstAcrossTheLine = AddFinisher(session, a, totalTime: 178_000);
        var secondAcrossTheLine = AddFinisher(session, b, totalTime: 180_000);
        var penalty = new StewardPenalty("1", CarModel, 5_000, false, "Track limits", Guid.NewGuid());

        Assert.That(session.GetStandings().Select(result => result.Key), Is.EqualTo(new byte[] { 0, 1 }));
        Assert.That(session.ApplyStewardPenalties([penalty]), Is.True);
        Assert.That(session.ApplyStewardPenalties([penalty]), Is.True, "A retry replaces the same decision batch");

        Assert.Multiple(() =>
        {
            Assert.That(firstAcrossTheLine.TotalTime, Is.EqualTo(178_000));
            Assert.That(firstAcrossTheLine.ClassifiedTime, Is.EqualTo(183_000));
            Assert.That(secondAcrossTheLine.ClassifiedTime, Is.EqualTo(180_000));
            Assert.That(firstAcrossTheLine.StewardPenalties.Single().Id, Is.EqualTo(penalty.Id));
            Assert.That(session.GetStandings().Select(result => result.Key), Is.EqualTo(new byte[] { 1, 0 }));
            Assert.That(secondAcrossTheLine.RacePos, Is.Zero);
        });

        var reverseRace = CreateRace();
        reverseRace.IsReversedGridRace = true;
        reverseRace.SetGrid([a, b], session, reversedPositions: 2);
        Assert.That(reverseRace.Grid!.Select(car => car.SessionId), Is.EqualTo(new byte[] { 0, 1 }));
    }

    [Test]
    public void RaceOverUsesAdjustedTimesAndLeavesDisqualifiedDriversUnclassified()
    {
        var a = new TestCar(0, new(10));
        var b = new TestCar(1, new(20));
        var c = new TestCar(2, new(30));
        var session = CreateRace();
        AddFinisher(session, a, totalTime: 178_000);
        AddFinisher(session, b, totalTime: 180_000);
        var disqualified = AddFinisher(session, c, totalTime: 170_000);

        Assert.That(session.ApplyStewardPenalties([
            new("10", CarModel, 120_000, false, "Speeding", Guid.NewGuid()),
            new("30", CarModel, 0, true, "Unserved drive-through", Guid.NewGuid())]), Is.True);

        var packet = new RaceOver { IsRace = true, PickupMode = true, Results = session.Results! };
        var buffer = new byte[64];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(packet);
        var reader = new PacketReader(null, buffer.AsMemory(0, length));
        Assert.That(reader.Read<byte>(), Is.EqualTo((byte)ACServerProtocol.RaceOver));

        var rows = new Dictionary<byte, (uint Time, ushort Laps)>();
        for (int i = 0; i < session.Results!.Count; i++)
            rows.Add(reader.Read<byte>(), (reader.Read<uint>(), reader.Read<ushort>()));

        Assert.Multiple(() =>
        {
            Assert.That(rows[0], Is.EqualTo((298_000u, (ushort)2)), "Even a penalty longer than a lap remains a time penalty");
            Assert.That(rows[1], Is.EqualTo((180_000u, (ushort)2)));
            Assert.That(rows[2], Is.EqualTo((uint.MaxValue, (ushort)0)));
            Assert.That(disqualified.TotalTime, Is.EqualTo(170_000));
            Assert.That(disqualified.NumLaps, Is.EqualTo(2));
            Assert.That(session.GetStandings().Select(result => result.Key), Is.EqualTo(new byte[] { 1, 0, 2 }));
        });

        var reverseRace = CreateRace();
        reverseRace.IsReversedGridRace = true;
        reverseRace.SetGrid([a, b, c], session, reversedPositions: -1);
        Assert.That(reverseRace.Grid!.Select(car => car.SessionId), Is.EqualTo(new byte[] { 0, 1, 2 }));
        Assert.That(reverseRace.InvertedGridSlots, Is.EqualTo(2));
    }

    [Test]
    public void AReusedSlotDoesNotReceiveThePreviousDriversPenalty()
    {
        var session = CreateRace();
        var previousDriver = AddFinisher(session, new TestCar(0, new(1)), totalTime: 180_000);
        var currentDriver = AddFinisher(session, new TestCar(0, new(2)), totalTime: 190_000);
        var previousPenalty = new StewardPenalty("1", CarModel, 5_000, false, null, Guid.NewGuid());

        Assert.That(session.ApplyStewardPenalties([
            previousPenalty,
            new("2", "another_car", 3_000, false, null, Guid.NewGuid())]), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(previousDriver.ClassifiedTime, Is.EqualTo(185_000));
            Assert.That(currentDriver.ClassifiedTime, Is.EqualTo(190_000));
            Assert.That(currentDriver.StewardPenalties, Is.Empty);
        });
    }

    [Test]
    public void DuplicateDecisionIdsLeaveThePreviousClassificationUntouched()
    {
        var session = CreateRace();
        var a = AddFinisher(session, new TestCar(0, new(1)), totalTime: 178_000);
        var b = AddFinisher(session, new TestCar(1, new(2)), totalTime: 180_000);
        var penalty = new StewardPenalty("1", CarModel, 5_000, false, null, Guid.NewGuid());

        Assert.That(session.ApplyStewardPenalties([penalty]), Is.True);
        Assert.That(session.ApplyStewardPenalties([penalty with { Milliseconds = 500 }, penalty with { Guid = "2" }]), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(a.ClassifiedTime, Is.EqualTo(183_000));
            Assert.That(b.ClassifiedTime, Is.EqualTo(180_000));
            Assert.That(session.GetStandings().Select(result => result.Key), Is.EqualTo(new byte[] { 1, 0 }));
        });
    }

    private static SessionState CreateRace() => new(new SessionConfiguration { Type = SessionType.Race }, () => 0)
    {
        Results = []
    };

    private static EntryCarResult AddFinisher(SessionState session, TestCar car, uint totalTime)
    {
        var result = new EntryCarResult(car.Client)
        {
            NumLaps = 2,
            TotalTime = totalTime,
            LastLap = 90_000,
            HasCompletedLastLap = true
        };
        session.Results![car.SessionId] = result;
        session.ResultArchive.ObserveDriver(car.SessionId, car.Model, car.Skin, 0, 0, result);
        return result;
    }

    private sealed record TestDriver(ulong Guid) : IClient
    {
        public string? Name => null;
        public string? Team => null;
        public string? NationCode => null;
    }

    private sealed record TestCar(byte SessionId, TestDriver Client) : IEntryCar<IClient>
    {
        IClient IEntryCar<IClient>.Client => Client;
        public bool IsSpectator => false;
        public string Model => CarModel;
        public string Skin => "";
        public CarStatus Status { get; } = new();
        public bool AiControlled => false;
        public string? AiName => null;
    }
}
