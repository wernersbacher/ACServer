using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssettoServer.Server;

namespace AssettoServer.Tests;

public class StewardIncidentRecorderTests
{
    private sealed class Sink(List<StewardIncidentClip> clips) : IStewardIncidentSink
    {
        public void Incident(StewardIncidentClip clip) => clips.Add(clip);
    }

    private sealed class Rig
    {
        public long Now;
        /// <summary>The x of each car.</summary>
        public float[] Lanes;
        public readonly List<StewardIncidentClip> Clips = [];
        public readonly StewardIncidentRecorder Recorder;

        public Rig(int cars = 8, int rateHz = 30, bool enabled = true)
        {
            Recorder = new StewardIncidentRecorder(cars, rateHz, () => Now, new Sink(Clips));
            Recorder.Enabled = enabled;
            Lanes = Enumerable.Range(0, cars).Select(i => i * 10f).ToArray();
            for (var i = 0; i < cars; i++)
                Recorder.ResetCar(i, Guid(i));
        }

        /// <summary>Every car of cars sends an update every stepMs from from to to (sample time = server time); polls after each step.</summary>
        public void Run(long from, long to, int[] cars, long stepMs = 40)
        {
            for (var t = from; t <= to; t += stepMs)
            {
                Now = t;
                foreach (var car in cars)
                    Update(car, t);
                Recorder.Poll();
            }
        }

        public void Update(int car, long t) => Recorder.Update(car, new Vector3(Lanes[car], 0, t * 0.05f), new Vector3(0, 0, 50), 0.5f, 0.25f, t);

        public bool Collide(int car, int? other, float speedKmh = 42) =>
            Recorder.Collision(car, Guid(car), other, other is { } o ? Guid(o) : 0, speedKmh, At(car, Now), 2, 1);
    }

    private static ulong Guid(int car) => 76561198000000000UL + (ulong)car;

    // car c drives along z at 50 m/s in its own lane x = 10 c, so a sample tells its time
    private static Vector3 At(int car, long t) => new(car * 10, 0, t * 0.05f);

    private static long[] Times(StewardIncidentTrack track) => track.Samples.Select(s => s.TimeMs).ToArray();

    [Test]
    public void ASampleIsFortyBytesAndTheMemoryIsFixed()
    {
        Assert.That(Unsafe.SizeOf<StewardClipSample>(), Is.EqualTo(40));

        var at30 = new StewardIncidentRecorder(24, 30, () => 0, new Sink([]));
        Assert.That(at30.MinSpacingMs, Is.EqualTo(25));
        Assert.That(at30.RingCapacity, Is.EqualTo(641));
        Assert.That(at30.FixedBytes, Is.EqualTo(24 * 641 * 40 + 64 * (56 * 40 + 64 * 48)));

        // the rate is bounded: a server configured faster records like 60 Hz
        var at255 = new StewardIncidentRecorder(255, 255, () => 0, new Sink([]));
        Assert.That(at255.RingCapacity, Is.EqualTo(1281));
        Assert.That(at255.FixedBytes, Is.LessThan(13_500_000), "worst case: 255 cars at the highest rate");

        Assert.That(at30.Allocated, Is.False, "nothing is allocated before incidents are wanted");
        at30.Enabled = true;
        Assert.That(at30.Allocated, Is.True);
    }

