using AssettoServer.Server;
using AssettoServer.Server.Configuration.Kunos;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;

namespace AssettoServer.Tests;

public class SessionTests
{
    [TestCase(2, 1, 3, 0, 2, 4)]
    [TestCase(-1, 0, 1, 3, 2, 4)]
    [TestCase(10, 0, 1, 3, 2, 4)]
    public void RaceTwoReversesOnlyTheSpecifiedFinishersInRaceOrder(int reverse, params int[] expected)
    {
        TestCar[] cars = [new(0, new(1)), new(1, new(2)), new(2, new(3)), new(3, new(4)), new(4, null)];
        var firstRace = CreateSession(SessionType.Race);
        firstRace.Results = new()
        {
            [0] = new(cars[0].Client) { NumLaps = 3, TotalTime = 283_000, BestLap = 90_000, HasCompletedLastLap = true },
            [1] = new(cars[1].Client) { NumLaps = 3, TotalTime = 280_000, BestLap = 91_000, HasCompletedLastLap = true },
            [2] = new(cars[2].Client) { NumLaps = 2, TotalTime = 185_000, BestLap = 85_000 },
            [3] = new(cars[3].Client) { NumLaps = 3, TotalTime = 275_000, BestLap = 92_000, HasCompletedLastLap = true },
            [4] = new(null)
        };

        var raceTwo = CreateSession(SessionType.Race);
        raceTwo.IsReversedGridRace = true;
        raceTwo.SetGrid(cars, firstRace, reverse);

        Assert.That(raceTwo.Grid!.Select(car => car.SessionId), Is.EqualTo(expected.Select(id => (byte)id)));
        Assert.That(raceTwo.InvertedGridSlots, Is.EqualTo(reverse == 2 ? 2 : 3));
        Assert.That(raceTwo.GetGridPosition(3), Is.EqualTo(Array.IndexOf(expected, 3)));
    }

