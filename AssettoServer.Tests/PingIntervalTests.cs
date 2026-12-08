using AssettoServer.Server;

namespace AssettoServer.Tests;

public class PingIntervalTests
{
    private const long Start = 100_000;

    [Test]
    public void UsesNormalIntervalWithoutSession()
    {
        Assert.That(PingSchedule.GetIntervalMs(Start, null, 1000, 200), Is.EqualTo(1000));
    }

    [TestCase(0)]
    [TestCase(Start - 60_000)]
    [TestCase(Start - PingSchedule.SessionStartWindowBeforeMs - 1)]
    [TestCase(Start + PingSchedule.SessionStartWindowAfterMs + 1)]
    [TestCase(Start + 600_000)]
    public void UsesNormalIntervalOutsideSessionStartWindow(long now)
    {
        Assert.That(PingSchedule.GetIntervalMs(now, Start, 1000, 200), Is.EqualTo(1000));
    }

    [TestCase(Start - PingSchedule.SessionStartWindowBeforeMs)]
    [TestCase(Start - 1)]
    [TestCase(Start)]
    [TestCase(Start + 1)]
    [TestCase(Start + PingSchedule.SessionStartWindowAfterMs)]
    public void UsesSessionStartIntervalAroundSessionStart(long now)
    {
        Assert.That(PingSchedule.GetIntervalMs(now, Start, 1000, 200), Is.EqualTo(200));
    }

    [Test]
    public void SessionStartWindowWorksForSessionStartingAtServerStart()
    {
        Assert.That(PingSchedule.GetIntervalMs(0, 0, 1000, 200), Is.EqualTo(200));
        Assert.That(PingSchedule.GetIntervalMs(PingSchedule.SessionStartWindowAfterMs + 1, 0, 1000, 200), Is.EqualTo(1000));
    }

    [Test]
    public void SessionStartIntervalNeverSlowsDownPinging()
    {
        Assert.That(PingSchedule.GetIntervalMs(Start, Start, 500, 2000), Is.EqualTo(500));
    }

    [TestCase(0)]
    [TestCase(-100)]
    public void NonPositiveSessionStartIntervalDisablesFastPinging(int sessionStartInterval)
    {
        Assert.That(PingSchedule.GetIntervalMs(Start, Start, 1000, sessionStartInterval), Is.EqualTo(1000));
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(10)]
    public void PingIntervalIsClampedToMinimum(int interval)
    {
        Assert.That(PingSchedule.GetIntervalMs(0, null, interval, 200), Is.EqualTo(PingSchedule.MinIntervalMs));
    }

    [TestCase(1)]
    [TestCase(10)]
    [TestCase(PingSchedule.MinIntervalMs - 1)]
    public void SessionStartIntervalIsClampedToMinimum(int interval)
    {
        Assert.That(PingSchedule.GetIntervalMs(Start, Start, 1000, interval), Is.EqualTo(PingSchedule.MinIntervalMs));
    }

    [Test]
    public void IsPingDueAfterInterval()
    {
        Assert.That(PingSchedule.IsPingDue(1_999, 1_000, 1000), Is.False);
        Assert.That(PingSchedule.IsPingDue(2_000, 1_000, 1000), Is.True);
        Assert.That(PingSchedule.IsPingDue(5_000, 1_000, 1000), Is.True);
    }

    [Test]
    public void FirstPingIsDueImmediatelyAfterReset()
    {
        Assert.That(PingSchedule.IsPingDue(1_000, 0, 1000), Is.True);
    }

    [Test]
    public void PingIntervalSwitchesWhenEnteringStartWindow()
    {
        long lastPing = Start - PingSchedule.SessionStartWindowBeforeMs - 500;
        long now = Start - PingSchedule.SessionStartWindowBeforeMs + 100;
        int interval = PingSchedule.GetIntervalMs(now, Start, 1000, 200);

        Assert.That(PingSchedule.IsPingDue(now, lastPing, interval), Is.True);
    }

    [Test]
    public void SimulatedLoopSendsMorePingsAroundSessionStart()
    {
        const int tickMs = 50;
        int pingsBefore = 0, pingsAround = 0;
        long lastPing = 0;
        for (long now = 0; now <= Start + 30_000; now += tickMs)
        {
            int interval = PingSchedule.GetIntervalMs(now, Start, 1000, 200);
            if (!PingSchedule.IsPingDue(now, lastPing, interval)) continue;
            lastPing = now;
            if (now >= Start - PingSchedule.SessionStartWindowBeforeMs && now <= Start + PingSchedule.SessionStartWindowAfterMs)
                pingsAround++;
            else if (now >= Start - 2 * PingSchedule.SessionStartWindowBeforeMs - PingSchedule.SessionStartWindowAfterMs
                     && now < Start - PingSchedule.SessionStartWindowBeforeMs)
                pingsBefore++;
        }

        int windowMs = PingSchedule.SessionStartWindowBeforeMs + PingSchedule.SessionStartWindowAfterMs;
        Assert.That(pingsAround, Is.InRange(windowMs / 200 - 1, windowMs / 200 + 1));
        Assert.That(pingsBefore, Is.InRange(windowMs / 1000 - 1, windowMs / 1000 + 1));
    }
}
