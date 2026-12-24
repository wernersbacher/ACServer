using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Numerics;
using AssettoServer.Server;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;

namespace AssettoServer.Tests;

/// <summary>The car states for ACPitwall's 3D view (docs/acpitwall-bridge.md, "Car states"); from a real server in <see cref="ScenarioServerTests"/>.</summary>
public class StewardCarStateTests
{
    private static CarStatus Status(long time, Vector3? position = null, Vector3? velocity = null) => new()
    {
        Timestamp = time, Position = position ?? new Vector3(100, 0, 0), Velocity = velocity ?? Vector3.Zero, NormalizedPosition = 0.5f
    };

    private static StewardCarStateRecorder Recorder(int cars = 4) => new(cars) { Enabled = true };

    private static void Add(StewardCarStateRecorder recorder, CarStatus status, byte car = 0, int session = 1, long? now = null)
    {
        Assert.That(StewardCarState.TryCreate(car, status, false, now ?? status.Timestamp, out var state), Is.True);
        recorder.Add(status, in state, session);
    }

    private static StewardCarState[] Take(StewardCarStateRecorder recorder, long notBefore = 0) => Take(recorder, notBefore, out _);

    private static StewardCarState[] Take(StewardCarStateRecorder recorder, long notBefore, out int session)
    {
        var states = new StewardCarState[StewardCarStateRecorder.Capacity];
        return states[..recorder.Take(states, notBefore, out session)];
    }

    [Test]
    public void ABatchHasTheAgreedBytes()
    {
        var status = new CarStatus
        {
            Timestamp = 0x0102030405, Position = new Vector3(1, -2, 0.5f), Rotation = new Vector3(1.5f, -0.25f, 0.125f), Velocity = new Vector3(-50, 0, 2),
            SteerAngle = 130, Gear = 4, Gas = 200, EngineRpm = 7000, NormalizedPosition = 0.25f,
            StatusFlag = CarStatusFlags.BrakeLightsOn | CarStatusFlags.LightsOn | CarStatusFlags.Horn
        };
        new byte[] { 101, 102, 103, 104 }.CopyTo(status.TyreAngularSpeed, 0);
        Assert.That(StewardCarState.TryCreate(7, status, false, 0x0102030405 + 20, out var state), Is.True);
        state.MotionId = 0xABCD;
        Assert.That(StewardCarState.TryCreate(8, Status(0x0102030405 + 31), false, 0x0102030405 + 31, out var other), Is.True);

        var body = StewardCarStateBatch.Encode([state, other], 0x11223344, 0x0102030405 + 30, 0x0000019876543210);

        Assert.That(Convert.ToHexString(body), Is.EqualTo(
            // version, reserved, count, session, server time, wall time
            "01" + "00" + "0200" + "44332211" + "2304030201000000" + "1032547698010000" +
            // car, flags, motion id, -30 ms, position
            "07" + "03" + "CDAB" + "E2FF" + "0000803F" + "000000C0" + "0000003F" +
            // rotation and velocity as f16
            "003E" + "00B4" + "0030" + "40D2" + "0000" + "0040" +
            // wheels, steer, gear, gas, reserved, rpm, spline
            "65666768" + "82" + "04" + "C8" + "00" + "581B" + "0000803E" +
            // a standing car one ms after the batch time
            "08" + "00" + "0000" + "0100" + "0000C842" + "00000000" + "00000000" + "0000" + "0000" + "0000" + "0000" + "0000" + "0000" +
            "64646464" + "7F" + "01" + "00" + "00" + "0000" + "0000003F"));
    }

    [Test]
    public void OnlyUsableSamplesAreTaken()
    {
        static bool Taken(Action<CarStatus> change)
        {
            var status = Status(1000);
            change(status);
            return StewardCarState.TryCreate(0, status, false, 1000, out _);
        }

        Assert.That(Taken(_ => { }), Is.True);
        Assert.That(Taken(s => s.Position = new Vector3(float.NaN, 0, 1)), Is.False);
        Assert.That(Taken(s => s.Position = new Vector3(1, float.PositiveInfinity, 1)), Is.False);
        Assert.That(Taken(s => s.Rotation = new Vector3(0, float.NaN, 0)), Is.False);
        Assert.That(Taken(s => s.Rotation = new Vector3(1e6f, 0, 0)), Is.False, "finite, but infinite as f16");
        Assert.That(Taken(s => s.Velocity = new Vector3(0, 0, float.NegativeInfinity)), Is.False);
        Assert.That(Taken(s => s.NormalizedPosition = float.NaN), Is.False);
        Assert.That(Taken(s => s.Position = Vector3.Zero), Is.False, "no position yet");
        Assert.That(Taken(s => s.Timestamp = 0), Is.False, "no update yet");
    }

