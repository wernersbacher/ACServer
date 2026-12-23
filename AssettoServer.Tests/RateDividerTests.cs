using AssettoServer.Server;

namespace AssettoServer.Tests;

public class RateDividerTests
{
    [TestCase(120, 30)]
    [TestCase(120, 18)]
    [TestCase(120, 60)]
    [TestCase(60, 18)]
    [TestCase(120, 1)]
    [TestCase(30, 30)]
    public void EveryItemIsDueAtItsRateAndEvenlySpread(int tickRateHz, int rateHz)
    {
        var divider = new RateDivider(tickRateHz, rateHz);
        var due = Enumerable.Range(0, 255).Select(_ => new List<int>()).ToArray();
        for (int tick = 0; tick < tickRateHz * 10; tick++)
        {
            divider.NextTick();
            for (int item = 0; item < due.Length; item++)
            {
                if (divider.IsDue(item)) due[item].Add(tick);
            }
        }

        Assert.That(due[0][0], Is.Zero);
        foreach (var ticks in due)
        {
            Assert.That(ticks, Has.Count.EqualTo(rateHz * 10));
            Assert.That(ticks.Zip(ticks.Skip(1), (a, b) => b - a),
                Is.All.InRange(tickRateHz / rateHz, (tickRateHz + rateHz - 1) / rateHz));
        }
    }

    [TestCase(120, 30, 40, 10, 10)]
    [TestCase(120, 30, 10, 2, 3)]
    [TestCase(120, 18, 40, 6, 6)]
    [TestCase(60, 30, 41, 20, 21)]
    [TestCase(30, 30, 40, 40, 40)]
    public void TheItemsAreSharedOutEvenlyBetweenTheTicks(int tickRateHz, int rateHz, int items, int min, int max)
    {
        var divider = new RateDivider(tickRateHz, rateHz);
        for (int tick = 0; tick < tickRateHz * 2; tick++)
        {
            divider.NextTick();
            Assert.That(Enumerable.Range(0, items).Count(divider.IsDue), Is.InRange(min, max), $"tick {tick}");
        }
    }

    [TestCase(18, 30)]
    [TestCase(30, 30)]
    public void WorkAtOrAboveTheTickRateIsDueOnEveryTick(int tickRateHz, int rateHz)
    {
        var divider = new RateDivider(tickRateHz, rateHz);
        for (int tick = 0; tick < 100; tick++)
        {
            divider.NextTick();
            Assert.That(Enumerable.Range(0, 40).Select(divider.IsDue), Is.All.True);
        }
    }

    [TestCase(0, 30)]
    [TestCase(30, 0)]
    public void InvalidRatesAreRejected(int tickRateHz, int rateHz)
        => Assert.Throws<ArgumentOutOfRangeException>(() => _ = new RateDivider(tickRateHz, rateHz));
}