    [Test]
    public void AClipHasOnlyTheInvolvedCarsFiveSecondsBeforeAndEightAfter()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1, 2]);
        Assert.That(rig.Collide(0, 1), Is.True);
        rig.Run(10_040, 19_000, [0, 1, 2]);

        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        var clip = rig.Clips[0];
        Assert.That(clip.CarId, Is.EqualTo(0));
        Assert.That(clip.Guid, Is.EqualTo(Guid(0)));
        Assert.That((clip.Session, clip.SessionIndex), Is.EqualTo((2, 1)));
        Assert.That(clip.TimeMs, Is.EqualTo(10_000));
        Assert.That((clip.FromMs, clip.ToMs), Is.EqualTo((5_000L, 18_000L)));
        Assert.That(clip.Contacts, Has.Length.EqualTo(1));
        Assert.That(clip.Contacts[0], Is.EqualTo(new StewardIncidentContact(10_000, 0, 1, 42, At(0, 10_000))));

        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }), "car 2 was not involved");
        foreach (var car in clip.Cars)
        {
            var times = Times(car);
            Assert.That(times.First(), Is.EqualTo(5_000));
            Assert.That(times.Last(), Is.EqualTo(18_000));
            Assert.That(times, Is.Ordered.Ascending);
            Assert.That(times, Has.Length.EqualTo((18_000 - 5_000) / 40 + 1), "every update of the window, none twice");
            Assert.That(car.Samples.All(s => s.Position == At(car.CarId, s.TimeMs)), Is.True);
            Assert.That(car.Left, Is.False);
        }
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(0));
    }

    [Test]
    public void TheMirroredReportOfTheOtherClientGoesIntoTheSameIncident()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 10_080, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(10_120, 20_000, [0, 1]);

        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        var clip = rig.Clips[0];
        Assert.That(clip.Contacts.Select(c => (c.CarId, c.OtherCarId)), Is.EqualTo(new (int, int?)[] { (0, 1), (1, 0) }));
        Assert.That(clip.ToMs, Is.EqualTo(10_080 + StewardIncidentRecorder.PostMs), "the window runs from the latest contact");
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void ContactsWithinFiveSecondsExtendTheWindowUpToTheCap()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 15_000, [0, 1]);
        rig.Collide(1, 0); // exactly 5 s after the first still goes into the incident
        rig.Run(15_040, 25_000, [0, 1]);

        var clip = rig.Clips.Single();
        Assert.That(clip.Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 15_000 }));
        Assert.That(clip.ToMs - clip.TimeMs, Is.EqualTo(10_000), "ACPitwall refuses a later end");
        Assert.That(Times(clip.Cars[0]).First(), Is.EqualTo(5_000));
        Assert.That(Times(clip.Cars[0]).Last(), Is.EqualTo(20_000));
    }

    [Test]
    public void ParallelIncidentsOfTheSameCarsBothHaveTheirFullAftermath()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 15_040, [0, 1]);
        rig.Collide(0, 1);
        Assert.That(rig.Clips, Is.Empty, "the old incident runs on");
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(2));
        rig.Run(15_080, 15_120, [0, 1]);
        rig.Collide(1, 0); // the other client's report: the new incident
        rig.Run(15_160, 30_000, [0, 1]);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.FromMs, c.ToMs)),
            Is.EqualTo(new[] { (10_000L, 5_000L, 18_000L), (15_040L, 10_040L, 23_120L) }));
        Assert.That(rig.Clips[0].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000 }), "a contact is in one clip only");
        Assert.That(rig.Clips[1].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 15_040, 15_120 }));
        foreach (var clip in rig.Clips)
        {
            Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
            foreach (var car in clip.Cars)
                AssertComplete(car, clip.FromMs, clip.ToMs);
        }
    }

    [Test]
    public void ALateCollisionWithTheWallDoesNotShortenTheClipOfTheOthers()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 14_000, all);
        rig.Collide(1, 2);
        rig.Run(14_040, 15_520, all);
        rig.Collide(0, null);
        rig.Run(15_560, 30_000, all);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 20_000L), (15_520L, 23_520L) }));
        Assert.That(rig.Clips[0].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 14_000 }));
        Assert.That(rig.Clips[0].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1, 2 }));
        foreach (var car in rig.Clips[0].Cars)
            AssertComplete(car, 5_000, 20_000);
        Assert.That(rig.Clips[1].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0 }));
        AssertComplete(rig.Clips[1].Cars[0], 10_520, 23_520);
    }

    [Test]
    public void AContactOfAnOldAndAYoungIncidentGoesIntoTheYoungOneAndTheOldRunsOn([Values] bool oldCarReports)
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 14_000, all);
        rig.Collide(2, 3);
        rig.Run(14_040, 16_000, all);
        rig.Collide(oldCarReports ? 0 : 2, oldCarReports ? 2 : 0);
        rig.Run(16_040, 30_000, all);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 18_000L), (14_000L, 24_000L) }));
        Assert.That(rig.Clips[0].Contacts, Has.Length.EqualTo(1));
        Assert.That(rig.Clips[0].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(rig.Clips[1].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 14_000, 16_000 }));
        Assert.That(rig.Clips[1].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 2, 3, 0 }));
        foreach (var car in rig.Clips[1].Cars)
            AssertComplete(car, 9_000, 24_000);
    }

    [Test]
    public void TheMirroredReportFollowsTheFirstOneAcrossTheLimit()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 10_080, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(10_120, 15_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(15_040, 15_080, [0, 1]);
        rig.Collide(1, 0); // 5.08 s after the first contact, but the same one as at 15 s
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));

        // the next contact, though within the time of a mirrored report: each report has one counterpart
        rig.Run(15_120, 15_280, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(15_320, 15_360, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(15_400, 30_000, [0, 1]);

        Assert.That(rig.Clips, Has.Count.EqualTo(2));
        Assert.That(rig.Clips[0].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 10_080, 15_000, 15_080 }));
        Assert.That(rig.Clips[1].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 15_280, 15_360 }));
    }

    [Test]
    public void AReportLongAfterTheOtherIsAnotherContact()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 14_800, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(14_840, 15_320, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(15_360, 30_000, [0, 1]);
        Assert.That(rig.Clips.Select(c => c.TimeMs), Is.EqualTo(new[] { 10_000L, 15_320L }));
    }

    [Test]
    public void AChainOfContactsNeverRunsOutOfTokens()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        for (var n = 0; n <= 120; n++)
        {
            var t = 10_000L + n * 480;
            if (n > 0)
                rig.Run(t - 440, t, [0]);
            Assert.That(rig.Collide(0, null), Is.True, $"collision at {t}");
        }
        rig.Run(67_640, 90_000, [0]);

        Assert.That(rig.Recorder.Refused, Is.EqualTo(0));
        Assert.That(rig.Clips.SelectMany(c => c.Contacts).Select(c => c.TimeMs), Is.EqualTo(Enumerable.Range(0, 121).Select(n => 10_000L + n * 480)),
            "every collision is in exactly one clip");
        foreach (var clip in rig.Clips)
        {
            Assert.That(clip.ToMs - clip.Contacts[^1].TimeMs, Is.InRange(5_000, 8_000), "aftermath of the last contact");
            AssertComplete(clip.Cars.Single(), clip.FromMs, clip.ToMs);
        }
    }

    [Test]
    public void ADriverSwapEndsTheCarsPartInEveryOpenIncidentAndMixesNothing()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1, 2]);
        rig.Collide(0, 1);
        rig.Run(10_040, 15_520, [0, 1, 2]);
        rig.Collide(1, null);
        rig.Run(15_560, 16_000, [0, 1, 2]);
        const ulong newDriver = 76561198999999999;
        rig.Recorder.ResetCar(1, 0);
        rig.Recorder.ResetCar(1, newDriver);
        rig.Run(16_040, 30_000, [0, 1, 2]);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 18_000L), (15_520L, 23_520L) }));
        foreach (var clip in rig.Clips)
        {
            Assert.That(clip.Cars.Concat(clip.Nearby).Select(c => c.Guid), Does.Not.Contain(newDriver));
            var car1 = clip.Cars.Single(c => c.CarId == 1);
            Assert.That((car1.Guid, car1.Left), Is.EqualTo((Guid(1), true)));
            AssertComplete(car1, clip.FromMs, 16_000);
        }
        AssertComplete(rig.Clips[0].Cars[0], 5_000, 18_000);
    }

    [Test]
    public void ADriverWhoLeavesAfterTheEndOfTheClipDidNotLeaveEarly()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        rig.Collide(0, null);
        rig.Run(10_040, 18_200, [0]);
        Assert.That(rig.Clips, Is.Empty, "it waits for late updates");
        rig.Recorder.ResetCar(0, 0);
        rig.Run(18_240, 19_000, []);
        Assert.That(rig.Clips.Single().Cars[0].Left, Is.False);
        AssertComplete(rig.Clips[0].Cars[0], 5_000, 18_000);
    }

    [Test]
    public void UpdatesThatArriveLateAreInTheClip()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        rig.Collide(0, null);
        for (var t = 10_040L; t <= 20_000; t += 40)
        {
            rig.Now = t;
            if (t >= 10_440)
                rig.Update(0, t - 400); // 400 ms on the way
            rig.Recorder.Poll();
        }
        AssertComplete(rig.Clips.Single().Cars[0], 5_000, 18_000);
    }

    [Test]
    public void SurroundingCarsWithinTheRadiusAreRecordedNearestFirst()
    {
        var rig = new Rig { Lanes = [0, 5, 305, 306, -150, -299, 50, 100] };
        int[] all = [0, 1, 2, 3, 4, 5, 6, 7];
        rig.Recorder.ResetCar(7, 0); // nobody drives it
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 19_000, all);

        var clip = rig.Clips.Single();
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
        // car 2 is 300 m from car 1, car 3 301 m; the distance is the one to the nearer involved car
        Assert.That(clip.Nearby.Select(c => c.CarId), Is.EqualTo(new[] { 6, 4, 5, 2 }));
        foreach (var car in clip.Nearby)
        {
            Assert.That(car.Guid, Is.EqualTo(Guid(car.CarId)));
            Assert.That(Times(car).First(), Is.EqualTo(5_000), "history included");
            Assert.That(Times(car).Last(), Is.EqualTo(18_000));
            Assert.That(car.Samples, Has.Length.EqualTo(131), "10 Hz");
            Assert.That(Gaps(car), Is.All.InRange(80, 120));
        }
    }

    [Test]
    public void EveryContactAddsTheCarsAroundItForTheWholeWindow()
    {
        var rig = new Rig { Lanes = [0, 5, 1000] };
        rig.Run(0, 10_000, [0, 1, 2]);
        rig.Collide(0, 1);
        rig.Lanes[2] = 100; // it comes along
        rig.Run(10_040, 12_000, [0, 1, 2]);
        rig.Collide(1, 0);
        rig.Lanes[2] = 1000;
        rig.Run(12_040, 21_000, [0, 1, 2]);

        var near = rig.Clips.Single().Nearby.Single();
        Assert.That(near.CarId, Is.EqualTo(2));
        Assert.That((Times(near).First(), Times(near).Last()), Is.EqualTo((5_000L, 20_000L)));
    }

    [Test]
    public void ASurroundingCarThatCollidesWithAnInvolvedOneBecomesInvolved()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 12_000, all);
        rig.Collide(2, 1);
        rig.Run(12_040, 21_000, all);

        var clip = rig.Clips.Single();
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1, 2 }));
        Assert.That(clip.Nearby.Select(c => c.CarId), Is.EqualTo(new[] { 3 }));
        AssertComplete(clip.Cars[2], 5_000, 20_000);
    }

    [Test]
    public void ASurroundingCarThatCollidesElsewhereHasItsOwnIncident()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, all);
        rig.Collide(2, null);
        rig.Run(11_040, 21_000, all);

        Assert.That(rig.Clips.Select(c => c.TimeMs), Is.EqualTo(new[] { 10_000L, 11_000L }));
        Assert.That(rig.Clips[0].Nearby.Select(c => c.CarId), Is.EqualTo(new[] { 2 }));
        Assert.That(rig.Clips[0].Contacts, Has.Length.EqualTo(1));
        Assert.That(rig.Clips[1].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 2 }));
        Assert.That(rig.Clips[1].Nearby.Select(c => c.CarId), Is.EqualTo(new[] { 1, 0 }));
    }

    [Test]
    public void ASurroundingDriverWhoLeavesKeepsHisSamplesAndIsNeverInBothFields()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1, 2]);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, [0, 1, 2]);
        rig.Recorder.ResetCar(2, 0);
        rig.Recorder.ResetCar(2, Guid(2)); // the same driver comes back
        rig.Run(11_040, 12_000, [0, 1, 2]);
        rig.Collide(0, 1);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));
        rig.Run(12_040, 13_000, [0, 1, 2]);
        rig.Collide(2, 0);
        rig.Run(13_040, 23_000, [0, 1, 2]);

        var clip = rig.Clips.Single();
        Assert.That(clip.Nearby, Is.Empty);
        var parts = clip.Cars.Where(c => c.CarId == 2).OrderBy(c => c.Samples[0].TimeMs).ToArray();
        Assert.That(parts.Select(p => p.Left), Is.EqualTo(new[] { true, false }));
        AssertComplete(parts[0], 5_000, 11_000);
        AssertComplete(parts[1], 11_040, 20_000);
    }

    [Test]
    public void TheNearestFortySurroundingCarsAreKept()
    {
        var rig = new Rig(cars: 60) { Lanes = Enumerable.Range(0, 60).Select(i => i * 4f).ToArray() };
        var all = Enumerable.Range(0, 60).ToArray();
        rig.Run(0, 10_000, all);
        rig.Collide(59, 58);
        rig.Run(10_040, 19_000, all);
        Assert.That(rig.Clips.Single().Nearby.Select(c => c.CarId), Is.EqualTo(Enumerable.Range(18, 40).Reverse()));
    }

    [Test]
    public void AFullGridInPairsIsRecordedWholeAlsoWhenTheSessionEnds()
    {
        const int grid = 64;
        var rig = new Rig(cars: grid) { Lanes = Enumerable.Range(0, grid).Select(i => i * 4f).ToArray() };
        var all = Enumerable.Range(0, grid).ToArray();
        rig.Run(0, 10_000, all, stepMs: 50);
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < grid; i += 2)
                Assert.That(rig.Collide(i, i + 1), Is.True);
            rig.Run(rig.Now + 50, rig.Now + (round == 0 ? 5_050 : 2_000), all, stepMs: 50);
        }
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(64));
        Assert.That(rig.Recorder.Refused, Is.EqualTo(0));

        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);
        var started = Stopwatch.GetTimestamp();
        rig.Recorder.ResetSession();
        TestContext.Out.WriteLine($"closing 64 incidents: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        Assert.That(rig.Clips, Has.Count.EqualTo(64));
        Assert.That(rig.Clips.Select(c => c.TimeMs), Is.Ordered.Ascending);
        foreach (var clip in rig.Clips)
        {
            Assert.That(clip.Cars, Has.Length.EqualTo(2));
            Assert.That(clip.Nearby, Has.Length.EqualTo(40));
            Assert.That(Times(clip.Cars[0]).First(), Is.EqualTo(clip.FromMs));
            queue.Add(ServerStewardIncidentRecorder.ToEvent(clip, 0));
        }
        var (events, dropped) = queue.Take(100);
        Assert.That((events.Length, dropped), Is.EqualTo((64, 0)));
        TestContext.Out.WriteLine($"a clip of 2 cars and 40 around: {StewardAdjudicationBridge.EncodeEvent(events[0])!.Length} bytes");
    }

    private static long[] Gaps(StewardIncidentTrack track)
    {
        var times = Times(track);
        return times.Zip(times.Skip(1), (a, b) => b - a).ToArray();
    }

    /// <summary>The car drove in its own lane from from to to with an update every 40 ms: all of it is there, nothing twice.</summary>
    private static void AssertComplete(StewardIncidentTrack car, long from, long to)
    {
        Assert.That((Times(car).First(), Times(car).Last()), Is.EqualTo((from, to)));
        Assert.That(car.Samples, Has.Length.EqualTo((to - from) / 40 + 1));
        Assert.That(car.Samples.All(s => s.Position == At(car.CarId, s.TimeMs)), Is.True);
    }

    [Test]
    public void APileUpMergesTheIncidentsIntoTheOlderOne()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3, 4];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 10_480, all);
        rig.Collide(2, 3);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(2));
        rig.Run(10_520, 11_000, all);
        rig.Collide(3, 0);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));
        rig.Run(11_040, 21_000, all);

        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        var clip = rig.Clips[0];
        Assert.That(clip.TimeMs, Is.EqualTo(10_000));
        Assert.That(clip.CarId, Is.EqualTo(0));
        Assert.That(clip.Cars.Select(c => c.CarId).Order(), Is.EqualTo(new[] { 0, 1, 2, 3 }));
        Assert.That(clip.Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 10_480, 11_000 }));
        Assert.That(clip.ToMs, Is.EqualTo(19_000));
        foreach (var car in clip.Cars)
            AssertComplete(car, 5_000, 19_000);
        Assert.That(clip.Nearby.Select(c => c.CarId), Is.EqualTo(new[] { 4 }));
    }

    [Test]
    public void TheFirstCollisionStaysFirstWhenIncidentsOfTheSameMomentMerge()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1, 2, 3]);
        rig.Collide(0, 1);
        rig.Collide(2, 3);
        rig.Collide(1, 2);
        rig.Run(10_040, 19_000, [0, 1, 2, 3]);

        var clip = rig.Clips.Single();
        Assert.That(clip.CarId, Is.EqualTo(0));
        Assert.That(clip.Contacts.Select(c => (c.CarId, c.OtherCarId)), Is.EqualTo(new (int, int?)[] { (0, 1), (2, 3), (1, 2) }));
        var evt = ServerStewardIncidentRecorder.ToEvent(clip, 0);
        Assert.That((evt.CarId, evt.OtherCarId), Is.EqualTo((0, (int?)1)));
    }

    [Test]
    public void AnInvolvedCarWithoutRoomIsRecordedAsASurroundingOne()
    {
        var rig = new Rig(cars: 20);
        var all = Enumerable.Range(0, 20).ToArray();
        rig.Run(0, 10_000, all);
        for (var other = 1; other < 15; other++)
            rig.Collide(0, other);
        rig.Collide(16, 17);
        rig.Collide(1, 16);
        rig.Run(10_040, 19_000, all);

        var clip = rig.Clips.Single();
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(Enumerable.Range(0, 15).Append(16)));
        Assert.That(clip.Nearby.Select(c => c.CarId), Is.EquivalentTo(new[] { 15, 17, 18, 19 }));
        Assert.That(clip.Nearby[0].CarId, Is.EqualTo(17), "it had a contact");
        Assert.That(clip.Contacts, Has.Length.EqualTo(16));
    }

    [Test]
    public void ACollisionWithTheEnvironmentHasOnlyTheReportingCar()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, null);
        rig.Run(10_040, 19_000, [0, 1]);

        Assert.That(rig.Clips.Single().Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0 }));
        Assert.That(rig.Clips.Single().Contacts.Single().OtherCarId, Is.Null);
    }

    [Test]
    public void ACarWithoutAConnectedDriverIsListedButNotRecorded()
    {
        var rig = new Rig();
        rig.Recorder.ResetCar(5, 0); // AI or empty slot
        rig.Run(0, 10_000, [0, 5]);
        Assert.That(rig.Recorder.Collision(0, Guid(0), 5, 0, 30, Vector3.Zero, 2, 1), Is.True);
        rig.Run(10_040, 19_000, [0, 5]);

        var clip = rig.Clips.Single();
        Assert.That(clip.Contacts.Single().OtherCarId, Is.EqualTo(5));
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0 }));
    }

    [Test]
    public void AReportOfAnUnknownDriverOpensNothing()
    {
        var rig = new Rig();
        rig.Run(0, 1_000, [0]);
        Assert.That(rig.Recorder.Collision(0, 12345, 1, Guid(1), 30, Vector3.Zero, 2, 1), Is.False);
        Assert.That(rig.Recorder.Collision(99, Guid(0), 1, Guid(1), 30, Vector3.Zero, 2, 1), Is.False);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(0));
    }

    [Test]
    public void TheRingBufferWrapsAroundAndKeepsTheLastFiveSeconds()
    {
        var rig = new Rig();
        rig.Run(0, 60_000, [0], stepMs: 25);
        rig.Collide(0, null);
        rig.Run(60_050, 69_000, [0], stepMs: 50); // slower, so the clip is not thinned

        var times = Times(rig.Clips.Single().Cars[0]);
        Assert.That(times.First(), Is.EqualTo(55_000));
        Assert.That(times.Last(), Is.EqualTo(68_000));
        Assert.That(times.Where(t => t <= 60_000), Is.EqualTo(Enumerable.Range(0, 201).Select(i => 55_000L + i * 25)), "no gap and nothing twice across the wrap");
    }

    [Test]
    public void ACollisionBeforeFiveSecondsOfHistoryHasWhatThereIs()
    {
        var rig = new Rig();
        rig.Run(9_000, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 19_000, [0, 1]);

        var clip = rig.Clips.Single();
        Assert.That(clip.FromMs, Is.EqualTo(5_000));
        Assert.That(Times(clip.Cars[0]).First(), Is.EqualTo(9_000));
    }

    [Test]
    public void ADriverWhoLeavesInThePostWindowEndsThereWithTheGuidOfTheCollision()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, [0, 1]);
        rig.Recorder.ResetCar(1, 0);
        rig.Run(11_040, 19_000, [0, 1]);

        var clip = rig.Clips.Single();
        var left = clip.Cars.Single(c => c.CarId == 1);
        Assert.That(left.Left, Is.True);
        Assert.That(left.Guid, Is.EqualTo(Guid(1)));
        Assert.That(Times(left).Last(), Is.EqualTo(11_000));
        Assert.That(Times(clip.Cars.Single(c => c.CarId == 0)).Last(), Is.EqualTo(18_000), "the other car is recorded to the end");
    }

    [Test]
    public void ANewDriverOfTheCarIsAnotherParticipant()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, [0, 1]);
        const ulong newDriver = 76561198999999999;
        rig.Recorder.ResetCar(1, newDriver);
        rig.Run(11_040, 11_480, [0, 1]);
        Assert.That(rig.Recorder.Collision(1, newDriver, 0, Guid(0), 20, Vector3.Zero, 2, 1), Is.True);
        rig.Run(11_520, 20_000, [0, 1]);

        var clip = rig.Clips.Single();
        var car1 = clip.Cars.Where(c => c.CarId == 1).ToArray();
        Assert.That(car1.Select(c => c.Guid), Is.EqualTo(new[] { Guid(1), newDriver }));
        Assert.That(car1[0].Left, Is.True);
        Assert.That(Times(car1[0]).Last(), Is.EqualTo(11_000), "the old driver's samples end at the change");
        Assert.That(Times(car1[1]).First(), Is.EqualTo(11_040), "the new driver's history starts at the change");
        Assert.That(clip.ToMs, Is.EqualTo(19_480));
    }

    [Test]
    public void ASessionChangeEmitsOpenIncidentsAtOnceWithTheirSession()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, [0, 1]);
        rig.Recorder.ResetSession();

        var clip = rig.Clips.Single();
        Assert.That((clip.Session, clip.SessionIndex), Is.EqualTo((2, 1)), "the session the incident started in");
        Assert.That(clip.ToMs, Is.EqualTo(11_000));
        Assert.That(Times(clip.Cars[0]).Last(), Is.EqualTo(11_000));
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(0));

        // the game places the cars again: no history from the old session
        rig.Run(11_040, 11_400, [0, 1]);
        rig.Recorder.Collision(0, Guid(0), 1, Guid(1), 10, Vector3.Zero, 3, 2);
        rig.Run(11_440, 20_000, [0, 1]);
        Assert.That(rig.Clips, Has.Count.EqualTo(2));
        Assert.That(rig.Clips[1].Session, Is.EqualTo(3));
        Assert.That(Times(rig.Clips[1].Cars[0]).First(), Is.EqualTo(11_040));
    }

    [Test]
    public void StaleDuplicateAndTooFrequentSamplesAreNotRecorded()
    {
        var rig = new Rig();
        rig.Now = 2_000;
        rig.Update(0, 1_000);
        rig.Update(0, 1_000); // the same moment again
        rig.Update(0, 990);   // older
        rig.Update(0, 1_010); // closer than the spacing kept (25 ms at 30 Hz)
        rig.Update(0, 1_030);
        rig.Collide(0, null);
        rig.Run(2_040, 11_000, []);

        Assert.That(Times(rig.Clips.Single().Cars[0]), Is.EqualTo(new long[] { 1_000, 1_030 }));
    }

    [Test]
    public void AClientFasterThanConfiguredStillCoversFiveSeconds()
    {
        var rig = new Rig(rateHz: 30);
        rig.Run(0, 20_000, [0], stepMs: 10);
        rig.Collide(0, null);
        rig.Run(20_010, 29_000, [0], stepMs: 10);

        var times = Times(rig.Clips.Single().Cars[0]);
        Assert.That(times.First(), Is.LessThanOrEqualTo(15_000 + 30));
        Assert.That(times.Zip(times.Skip(1), (a, b) => b - a), Is.All.GreaterThanOrEqualTo(25));
    }

    [Test]
    public void AClockJumpBackDropsTheHistoryAndEndsTheCarsPart()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, [0, 1]);
        // car 1's sample times jump back 3 s (a clock discontinuity the sequencer lets through)
        rig.Now = 11_040;
        rig.Recorder.Update(1, At(1, 11_040), Vector3.Zero, 0, 0, 8_000);
        rig.Run(11_080, 19_000, [0]);

        var car1 = rig.Clips.Single().Cars.Single(c => c.CarId == 1);
        Assert.That(Times(car1).Last(), Is.EqualTo(11_000));
        Assert.That(Times(car1), Is.Ordered.Ascending);
        Assert.That(car1.Left, Is.True, "its samples end early, as documented for left");
    }

    [Test]
    public void TeleportsInsideTheWindowAreKeptAsTheyCame()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        rig.Collide(0, null);
        rig.Now = 10_040;
        rig.Recorder.Update(0, new Vector3(500, 0, -800), Vector3.Zero, 0, 0, 10_040); // to the pits
        rig.Run(10_080, 19_000, [0]);

        var samples = rig.Clips.Single().Cars[0].Samples;
        Assert.That(samples.Single(s => s.TimeMs == 10_040).Position, Is.EqualTo(new Vector3(500, 0, -800)));
        Assert.That(samples.Single(s => s.TimeMs == 10_080).Position, Is.EqualTo(At(0, 10_080)));
    }

    [Test]
    public void NonFiniteValuesAreSkippedOrWrittenAsNull()
    {
        var rig = new Rig();
        rig.Now = 1_000;
        rig.Recorder.Update(0, new Vector3(float.NaN, 0, 0), Vector3.Zero, 0, 0, 900);
        rig.Recorder.Update(0, Vector3.One, new Vector3(float.PositiveInfinity, 0, 0), 0, 0, 950);
        rig.Recorder.Update(0, Vector3.One, Vector3.Zero, float.NaN, float.NaN, 1_000);
        rig.Recorder.Collision(0, Guid(0), null, 0, float.NaN, new Vector3(float.NaN, 1, 2), 2, 1);
        rig.Run(1_040, 10_000, []);

        var clip = rig.Clips.Single();
        Assert.That(Times(clip.Cars[0]), Is.EqualTo(new long[] { 1_000 }), "a sample without a finite position or velocity is not taken");

        var json = StewardAdjudicationBridge.EncodeEvent(ServerStewardIncidentRecorder.ToEvent(clip, 0));
        Assert.That(json, Is.Not.Null);
        using var doc = JsonDocument.Parse(json!);
        var root = doc.RootElement;
        var sample = root.GetProperty("cars")[0].GetProperty("samples")[0];
        Assert.That(sample[7].ValueKind, Is.EqualTo(JsonValueKind.Null), "heading");
        Assert.That(sample[8].ValueKind, Is.EqualTo(JsonValueKind.Null), "spline");
        var contact = root.GetProperty("contacts")[0];
        Assert.That(contact[3].ValueKind, Is.EqualTo(JsonValueKind.Null), "speed");
        Assert.That(contact[4].ValueKind, Is.EqualTo(JsonValueKind.Null), "x");
        Assert.That(root.TryGetProperty("x", out _), Is.False);
        Assert.That(root.TryGetProperty("speedKmh", out _), Is.False);
    }

    [Test]
    public void NothingIsRecordedWhileNotWanted()
    {
        var rig = new Rig(enabled: false);
        rig.Run(0, 10_000, [0, 1]);
        Assert.That(rig.Collide(0, 1), Is.False);
        Assert.That(rig.Recorder.Allocated, Is.False);

        // wanted from now: the drivers are known, the history starts now
        rig.Recorder.Enabled = true;
        rig.Run(10_040, 11_000, [0, 1]);
        Assert.That(rig.Collide(0, 1), Is.True);
        rig.Run(11_040, 20_000, [0, 1]);
        Assert.That(Times(rig.Clips.Single().Cars[0]).First(), Is.EqualTo(10_040));
    }

    [Test]
    public void IncidentsOpenWhenNoLongerWantedAreDropped()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Recorder.Enabled = false;
        rig.Run(10_040, 14_000, [0, 1]);
        Assert.That(rig.Clips, Is.Empty);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(0));

        // wanted again: nothing of before carries over
        rig.Recorder.Enabled = true;
        rig.Run(14_040, 15_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(15_040, 24_000, [0, 1]);
        Assert.That(Times(rig.Clips.Single().Cars[0]).First(), Is.EqualTo(14_040));
    }

    [Test]
    public void AnIncidentClosesWithoutUpdates()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Now = 18_499;
        rig.Recorder.Poll();
        Assert.That(rig.Clips, Is.Empty);
        rig.Now = 18_500;
        rig.Recorder.Poll();
        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        Assert.That(Times(rig.Clips[0].Cars[0]).Last(), Is.EqualTo(10_000));
    }

    [Test]
    public void TheOpenIncidentsAndTheContactsAreLimited()
    {
        var rig = new Rig(cars: 70);
        var all = Enumerable.Range(0, 70).ToArray();
        rig.Run(0, 10_000, all);
        for (var i = 0; i < StewardIncidentRecorder.MaxOpenIncidents; i++)
            Assert.That(rig.Collide(i, null), Is.True);
        Assert.That(rig.Collide(65, 66), Is.False);
        Assert.That(rig.Recorder.Refused, Is.EqualTo(1));
        Assert.That(StewardIncidentRecorder.MaxOpenIncidents, Is.LessThanOrEqualTo(StewardEventQueue.MaxQueuedIncidents), "a new session closes all of them at once");

        for (var n = 0; n < 100; n++)
            Assert.That(rig.Collide(0, null), Is.True);
        rig.Run(10_040, 19_000, all);
        Assert.That(rig.Clips, Has.Count.EqualTo(StewardIncidentRecorder.MaxOpenIncidents));
        Assert.That(rig.Clips.Single(c => c.CarId == 0).Contacts, Has.Length.EqualTo(StewardIncidentRecorder.MaxContacts));
        Assert.That(rig.Collide(65, 66), Is.True, "free again once they closed");
    }

    [Test]
    public void ReconnectingDoesNotRefillTheIncidentsACarMayOpen()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        var opened = 0;
        for (var t = 10_000L; t <= 14_000; t += 400)
        {
            rig.Run(t - 360, t, [0]);
            if (rig.Collide(0, null))
                opened++;
            // the driver leaves and comes back between the collisions
            rig.Recorder.ResetCar(0, 0);
            rig.Recorder.ResetCar(0, Guid(0));
        }

        Assert.That(opened, Is.EqualTo(3), "the burst of 3, the next one after 5 s");
        Assert.That(rig.Recorder.Refused, Is.EqualTo(8), "every try without a token is counted");
    }

    [Test]
    public void AClipAtTheHighestRateIsThinnedEvenly()
    {
        var rig = new Rig(rateHz: 255);
        var all = Enumerable.Range(0, 8).ToArray();
        rig.Run(0, 10_000, all, stepMs: 13);
        for (var k = 1; k < 8; k++)
            rig.Collide(0, k);
        for (var t = 10_400L; t <= 14_800; t += 400)
        {
            rig.Run(t - 387, t, all, stepMs: 13);
            rig.Collide(1, 0);
        }
        rig.Run(14_813, 21_000, all, stepMs: 13);

        var clip = rig.Clips.Single();
        Assert.That(clip.ToMs - clip.FromMs, Is.EqualTo(15_000), "the longest clip");
        Assert.That(clip.Cars, Has.Length.EqualTo(8));
        foreach (var car in clip.Cars)
        {
            var times = Times(car);
            Assert.That(times, Has.Length.EqualTo(StewardIncidentRecorder.MaxSamplesPerCar));
            Assert.That(times, Is.Ordered.Ascending);
            Assert.That(times.Zip(times.Skip(1), (a, b) => b - a), Is.All.LessThanOrEqualTo(50), "at least every third sample");
            Assert.That(times.First(), Is.LessThanOrEqualTo(5_013));
            Assert.That(times.Last(), Is.GreaterThanOrEqualTo(clip.ToMs - 13).And.LessThanOrEqualTo(clip.ToMs));
        }

        var json = StewardAdjudicationBridge.EncodeEvent(ServerStewardIncidentRecorder.ToEvent(clip, 0));
        Assert.That(json!.Length, Is.LessThan(StewardEventStream.MaxBatchBytes / 2));
    }

    [Test]
    public void ThinningKeepsTheFirstAndTheLast()
    {
        var kept = Enumerable.Range(0, 400).Select(k => StewardIncidentRecorder.Thinned(k, 1000, 400)).ToArray();
        Assert.That((kept[0], kept[^1]), Is.EqualTo((0, 999)));
        Assert.That(kept, Is.Unique.And.Ordered.Ascending);
        Assert.That(Enumerable.Range(0, 10).Select(k => StewardIncidentRecorder.Thinned(k, 10, 10)), Is.EqualTo(Enumerable.Range(0, 10)));
    }

    [TestCase(2, 800, 40, 400, 150)]
    [TestCase(16, 6400, 0, 400, 151)]
    [TestCase(4, 1560, 40, 400, 131)]
    [TestCase(16, 6400, 40, 237, 75)]
    [TestCase(0, 0, 0, 400, 151)]
    public void TheSamplesOfAClipAreShared(int involved, int samples, int nearby, int perInvolved, int perNearby)
    {
        Assert.That(StewardIncidentRecorder.SampleShares(involved, samples, nearby), Is.EqualTo((perInvolved, perNearby)));
        Assert.That(Math.Min(samples, involved * perInvolved) + nearby * perNearby, Is.LessThanOrEqualTo(StewardIncidentRecorder.MaxSamplesPerClip));
    }

    [TestCase(17)]
    [TestCase(25)]
    [TestCase(33)]
    [TestCase(37)]
    [TestCase(50)]
    public void AContactInTheLongestClipStaysWellSampled(int intervalMs)
    {
        var count = 15_000 / intervalMs + 1;
        var kept = Math.Min(count, StewardIncidentRecorder.MaxSamplesPerCar);
        var times = Enumerable.Range(0, kept).Select(k => StewardIncidentRecorder.Thinned(k, count, kept) * intervalMs).ToArray();
        Assert.That(times.Zip(times.Skip(1), (a, b) => b - a), Is.All.LessThanOrEqualTo(75));
    }

    [Test]
    public void TheEventIsCompactJson()
    {
        var samples = new[]
        {
            new StewardClipSample { TimeMs = 5_000, Position = new Vector3(1.23456f, -2.005f, 1234.567f), Velocity = new Vector3(12.345f, 0, -3.21f), Heading = 4f, Spline = 0.123456f },
            new StewardClipSample { TimeMs = 10_040, Position = new Vector3(1, 2, 3), Velocity = Vector3.Zero, Heading = -0.5f, Spline = 1.5f },
        };
        var clip = new StewardIncidentClip(3, 76561198000000003, 2, 1, 10_000, 5_000, 18_000,
            [new StewardIncidentContact(10_000, 3, 5, 42.25f, new Vector3(1, 2, 3)), new StewardIncidentContact(10_100, 5, null, 10, Vector3.Zero)],
            [new StewardIncidentTrack(3, 76561198000000003, false, samples), new StewardIncidentTrack(5, 76561198000000005, true, [])],
            [new StewardIncidentTrack(7, 76561198000000007, false, [samples[1]])]);

        var json = System.Text.Encoding.UTF8.GetString(StewardAdjudicationBridge.EncodeEvent(ServerStewardIncidentRecorder.ToEvent(clip, 1_733_670_000_000))!);
        TestContext.Out.WriteLine(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.That(root.GetProperty("kind").GetString(), Is.EqualTo("incident"));
        Assert.That(root.GetProperty("carId").GetInt32(), Is.EqualTo(3));
        Assert.That(root.GetProperty("guid").GetString(), Is.EqualTo("76561198000000003"));
        Assert.That(root.GetProperty("serverTimeMs").GetInt64(), Is.EqualTo(10_000));
        Assert.That(root.GetProperty("wallTimeMs").GetInt64(), Is.EqualTo(1_733_670_000_000));
        Assert.That(root.GetProperty("otherCarId").GetInt32(), Is.EqualTo(5));
        Assert.That(root.GetProperty("speedKmh").GetSingle(), Is.EqualTo(42.25f));
        Assert.That(root.GetProperty("x").GetSingle(), Is.EqualTo(1));
        Assert.That(root.GetProperty("fromMs").GetInt64(), Is.EqualTo(-5_000));
        Assert.That(root.GetProperty("toMs").GetInt64(), Is.EqualTo(8_000));

        Assert.That(json, Does.Contain("\"contacts\":[[0,3,5,42.3,1,2,3],[100,5,null,10,0,0,0]]"));
        Assert.That(json, Does.Contain("\"cars\":[{\"carId\":3,\"guid\":\"76561198000000003\",\"samples\":[[-5000,1.23,-2.01,1234.57,12.3,0,-3.2,-2.283,0.12346],[40,1,2,3,0,0,0,-0.5,null]]}"));
        Assert.That(json, Does.Contain("{\"carId\":5,\"guid\":\"76561198000000005\",\"samples\":[],\"left\":true}]"));
        Assert.That(json, Does.Contain("\"nearby\":[{\"carId\":7,\"guid\":\"76561198000000007\",\"samples\":[[40,1,2,3,0,0,0,-0.5,null]]}]"));
        Assert.That(root.GetProperty("cars")[0].TryGetProperty("left", out _), Is.False, "left only when true");
    }

    [Test]
    public void TheWorstCaseIncidentFitsIntoABatch()
    {
        // 16 involved and 40 surrounding cars over the longest clip at the highest rate, every one leaves at its end, and the
        // longest numbers the format writes: positions near the 100 km limit, velocities near 1000 m/s, every field set
        const int cars = 56;
        var now = 1_000_000_000L;
        var clips = new List<StewardIncidentClip>();
        var recorder = new StewardIncidentRecorder(256, 60, () => now, new Sink(clips)) { Enabled = true };
        for (var i = 0; i < cars; i++)
            recorder.ResetCar(200 + i, Guid(i));
        void Run(long ms)
        {
            for (var until = now + ms; now < until;)
            {
                now += 13;
                for (var i = 0; i < cars; i++)
                    recorder.Update(200 + i, new Vector3(-99999.99f), new Vector3(-999.94f), -3.1414f, 0.12345f, now);
            }
        }

        Run(6_000);
        for (var i = 1; i < 16; i++)
            recorder.Collision(200, Guid(0), 200 + i, Guid(i), 3599.94f, new Vector3(-99999.99f), int.MaxValue, int.MaxValue);
        Run(4_900);
        for (var i = 0; i < StewardIncidentRecorder.MaxContacts; i++)
            recorder.Collision(200, Guid(0), 201, Guid(1), 3599.94f, new Vector3(-99999.99f), int.MaxValue, int.MaxValue);
        Run(5_050);
        for (var i = 0; i < cars; i++)
            recorder.ResetCar(200 + i, 0);
        now += 1_000;
        recorder.Poll();

        var clip = clips.Single();
        Assert.That((clip.Cars.Length, clip.Nearby.Length, clip.Contacts.Length), Is.EqualTo((16, 40, 64)));
        Assert.That(clip.Cars.Select(c => c.Samples.Length), Is.All.EqualTo(237));
        Assert.That(clip.Nearby.Select(c => c.Samples.Length), Is.All.EqualTo(75));
        Assert.That(clip.Cars.Concat(clip.Nearby).Select(c => c.Left), Is.All.True);
        Assert.That(clip.Cars.SelectMany(Gaps), Is.All.LessThanOrEqualTo(78));
        Assert.That(clip.Nearby.SelectMany(Gaps), Is.All.LessThanOrEqualTo(221));

        var json = StewardAdjudicationBridge.EncodeEvent(ServerStewardIncidentRecorder.ToEvent(clip, long.MaxValue))!;
        TestContext.Out.WriteLine($"worst case incident: {json.Length} bytes, the longest sample {LongestSample} bytes");
        Assert.That(System.Text.Encoding.UTF8.GetString(json), Does.Contain(",-99999.99,-99999.99,-99999.99,-999.9,-999.9,-999.9,-3.141,0.12345]"));
        Assert.That(json.Length + StewardAdjudicationBridge.EventsEnvelopeBytes, Is.LessThanOrEqualTo(StewardEventStream.MaxBatchBytes));
        // also when every sample were as long as the longest
        Assert.That(StewardIncidentRecorder.MaxSamplesPerClip * LongestSample + (json.Length - clip.Cars.Concat(clip.Nearby).Sum(c => c.Samples.Sum(s => SampleBytes(s, clip.TimeMs)))),
            Is.LessThanOrEqualTo(StewardEventStream.MaxBatchBytes - StewardAdjudicationBridge.EventsEnvelopeBytes));
    }

    private static readonly int LongestSample = "[-5000,-99999.99,-99999.99,-99999.99,-999.9,-999.9,-999.9,-3.141,0.12345],".Length;

    private static int SampleBytes(StewardClipSample s, long baseMs) => LongestSample - "-5000".Length + (s.TimeMs - baseMs).ToString().Length;

    [Test]
    public void TheQueueKeepsAtMostSixtyFourIncidents()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);
        StewardEvent Event(string kind, int car) => ServerStewardEventSource.Event(kind, car, 76561198000000001, 2, 1, 1000, 0);

        for (var i = 0; i < 68; i++)
        {
            queue.Add(Event(StewardEventKinds.Incident, i));
            queue.Add(Event(StewardEventKinds.JumpStart, i));
        }

        var (events, dropped) = queue.Take(200);
        Assert.That(dropped, Is.EqualTo(4));
        Assert.That(events.Where(e => e.Kind == StewardEventKinds.Incident).Select(e => e.CarId), Is.EqualTo(Enumerable.Range(4, 64)), "the oldest incidents went");
        Assert.That(events.Count(e => e.Kind == StewardEventKinds.JumpStart), Is.EqualTo(68), "other kinds are not touched");

        // the count follows what leaves the queue
        for (var i = 0; i < 64; i++)
            queue.Add(Event(StewardEventKinds.Incident, i));
        Assert.That(queue.Take(100).Dropped, Is.EqualTo(0));
    }

    [Test]
    public void IncidentIsAReportedKind()
    {
        Assert.That(StewardEventKinds.All, Does.Contain("incident"));
    }

    [Test]
    public void BenchmarkAnUpdateAllocatesNothingAndIsCheap()
    {
        const int cars = 24;
        var now = 0L;
        var recorder = new StewardIncidentRecorder(cars, 30, () => now, new Sink([])) { Enabled = true };
        for (var i = 0; i < cars; i++)
            recorder.ResetCar(i, Guid(i));
        var positions = new Vector3[1000];
        for (var i = 0; i < positions.Length; i++)
            positions[i] = new Vector3(i, 0, -i);

        var tick = 0L;
        void Run(int updates)
        {
            for (var n = 0; n < updates; n++)
            {
                var car = n % cars;
                if (car == 0)
                    tick++;
                recorder.Update(car, positions[(int)(tick % 1000)], new Vector3(50, 0, 0), 0.3f, 0.5f, tick * 34);
            }
        }

        Run(100_000); // warm up (JIT)
        // an open incident changes nothing for an update (the clock stands, so it never closes here)
        now = tick * 34;
        recorder.Collision(0, Guid(0), 1, Guid(1), 50, Vector3.Zero, 1, 0);
        Assert.That(recorder.OpenIncidents, Is.EqualTo(1));

        const int measured = 1_000_000;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        Run(measured);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        var nsPerUpdate = elapsed.TotalMilliseconds * 1_000_000 / measured;
        TestContext.Out.WriteLine($"StewardIncidentRecorder.Update: {nsPerUpdate:F0} ns per update, {allocated} bytes allocated in {measured} updates");

        Assert.That(allocated, Is.EqualTo(0), "an update allocates nothing");
        Assert.That(nsPerUpdate, Is.LessThan(5000), "an update costs far less than 5 µs");

        // and while not wanted an update is only a check
        recorder.Enabled = false;
        allocated = GC.GetAllocatedBytesForCurrentThread();
        Run(100_000);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - allocated, Is.EqualTo(0));
    }
}
