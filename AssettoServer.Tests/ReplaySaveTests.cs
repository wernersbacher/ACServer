using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.GeoParams;
using AssettoServer.Server.OpenSlotFilters;
using AssettoServer.Server.Weather;
using Microsoft.Extensions.Hosting;
using ReplayPlugin;
using ReplayPlugin.Data;

namespace AssettoServer.Tests;

/// <summary>
/// Saves replays with the real ReplaySegmentManager, ReplayWriter and ReplayService from fake frames: three cars at 20 Hz
/// for 90 simulated seconds (a fake server clock, no waiting). Only the file is checked, not that Assetto Corsa plays it.
/// </summary>
[NonParallelizable] // changes the working directory
public class ReplaySaveTests
{
    private const int FrameIntervalMs = 50; // CLIENT_SEND_INTERVAL_HZ=20, RefreshRateDivisor 1
    private const int CarCount = 3;
    private const int FeedSeconds = 90;

    private string _previousDirectory = null!;
    private string _directory = null!;
    private ReplayBufferDirectory _buffer = null!;
    private ReplaySegmentManager? _segments;
    private ReplayService? _service;

    private sealed class FakeClockSessionManager(ACServerConfiguration configuration, EntryCarManager entryCars, Lazy<WeatherManager> weather)
        : SessionManager(configuration, null!, entryCars, weather, null!)
    {
        public long Now { get; set; }
        public override long ServerTimeMilliseconds => Now;
    }

    private sealed class Rig
    {
        public required FakeClockSessionManager Session { get; init; }
        public required ReplaySegmentManager Segments { get; init; }
        public required ReplayService Service { get; init; }
        public required ReplayConfiguration Replay { get; init; }
        public required ReplayMetadataProvider Metadata { get; init; }
    }

