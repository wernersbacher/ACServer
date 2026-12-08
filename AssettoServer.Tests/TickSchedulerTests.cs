using AssettoServer.Server;

namespace AssettoServer.Tests;

public class TickSchedulerTests
{
    private const long LinuxFrequency = 1_000_000_000;
    private const long WindowsFrequency = 10_000_000;

    private sealed class FakeTime(long frequency, long start = 0)
    {
        public long Frequency { get; } = frequency;
        public long Now { get; set; } = start;
        public long SleepOvershoot { get; set; }
        public long SleepGranularity { get; set; }
        public long SpinStep { get; set; } = frequency / 10_000;
        public int Sleeps { get; private set; }
        public int Spins { get; private set; }
        public long TotalSlept { get; private set; }

        public void Sleep(int ms)
        {
            Assert.That(ms, Is.Positive);
            Sleeps++;
            long duration = ms * Frequency / 1000;
            if (SleepGranularity > 0)
                duration = (duration + SleepGranularity - 1) / SleepGranularity * SleepGranularity;
            duration += SleepOvershoot;
            TotalSlept += duration;
            Now += duration;
        }

        public void Spin()
        {
            Spins++;
            Now += SpinStep;
        }

        public long Ms(double ms) => (long)(ms * Frequency / 1000);

        public TickScheduler Create(int rateHz, bool coarseSleep = false)
            => new(rateHz, () => Now, Frequency, coarseSleep, Sleep, Spin);
    }

    private static long ExpectedTickTime(long start, long ticks, long frequency, int rateHz)
        => start + (long)((Int128)ticks * frequency / rateHz);

    [TestCase(18, LinuxFrequency)]
    [TestCase(30, LinuxFrequency)]
    [TestCase(60, LinuxFrequency)]
    [TestCase(120, LinuxFrequency)]
    [TestCase(18, WindowsFrequency)]
    [TestCase(30, WindowsFrequency)]
    [TestCase(60, WindowsFrequency)]
    [TestCase(120, WindowsFrequency)]
    [TestCase(60, 1000L)]
    [TestCase(7, 1000L)]
    public void ScheduleDoesNotDriftOverOneMillionTicks(int rateHz, long frequency)
    {
        const long start = 123_456_789;
        var time = new FakeTime(frequency, start);
        var scheduler = time.Create(rateHz);

        long totalLate = 0;
        for (int i = 0; i < 1_000_000; i++)
            totalLate += scheduler.Advance(scheduler.NextTick);

        Assert.That(totalLate, Is.Zero);
        Assert.That(scheduler.NextTick, Is.EqualTo(ExpectedTickTime(start, 1_000_000, frequency, rateHz)));
    }

    [TestCase(18, LinuxFrequency, false)]
    [TestCase(30, LinuxFrequency, false)]
    [TestCase(60, LinuxFrequency, false)]
    [TestCase(120, LinuxFrequency, false)]
    [TestCase(18, WindowsFrequency, true)]
    [TestCase(30, WindowsFrequency, true)]
    [TestCase(60, WindowsFrequency, true)]
    [TestCase(120, WindowsFrequency, true)]
    public void WaitLoopKeepsTheExactRateOverOneMillionTicks(int rateHz, long frequency, bool coarseSleep)
    {
        var time = new FakeTime(frequency, 42) { SleepOvershoot = frequency / 20_000 };
        var scheduler = time.Create(rateHz, coarseSleep);

        long totalLate = 0;
        for (int i = 0; i < 1_000_000; i++)
            totalLate += scheduler.WaitForNextTick();

        Assert.That(totalLate, Is.Zero);
        long expected = ExpectedTickTime(42, 999_999, frequency, rateHz);
        Assert.That(scheduler.NextTick, Is.EqualTo(ExpectedTickTime(42, 1_000_000, frequency, rateHz)));
        Assert.That(time.Now, Is.InRange(expected - time.Ms(TickScheduler.FineSleepToleranceMs), expected + time.Ms(1)));
    }

    [TestCase(30)]
    [TestCase(60)]
    public void IntegerMillisecondPeriodWouldDriftButScheduleDoesNot(int rateHz)
    {
        var time = new FakeTime(1000);
        var scheduler = time.Create(rateHz);
        long integerPeriodNextTick = 0;

        for (int i = 0; i < rateHz * 60; i++)
        {
            scheduler.Advance(scheduler.NextTick);
            integerPeriodNextTick += 1000 / rateHz;
        }

        Assert.That(scheduler.NextTick, Is.EqualTo(60_000));
        Assert.That(integerPeriodNextTick, Is.Not.EqualTo(60_000));
    }

