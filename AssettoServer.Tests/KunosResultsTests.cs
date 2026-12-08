using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using AssettoServer.Server;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.UdpPlugin;

namespace AssettoServer.Tests;

public class KunosResultsTests
{
    [Test]
    public void CompleteResultPreservesDrivenTimeAndWritesExactStewardPenalty()
    {
        var archive = new KunosResultArchive();
        var early = new EntryCarResult(null) { Guid = 123, Name = "First across", NumLaps = 1, TotalTime = 88_000,
            BestLap = 88_000, HasCompletedLastLap = true };
        var late = new EntryCarResult(null) { Guid = 456, Name = "Winner", NumLaps = 1, TotalTime = 90_000,
            BestLap = 90_000, HasCompletedLastLap = true };
        var penaltyId = Guid.Parse("c1407093-3aac-5ee3-9302-fa073ef3ddda");
        early.SetStewardPenalties([new(penaltyId, 5000, false, "Track limits")]);
        archive.ObserveDriver(0, "abarth500", "red", 20, 1, early);
        archive.ObserveDriver(1, "abarth500", "blue", 0, 0, late);
        archive.RecordLap(early, new LapCompletedIncoming { LapTime = 88_000, Cuts = 2, Splits = [30_000, 28_000, 30_000] }, 88_000, "M");
        archive.RecordLap(late, new LapCompletedIncoming { LapTime = 90_000 }, 90_000, "H");

        var directory = Directory.CreateTempSubdirectory("assetto-results-");
        try
        {
            string? filename = KunosResultsWriter.Write(directory.FullName, "monza", "junior", SessionType.Race, archive, stewardPreapplied: true);
            Assert.That(filename, Does.Match(@"^\d{4}(?:_\d+){5}_[0-9a-f]{32}_RACE\.json$"));
            Assert.That(directory.EnumerateFiles().Select(file => file.Name), Is.EqualTo(new[] { filename }));

            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.FullName, filename!)));
            var report = json.RootElement;
            var standings = report.GetProperty("Result");
            var penalized = standings[1];
            var penalty = penalized.GetProperty("Penalties")[0];
            var lap = report.GetProperty("Laps")[0];
            Assert.Multiple(() =>
            {
                Assert.That(report.GetProperty("TrackName").GetString(), Is.EqualTo("monza"));
                Assert.That(report.GetProperty("TrackConfig").GetString(), Is.EqualTo("junior"));
                Assert.That(report.GetProperty("Type").GetString(), Is.EqualTo("RACE"));
                Assert.That(report.GetProperty("StewardPreapplied").GetBoolean(), Is.True);
                Assert.That(report.TryGetProperty("Incomplete", out _), Is.False);
                Assert.That(report.GetProperty("Cars")[0].GetProperty("Driver").GetProperty("Guid").GetString(), Is.EqualTo("123"));
                Assert.That(standings[0].GetProperty("DriverGuid").GetString(), Is.EqualTo("456"));
                Assert.That(penalized.GetProperty("Finished").GetBoolean(), Is.True);
                Assert.That(penalized.GetProperty("TotalTime").GetInt64(), Is.EqualTo(88_000));
                Assert.That(penalized.GetProperty("PenaltyTime").GetInt64(), Is.EqualTo(5_000_000_000L));
                Assert.That(penalty.GetProperty("ID").GetGuid(), Is.EqualTo(penaltyId));
                Assert.That(penalty.GetProperty("Seconds").GetDouble(), Is.EqualTo(5));
                Assert.That(lap.GetProperty("Timestamp").GetInt64(), Is.EqualTo(88_000));
                Assert.That(lap.GetProperty("Sectors").EnumerateArray().Select(sector => sector.GetUInt32()),
                    Is.EqualTo(new uint[] { 30_000, 28_000, 30_000 }));
            });
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Test]
    public void RevisedLapCutsUseEachEqualTimeOnceAndUpdateBestOnlyAfterValidation()
    {
        var archive = new KunosResultArchive();
        var driver = new EntryCarResult(null) { Guid = 123, BestLap = 80_000 };
        archive.ObserveDriver(4, "abarth500", "red", 0, 0, driver);
        archive.RecordLap(driver, new LapCompletedIncoming { LapTime = 80_000 }, 80_000, null);
        archive.RecordLap(driver, new LapCompletedIncoming { LapTime = 80_000 }, 160_000, null);
        archive.RecordLap(driver, new LapCompletedIncoming { LapTime = 81_000, Cuts = 1 }, 241_000, null);
        var voidFirst = new StewardLapDecision("123", "abarth500", 80_000, 1, VoidedByLateCut: true);
        var rejectSecond = new StewardLapDecision("123", "abarth500", 80_000, 2);
        var acceptThird = new StewardLapDecision("123", "abarth500", 81_000, 0);

        Assert.That(archive.ApplyStewardLapDecisions([voidFirst, rejectSecond with { Guid = "456" }]), Is.False);
        Assert.That(archive.Laps.Select(lap => lap.Cuts), Is.EqualTo(new[] { 0, 0, 1 }));
        Assert.That(archive.ApplyStewardLapDecisions([voidFirst, rejectSecond, acceptThird], validateOnly: true), Is.True);
        Assert.That(driver.BestLap, Is.EqualTo(80_000));
        Assert.That(archive.ApplyStewardLapDecisions([voidFirst, rejectSecond, acceptThird]), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(driver.BestLap, Is.EqualTo(81_000));
            Assert.That(archive.Laps.Select(lap => lap.Cuts), Is.EqualTo(new[] { 1, 2, 0 }));
            Assert.That(archive.Laps.Select(lap => lap.VoidedByLateCut), Is.EqualTo(new[] { true, false, false }));
        });
    }

    [Test]
    public void ReconnectedDriverKeepsArchivedIdentityWhenAnotherDriverTakesTheOriginalSlot()
    {
        var archive = new KunosResultArchive();
        var first = new EntryCarResult(null) { Guid = 123 };
        var next = new EntryCarResult(null) { Guid = 456 };
        archive.ObserveDriver(4, "abarth500", "red", 0, 0, first);
        archive.ObserveDriver(4, "abarth500", "red", 0, 0, next);
        archive.ObserveDriver(9, "abarth500", "blue", 0, 0, first);

        Assert.Multiple(() =>
        {
            Assert.That(archive.FindDriver(123, "abarth500"), Is.SameAs(first));
            Assert.That(archive.FindDriver(123, "bmw"), Is.Null);
            Assert.That(archive.Entrants.Select(entrant => entrant.CarId), Is.EquivalentTo(new[] { 4, 256 }));
        });
    }

    [Test]
    public void EndSessionCarriesTheUtf32FilenameExpectedByKunosPlugins()
    {
        const string filename = "2026_12_8_21_36_RACE.json";
        byte[] buffer = new byte[256];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(new EndSession { ReportJsonFilename = filename });

        Assert.Multiple(() =>
        {
            Assert.That(buffer[0], Is.EqualTo((byte)UdpPluginProtocol.EndSession));
            Assert.That(buffer[1], Is.EqualTo(filename.Length));
            Assert.That(buffer[2..length], Is.EqualTo(Encoding.UTF32.GetBytes(filename)));
        });
    }

    [Test]
    public void LegacySessionInfoWeatherUsesSingleByteTextBeforeElapsedMilliseconds()
    {
        const string graphics = "3_clear";
        const int elapsed = -8000;
        byte[] buffer = new byte[128];
        var writer = new PacketWriter(buffer);
        int length = writer.WritePacket(new SessionInfo { WeatherGraphics = graphics, ElapsedMs = elapsed });
        int weather = length - sizeof(int) - graphics.Length - 1;

        Assert.Multiple(() =>
        {
            Assert.That(buffer[weather], Is.EqualTo(graphics.Length));
            Assert.That(Encoding.UTF8.GetString(buffer.AsSpan(weather + 1, graphics.Length)), Is.EqualTo(graphics));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(length - sizeof(int), sizeof(int))), Is.EqualTo(elapsed));
        });
    }
}