    [Test]
    public void LightsAndTimesAreThoseTheOthersSee()
    {
        StewardCarState.TryCreate(0, Status(1000), forceLights: true, 1500, out var state);
        Assert.That((state.Flags, state.TimeMs), Is.EqualTo((StewardCarState.HeadLights, 1000L)));

        StewardCarState.TryCreate(0, Status(1000), false, 1000 + CarMotion.MaxSampleAgeMs + 1, out state);
        Assert.That(state.TimeMs, Is.EqualTo(state.TakenMs), "a sample without a usable time counts for its arrival, as in the replay");
    }

    [TestCase(18, 18)]
    [TestCase(20, 20)]
    [TestCase(25, 20)]
    [TestCase(30, 20)]
    [TestCase(35, 20)]
    [TestCase(60, 20)]
    public void ACarHasAtMostTwentySamplesASecond(int clientHz, int expectedHz)
    {
        const int seconds = 60;
        var recorder = Recorder();
        var status = Status(0);
        var random = new Random(clientHz);
        var times = new List<long>();
        for (var i = 1; i <= clientHz * seconds; i++)
        {
            // the client sends with a frame of the game, not on the millisecond
            status.Timestamp = 10_000 + i * 1000 / clientHz + random.Next(-7, 8);
            Add(recorder, status);
            times.AddRange(Take(recorder).Select(s => s.TimeMs));
        }

        var rate = times.Count / (double)seconds;
        TestContext.Out.WriteLine($"{clientHz} Hz: {rate:F2} samples per second, steps {times.Zip(times.Skip(1), (a, b) => b - a).Min()} to {times.Zip(times.Skip(1), (a, b) => b - a).Max()} ms");
        Assert.That(rate, Is.InRange(expectedHz * 0.97, 20.1));
        Assert.That(times.Max(t => times.Count(other => other >= t && other < t + 1000)), Is.LessThanOrEqualTo(21), "in any second");
        Assert.That(times, Is.Ordered.Ascending.And.Unique);
    }

    [Test]
    public void AnUnusualClockDoesNotStopACar()
    {
        var recorder = Recorder();
        var status = Status(10_000);
        long[] Times(params long[] times) => times.SelectMany(time =>
        {
            status.Timestamp = time;
            Add(recorder, status);
            return Take(recorder);
        }).Select(s => s.TimeMs).ToArray();

        Assert.That(Times(10_000, 10_000, 9_990, 10_060), Is.EqualTo(new[] { 10_000, 10_060 }), "the same moment and an older one");
        Assert.That(Times(20_000, 20_050, 20_100), Is.EqualTo(new[] { 20_000, 20_050, 20_100 }), "after a hole nothing is caught up");
        Assert.That(Times(5_000, 5_050), Is.EqualTo(new[] { 5_000, 5_050 }), "the clock jumped back");
    }

    [Test]
    public void EveryDriveHasItsOwnMotionId()
    {
        var recorder = Recorder();
        var status = Status(0);
        var time = 1000L;
        ushort Id(float x, CarStatus? of = null, byte car = 0, float speed = 50)
        {
            of ??= status;
            of.Timestamp = time += 50;
            of.Position = new Vector3(x, 0, 1);
            of.Velocity = new Vector3(speed, 0, 0);
            Add(recorder, of, car);
            return Take(recorder).Single().MotionId;
        }

        var first = Id(100);
        Assert.That(Id(102.5f), Is.EqualTo(first), "driving");
        Assert.That(Id(107), Is.EqualTo(first), "a late sample");
        time += 900;
        Assert.That(Id(150), Is.EqualTo(first), "after a hole of a second where the car can be by now");
        var teleported = Id(500);
        Assert.That(teleported, Is.Not.EqualTo(first), "a teleport");
        Assert.That(Id(500, speed: 0), Is.EqualTo(teleported));
        var close = Id(515, speed: 0);
        Assert.That(close, Is.Not.EqualTo(teleported), "a standing car put 15 m away");

        // the driver left (EntryCar.Reset) or the session changed: the car gets a new status
        var rejoined = Id(515, new CarStatus());
        Assert.That(rejoined, Is.Not.EqualTo(close));
        Assert.That(Id(100, new CarStatus(), car: 1), Is.Not.EqualTo(rejoined));

        recorder.Enabled = false;
        recorder.Enabled = true;
        Assert.That(Id(515, status), Is.Not.AnyOf(first, teleported, close, rejoined), "ACPitwall did not see what was in between");
    }

