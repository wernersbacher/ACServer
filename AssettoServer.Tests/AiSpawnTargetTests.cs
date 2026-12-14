using AssettoServer.Server.Ai;

namespace AssettoServer.Tests;

public class AiSpawnTargetTests
{
    private const float AfkTimeout = 10_000;
    private const long AfkTimeoutMs = 10_000;

    private static (bool Result, int Lookups) Check(bool hasSentFirstUpdate, long sinceActive, bool anyDirection, bool rightWay)
    {
        int lookups = 0;
        bool result = AiBehavior.IsSpawnTarget(hasSentFirstUpdate, sinceActive, AfkTimeout, anyDirection, () =>
        {
            lookups++;
            return rightWay;
        });
        return (result, lookups);
    }

    [Test]
    public void EmptySlotNeedsNoSplineLookup()
    {
        Assert.That(Check(hasSentFirstUpdate: false, sinceActive: 0, anyDirection: false, rightWay: true), Is.EqualTo((false, 0)));
    }

    [Test]
    public void AfkPlayerNeedsNoSplineLookup()
    {
        Assert.That(Check(hasSentFirstUpdate: true, sinceActive: AfkTimeoutMs, anyDirection: false, rightWay: true), Is.EqualTo((false, 0)));
    }

    [Test]
    public void ActivePlayerIsCheckedForDirection()
    {
        Assert.That(Check(hasSentFirstUpdate: true, sinceActive: 0, anyDirection: false, rightWay: true), Is.EqualTo((true, 1)));
        Assert.That(Check(hasSentFirstUpdate: true, sinceActive: 0, anyDirection: false, rightWay: false), Is.EqualTo((false, 1)));
    }

    [Test]
    public void TrafficInBothDirectionsSkipsTheDirectionCheck()
    {
        Assert.That(Check(hasSentFirstUpdate: true, sinceActive: 0, anyDirection: true, rightWay: false), Is.EqualTo((true, 0)));
    }
}