    [SetUp]
    public void EnterTemporaryWorkingDirectory()
    {
        _previousDirectory = Directory.GetCurrentDirectory();
        _directory = Path.Join(Path.GetTempPath(), $"assettoserver-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        Directory.SetCurrentDirectory(_directory);
        // the segment files go to a directory of this test, not the process wide ConfigurationLocations.CacheDirectory buffer
        _buffer = new ReplayBufferDirectory(Path.Join(_directory, "cache", "replay"));
    }

    [TearDown]
    public async Task LeaveTemporaryWorkingDirectory()
    {
        if (_service != null) await _service.StopAsync(CancellationToken.None);
        _service = null;
        _segments?.Dispose();
        _segments = null;
        _buffer.Dispose();
        Directory.SetCurrentDirectory(_previousDirectory);
        Directory.Delete(_directory, true);
        Assert.That(Directory.Exists(_directory), Is.False, "the test must leave no temp files behind");
    }

    private async Task<Rig> CreateRigAsync(Action<ReplayConfiguration>? configure = null, string extraConfig = "")
    {
        var cfg = Path.Join(_directory, "cfg");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Join(cfg, "server_cfg.ini"), """
            [SERVER]
            NAME=Replay Test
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
        File.WriteAllText(Path.Join(cfg, "entry_list.ini"), string.Concat(Enumerable.Range(0, CarCount).Select(i => $"""
            [CAR_{i}]
            MODEL=car_model_{i}
            SKIN=skin_{i}


            """)));
        File.WriteAllText(Path.Join(cfg, "extra_cfg.yml"), "Mode: Freeroam\n" + extraConfig);

        var config = new ACServerConfiguration(null, ConfigurationLocations.FromOptions(null, Path.Join(cfg, "server_cfg.ini"), null), false, null, false);

        FakeClockSessionManager session = null!;
        WeatherManager weather = null!;
        EntryCarManager entryCars = null!;
        entryCars = new EntryCarManager(config,
            (model, skin, id) => new EntryCar(model, skin, id, _ => null!, session, config, entryCars),
            null!, null!, new Lazy<OpenSlotFilterChain>(() => null!));
        session = new FakeClockSessionManager(config, entryCars, new Lazy<WeatherManager>(() => weather));
        weather = new WeatherManager(null!, null!, null!, config, session, null!, null!);
        await entryCars.StartingAsync(CancellationToken.None);
        Assert.That(entryCars.EntryCars, Has.Length.EqualTo(CarCount));

        var replay = new ReplayConfiguration
        {
            // small segments, so 90 s of frames roll over several times
            MinSegmentSizeKilobytes = 40,
            MaxSegmentSizeKilobytes = 60,
            ReplayDurationSeconds = 120,
            OutputDirectory = "replays"
        };
        configure?.Invoke(replay);

        var extra = new EntryCarExtraDataManager();
        extra.Initialize(CarCount);
        var metadata = new ReplayMetadataProvider(entryCars, config, new GeoParamsManager(null!, config));
        _segments = new ReplaySegmentManager(session, replay, metadata, _buffer);
        var writer = new ReplayWriter(replay, config, entryCars, weather, extra, metadata, _segments);
        _service = new ReplayService(writer, _segments, session, replay);
        await _service.StartAsync(CancellationToken.None);

        return new Rig { Session = session, Segments = _segments, Service = _service, Replay = replay, Metadata = metadata };
    }

    private sealed class FrameState
    {
        public long Time;
    }

    /// <summary>Frames at 0, 50, ... ms; the clock ends one frame interval after the last frame, as the next tick would.</summary>
    private static void Feed(Rig rig, int seconds)
    {
        var state = new FrameState();
        var frames = seconds * 1000 / FrameIntervalMs;
        for (var i = 0; i < frames; i++)
        {
            state.Time = (long)i * FrameIntervalMs;
            rig.Session.Now = state.Time;
            rig.Segments.AddFrame(CarCount, 0, CarCount, rig.Metadata.Index, state, WriteFrame);
        }

        rig.Session.Now = (long)frames * FrameIntervalMs;
    }

    private static void WriteFrame(ref ReplayFrame frame, FrameState state)
    {
        frame.Header.ServerTime = state.Time;
        for (var i = 0; i < CarCount; i++)
        {
            frame.CarFrames[i].SessionId = (byte)i;
            // X carries the frame time (exact as a float), Y the car, so the file can be checked frame by frame
            frame.CarFrames[i].WorldTranslation = new System.Numerics.Vector3(state.Time, i, 0);
            frame.CarFrames[i].AiMappingStartIndex = (short)i;
            frame.AiMappings[i] = 0;
        }
    }

    private sealed record ReadCar(string? Model, string? Skin, uint FrameCount, KunosReplayCarFrame[] Frames, string? Driver = null);

    private sealed record ReadReplay(uint Version, double IntervalMs, string Track, string TrackConfig, uint Cars,
        uint CurrentIndex, uint RecordedFrames, ReadCar[] CarData, byte[] Raw);

    private static string ReadACString(BinaryReader reader) => Encoding.UTF8.GetString(reader.ReadBytes((int)reader.ReadUInt32()));

    /// <summary>Reads the Kunos layout the writer produces (see KunosReplayHeader, KunosReplayCarHeader).</summary>
    private static ReadReplay ReadKunos(byte[] raw)
    {
        using var reader = new BinaryReader(new MemoryStream(raw));
        var version = reader.ReadUInt32();
        var interval = reader.ReadDouble();
        ReadACString(reader); // weather
        var track = ReadACString(reader);
        var trackConfig = ReadACString(reader);
        var cars = reader.ReadUInt32();
        var currentIndex = reader.ReadUInt32();
        var recorded = reader.ReadUInt32();
        reader.ReadUInt32(); // track objects

        reader.BaseStream.Seek(4L * recorded, SeekOrigin.Current); // track frames

        var carData = new ReadCar[cars];
        for (var c = 0; c < cars; c++)
        {
            var model = ReadACString(reader);
            var driver = ReadACString(reader);
            ReadACString(reader); // nation
            ReadACString(reader); // team
            var skin = ReadACString(reader);
            var frameCount = reader.ReadUInt32();
            reader.ReadUInt32(); // wings

            var frames = new KunosReplayCarFrame[frameCount];
            reader.Read(MemoryMarshal.AsBytes(frames.AsSpan()));
            reader.ReadInt32(); // wing data
            carData[c] = new ReadCar(model, skin, frameCount, frames, driver);
        }

        return new ReadReplay(version, interval, track, trackConfig, cars, currentIndex, recorded, carData, raw);
    }

    private static byte[] ReadSingleEntry(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        Assert.That(zip.Entries, Has.Count.EqualTo(1));
        Assert.That(zip.Entries[0].FullName, Does.EndWith(".acreplay"));
        using var stream = zip.Entries[0].Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void AssertFrames(ReadReplay replay, int expectedFrames, long expectedFirstTime)
    {
        Assert.That(replay.Version, Is.EqualTo(KunosReplayHeader.Version));
        Assert.That(replay.Track, Is.EqualTo("ks_vallelunga"));
        Assert.That(replay.TrackConfig, Is.EqualTo("club_circuit"));
        Assert.That(replay.Cars, Is.EqualTo((uint)CarCount));
        Assert.That(replay.IntervalMs, Is.EqualTo(FrameIntervalMs).Within(0.001));
        Assert.That(replay.RecordedFrames, Is.EqualTo((uint)expectedFrames));
        Assert.That(replay.CurrentIndex, Is.EqualTo((uint)expectedFrames));
        for (var c = 0; c < CarCount; c++)
        {
            var car = replay.CarData[c];
            Assert.That(car.Model, Is.EqualTo($"car_model_{c}"));
            Assert.That(car.Skin, Is.EqualTo($"skin_{c}"));
            Assert.That(car.FrameCount, Is.EqualTo((uint)expectedFrames));
            Assert.That(car.Frames.All(f => f.Connected), Is.True);
            // consecutive frames, in order, each belonging to its car
            for (var f = 0; f < car.Frames.Length; f++)
            {
                Assert.That(car.Frames[f].WorldTranslation.X, Is.EqualTo(expectedFirstTime + (long)f * FrameIntervalMs), $"car {c} frame {f}");
                Assert.That(car.Frames[f].WorldTranslation.Y, Is.EqualTo(c));
            }
        }

        // the CSP trailer ends the file: magic, start of the CSP data, version 1
        var magic = "__AC_SHADERS_PATCH_v1__"u8;
        Assert.That(replay.Raw.AsSpan(replay.Raw.Length - 8 - magic.Length, magic.Length).SequenceEqual(magic), Is.True);
        Assert.That(BitConverter.ToInt32(replay.Raw, replay.Raw.Length - 4), Is.EqualTo(1));
    }

    [Test]
    public async Task DefaultCommandSavesTheLastThirtySecondsOfAMultiSegmentBuffer()
    {
        var rig = await CreateRigAsync();
        Feed(rig, FeedSeconds);
        Assert.That(rig.Segments.Segments.Count, Is.GreaterThan(2), "the buffer must span several segments");

        var returned = await rig.Service.SaveCommandReplayAsync(ReplayCommandModule.DefaultReplaySeconds, 1);

        var archive = Path.GetFullPath(returned);
        Assert.That(Path.GetDirectoryName(archive), Is.EqualTo(Path.Join(_directory, "replays")));
        Assert.That(Path.GetFileName(archive), Does.Match(@"^replay_\d{8}T\d{6}_1\.acreplay\.zip$"));
        Assert.That(File.Exists(archive));
        Assert.That(Directory.GetFiles(Path.Join(_directory, "replays")), Has.Length.EqualTo(1));
        Assert.That(Directory.GetFiles(Path.Join(_directory, "replays"), "*.tmp"), Is.Empty);

        var replay = ReadKunos(ReadSingleEntry(archive));
        var frames = ReplayCommandModule.DefaultReplaySeconds * 1000 / FrameIntervalMs;
        AssertFrames(replay, frames, FeedSeconds * 1000 - ReplayCommandModule.DefaultReplaySeconds * 1000);
    }

    [Test]
    public async Task AskingForMoreThanTheBufferHoldsGivesAShorterReplay()
    {
        var rig = await CreateRigAsync(c => c.ReplayDurationSeconds = 60);
        Feed(rig, FeedSeconds);

        var returned = await rig.Service.SaveCommandReplayAsync(600, 0);

        var replay = ReadKunos(ReadSingleEntry(Path.GetFullPath(returned)));
        var firstTime = (long)replay.CarData[0].Frames[0].WorldTranslation.X;
        Assert.That(firstTime, Is.GreaterThan(0), "the oldest segments were dropped from the buffer");
        Assert.That(replay.RecordedFrames, Is.LessThan(FeedSeconds * 1000 / FrameIntervalMs));
        Assert.That(replay.RecordedFrames, Is.GreaterThanOrEqualTo(60 * 1000 / FrameIntervalMs), "at least the configured duration is kept");
        // frames run from the oldest kept one to the newest
        AssertFrames(replay, (int)replay.RecordedFrames, firstTime);
        Assert.That(replay.CarData[0].Frames[^1].WorldTranslation.X, Is.EqualTo(FeedSeconds * 1000 - FrameIntervalMs));
    }

    [Test]
    public async Task AskingForMoreThanWasRecordedSoFarKeepsEverything()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 10);

        var returned = await rig.Service.SaveCommandReplayAsync(30, 0);

        var replay = ReadKunos(ReadSingleEntry(Path.GetFullPath(returned)));
        AssertFrames(replay, 10 * 1000 / FrameIntervalMs, 0);
    }

    // the range is [start, end): a frame at exactly endTime is neither counted in the header nor written
    [TestCase(10, 5000L, 9950L, 99, TestName = "EndOnAFrameInASingleSegment")]
    [TestCase(10, 5000L, 5000L, 0, TestName = "EmptyRangeOnAFrame")]
    [TestCase(90, 60000L, 89950L, 599, TestName = "EndOnTheLastFrameOfAMultiSegmentBuffer")]
    [TestCase(90, 60050L, 89900L, 597, TestName = "StartAndEndOnFramesOfAMultiSegmentBuffer")]
    public async Task RangeBoundsOnFrameTimesKeepHeaderAndFramesInStep(int feedSeconds, long start, long end, int expectedFrames)
    {
        var rig = await CreateRigAsync();
        Feed(rig, feedSeconds);
        Directory.CreateDirectory(Path.Join(_directory, "out"));
        var path = Path.Join(_directory, "out", "replay_bounds.acreplay");

        await rig.Service.SaveReplayAsync(start, end, 0, path);

        var replay = ReadKunos(ReadSingleEntry(path + ".zip"));
        Assert.That(replay.RecordedFrames, Is.EqualTo((uint)expectedFrames));
        if (expectedFrames > 0) AssertFrames(replay, expectedFrames, start);
    }

    // half as many updates as frames: the file has the car in between them, not every position twice
    [Test]
    public async Task LateUpdatesAreEvenInTheFile()
    {
        var rig = await CreateRigAsync();
        for (var i = 0; i < 400; i++)
        {
            rig.Session.Now = i * FrameIntervalMs;
            rig.Segments.AddFrame(CarCount, 0, CarCount, rig.Metadata.Index, rig.Session.Now, static (ref ReplayFrame frame, long now) =>
            {
                frame.Header.ServerTime = now;
                var sent = Math.Max(1, now - now % 100 - 60);
                var status = new Shared.Model.CarStatus { Timestamp = sent, Position = new(sent * 0.03f, 0, 0), Velocity = new(30, 0, 0) };
                for (var c = 0; c < CarCount; c++)
                {
                    frame.CarFrames[c].FromCarStatus((byte)c, (ushort)c, status, now);
                    frame.CarFrames[c].AiMappingStartIndex = (short)c;
                    frame.AiMappings[c] = 0;
                }
            });
        }

        var path = Path.Join(_directory, "out", "replay_even.acreplay");
        await rig.Service.SaveReplayAsync(5_000, 15_000, 0, path);

        var replay = ReadKunos(ReadSingleEntry(path + ".zip"));
        Assert.That(replay.RecordedFrames, Is.EqualTo(200u));
        foreach (var car in replay.CarData)
            for (var f = 0; f < car.Frames.Length; f++)
                Assert.That(car.Frames[f].WorldTranslation.X, Is.EqualTo((5_000 + f * FrameIntervalMs) * 0.03).Within(0.01), $"frame {f}");
    }

    // frames are recorded per tick of the server, so its rate decides about the interval, not that of the clients
    [TestCase(80, 2, 25)]
    [TestCase(120, 4, 1000 * 4 / 120.0)] // 30 Hz send rate
    [TestCase(120, 7, 1000 * 7 / 120.0)] // 18 Hz send rate
    public async Task TheIntervalIsThatOfTheServerTicks(int tickRateHz, int divisor, double intervalMs)
    {
        var rig = await CreateRigAsync(c => c.RefreshRateDivisor = divisor, $"Network:\n  ServerTickRateHz: {tickRateHz}\n");
        Feed(rig, 20);
        var path = Path.Join(_directory, "out", "replay_rate.acreplay");

        await rig.Service.SaveReplayAsync(5_000, 15_000, 0, path);

        var replay = ReadKunos(ReadSingleEntry(path + ".zip"));
        Assert.That(replay.IntervalMs, Is.EqualTo(intervalMs).Within(0.001));
        // the replay is as long as the requested 10 s window
        Assert.That(replay.RecordedFrames * replay.IntervalMs, Is.EqualTo(10_000).Within(intervalMs));
    }

    [Test]
    public async Task SavingTwiceInTheSameSecondKeepsAllReplays()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 20);

        var first = await rig.Service.SaveCommandReplayAsync(10, 3);
        var second = await rig.Service.SaveCommandReplayAsync(10, 3);
        var third = await rig.Service.SaveCommandReplayAsync(10, 3);

        var names = new[] { first, second, third }.Select(Path.GetFileName).ToArray();
        Assert.That(names.Distinct().Count(), Is.EqualTo(3));
        Assert.That(names, Has.All.Match(@"^replay_\d{8}T\d{6}_3(_\d+)?\.acreplay\.zip$"));
        Assert.That(Directory.GetFiles(Path.Join(_directory, "replays")), Has.Length.EqualTo(3));
        Assert.That(Directory.GetFiles(Path.Join(_directory, "replays"), "*.tmp"), Is.Empty);
    }

    [Test]
    public async Task SuffixedReplaysCountForTheSavedReplayLimit()
    {
        var rig = await CreateRigAsync(c => c.MaxSavedReplays = 2);
        Feed(rig, 20);

        for (var i = 0; i < 4; i++)
            await rig.Service.SaveCommandReplayAsync(10, 3);

        Assert.That(Directory.GetFiles(Path.Join(_directory, "replays"), "replay_*.acreplay.zip"), Has.Length.EqualTo(2));
    }

    private const string Id1 = "0123456789abcdef0123456789abcdef";

    private static string NewId(int n) => n.ToString("x32");

    private static async Task<StewardReplaySaved> NextSavedAsync(Rig rig, Func<StewardReplayResponse> request)
    {
        var done = new TaskCompletionSource<StewardReplaySaved>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.Saved += (_, saved) => done.TrySetResult(saved);
        Assert.That(request().Status, Is.EqualTo(StewardReplayStatus.Accepted));
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task ARequestedReplayIsSavedOnceTheWindowEndedWithTheGivenNames()
    {
        var rig = await CreateRigAsync();
        Feed(rig, FeedSeconds);
        rig.Session.Now = 70_000; // the event is "now", 5 s of the window are still to come
        var directory = Path.Join(_directory, "replays");

        var done = new TaskCompletionSource<StewardReplaySaved>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.Saved += (_, saved) => done.TrySetResult(saved);
        var response = rig.Service.Request(new StewardReplayRequest(Id1, 2, 10_000, 5_000, null,
            new Dictionary<int, string> { [0] = "Markus W.", [2] = "Jörg Äpfel" }));
        Assert.That(response.Status, Is.EqualTo(StewardReplayStatus.Accepted));

        await Task.Delay(300);
        Assert.That(done.Task.IsCompleted, Is.False, "nothing is written before the window ended");
        Assert.That(Directory.Exists(directory) ? Directory.GetFiles(directory) : [], Is.Empty);
        Assert.That(rig.Segments.PauseCleanup, Is.True, "the segments of the window stay while the save waits");

        rig.Session.Now = 75_000;
        var saved = await done.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(saved.Ok, Is.True, saved.Error);
        Assert.That(saved.ReplayId, Is.EqualTo(Id1));
        Assert.That((saved.StartMs, saved.EndMs), Is.EqualTo((60_000L, 75_000L)));
        Assert.That(saved.File, Does.Match(@"^replay_\d{8}T\d{6}_2_" + Id1 + @"\.acreplay\.zip$"));
        var archive = Path.Join(directory, saved.File);
        Assert.That(saved.Size, Is.EqualTo(new FileInfo(archive).Length));
        Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));

        var replay = ReadKunos(ReadSingleEntry(archive));
        AssertFrames(replay, 15_000 / FrameIntervalMs, 60_000);
        // names of the command win; a slot without a name and without a driver is "-"; the header is plain ASCII
        Assert.That(replay.CarData.Select(c => c.Driver), Is.EqualTo(new[] { "Markus W.", "-", "Jorg Apfel" }));
        await Task.Delay(100);
        Assert.That(rig.Segments.PauseCleanup, Is.False);
    }

    [Test]
    public async Task ARequestedReplayInThePastIsSavedAtOnce()
    {
        var rig = await CreateRigAsync();
        Feed(rig, FeedSeconds);

        var saved = await NextSavedAsync(rig, () => rig.Service.Request(new StewardReplayRequest(Id1, 1, 8_000, 2_000, 50_000, new Dictionary<int, string>())));

        Assert.That(saved.Ok, Is.True, saved.Error);
        Assert.That((saved.StartMs, saved.EndMs), Is.EqualTo((42_000L, 52_000L)));
        AssertFrames(ReadKunos(ReadSingleEntry(Path.Join(_directory, "replays", saved.File!))), 10_000 / FrameIntervalMs, 42_000);
    }

    [Test]
    public async Task AWindowStartingBeforeTheServerTimeZeroIsClamped()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 10);

        var saved = await NextSavedAsync(rig, () => rig.Service.Request(new StewardReplayRequest(Id1, 0, 8_000, 2_000, 3_000, new Dictionary<int, string>())));

        Assert.That(saved.Ok, Is.True, saved.Error);
        Assert.That(saved.StartMs, Is.EqualTo(0));
    }

    [Test]
    public async Task AWindowThatFellOutOfTheBufferFailsAtOnce()
    {
        var rig = await CreateRigAsync(c => c.ReplayDurationSeconds = 60);
        Feed(rig, FeedSeconds);
        Assert.That(rig.Segments.Segments.TryPeek(out var oldest) && oldest.StartTime > 4_000, Is.True);

        var response = rig.Service.Request(new StewardReplayRequest(Id1, 1, 4_000, 1_000, 5_000, new Dictionary<int, string>()));

        Assert.That(response.Status, Is.EqualTo(StewardReplayStatus.Failed));
        Assert.That(Directory.Exists(Path.Join(_directory, "replays")) ? Directory.GetFiles(Path.Join(_directory, "replays")) : [], Is.Empty);
    }

    [Test]
    public async Task InvalidWindowsAndTakenIdsAreRefused()
    {
        var rig = await CreateRigAsync(c => c.ReplayDurationSeconds = 60);
        Feed(rig, FeedSeconds);
        var none = new Dictionary<int, string>();

        Assert.That(rig.Service.BufferMilliseconds, Is.EqualTo(60_000));
        Assert.That(rig.Service.Request(new StewardReplayRequest(Id1, 1, 50_000, 10_001, null, none)).Status, Is.EqualTo(StewardReplayStatus.Invalid));
        Assert.That(rig.Service.Request(new StewardReplayRequest(Id1, 1, 0, 1_000, null, none)).Status, Is.EqualTo(StewardReplayStatus.Invalid));
        Assert.That(rig.Service.Request(new StewardReplayRequest(Id1, 1, 1_000, 1_000, rig.Session.Now + 60_000, none)).Status, Is.EqualTo(StewardReplayStatus.Invalid));

        Assert.That(rig.Service.Request(new StewardReplayRequest(Id1, 1, 1_000, 5_000, null, none)).Status, Is.EqualTo(StewardReplayStatus.Accepted));
        var again = rig.Service.Request(new StewardReplayRequest(Id1, 2, 1_000, 5_000, null, none));
        Assert.That(again.Status, Is.EqualTo(StewardReplayStatus.Invalid));
        Assert.That(again.Detail, Does.Contain("replayId"));
    }

    [Test]
    public async Task AFullQueueIsBusy()
    {
        var rig = await CreateRigAsync();
        Feed(rig, FeedSeconds);
        var none = new Dictionary<int, string>();

        for (var i = 1; i <= ReplayService.MaxPendingSaves; i++)
            Assert.That(rig.Service.Request(new StewardReplayRequest(NewId(i), 1, 1_000, 5_000, null, none)).Status, Is.EqualTo(StewardReplayStatus.Accepted), $"request {i}");

        Assert.That(rig.Service.Request(new StewardReplayRequest(NewId(99), 1, 1_000, 5_000, null, none)).Status, Is.EqualTo(StewardReplayStatus.Busy));
    }

    [Test]
    public async Task AFailedSaveIsReportedWithItsError()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 5);
        var saved = await NextSavedAsync(rig, () => rig.Service.Request(new StewardReplayRequest(Id1, 1, 1_000, 1_000, 3_000, new Dictionary<int, string>())));
        Assert.That(saved.Ok, Is.True, saved.Error);

        Directory.Delete(Path.Join(_directory, "replays"), true);
        File.WriteAllText(Path.Join(_directory, "replays"), "a file where the directory should be");
        var failed = await NextSavedAsync(rig, () => rig.Service.Request(new StewardReplayRequest(NewId(2), 1, 1_000, 1_000, 3_000, new Dictionary<int, string>())));

        Assert.That(failed.Ok, Is.False);
        Assert.That(failed.Error, Is.Not.Empty);
        Assert.That(failed.File, Is.Null);
        File.Delete(Path.Join(_directory, "replays"));
    }

    [Test]
    public async Task AdminReplaysGetTheNamesOfTheirDrivers()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 20);

        var path = Path.Join(_directory, "replays", "replay_admin.acreplay");
        await rig.Service.SaveReplayAsync(0, 10_000, 1, path);

        // nobody is connected: every slot is empty (the old placeholder "AssettoServer App Missing" is gone)
        Assert.That(ReadKunos(ReadSingleEntry(path + ".zip")).CarData.Select(c => c.Driver), Is.All.EqualTo("-"));
    }

    [Test]
    public async Task ReplaysOfAcpitwallAreNotPruned()
    {
        var rig = await CreateRigAsync(c => c.MaxSavedReplays = 1);
        Feed(rig, 30);
        var directory = Path.Join(_directory, "replays");
        Directory.CreateDirectory(directory);
        var managed = Enumerable.Range(1, 3).Select(i => Path.Join(directory, $"replay_2026010100000{i}_{i}_{NewId(i)}.acreplay.zip")).ToArray();
        foreach (var file in managed) File.WriteAllText(file, "x");
        File.WriteAllText(Path.Join(directory, "replay_20260101000009_0.acreplay.zip"), "old admin replay");
        File.SetLastWriteTimeUtc(Path.Join(directory, "replay_20260101000009_0.acreplay.zip"), new DateTime(2026, 1, 1, 0, 0, 9, DateTimeKind.Utc));

        await rig.Service.SaveReplayAsync(10, 0, Path.Join(directory, "replay_20260101000010_0.acreplay"));

        var names = Directory.GetFiles(directory).Select(Path.GetFileName).ToArray();
        Assert.That(names, Is.SupersetOf(managed.Select(Path.GetFileName)));
        Assert.That(names, Does.Contain("replay_20260101000010_0.acreplay.zip"));
        Assert.That(names, Does.Not.Contain("replay_20260101000009_0.acreplay.zip"));
    }

    [Test]
    public async Task SavingToAnExplicitPathCreatesItsDirectory()
    {
        var rig = await CreateRigAsync();
        Feed(rig, 5);
        var path = Path.Join(_directory, "does", "not", "exist", "replay_x.acreplay");

        await rig.Service.SaveReplayAsync(3, 0, path);

        Assert.That(File.Exists(path + ".zip"));
    }

    [Test]
    public async Task OnlyTheNewestSavedReplaysAreKept()
    {
        var rig = await CreateRigAsync(c => c.MaxSavedReplays = 2);
        Feed(rig, 40);
        var directory = Path.Join(_directory, "replays");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, "notes.txt"), "not a replay");
        File.WriteAllText(Path.Join(directory, "other.acreplay.zip"), "not ours");

        for (var i = 1; i <= 4; i++)
        {
            var path = Path.Join(directory, $"replay_20260101T00000{i}_0.acreplay");
            await rig.Service.SaveReplayAsync(10, 0, path);
            File.SetLastWriteTimeUtc($"{path}.zip", new DateTime(2026, 1, 1, 0, 0, i, DateTimeKind.Utc));
        }

        // the prune after a save runs on the files as they are then: the last save is the newest
        await rig.Service.SaveReplayAsync(10, 0, Path.Join(directory, "replay_20260101T000005_0.acreplay"));

        var names = Directory.GetFiles(directory).Select(Path.GetFileName).Order().ToArray();
        Assert.That(names, Is.EqualTo(new[]
        {
            "notes.txt", "other.acreplay.zip", "replay_20260101T000005_0.acreplay.zip", "replay_20260101T000004_0.acreplay.zip"
        }.Order().ToArray()));
        Assert.That(names.Any(n => n!.EndsWith(".tmp")), Is.False);
    }
}
