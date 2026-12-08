using AssettoServer.Server;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

public class ServerModeTests
{
    [Test]
    public void DefaultModeIsRace()
    {
        Assert.That(new ACExtraConfiguration().Mode, Is.EqualTo(ServerMode.Race));
    }

    [Test]
    public void DefaultConfigurationSendsEveryCarAtTheFullRate()
    {
        var extra = new ACExtraConfiguration();
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(extra.Mode, extra.NetworkBubbleDistance);

        Assert.That(NetworkBubble.IsReducedRate(false, 5000f * 5000f, networkDistanceSquared), Is.False);
    }

    [TestCase(0f)]
    [TestCase(1f)]
    [TestCase(500f)]
    [TestCase(10_000f)]
    public void RaceModeHasNoNetworkBubble(float bubbleDistance)
    {
        Assert.That(NetworkBubble.GetDistanceSquared(ServerMode.Race, bubbleDistance), Is.EqualTo(float.PositiveInfinity));
    }

    [TestCase(0f)]
    [TestCase(1f)]
    [TestCase(499f)]
    [TestCase(501f)]
    [TestCase(25_000f)]
    [TestCase(float.MaxValue)]
    public void RaceModeSendsCarsOnTrackAtTheFullRateAtAnyDistance(float distance)
    {
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(ServerMode.Race, 500);
        Assert.That(NetworkBubble.IsReducedRate(false, distance * distance, networkDistanceSquared), Is.False);
    }

    [Test]
    public void RaceModeSendsCarsAtTheFullRateEvenWhenTheDistanceIsInfinite()
    {
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(ServerMode.Race, 500);
        Assert.That(NetworkBubble.IsReducedRate(false, float.PositiveInfinity, networkDistanceSquared), Is.False);
    }

    [TestCase(ServerMode.Race)]
    [TestCase(ServerMode.Freeroam)]
    public void SpectatingCarsAreAlwaysSentAtTheReducedRate(ServerMode mode)
    {
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(mode, 500);

        Assert.That(NetworkBubble.IsReducedRate(true, 0, networkDistanceSquared), Is.True);
        Assert.That(NetworkBubble.IsReducedRate(true, 100f * 100f, networkDistanceSquared), Is.True);
        Assert.That(NetworkBubble.IsReducedRate(true, 5000f * 5000f, networkDistanceSquared), Is.True);
    }

    [TestCase(500f, 250_000f)]
    [TestCase(100f, 10_000f)]
    [TestCase(0f, 0f)]
    public void FreeroamModeUsesTheConfiguredBubble(float bubbleDistance, float expected)
    {
        Assert.That(NetworkBubble.GetDistanceSquared(ServerMode.Freeroam, bubbleDistance), Is.EqualTo(expected));
    }

    [TestCase(0f, false)]
    [TestCase(250f, false)]
    [TestCase(500f, false)]
    [TestCase(500.1f, true)]
    [TestCase(2000f, true)]
    public void FreeroamModeReducesTheRateOnlyOutsideTheBubble(float distance, bool reduced)
    {
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(ServerMode.Freeroam, 500);
        Assert.That(NetworkBubble.IsReducedRate(false, distance * distance, networkDistanceSquared), Is.EqualTo(reduced));
    }

    [Test]
    public void FreeroamModeWithZeroBubbleReducesEveryCarThatIsNotAtTheSamePosition()
    {
        float networkDistanceSquared = NetworkBubble.GetDistanceSquared(ServerMode.Freeroam, 0);

        Assert.That(NetworkBubble.IsReducedRate(false, 0, networkDistanceSquared), Is.False);
        Assert.That(NetworkBubble.IsReducedRate(false, 0.01f, networkDistanceSquared), Is.True);
    }

    [Test]
    public void UndefinedModeFallsBackToTheFullRate()
    {
        Assert.That(NetworkBubble.GetDistanceSquared((ServerMode)42, 500), Is.EqualTo(float.PositiveInfinity));
    }

    [TestCase(4, 250)]
    [TestCase(1, 1000)]
    [TestCase(3, 333)]
    [TestCase(60, 16)]
    [TestCase(1000, 1)]
    [TestCase(2000, 0)]
    public void OutsideUpdateIntervalFollowsTheConfiguredRate(int hz, int expectedMs)
    {
        Assert.That(NetworkBubble.GetOutsideUpdateIntervalMs(hz), Is.EqualTo(expectedMs));
    }

    [Test]
    public void ZeroOutsideRateWouldDivideByZeroAndMustBeRejectedByValidation()
    {
        Assert.Throws<DivideByZeroException>(() => NetworkBubble.GetOutsideUpdateIntervalMs(0));
    }
}