    [TestCase(1)]
    [TestCase(7)]
    [TestCase(18)]
    [TestCase(60)]
    [TestCase(120)]
    public void TickSpacingIsAlwaysFloorOrCeilOfThePeriodAndAddsUpToOneSecond(int rateHz)
    {
        var time = new FakeTime(WindowsFrequency);
        var scheduler = time.Create(rateHz);
        long previous = scheduler.NextTick;

        for (int i = 0; i < rateHz * 3; i++)
        {
            scheduler.Advance(scheduler.NextTick);
            long spacing = scheduler.NextTick - previous;
            Assert.That(spacing, Is.InRange(WindowsFrequency / rateHz, (WindowsFrequency + rateHz - 1) / rateHz));
            previous = scheduler.NextTick;
        }

        Assert.That(scheduler.NextTick, Is.EqualTo(3 * WindowsFrequency));
    }

    [Test]
    public void OneHertzTicksOncePerSecond()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(1);

        Assert.That(scheduler.Period, Is.EqualTo(LinuxFrequency));
        for (int i = 1; i <= 5; i++)
        {
            Assert.That(scheduler.WaitForNextTick(), Is.Zero);
            Assert.That(scheduler.NextTick, Is.EqualTo(i * LinuxFrequency));
        }

        Assert.That(time.Now, Is.EqualTo(4 * LinuxFrequency));
    }

    [Test]
    public void FirstTickIsDueImmediately()
    {
        var time = new FakeTime(LinuxFrequency, 1000);
        var scheduler = time.Create(60);

        Assert.That(scheduler.NextTick, Is.EqualTo(1000));
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);
        Assert.That(time.Sleeps, Is.Zero);
        Assert.That(time.Spins, Is.Zero);
    }

    [Test]
    public void WaitsAboutOnePeriodBetweenTicks()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        scheduler.WaitForNextTick();

        long before = time.Now;
        scheduler.WaitForNextTick();

        Assert.That(time.Now - before, Is.InRange(time.Ms(16.67 - 0.5), time.Ms(16.67 + 0.5)));
    }

    [Test]
    public void LateByLessThanOnePeriodCatchesUpWithoutRealigning()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        long period = scheduler.Period;

        Assert.That(scheduler.Advance(period / 2), Is.Zero);
        Assert.That(scheduler.NextTick, Is.EqualTo(LinuxFrequency / 60));
    }

    [Test]
    public void LateByExactlyOnePeriodIsNotRealigned()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);

        Assert.That(scheduler.Advance(scheduler.Period), Is.Zero);
        Assert.That(scheduler.NextTick, Is.EqualTo(LinuxFrequency / 60));
    }

    [Test]
    public void LateByMoreThanOnePeriodRealignsAndReportsTheDelay()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        long now = scheduler.Period + 1;

        Assert.That(scheduler.Advance(now), Is.EqualTo(scheduler.Period + 1));
        Assert.That(scheduler.NextTick, Is.EqualTo(now + LinuxFrequency / 60));
    }

    [TestCase(2)]
    [TestCase(3)]
    [TestCase(50)]
    public void SeveralPeriodsLateRunsOneImmediateTickInsteadOfABurst(int periodsLate)
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        scheduler.WaitForNextTick();
        scheduler.WaitForNextTick();

        time.Now += periodsLate * scheduler.Period + time.Ms(1);
        int sleepsBefore = time.Sleeps;
        Assert.That(scheduler.WaitForNextTick(), Is.Positive);
        Assert.That(time.Sleeps, Is.EqualTo(sleepsBefore));

        long before = time.Now;
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);
        Assert.That(time.Now - before, Is.InRange(time.Ms(16.67 - 0.5), time.Ms(16.67 + 0.5)));
    }

    [TestCase(60, false)]
    [TestCase(120, true)]
    [TestCase(18, false)]
    public void LargeHangIsReportedOnceAndFollowedByTheNormalRate(int rateHz, bool coarseSleep)
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(rateHz, coarseSleep);
        for (int i = 0; i < rateHz; i++)
            scheduler.WaitForNextTick();

        time.Now += 5 * LinuxFrequency;
        long late = scheduler.WaitForNextTick();
        Assert.That(scheduler.ToMilliseconds(late), Is.InRange(5000 - 1000.0 / rateHz - 1, 5000));

        long start = time.Now;
        int ticks = 0;
        while (time.Now - start < LinuxFrequency)
        {
            Assert.That(scheduler.WaitForNextTick(), Is.Zero);
            ticks++;
        }

        Assert.That(ticks, Is.InRange(rateHz, rateHz + 1));
    }

    [Test]
    public void SlowTicksAreReportedOnlyWhenMoreThanOnePeriodBehind()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        int reported = 0;

        for (int i = 0; i < 600; i++)
        {
            time.Now += scheduler.Period * 3 / 2;
            if (scheduler.WaitForNextTick() > 0)
                reported++;
        }

        Assert.That(reported, Is.InRange(1, 600));
        Assert.That(time.Sleeps, Is.Zero);
    }

    [Test]
    public void HugeForwardClockJumpRealignsWithoutOverflow()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(120);
        scheduler.WaitForNextTick();

        time.Now = long.MaxValue / 2;
        long late = scheduler.WaitForNextTick();

        Assert.That(late, Is.EqualTo(long.MaxValue / 2 - LinuxFrequency / 120));
        Assert.That(scheduler.NextTick, Is.EqualTo(long.MaxValue / 2 + LinuxFrequency / 120));
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);
    }

    [Test]
    public void BackwardClockJumpDoesNotBlockTheLoop()
    {
        var time = new FakeTime(LinuxFrequency, 100 * LinuxFrequency);
        var scheduler = time.Create(60);
        scheduler.WaitForNextTick();
        scheduler.WaitForNextTick();

        time.Now -= 50 * LinuxFrequency;
        long sleptBefore = time.TotalSlept;
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);
        Assert.That(time.TotalSlept - sleptBefore, Is.Zero);

        long before = time.Now;
        scheduler.WaitForNextTick();
        Assert.That(time.Now - before, Is.InRange(time.Ms(16.67 - 0.5), time.Ms(16.67 + 0.5)));
    }

    [Test]
    public void SmallBackwardClockJumpIsWaitedOut()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        scheduler.WaitForNextTick();
        scheduler.WaitForNextTick();

        time.Now -= time.Ms(5);
        long before = time.Now;
        long due = scheduler.NextTick;
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);

        Assert.That(due - before, Is.GreaterThan(scheduler.Period));
        Assert.That(time.Now - due, Is.InRange(-time.Ms(0.5), time.Ms(0.5)));
    }

    [Test]
    public void ResetMakesTheNextTickDueNow()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(60);
        scheduler.WaitForNextTick();

        time.Now += 10 * LinuxFrequency;
        scheduler.Reset();

        Assert.That(scheduler.NextTick, Is.EqualTo(time.Now));
        Assert.That(scheduler.WaitForNextTick(), Is.Zero);
        Assert.That(scheduler.NextTick, Is.EqualTo(time.Now + LinuxFrequency / 60));
    }

    [Test]
    public void RateAndPeriodNeverChange()
    {
        var time = new FakeTime(LinuxFrequency);
        var scheduler = time.Create(18);

        for (int i = 0; i < 1000; i++)
        {
            if (i % 100 == 0) time.Now += 3 * LinuxFrequency;
            if (i % 250 == 0) scheduler.Reset();
            scheduler.WaitForNextTick();
            Assert.That(scheduler.RateHz, Is.EqualTo(18));
            Assert.That(scheduler.Period, Is.EqualTo(LinuxFrequency / 18));
        }
    }

    [Test]
    public void FineSleepNeverSpins()
    {
        var time = new FakeTime(LinuxFrequency) { SleepOvershoot = 60_000 };
        var scheduler = time.Create(60);

        for (int i = 0; i < 10_000; i++)
            scheduler.WaitForNextTick();

        Assert.That(time.Spins, Is.Zero);
        Assert.That(time.Sleeps, Is.LessThanOrEqualTo(2 * 10_000));
    }

    [Test]
    public void FineSleepStartsEachTickWithinTolerance()
    {
        var time = new FakeTime(LinuxFrequency) { SleepOvershoot = 60_000 };
        var scheduler = time.Create(60);

        for (int i = 0; i < 10_000; i++)
        {
            long due = scheduler.NextTick;
            scheduler.WaitForNextTick();
            Assert.That(time.Now - due, Is.InRange(-time.Ms(TickScheduler.FineSleepToleranceMs), time.Ms(0.5) + 60_000));
        }
    }

    [Test]
    public void CoarseSleepNeverStartsATickEarlyAndSpinsOnlyBriefly()
    {
        var time = new FakeTime(WindowsFrequency) { SleepGranularity = 156_250 };
        var scheduler = time.Create(60, coarseSleep: true);
        int maxSpinsPerTick = 0;

        for (int i = 0; i < 10_000; i++)
        {
            long due = scheduler.NextTick;
            int spinsBefore = time.Spins;
            scheduler.WaitForNextTick();
            Assert.That(time.Now, Is.GreaterThanOrEqualTo(due));
            maxSpinsPerTick = Math.Max(maxSpinsPerTick, time.Spins - spinsBefore);
        }

        Assert.That(maxSpinsPerTick, Is.LessThanOrEqualTo(31));
        Assert.That(scheduler.NextTick, Is.EqualTo(ExpectedTickTime(0, 10_000, WindowsFrequency, 60)));
    }

    [TestCase(0, false, TickWaitKind.Done, 0)]
    [TestCase(-5_000_000, false, TickWaitKind.Done, 0)]
    [TestCase(400_000, false, TickWaitKind.Done, 0)]
    [TestCase(500_000, false, TickWaitKind.Sleep, 1)]
    [TestCase(1_400_000, false, TickWaitKind.Sleep, 1)]
    [TestCase(16_666_666, false, TickWaitKind.Sleep, 17)]
    [TestCase(33_333_333, false, TickWaitKind.Sleep, 33)]
    [TestCase(0, true, TickWaitKind.Done, 0)]
    [TestCase(-1, true, TickWaitKind.Done, 0)]
    [TestCase(1, true, TickWaitKind.Spin, 0)]
    [TestCase(2_500_000, true, TickWaitKind.Spin, 0)]
    [TestCase(2_999_999, true, TickWaitKind.Spin, 0)]
    [TestCase(3_000_000, true, TickWaitKind.Sleep, 1)]
    [TestCase(16_666_666, true, TickWaitKind.Sleep, 14)]
    public void WaitStepDependsOnTheRemainingTimeAndSleepResolution(long remaining, bool coarseSleep, TickWaitKind kind, int sleepMs)
    {
        Assert.That(TickScheduler.GetWaitStep(remaining, LinuxFrequency, coarseSleep), Is.EqualTo(new TickWaitStep(kind, sleepMs)));
    }

    [Test]
    public void WaitStepDoesNotOverflowForHugeRemainingTimes()
    {
        Assert.That(TickScheduler.GetWaitStep(long.MaxValue, 1000, false).SleepMs, Is.EqualTo(int.MaxValue));
        Assert.That(TickScheduler.GetWaitStep(long.MaxValue, 1000, true).SleepMs, Is.EqualTo(int.MaxValue));
    }

    [TestCase(null, 18, 18)]
    [TestCase(null, 60, 60)]
    [TestCase(60, 18, 60)]
    [TestCase(18, 60, 18)]
    [TestCase(1, 30, 1)]
    public void EffectiveRateFallsBackToTheClientSendRate(int? serverTickRateHz, int refreshRateHz, int expected)
    {
        Assert.That(TickScheduler.GetEffectiveRateHz(serverTickRateHz, refreshRateHz), Is.EqualTo(expected));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void InvalidRateIsRejected(int rateHz)
    {
        var time = new FakeTime(LinuxFrequency);
        Assert.Throws<ArgumentOutOfRangeException>(() => time.Create(rateHz));
    }

    [Test]
    public void FrequencyBelowRateIsRejected()
    {
        var time = new FakeTime(10);
        Assert.Throws<ArgumentOutOfRangeException>(() => time.Create(60));
    }

    [TestCase(LinuxFrequency)]
    [TestCase(WindowsFrequency)]
    public void LatenessIsConvertedToMilliseconds(long frequency)
    {
        var scheduler = new FakeTime(frequency).Create(60);
        Assert.That(scheduler.ToMilliseconds(frequency * 3 / 2), Is.EqualTo(1500).Within(1e-9));
    }

    [Test]
    public void CreateUsesTheStopwatch()
    {
        var scheduler = TickScheduler.Create(60);
        Assert.That(scheduler.Frequency, Is.EqualTo(System.Diagnostics.Stopwatch.Frequency));
        Assert.That(scheduler.CoarseSleep, Is.EqualTo(OperatingSystem.IsWindows()));
        Assert.That(scheduler.NextTick, Is.LessThanOrEqualTo(System.Diagnostics.Stopwatch.GetTimestamp()));
    }
}