    [Test]
    public void OnlyTheNewestSamplesOfOneSessionWait()
    {
        var recorder = Recorder(200);
        for (var i = 0; i < 1100; i++)
            Add(recorder, Status(1000 + i / 200 * 50), (byte)(i % 200));

        Assert.That(recorder.Dropped, Is.EqualTo(76));
        var states = Take(recorder);
        Assert.That(states, Has.Length.EqualTo(StewardCarStateRecorder.Capacity));
        Assert.That((states[0].Car, states[0].TimeMs, states[^1].Car, states[^1].TimeMs), Is.EqualTo(((byte)76, 1000L, (byte)99, 1250L)));
        Assert.That(Take(recorder), Is.Empty);

        Add(recorder, Status(2000));
        Add(recorder, Status(2900), 1);
        Assert.That(Take(recorder, notBefore: 2500).Select(s => s.Car), Is.EqualTo(new[] { 1 }), "what waited too long is not sent");

        Add(recorder, Status(3000), session: 1);
        Add(recorder, Status(3000), 1, session: 2);
        states = Take(recorder, 0, out var session);
        Assert.That((session, states.Single().Car), Is.EqualTo((2, (byte)1)));
    }

    [Test]
    public void NothingIsTakenWhileNobodyAsks()
    {
        var recorder = new StewardCarStateRecorder(4);
        Add(recorder, Status(1000));
        Assert.That(Take(recorder), Is.Empty);

        recorder.Enabled = true;
        Add(recorder, Status(1100));
        recorder.Enabled = false;
        Assert.That(Take(recorder), Is.Empty);
    }

