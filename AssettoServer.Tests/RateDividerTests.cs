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
    public void WorkIsDueAtItsRateAndEvenlySpread(int tickRateHz, int rateHz)
    {
        var divider = new RateDivider(tickRateHz, rateHz);
        var due = new List<int>();
        for (int tick = 0; tick < tickRateHz * 10; tick++)
        {
            if (divider.Next()) due.Add(tick);
        }

        Assert.That(due, Has.Count.EqualTo(rateHz * 10));
        Assert.That(due[0], Is.Zero);
        Assert.That(due.Zip(due.Skip(1), (a, b) => b - a),
            Is.All.InRange(tickRateHz / rateHz, (tickRateHz + rateHz - 1) / rateHz));
    }

    [TestCase(18, 30)]
    [TestCase(30, 30)]
    public void WorkAtOrAboveTheTickRateIsDueOnEveryTick(int tickRateHz, int rateHz)
    {
        var divider = new RateDivider(tickRateHz, rateHz);
        Assert.That(Enumerable.Range(0, 100).Select(_ => divider.Next()), Is.All.True);
    }

    [TestCase(0, 30)]
    [TestCase(30, 0)]
    public void InvalidRatesAreRejected(int tickRateHz, int rateHz)
        => Assert.Throws<ArgumentOutOfRangeException>(() => _ = new RateDivider(tickRateHz, rateHz));
}
