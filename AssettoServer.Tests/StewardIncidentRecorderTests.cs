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
        public readonly List<StewardIncidentClip> Clips = [];
        public readonly StewardIncidentRecorder Recorder;

        public Rig(int cars = 8, int rateHz = 30, bool enabled = true)
        {
            Recorder = new StewardIncidentRecorder(cars, rateHz, () => Now, new Sink(Clips));
            Recorder.Enabled = enabled;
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

        public void Update(int car, long t) => Recorder.Update(car, At(car, t), new Vector3(0, 0, 50), 0.5f, 0.25f, t);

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
        Assert.That(at30.RingCapacity, Is.EqualTo(201));
        Assert.That(at30.SlotCapacity, Is.EqualTo(602));
        Assert.That(at30.FixedBytes, Is.EqualTo((24 * 201 + 48 * 602) * 40));

        // the rate is bounded: a server configured faster records like 60 Hz
        var at255 = new StewardIncidentRecorder(255, 255, () => 0, new Sink([]));
        Assert.That(at255.RingCapacity, Is.EqualTo(401));
        Assert.That(at255.SlotCapacity, Is.EqualTo(1202));
        Assert.That(at255.FixedBytes, Is.LessThan(6_500_000), "worst case: 255 cars at the highest rate");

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
    public void ALateCollisionClosesTheIncidentAndOpensANewOneWithTheHistory()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 15_040, [0, 1]);
        Assert.That(rig.Collide(0, 1), Is.True);

        Assert.That(rig.Clips, Has.Count.EqualTo(1), "the old clip is sent at once");
        Assert.That(rig.Clips[0].ToMs, Is.EqualTo(15_040));
        Assert.That(rig.Clips[0].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000 }));
        Assert.That(rig.Clips[0].Cars.Select(c => Times(c).Last()), Is.All.EqualTo(15_040));
        Assert.That(rig.Clips[0].Cars.Select(c => c.Left), Is.All.False);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));

        // the report of the other client a moment later belongs to the new incident
        rig.Run(15_080, 15_120, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(15_160, 30_000, [0, 1]);

        Assert.That(rig.Clips, Has.Count.EqualTo(2));
        var clip = rig.Clips[1];
        Assert.That((clip.CarId, clip.TimeMs, clip.FromMs, clip.ToMs), Is.EqualTo((0, 15_040L, 10_040L, 23_120L)));
        Assert.That(clip.Contacts.Select(c => (c.CarId, c.OtherCarId)), Is.EqualTo(new (int, int?)[] { (0, 1), (1, 0) }));
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
        foreach (var car in clip.Cars)
        {
            Assert.That(Times(car).First(), Is.EqualTo(10_040));
            Assert.That(Times(car).Last(), Is.EqualTo(23_120));
            Assert.That(Times(car), Has.Length.EqualTo((23_120 - 10_040) / 40 + 1), "no gap and nothing twice");
        }
    }

    [Test]
    public void TheTwoReportsOfAContactOnEitherSideOfTheLimitAreInBothClips()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(10_040, 15_000, [0, 1]);
        rig.Collide(0, 1);
        rig.Run(15_040, 15_080, [0, 1]);
        rig.Collide(1, 0);
        rig.Run(15_120, 30_000, [0, 1]);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 15_080L), (15_080L, 23_080L) }));
        Assert.That(rig.Clips[0].Contacts.Last().TimeMs, Is.EqualTo(15_000));
    }

    [Test]
    public void ALateCollisionWithACarOfAYoungIncidentGoesIntoThatOne([Values] bool oldCarReports)
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 14_000, all);
        rig.Collide(2, 3);
        rig.Run(14_040, 16_000, all);
        rig.Collide(oldCarReports ? 0 : 2, oldCarReports ? 2 : 0);

        Assert.That(rig.Clips.Single().ToMs, Is.EqualTo(16_000), "the old one closed");
        Assert.That(rig.Clips[0].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));
        rig.Run(16_040, 30_000, all);

        Assert.That(rig.Clips, Has.Count.EqualTo(2));
        var clip = rig.Clips[1];
        Assert.That((clip.TimeMs, clip.ToMs), Is.EqualTo((14_000L, 24_000L)));
        Assert.That(clip.Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 14_000, 16_000 }));
        Assert.That(clip.Cars.Select(c => c.CarId), Is.EqualTo(new[] { 2, 3, 0 }));
        Assert.That(Times(clip.Cars[2]).First(), Is.EqualTo(9_000), "its history in the window of the young one");
        Assert.That(Times(clip.Cars[2]).Last(), Is.EqualTo(24_000));
    }

    [Test]
    public void ALateCollisionOfTwoOldIncidentsClosesBothTheOlderFirst()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 11_000, all);
        rig.Collide(2, 3);
        rig.Run(11_040, 17_000, all);
        rig.Collide(2, 0);

        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 17_000L), (11_000L, 17_000L) }));
        rig.Run(17_040, 30_000, all);
        Assert.That(rig.Clips, Has.Count.EqualTo(3));
        Assert.That((rig.Clips[2].TimeMs, rig.Clips[2].ToMs), Is.EqualTo((17_000L, 25_000L)));
        Assert.That(rig.Clips[2].Cars.Select(c => c.CarId), Is.EqualTo(new[] { 2, 0 }));
    }

    [Test]
    public void ALateCollisionOfAnotherPairLeavesTheOldIncidentOpen()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        rig.Run(0, 10_000, all);
        rig.Collide(0, 1);
        rig.Run(10_040, 16_000, all);
        rig.Collide(2, 3);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(2));
        rig.Run(16_040, 30_000, all);
        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)), Is.EqualTo(new[] { (10_000L, 18_000L), (16_000L, 24_000L) }));
    }

    [Test]
    public void AChainOfContactsIsSplitAndStaysWholeWithoutTokens()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        var refused = new List<long>();
        for (var t = 10_000L; t <= 41_360; t += 1_120)
        {
            if (t > 10_000)
                rig.Run(t - 1_080, t, [0]);
            if (!rig.Collide(0, null))
                refused.Add(t);
        }
        rig.Run(41_400, 60_000, [0]);

        // the burst of three opens the first incidents; the third stays open until the next token (one per 20 s) is
        // there, the fourth until its cap, as no further token comes in time
        Assert.That(rig.Clips.Select(c => (c.TimeMs, c.ToMs)),
            Is.EqualTo(new[] { (10_000L, 15_600L), (15_600L, 21_200L), (21_200L, 30_160L), (30_160L, 40_160L) }));
        Assert.That(refused, Is.EqualTo(new long[] { 40_240, 41_360 }), "no incident open and no token");
        Assert.That(rig.Clips.SelectMany(c => c.Contacts).Select(c => c.TimeMs),
            Is.EqualTo(Enumerable.Range(0, 27).Select(n => 10_000L + n * 1_120)), "every other collision is in exactly one clip");
    }

    [Test]
    public void WithoutATokenALateCollisionStaysInTheOldIncident()
    {
        var rig = new Rig();
        int[] all = [0, 1, 2, 3];
        SpendTokens(rig, 0);
        rig.Run(1_040, 10_000, all);
        rig.Clips.Clear();
        rig.Collide(1, 0);
        rig.Run(10_040, 10_960, all);
        rig.Collide(2, 3);
        rig.Run(11_000, 17_000, all);

        // car 0 has no token: the two old incidents merge as a collision within 5 s would
        Assert.That(rig.Collide(0, 2), Is.True);
        Assert.That(rig.Clips, Is.Empty);
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(1));
        Assert.That(rig.Recorder.Refused, Is.EqualTo(0), "the collision is not lost");

        // the other client has one: its report of the same contact splits
        rig.Run(17_040, 17_080, all);
        rig.Collide(2, 0);
        Assert.That(rig.Clips.Single().ToMs, Is.EqualTo(17_080));
        Assert.That(rig.Clips[0].Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 10_960, 17_000 }));
        rig.Run(17_120, 30_000, all);
        Assert.That(rig.Clips, Has.Count.EqualTo(2));
        Assert.That((rig.Clips[1].TimeMs, rig.Clips[1].ToMs), Is.EqualTo((17_080L, 25_080L)));
    }

    [Test]
    public void WithoutATokenALateCollisionIsRecordedUpToTheCap()
    {
        var rig = new Rig();
        SpendTokens(rig, 0);
        rig.Run(1_040, 10_000, [0, 1]);
        rig.Clips.Clear();
        rig.Collide(1, 0);
        rig.Run(10_040, 16_000, [0, 1]);
        Assert.That(rig.Collide(0, 1), Is.True);
        rig.Run(16_040, 30_000, [0, 1]);

        var clip = rig.Clips.Single();
        Assert.That(clip.Contacts.Select(c => c.TimeMs), Is.EqualTo(new long[] { 10_000, 16_000 }));
        Assert.That(clip.ToMs, Is.EqualTo(20_000));
    }

    [Test]
    public void ALateCollisionSplitsAlsoWhenEverythingIsInUse()
    {
        var rig = new Rig(cars: 60);
        var all = Enumerable.Range(0, 60).ToArray();
        rig.Run(0, 10_000, all);
        for (var i = 0; i < 6; i++)
            for (var k = 1; k < 8; k++)
                rig.Collide(i * 8, i * 8 + k);
        rig.Run(10_040, 16_000, all);
        Assert.That(rig.Collide(50, 51), Is.False, "no slot left");

        // closing the old incident makes the room for the new one
        Assert.That(rig.Collide(0, 1), Is.True);
        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(6));
        rig.Run(16_040, 30_000, all);
        Assert.That(rig.Clips.Last().Cars.Select(c => c.CarId), Is.EqualTo(new[] { 0, 1 }));
        Assert.That((rig.Clips.Last().TimeMs, rig.Clips.Last().ToMs), Is.EqualTo((16_000L, 24_000L)));
    }

    /// <summary>Uses up the incidents car may open within the first second (it reconnects, so each collision is a new incident).</summary>
    private static void SpendTokens(Rig rig, int car)
    {
        rig.Run(0, 1_000, [car]);
        for (var n = 0; n < StewardIncidentRecorder.OpenBurst; n++)
        {
            Assert.That(rig.Collide(car, null), Is.True);
            rig.Recorder.ResetCar(car, 0);
            rig.Recorder.ResetCar(car, Guid(car));
        }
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
        // the cars of the newer incident keep their history from 5 s before their own first contact
        var car2 = clip.Cars.Single(c => c.CarId == 2);
        Assert.That(Times(car2).First(), Is.EqualTo(5_480));
        Assert.That(Times(car2).Last(), Is.EqualTo(19_000));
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
    public void AMergeKeepsAtMostTheParticipantCap()
    {
        var rig = new Rig(cars: 16);
        var all = Enumerable.Range(0, 16).ToArray();
        rig.Run(0, 10_000, all);
        for (var other = 1; other < 8; other++)
            rig.Collide(0, other);
        rig.Collide(8, 9);
        rig.Collide(1, 8);
        rig.Run(10_040, 19_000, all);

        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        Assert.That(rig.Clips[0].Cars.Select(c => c.CarId), Is.EqualTo(Enumerable.Range(0, 8)));
        Assert.That(rig.Clips[0].Contacts, Has.Length.EqualTo(9));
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
        rig.Now = 17_999;
        rig.Recorder.Poll();
        Assert.That(rig.Clips, Is.Empty);
        rig.Now = 18_000;
        rig.Recorder.Poll();
        Assert.That(rig.Clips, Has.Count.EqualTo(1));
        Assert.That(Times(rig.Clips[0].Cars[0]).Last(), Is.EqualTo(10_000));
    }

    [Test]
    public void ManySimultaneousCollisionsHitTheCaps()
    {
        var rig = new Rig(cars: 60);
        var all = Enumerable.Range(0, 60).ToArray();
        rig.Run(0, 10_000, all);

        // six incidents of 8 cars take all 48 slots
        for (var i = 0; i < 6; i++)
            for (var k = 1; k < 8; k++)
                Assert.That(rig.Collide(i * 8, i * 8 + k), Is.True);
        Assert.That(rig.Collide(50, 51), Is.False, "no slot left");
        Assert.That(rig.Recorder.Refused, Is.EqualTo(1));
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(6));

        // a car of a full incident still adds its contacts, up to the cap
        for (var n = 0; n < 100; n++)
            rig.Collide(0, 1);
        rig.Run(10_040, 19_000, all);

        Assert.That(rig.Clips, Has.Count.EqualTo(6));
        Assert.That(rig.Clips.Select(c => c.Cars.Length), Is.All.EqualTo(8));
        Assert.That(rig.Clips[0].Contacts, Has.Length.EqualTo(StewardIncidentRecorder.MaxContacts));
    }

    [Test]
    public void AtMostSixteenIncidentsAreOpenAndTheyFitIntoTheQueue()
    {
        var rig = new Rig(cars: 40);
        var all = Enumerable.Range(0, 40).ToArray();
        rig.Run(0, 10_000, all);

        for (var i = 0; i < StewardIncidentRecorder.MaxOpenIncidents; i++)
            Assert.That(rig.Collide(i * 2, i * 2 + 1), Is.True);
        Assert.That(rig.Collide(34, 35), Is.False);
        Assert.That(StewardIncidentRecorder.MaxOpenIncidents, Is.LessThanOrEqualTo(StewardEventQueue.MaxQueuedIncidents), "a new session closes all of them at once");
        Assert.That(rig.Recorder.OpenIncidents, Is.EqualTo(StewardIncidentRecorder.MaxOpenIncidents));

        rig.Run(10_040, 19_000, all);
        Assert.That(rig.Clips, Has.Count.EqualTo(StewardIncidentRecorder.MaxOpenIncidents));
        Assert.That(rig.Collide(34, 35), Is.True, "free again once they closed");
    }

    [Test]
    public void ACarCannotSpamIncidents()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        var opened = new List<long>();
        for (var t = 10_000L; t <= 73_000; t += 9_000) // each incident has closed before the next collision
        {
            rig.Run(t - 8_960, t, [0]);
            var open = rig.Recorder.OpenIncidents;
            if (rig.Collide(0, null) && rig.Recorder.OpenIncidents > open)
                opened.Add(t);
        }

        // a burst of 3, then one more per 20 s
        Assert.That(opened, Is.EqualTo(new long[] { 10_000, 19_000, 28_000, 37_000, 55_000, 73_000 }));
        Assert.That(rig.Recorder.Refused, Is.EqualTo(2), "every try without a token is counted");
    }

    [Test]
    public void ReconnectingDoesNotRefillTheIncidentsACarMayOpen()
    {
        var rig = new Rig();
        rig.Run(0, 10_000, [0]);
        var opened = 0;
        for (var t = 10_000L; t <= 22_000; t += 3_000)
        {
            rig.Run(t - 2_960, t, [0]);
            var open = rig.Recorder.OpenIncidents;
            if (rig.Collide(0, null) && rig.Recorder.OpenIncidents > open)
                opened++;
            // the driver leaves and comes back between the collisions
            rig.Recorder.ResetCar(0, 0);
            rig.Recorder.ResetCar(0, Guid(0));
        }

        Assert.That(opened, Is.EqualTo(3), "the burst of 3, no refill by reconnecting within 20 s");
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
        rig.Run(14_813, 20_500, all, stepMs: 13);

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
        var samples = Enumerable.Range(0, 1000).Select(i => new StewardClipSample { TimeMs = i }).ToArray();
        var thinned = StewardIncidentRecorder.Thin(samples, 400);
        Assert.That(thinned, Has.Length.EqualTo(400));
        Assert.That(thinned[0].TimeMs, Is.EqualTo(0));
        Assert.That(thinned[^1].TimeMs, Is.EqualTo(999));
        Assert.That(thinned.Select(s => s.TimeMs), Is.Unique.And.Ordered.Ascending);
        Assert.That(StewardIncidentRecorder.Thin(samples.AsSpan(0, 10), 400), Has.Length.EqualTo(10));
    }

    [TestCase(17)]
    [TestCase(25)]
    [TestCase(33)]
    [TestCase(37)]
    [TestCase(50)]
    public void AContactInTheLongestClipStaysWellSampled(int intervalMs)
    {
        var samples = Enumerable.Range(0, 15_000 / intervalMs + 1).Select(i => new StewardClipSample { TimeMs = i * intervalMs }).ToArray();
        var times = StewardIncidentRecorder.Thin(samples, StewardIncidentRecorder.MaxSamplesPerCar).Select(s => s.TimeMs).ToArray();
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
            [new StewardIncidentTrack(3, 76561198000000003, false, samples), new StewardIncidentTrack(5, 76561198000000005, true, [])]);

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
        Assert.That(json, Does.Contain("{\"carId\":5,\"guid\":\"76561198000000005\",\"samples\":[],\"left\":true}"));
        Assert.That(root.GetProperty("cars")[0].TryGetProperty("left", out _), Is.False, "left only when true");
    }

    [Test]
    public void TheWorstCaseIncidentStaysFarBelowTheBodyLimit()
    {
        // the longest numbers the format writes: positions near the 100 km limit, velocities near 1000 m/s, every field set
        var samples = Enumerable.Range(0, StewardIncidentRecorder.MaxSamplesPerCar).Select(i => new StewardClipSample
        {
            TimeMs = 10_000 - StewardIncidentRecorder.HistoryMs + i * 15_000 / (StewardIncidentRecorder.MaxSamplesPerCar - 1),
            Position = new Vector3(-99999.99f, -99999.99f, -99999.99f),
            Velocity = new Vector3(-999.94f, -999.94f, -999.94f),
            Heading = -3.1414f,
            Spline = 0.12345f,
        }).ToArray();
        var cars = Enumerable.Range(0, StewardIncidentRecorder.MaxParticipants)
            .Select(i => new StewardIncidentTrack(200 + i, 76561198000000000 + (ulong)i, true, samples)).ToArray();
        var contacts = Enumerable.Range(0, StewardIncidentRecorder.MaxContacts)
            .Select(i => new StewardIncidentContact(10_000 + StewardIncidentRecorder.MaxIncidentMs, 254, 253, -9999.94f, new Vector3(-99999.99f))).ToArray();
        var clip = new StewardIncidentClip(254, 76561198000000000, int.MaxValue, int.MaxValue, 10_000, 5_000, 20_000, contacts, cars);

        var json = StewardAdjudicationBridge.EncodeEvent(ServerStewardIncidentRecorder.ToEvent(clip, long.MaxValue));
        TestContext.Out.WriteLine($"worst case incident: {json!.Length} bytes");

        Assert.That(json.Length, Is.LessThan(StewardEventStream.MaxBatchBytes / 2), "at most half the body limit of a batch");
        Assert.That(System.Text.Encoding.UTF8.GetString(json), Does.Contain("[-5000,-99999.99,-99999.99,-99999.99,-999.9,-999.9,-999.9,-3.141,0.12345]"));
    }

    [Test]
    public void TheQueueKeepsAtMostSixteenIncidents()
    {
        var queue = new StewardEventQueue();
        queue.SetWanted(StewardEventKinds.All);
        StewardEvent Event(string kind, int car) => ServerStewardEventSource.Event(kind, car, 76561198000000001, 2, 1, 1000, 0);

        for (var i = 0; i < 20; i++)
        {
            queue.Add(Event(StewardEventKinds.Incident, i));
            queue.Add(Event(StewardEventKinds.JumpStart, i));
        }

        var (events, dropped) = queue.Take(100);
        Assert.That(dropped, Is.EqualTo(4));
        Assert.That(events.Where(e => e.Kind == StewardEventKinds.Incident).Select(e => e.CarId), Is.EqualTo(Enumerable.Range(4, 16)), "the oldest incidents went");
        Assert.That(events.Count(e => e.Kind == StewardEventKinds.JumpStart), Is.EqualTo(20), "other kinds are not touched");

        // the count follows what leaves the queue
        for (var i = 0; i < 16; i++)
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
        // an open incident: its cars append to their slots as well (the clock stands, so it never closes here)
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