    [Test]
    public void QualifyingGridKeepsUnqualifiedDriversAndDoesNotTransferTimesAcrossSlotOwners()
    {
        TestCar[] cars = [new(0, new(11)), new(1, new(2)), new(2, new(3)), new(3, new(4)), new(4, null)];
        var qualifying = CreateSession(SessionType.Qualifying);
        qualifying.Results = new()
        {
            [0] = new(new TestDriver(1)) { BestLap = 80_000 },
            [1] = new(cars[1].Client),
            [2] = new(cars[2].Client) { BestLap = 95_000 },
            [3] = new(cars[3].Client) { BestLap = 90_000 },
            [4] = new(new TestDriver(5)) { BestLap = 85_000 }
        };

        var race = CreateSession(SessionType.Race);
        race.SetGrid(cars, qualifying, reversedPositions: 0);

        Assert.That(race.Grid!.Select(car => car.SessionId), Is.EqualTo(new byte[] { 3, 2, 0, 1, 4 }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RaceOnlyServerRunsOneReverseGridHeatBeforeLoopOrShutdown(bool loop)
    {
        var race = CreateSession(SessionType.Race);
        Assert.That(SessionManager.GetNextSession(1, null, reverseGrid: true, loop), Is.EqualTo((0, false)));
        Assert.That(SessionManager.GetNextSession(1, race, reverseGrid: true, loop), Is.EqualTo((0, true)));

        race.IsReversedGridRace = true;
        Assert.That(SessionManager.GetNextSession(1, race, reverseGrid: true, loop), Is.EqualTo(loop ? ((int, bool)?)(0, false) : null));
    }

    [Test]
    public void RaceWeekendReturnsToPracticeAfterReverseGridHeat()
    {
        var practice = CreateSession(SessionType.Practice);
        var qualifying = CreateSession(SessionType.Qualifying);
        qualifying.Configuration.Id = 1;
        var race = CreateSession(SessionType.Race);
        race.Configuration.Id = 2;

        Assert.That(SessionManager.GetNextSession(3, practice, reverseGrid: true, loop: true), Is.EqualTo((1, false)));
        Assert.That(SessionManager.GetNextSession(3, qualifying, reverseGrid: true, loop: true), Is.EqualTo((2, false)));
        Assert.That(SessionManager.GetNextSession(3, race, reverseGrid: true, loop: true), Is.EqualTo((2, true)));

        race.IsReversedGridRace = true;
        Assert.That(SessionManager.GetNextSession(3, race, reverseGrid: true, loop: true), Is.EqualTo((0, false)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TimedRaceLetsLappedDriversFinishAfterLeader(bool extraLap)
    {
        long clock = 20_000;
        var race = new SessionState(new SessionConfiguration { Type = SessionType.Race, Time = 1 }, () => clock);
        var leader = new EntryCarResult(null);
        var lapped = new EntryCarResult(null);
        race.TryRecordLap(leader, 20_000, 0, 0, extraLap);
        clock = 40_000;
        race.TryRecordLap(leader, 20_000, 0, 0, extraLap);
        race.TryRecordLap(lapped, 40_000, 0, 0, extraLap);
        clock = 60_000;
        race.TryRecordLap(leader, 20_000, 0, 0, extraLap);
        Assert.That(leader.HasCompletedLastLap, Is.EqualTo(!extraLap));

        if (extraLap)
        {
            clock = 80_000;
            race.TryRecordLap(leader, 20_000, 0, 0, extraLap);
        }

        clock = 85_000;
        Assert.That(race.TryRecordLap(lapped, 45_000, 0, 0, extraLap), Is.True);
        Assert.That(lapped.HasCompletedLastLap, Is.True);
        Assert.That(race.TryRecordLap(lapped, 45_000, 0, 0, extraLap), Is.False);
    }

    [Test]
    public void LapRaceRejectsLapsBeforeStartAndAfterResults()
    {
        long clock = 9_999;
        var race = new SessionState(new SessionConfiguration { Type = SessionType.Race, Laps = 1 }, () => clock)
        {
            StartTimeMilliseconds = 10_000
        };
        var winner = new EntryCarResult(null);
        var other = new EntryCarResult(null);
        Assert.That(race.IsCutoffReached, Is.False);
        Assert.That(race.TimeLeftMilliseconds, Is.EqualTo(1));
        Assert.That(race.TryRecordLap(winner, 100, 0, 200, false), Is.False);

        clock = 10_000;
        Assert.That(race.IsCutoffReached, Is.True);
        Assert.That(race.TimeLeftMilliseconds, Is.Zero);
        Assert.That(race.TryRecordLap(winner, 100, 0, 200, false), Is.True);
        Assert.That(winner.TotalTime, Is.Zero);
        Assert.That(winner.HasCompletedLastLap, Is.True);

        race.HasSentRaceOverPacket = true;
        Assert.That(race.TryRecordLap(other, 100, 0, 0, false), Is.False);
        Assert.That(other.NumLaps, Is.Zero);
    }

    [Test]
    public void RaceConfiguredToCloseAtStartStopsAcceptingJoinsTwentySecondsBeforeGreen()
    {
        long clock = 39_999;
        var race = new SessionState(new SessionConfiguration { Type = SessionType.Race, Laps = 3, IsOpen = IsOpenMode.CloseAtStart },
            () => clock) { StartTimeMilliseconds = 60_000 };

        Assert.That(race.IsCutoffReached, Is.False);
        clock = 40_000;
        Assert.That(race.IsCutoffReached, Is.True);
    }

    [Test]
    public void QualifyingOvertimeUsesFastestValidLapEvenAfterLongUptime()
    {
        const long start = 3_600_000;
        long clock = start + 100_000;
        var qualifying = new SessionState(new SessionConfiguration { Type = SessionType.Qualifying, Time = 5 }, () => clock)
        {
            StartTimeMilliseconds = start
        };
        var clean = new EntryCarResult(null);
        var cuts = new EntryCarResult(null);
        qualifying.Results = new() { [0] = clean, [1] = cuts };
        qualifying.TryRecordLap(clean, 90_000, 0, 0, false);
        qualifying.TryRecordLap(cuts, 85_000, 1, 0, false);

        Assert.That(qualifying.GetQualifyingOverTime(120), Is.EqualTo(108_000));
        clock = start + qualifying.TimeLimitMilliseconds;
        Assert.That(qualifying.TryRecordLap(cuts, 86_000, 1, 0, false), Is.True);
        Assert.That(cuts.HasCompletedLastLap, Is.True);
        Assert.That(cuts.BestLap, Is.EqualTo(EntryCarResult.NoLapTime));
    }

    [Test]
    public void DynamicTrackTransfersOnlyTheGripActuallyGained()
    {
        var track = new DynamicTrackConfiguration { StartGrip = 0.9f, SessionTransfer = 0.9f, LapGain = 1, TotalLapCount = 30 };

        track.TransferSession();

        Assert.That(track.CurrentGrip, Is.EqualTo(0.99f).Within(0.0001f));
    }

    [Test]
    public void HandshakeKeepsSpawnPositionSeparateFromTheSlotId()
    {
        byte[] buffer = new byte[512];
        var writer = new PacketWriter(buffer);
        var handshake = new HandshakeResponse { SessionId = 5, SpawnPosition = 2, CurrentSession = new Session(), Sessions = [] };
        int length = writer.WritePacket(handshake);
        var reader = new PacketReader(null, buffer.AsMemory(0, length));
        reader.Read<byte>();
        var parsed = reader.ReadPacket<HandshakeResponse>();

        Assert.That(parsed.SessionId, Is.EqualTo(5));
        Assert.That(parsed.SpawnPosition, Is.EqualTo(2));
    }

    [Test]
    public void NoVotesDoNotContributeToQuorum()
    {
        Assert.That(VoteManager.HasReachedQuorum([true, false, false], 2), Is.False);
        Assert.That(VoteManager.HasReachedQuorum([true, true, false], 2), Is.True);
    }

    [Test]
    public async Task PacketReaderOnlyReturnsCompletePayloads()
    {
        using var completeFrame = new MemoryStream([1, 0, 0x5A]);
        var complete = new PacketReader(completeFrame, new byte[8]);
        complete.SliceBuffer(await complete.ReadPacketAsync());
        Assert.That(complete.Read<byte>(), Is.EqualTo(0x5A));

        using var disconnectedMidFrame = new MemoryStream([2, 0, 0x5A]);
        var incomplete = new PacketReader(disconnectedMidFrame, new byte[8]);
        Assert.That(await incomplete.ReadPacketAsync(), Is.Zero);
    }

    [TestCase(180, 3)]
    [TestCase(0, 0)]
    [TestCase(90, 2)]
    [TestCase(3600, 60)]
    [TestCase(ushort.MaxValue * 60, ushort.MaxValue)]
    public void PluginSetSessionTimeIsSecondsAndBecomesMinutes(int seconds, int minutes)
    {
        int? converted = SessionManager.PluginSessionTimeToMinutes(seconds);
        Assert.That(converted, Is.EqualTo(minutes));

        // What CM shows: durations are advertised in seconds, so a 3-minute qualifying must advertise 180, not 10800.
        var qualifying = new SessionConfiguration { Type = SessionType.Qualifying, Time = converted!.Value };
        Assert.That(qualifying.AdvertisedDuration, Is.EqualTo(minutes * 60));
    }

    [TestCase(-1)]
    [TestCase(ushort.MaxValue * 60 + 1)]
    [TestCase(int.MaxValue)]
    public void PluginSetSessionTimeOutOfRangeIsRejected(int seconds) =>
        Assert.That(SessionManager.PluginSessionTimeToMinutes(seconds), Is.Null);

    private static SessionState CreateSession(SessionType type) => new(new SessionConfiguration { Type = type }, () => 0);

    private sealed record TestDriver(ulong Guid) : IClient
    {
        public string? Name => null;
        public string? Team => null;
        public string? NationCode => null;
    }

    private sealed record TestCar(byte SessionId, TestDriver? Client) : IEntryCar<IClient>
    {
        IClient? IEntryCar<IClient>.Client => Client;
        public bool IsSpectator => false;
        public string Model => "abarth500";
        public string Skin => "";
        public CarStatus Status { get; } = new();
        public bool AiControlled => false;
        public string? AiName => null;
    }
}
