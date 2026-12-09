using System.Diagnostics;
using System.Text.Json;
using AssettoServer.Server;

namespace AssettoServer.Tests;

public class StewardConnectionQualityTests
{
    private const ulong Guid = 76561198000000001;
    private const ulong OtherGuid = 76561198000000002;

    private sealed class Sink : IStewardConnectionQualitySink
    {
        public readonly List<StewardConnectionQualityReport> Reports = [];

        public void ConnectionQuality(in StewardConnectionQualityReport report) => Reports.Add(report);
    }

    private static (StewardConnectionQualityTracker Tracker, Sink Sink) Tracker(bool ghosting = true, bool enabled = true)
    {
        var sink = new Sink();
        var tracker = new StewardConnectionQualityTracker(4, ghosting, sink) { Enabled = enabled };
        return (tracker, sink);
    }

    /// <summary>Position updates of a car every stepMs from fromTime up to (excluding) toTime.</summary>
    private static void Updates(StewardConnectionQualityTracker tracker, int car, long fromTime, long toTime, long stepMs)
    {
        for (var t = fromTime; t < toTime; t += stepMs)
            tracker.PositionUpdate(car, t);
    }

    [Test]
    public void ReportsRatesJitterAndTheLongestGapOfAnInterval()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 500);
        Updates(tracker, 0, 1000, 6000, 50); // 100 updates
        Updates(tracker, 0, 6800, 11000, 50); // a gap of 850 ms, 84 updates
        tracker.StaleUpdate(0);
        tracker.StaleUpdate(0);
        tracker.PingSample(0, 40, 41, 12345);
        tracker.PingSample(0, 60, 45, 12346); // |60-40| = 20
        tracker.PingSample(0, 50, 46, 12347); // |50-60| = 10

        tracker.Tick(10_999);
        Assert.That(sink.Reports, Is.Empty, "the interval starts at the first update, not at the connection");

        tracker.Tick(11_000);
        var r = sink.Reports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(r.Car, Is.Zero);
            Assert.That(r.Guid, Is.EqualTo(Guid));
            Assert.That(r.Trigger, Is.EqualTo(StewardConnectionQualityTracker.TriggerPeriod));
            Assert.That(r.IntervalMs, Is.EqualTo(10_000));
            Assert.That(r.UpdatesPerSec, Is.EqualTo(18.4));
            Assert.That(r.StaleUpdates, Is.EqualTo(2));
            Assert.That(r.GapMaxMs, Is.EqualTo(850));
            Assert.That(r.PingSamples, Is.EqualTo(3));
            Assert.That(r.PingMaxMs, Is.EqualTo(60));
            Assert.That(r.JitterMs, Is.EqualTo(15.0));
            Assert.That(r.PingMs, Is.EqualTo(46));
            Assert.That(r.ClockOffsetMs, Is.EqualTo(12347));
            Assert.That(r.ClockOffsetChangeMs, Is.Null, "no previous report");
            Assert.That(r.GhostPhases, Is.Zero);
            Assert.That(r.GhostMs, Is.Zero);
            Assert.That(r.Ghosted, Is.False);
        });
    }

    [Test]
    public void TheNextIntervalStartsAnewButJitterAndOffsetChangeContinueFromThePreviousSample()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        tracker.PositionUpdate(0, 1000);
        tracker.PingSample(0, 40, 40, 100);
        tracker.Tick(11_000);

        tracker.PositionUpdate(0, 12_000);
        tracker.PingSample(0, 70, 50, 130);
        tracker.Tick(20_999);
        Assert.That(sink.Reports, Has.Count.EqualTo(1), "not before the interval is over");
        tracker.Tick(21_000);

        var r = sink.Reports[1];
        Assert.Multiple(() =>
        {
            Assert.That(r.IntervalMs, Is.EqualTo(10_000));
            Assert.That(r.UpdatesPerSec, Is.EqualTo(0.1));
            Assert.That(r.GapMaxMs, Is.EqualTo(11_000), "the gap from the last update of the previous interval counts in full");
            Assert.That(r.PingSamples, Is.EqualTo(1));
            Assert.That(r.PingMaxMs, Is.EqualTo(70));
            Assert.That(r.JitterMs, Is.EqualTo(30), "against the last sample of the previous interval");
            Assert.That(r.ClockOffsetChangeMs, Is.EqualTo(30));
        });
    }

    [Test]
    public void ASilentDriverIsStillReportedWithItsRunningGap()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        tracker.PositionUpdate(0, 1000);
        tracker.Tick(11_000);
        tracker.Tick(21_000);

        Assert.That(sink.Reports, Has.Count.EqualTo(2));
        var r = sink.Reports[1];
        Assert.Multiple(() =>
        {
            Assert.That(r.UpdatesPerSec, Is.Zero);
            Assert.That(r.StaleUpdates, Is.Zero);
            Assert.That(r.GapMaxMs, Is.EqualTo(20_000), "the gap still running at the end of the interval");
            Assert.That(r.PingSamples, Is.Zero);
            Assert.That(r.PingMaxMs, Is.Null);
            Assert.That(r.JitterMs, Is.Null);
            Assert.That(r.PingMs, Is.Null, "no sample ever");
            Assert.That(r.ClockOffsetMs, Is.Null);
        });
    }

    [Test]
    public void ADriverWithoutAnyUpdateIsNotReported()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        tracker.PingSample(0, 40, 40, 0);
        tracker.Tick(60_000);
        Assert.That(sink.Reports, Is.Empty, "still loading");
    }

    [Test]
    public void ACarWithoutDriverIsNotReportedAndADriverChangeStartsAnew()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        Updates(tracker, 0, 1000, 5000, 50);
        tracker.StaleUpdate(0);
        tracker.PingSample(0, 40, 40, 100);
        tracker.Disconnect(0, 5000);

        tracker.PositionUpdate(0, 6000);
        tracker.StaleUpdate(0);
        tracker.Tick(20_000);
        Assert.That(sink.Reports, Is.Empty, "no driver");

        tracker.Connect(0, OtherGuid, 20_000);
        tracker.PositionUpdate(0, 21_000);
        tracker.Tick(31_000);

        var r = sink.Reports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(r.Guid, Is.EqualTo(OtherGuid));
            Assert.That(r.UpdatesPerSec, Is.EqualTo(0.1));
            Assert.That(r.StaleUpdates, Is.Zero);
            Assert.That(r.PingSamples, Is.Zero);
            Assert.That(r.PingMs, Is.Null, "nothing of the previous driver");
            Assert.That(r.GapMaxMs, Is.EqualTo(10_000));
        });
    }

    [Test]
    public void ANewSessionStartsANewIntervalAndCountsTheGhostPhasesFromZero()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        tracker.PositionUpdate(0, 1000);
        tracker.GhostStarted(0, Guid, 2000);
        tracker.GhostEnded(0, Guid, 3000);
        tracker.GhostStarted(0, Guid, 4000);
        Updates(tracker, 0, 4000, 6000, 100);
        tracker.StaleUpdate(0);

        tracker.ResetSession(6000);
        Assert.That(tracker.GhostTotals(Guid, 6000), Is.EqualTo(new StewardGhostTotals(0, 0, true)), "the running phase goes on, not counted again");

        tracker.Tick(15_999);
        Assert.That(sink.Reports, Is.Empty, "the pending ghost report and the interval of the old session are gone");
        tracker.Tick(16_000);
        var r = sink.Reports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(r.IntervalMs, Is.EqualTo(10_000));
            Assert.That(r.UpdatesPerSec, Is.Zero);
            Assert.That(r.StaleUpdates, Is.Zero);
            Assert.That(r.GapMaxMs, Is.EqualTo(10_100), "the update time carries over the session change");
            Assert.That(r.GhostPhases, Is.Zero);
            Assert.That(r.GhostMs, Is.EqualTo(10_000), "counted from the session start");
            Assert.That(r.Ghosted, Is.True);
        });
    }

    [Test]
    public void GhostPhasesAreCountedPerDriverAndSessionAndReportedAtOnceButRateLimited()
    {
        var (tracker, sink) = Tracker();
        tracker.Connect(0, Guid, 0);
        tracker.PositionUpdate(0, 1000);

        tracker.GhostStarted(0, Guid, 2000);
        tracker.Tick(2500);
        Assert.That(sink.Reports, Is.Empty, $"not sooner than {StewardConnectionQualityTracker.MinReportGapMs} ms after the interval started");
        tracker.Tick(3000);
        Assert.That(sink.Reports, Has.Count.EqualTo(1));
        Assert.That(sink.Reports[0].Trigger, Is.EqualTo(StewardConnectionQualityTracker.TriggerGhostStarted));
        Assert.That(sink.Reports[0].IntervalMs, Is.EqualTo(2000));
        Assert.That(sink.Reports[0].GhostPhases, Is.EqualTo(1));
        Assert.That(sink.Reports[0].GhostMs, Is.EqualTo(1000));
        Assert.That(sink.Reports[0].Ghosted, Is.True);

        tracker.GhostStarted(0, Guid, 3200); // repeated: not a new phase
        tracker.GhostEnded(0, Guid, 4000);
        tracker.Tick(4000);
        Assert.That(sink.Reports, Has.Count.EqualTo(1), "rate limited");
        tracker.Tick(5000);
        Assert.That(sink.Reports, Has.Count.EqualTo(2));
        Assert.That(sink.Reports[1].Trigger, Is.EqualTo(StewardConnectionQualityTracker.TriggerGhostEnded));
        Assert.That(sink.Reports[1].GhostPhases, Is.EqualTo(1));
        Assert.That(sink.Reports[1].GhostMs, Is.EqualTo(2000));
        Assert.That(sink.Reports[1].Ghosted, Is.False);

        // a reconnect keeps the phases of the session; leaving ends a running one
        tracker.GhostStarted(0, Guid, 6000);
        tracker.Disconnect(0, 6500);
        Assert.That(tracker.GhostTotals(Guid, 9000), Is.EqualTo(new StewardGhostTotals(2, 2500, false)));
        tracker.Connect(0, Guid, 9000);
        tracker.PositionUpdate(0, 9000);
        tracker.Tick(19_000);
        Assert.That(sink.Reports[2].Trigger, Is.EqualTo(StewardConnectionQualityTracker.TriggerPeriod));
        Assert.That(sink.Reports[2].GhostPhases, Is.EqualTo(2));
        Assert.That(sink.Reports[2].GhostMs, Is.EqualTo(2500));

        // another driver's phase does not trigger a report of this car
        tracker.GhostStarted(0, OtherGuid, 20_000);
        tracker.Tick(22_000);
        Assert.That(sink.Reports, Has.Count.EqualTo(3));
    }

    [Test]
    public void GhostPhasesAreTrackedWhileNothingIsReported()
    {
        var (tracker, sink) = Tracker(enabled: false);
        tracker.Connect(0, Guid, 0);
        tracker.GhostStarted(0, Guid, 1000);
        tracker.GhostEnded(0, Guid, 1500);
        tracker.Tick(60_000);

        Assert.That(sink.Reports, Is.Empty);
        Assert.That(tracker.GhostTotals(Guid, 60_000), Is.EqualTo(new StewardGhostTotals(1, 500, false)));
    }

    [Test]
    public void WithoutConnectionGhostingTheGhostFieldsAreLeftOut()
    {
        var (tracker, sink) = Tracker(ghosting: false);
        tracker.Connect(0, Guid, 0);
        tracker.PositionUpdate(0, 1000);
        tracker.Tick(11_000);

        var r = sink.Reports.Single();
        Assert.That(r.GhostPhases, Is.Null);
        Assert.That(r.GhostMs, Is.Null);
        Assert.That(r.Ghosted, Is.Null);
    }

    [Test]
    public void NothingIsCountedOrReportedWhileNotWanted()
    {
        var (tracker, sink) = Tracker(enabled: false);
        tracker.Connect(0, Guid, 0);
        Updates(tracker, 0, 1000, 20_000, 50);
        tracker.StaleUpdate(0);
        tracker.PingSample(0, 40, 40, 0);
        tracker.Tick(30_000);
        Assert.That(sink.Reports, Is.Empty);

        // switched on mid-session: the adapter connects the drivers again with what is known
        tracker.Enabled = true;
        tracker.Connect(0, Guid, 30_000, lastUpdateTime: 19_950, pingMs: 42, clockOffsetMs: 777);
        tracker.Tick(39_999);
        Assert.That(sink.Reports, Is.Empty);
        tracker.Tick(40_000);

        var r = sink.Reports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(r.IntervalMs, Is.EqualTo(10_000));
            Assert.That(r.UpdatesPerSec, Is.Zero, "nothing counted while not wanted");
            Assert.That(r.StaleUpdates, Is.Zero);
            Assert.That(r.PingSamples, Is.Zero);
            Assert.That(r.PingMs, Is.EqualTo(42));
            Assert.That(r.ClockOffsetMs, Is.EqualTo(777));
            Assert.That(r.GapMaxMs, Is.EqualTo(20_050));
        });

        tracker.Enabled = false;
        tracker.Tick(60_000);
        Assert.That(sink.Reports, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheEventCarriesThePayloadAndLeavesOutWhatIsNotFinite()
    {
        var report = new StewardConnectionQualityReport(3, Guid, 912_345, StewardConnectionQualityTracker.TriggerPeriod, 10_000,
            45, 20, 80, 3.5, 1234, -2, 30.1, 1, 120, 2, 1500, false);
        var header = ServerStewardEventSource.Event(StewardEventKinds.ConnectionQuality, 3, Guid, 2, 1, 912_345, 1_733_670_000_000);
        var evt = ServerStewardConnectionQualityMonitor.ToEvent(header, report);

        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(evt.Sanitized(), StewardCommandJson.Options)))
        {
            var root = json.RootElement;
            Assert.Multiple(() =>
            {
                Assert.That(root.GetProperty("kind").GetString(), Is.EqualTo("connection_quality"));
                Assert.That(root.GetProperty("carId").GetInt32(), Is.EqualTo(3));
                Assert.That(root.GetProperty("guid").GetString(), Is.EqualTo("76561198000000001"));
                Assert.That(root.GetProperty("reason").GetString(), Is.EqualTo("period"));
                Assert.That(root.GetProperty("intervalMs").GetInt64(), Is.EqualTo(10_000));
                Assert.That(root.GetProperty("pingMs").GetInt32(), Is.EqualTo(45));
                Assert.That(root.GetProperty("pingSamples").GetInt32(), Is.EqualTo(20));
                Assert.That(root.GetProperty("pingMaxMs").GetInt32(), Is.EqualTo(80));
                Assert.That(root.GetProperty("jitterMs").GetDouble(), Is.EqualTo(3.5));
                Assert.That(root.GetProperty("clockOffsetMs").GetInt32(), Is.EqualTo(1234));
                Assert.That(root.GetProperty("clockOffsetChangeMs").GetInt32(), Is.EqualTo(-2));
                Assert.That(root.GetProperty("updatesPerSec").GetDouble(), Is.EqualTo(30.1));
                Assert.That(root.GetProperty("staleUpdates").GetInt32(), Is.EqualTo(1));
                Assert.That(root.GetProperty("gapMaxMs").GetInt64(), Is.EqualTo(120));
                Assert.That(root.GetProperty("ghostPhases").GetInt32(), Is.EqualTo(2));
                Assert.That(root.GetProperty("ghostMs").GetInt64(), Is.EqualTo(1500));
                Assert.That(root.GetProperty("ghosted").GetBoolean(), Is.False);
            });
        }

        var broken = evt with { JitterMs = double.NaN, UpdatesPerSec = double.PositiveInfinity };
        var sanitized = broken.Sanitized();
        Assert.That(sanitized.JitterMs, Is.Null);
        Assert.That(sanitized.UpdatesPerSec, Is.Null);
        Assert.That(sanitized.PingMs, Is.EqualTo(45));
        Assert.DoesNotThrow(() => JsonSerializer.Serialize(sanitized, StewardCommandJson.Options));

        // the queue sanitizes too, and takes the kind only while wanted
        var queue = new StewardEventQueue();
        Assert.That(queue.Add(broken), Is.False);
        queue.SetWanted([StewardEventKinds.ConnectionQuality]);
        Assert.That(queue.Add(broken), Is.True);
        Assert.That(queue.Take(1).Events[0].JitterMs, Is.Null);
    }

    [Test]
    public void TheKindIsOffered()
    {
        Assert.That(StewardEventKinds.All, Does.Contain("connection_quality"));
    }

    [Test]
    public void AnUpdateAStaleUpdateAndAPingSampleAllocateNothing()
    {
        const int cars = 24;
        var sink = new Sink();
        var tracker = new StewardConnectionQualityTracker(cars, true, sink) { Enabled = true };
        for (var i = 0; i < cars; i++)
            tracker.Connect(i, Guid + (ulong)i, 0);

        void Run(int updates, long offset)
        {
            for (var n = 0; n < updates; n++)
            {
                var car = n % cars;
                var time = offset + n / cars * 33L + 1;
                tracker.PositionUpdate(car, time);
                if (n % 16 == 0)
                    tracker.StaleUpdate(car);
                if (n % 8 == 0)
                    tracker.PingSample(car, 40 + n % 7, 42, 1000);
            }
        }

        Run(100_000, 0); // warm up (JIT)

        const int measured = 1_000_000;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        Run(measured, 1_000_000);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        var nsPerUpdate = elapsed.TotalMilliseconds * 1_000_000 / measured;
        TestContext.Out.WriteLine($"StewardConnectionQualityTracker: {nsPerUpdate:F0} ns per update, {allocated} bytes allocated in {measured} updates");

        Assert.That(allocated, Is.EqualTo(0), "an update allocates nothing");
        Assert.That(nsPerUpdate, Is.LessThan(5000));
        Assert.That(sink.Reports, Is.Empty, "no report without a tick");
    }
}
