using AssettoServer.Server;

namespace AssettoServer.Tests;

public class ConnectionGhostServiceTests
{
    [TestCase(0L)]
    [TestCase(1L)]
    [TestCase(-5_000L)]
    [TestCase(3_600_000L)]
    public void TheFirstUpdateEvaluates(long now)
    {
        long last = ConnectionGhostService.NeverEvaluated;

        Assert.That(ConnectionGhostService.IsEvaluationDue(now, ref last), Is.True);
        Assert.That(last, Is.EqualTo(now));
    }

    [Test]
    public void EvaluatesEveryIntervalAndNotInBetween()
    {
        long last = ConnectionGhostService.NeverEvaluated;
        var evaluated = new List<long>();

        for (long now = 0; now <= 1000; now += 20)
            if (ConnectionGhostService.IsEvaluationDue(now, ref last))
                evaluated.Add(now);

        Assert.That(evaluated, Is.EqualTo(new long[] { 0, 100, 200, 300, 400, 500, 600, 700, 800, 900, 1000 }));
    }

    [Test]
    public void ARefusedCheckKeepsTheLastEvaluation()
    {
        long last = 1000;

        Assert.That(ConnectionGhostService.IsEvaluationDue(1000 + ConnectionGhostService.EvaluationIntervalMs - 1, ref last), Is.False);
        Assert.That(last, Is.EqualTo(1000));
        Assert.That(ConnectionGhostService.IsEvaluationDue(1000 + ConnectionGhostService.EvaluationIntervalMs, ref last), Is.True);
    }

    [Test]
    public void TheStartValueCannotOverflow()
    {
        // The bug this guards against: long.MinValue as start value made now - last overflow and the evaluation never ran.
        Assert.That(0L - ConnectionGhostService.NeverEvaluated, Is.GreaterThan(ConnectionGhostService.EvaluationIntervalMs));
    }

    [Test]
    public void ATeleportedCarIsForgottenInItsOwnDeltasAndInThoseOfTheOthers()
    {
        float[] deltas = [0, 1, 2, 3, 4, 5, 6, 7, 8];

        ConnectionGhostService.ClearTrackDeltas(deltas, 1, 3);

        Assert.That(deltas, Is.EqualTo(new[] { 0, float.NaN, 2, float.NaN, float.NaN, float.NaN, 6, float.NaN, 8 }));
    }
}