    [Test]
    public void BenchmarkAnUpdateAllocatesNothingAndIsCheap()
    {
        const int cars = 24, measured = 1_000_000;
        var recorder = Recorder(cars);
        var statuses = Enumerable.Range(0, cars).Select(_ => Status(0)).ToArray();
        var time = 1000L;
        void Run()
        {
            for (var n = 0; n < measured; n++)
            {
                if (n % cars == 0)
                    time += 33;
                var status = statuses[n % cars];
                status.Timestamp = time;
                if (StewardCarState.TryCreate((byte)(n % cars), status, false, time, out var state))
                    recorder.Add(status, in state, 1);
            }
        }

        Run(); // warm up (JIT)
        foreach (var enabled in new[] { true, false })
        {
            recorder.Enabled = enabled;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            Run();
            var elapsed = Stopwatch.GetElapsedTime(start);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            TestContext.Out.WriteLine($"enabled {enabled}: {elapsed.TotalMilliseconds * 1_000_000 / measured:F0} ns per update, {allocated} bytes allocated in {measured} updates");
            Assert.That(allocated, Is.Zero);
            Assert.That(elapsed.TotalMilliseconds * 1_000_000 / measured, Is.LessThan(5000));
        }
    }
}

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class StewardCarStateStreamTests
{
    private readonly StewardEventQueue _queue = new();
    private readonly StewardCarStateRecorder _recorder = new(4) { Enabled = true };
    private readonly CarStatus _status = new() { Position = new Vector3(100, 0, 0) };
    private readonly List<TimeSpan> _delays = [];
    private long _now;
    private Func<int, bool> _moves = _ => true;

    [SetUp]
    public void Ask() => _queue.SetWanted([StewardEventKinds.CarStates]);

    /// <summary>Runs the sender; time passes only in its pauses, and before each batch the car sends one position.</summary>
    private async Task Run(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, int pauses)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var bridge = new StewardAdjudicationBridge("http://127.0.0.1:8082/finish", "test-token", "2", new CallbackHandler(answer));
        await new StewardCarStateStream(bridge, _queue, () => _recorder, () => _now, (delay, _) =>
        {
            _delays.Add(delay);
            _now += (long)Math.Max(1, delay.TotalMilliseconds);
            if (_delays.Count > pauses)
                stop.Cancel();
            else if (_moves(_delays.Count))
                Move();
            return stop.IsCancellationRequested ? Task.FromCanceled(stop.Token) : Task.CompletedTask;
        }).RunAsync(stop.Token);
    }

    private void Move()
    {
        _status.Timestamp = _now;
        StewardCarState.TryCreate(1, _status, false, _now, out var state);
        _recorder.Add(_status, in state, 3);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status) => new(status);

    [Test]
    public async Task ABatchGoesOutOnlyWithASample()
    {
        var bodies = new List<byte[]>();
        _moves = pause => pause is 1 or 4;
        await Run(async (request, _) =>
        {
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/positions"));
            Assert.That(request.Headers.Authorization!.ToString(), Is.EqualTo("Bearer test-token"));
            Assert.That(request.Headers.GetValues(StewardAdjudicationBridge.ProtocolHeader), Is.EqualTo(new[] { "2" }));
            Assert.That(request.Content!.Headers.ContentType!.ToString(), Is.EqualTo("application/octet-stream"));
            bodies.Add(await request.Content.ReadAsByteArrayAsync());
            return Answer(HttpStatusCode.NoContent);
        }, pauses: 6);

        Assert.That(bodies, Has.Count.EqualTo(2));
        Assert.That(bodies[0], Has.Length.EqualTo(24 + 44));
        Assert.That((BitConverter.ToInt32(bodies[0], 4), BitConverter.ToInt64(bodies[0], 8)), Is.EqualTo((3, 100L)));
        Assert.That(BitConverter.ToInt64(bodies[0], 16), Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Within(60_000));
    }

    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.RequestEntityTooLarge)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase((HttpStatusCode)0)]
    public async Task AFailedBatchIsLostAndThePauseGrows(HttpStatusCode status)
    {
        var times = new List<long>();
        await Run(async (request, _) =>
        {
            var body = await request.Content!.ReadAsByteArrayAsync();
            times.Add(BitConverter.ToInt64(body, 8) + BitConverter.ToInt16(body, 24 + 4));
            Assert.That(body, Has.Length.EqualTo(24 + 44), "never the batch before");
            if (times.Count > 9)
                return Answer(HttpStatusCode.NoContent);
            return status == 0 ? throw new HttpRequestException("refused") : Answer(status);
        }, pauses: 12);

        Assert.That(times, Is.Ordered.Ascending.And.Unique);
        Assert.That(_delays.Take(10).Select(d => d.TotalMilliseconds), Is.EqualTo(new[] { 100, 200, 400, 800, 1600, 3200, 5000, 5000, 5000, 5000 }));
        Assert.That(_delays[10], Is.LessThanOrEqualTo(StewardCarStateStream.BatchInterval), "back to normal at once");
        Assert.That(_queue.IsWanted(StewardEventKinds.CarStates), Is.True);
    }

    [Test]
    public async Task ASlowReceiverLosesOldSamplesAndHoldsNobodyUp()
    {
        var samples = new List<int>();
        await Run(async (request, _) =>
        {
            samples.Add((await request.Content!.ReadAsByteArrayAsync() is { } body ? body.Length - 24 : 0) / 44);
            if (samples.Count == 1)
            {
                // meanwhile the car sends for two minutes, on the thread of the game
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < 2400; i++)
                {
                    _now += 50;
                    Move();
                }
                Assert.That(Stopwatch.GetElapsedTime(start), Is.LessThan(TimeSpan.FromSeconds(2)));
            }
            return Answer(HttpStatusCode.NoContent);
        }, pauses: 3);

        Assert.That(samples[0], Is.EqualTo(1));
        Assert.That(samples[1], Is.InRange(19, 22), "the last second");
        Assert.That(samples[2], Is.EqualTo(1));
        Assert.That(_recorder.Dropped, Is.GreaterThan(2300));
    }

    [Test]
    public async Task ARequestThatHangsIsGivenUp()
    {
        var requests = 0;
        var start = Stopwatch.GetTimestamp();
        await Run(async (_, token) =>
        {
            if (++requests == 1)
                await Task.Delay(Timeout.Infinite, token);
            return Answer(HttpStatusCode.NoContent);
        }, pauses: 2);

        Assert.That(requests, Is.EqualTo(2));
        Assert.That(Stopwatch.GetElapsedTime(start), Is.EqualTo(StewardAdjudicationBridge.PositionsTimeout).Within(TimeSpan.FromSeconds(1.5)));
    }

    [Test]
    public async Task AProtocolMismatchSwitchesOnlyTheCarStatesOff()
    {
        _queue.SetWanted(StewardEventKinds.Known);

        await Run((_, _) => Task.FromResult(Answer(HttpStatusCode.Conflict)), pauses: 5);

        Assert.That(_delays, Has.Count.EqualTo(1), "the sender ended");
        _queue.SetWanted(StewardEventKinds.Known);
        Assert.That(_queue.Wanted, Is.EqualTo(StewardEventKinds.Known.Where(k => k != StewardEventKinds.CarStates)));
        Assert.That(_queue.Offered(StewardEventKinds.All), Does.Not.Contain("car_states").And.Contain("incident"));
    }

    [Test]
    public async Task TheSenderSleepsUntilACPitwallAsks()
    {
        _queue.SetWanted([StewardEventKinds.JumpStart]);
        var posts = 0;
        var run = Run((_, _) =>
        {
            posts++;
            return Task.FromResult(Answer(HttpStatusCode.NoContent));
        }, pauses: 3);

        await Task.Delay(300);
        Assert.That((_delays.Count, posts, run.IsCompleted), Is.EqualTo((0, 0, false)));
        _queue.SetWanted([StewardEventKinds.JumpStart, StewardEventKinds.CarStates]);
        await run;
        Assert.That(posts, Is.EqualTo(3));
        Assert.That(StewardEventKinds.All, Does.Contain("car_states"));
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
