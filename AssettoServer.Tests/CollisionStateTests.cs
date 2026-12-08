using AssettoServer.Server;

namespace AssettoServer.Tests;

public class CollisionStateTests
{
    [Test]
    public void CollisionsAreOnByDefault()
    {
        var state = new CollisionState();

        Assert.That(state.Enabled, Is.True);
        Assert.That(state.Reasons, Is.EqualTo(CollisionDisableReason.None));
    }

    [Test]
    public void ManualReasonSwitchesCollisionsOffAndOn()
    {
        var state = new CollisionState();

        Assert.That(state.Set(CollisionDisableReason.Manual, true), Is.True);
        Assert.That(state.Enabled, Is.False);
        Assert.That(state.Set(CollisionDisableReason.Manual, false), Is.True);
        Assert.That(state.Enabled, Is.True);
    }

    [Test]
    public void SettingTheSameReasonTwiceIsNoChange()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.ConnectionGhost, true);

        Assert.That(state.Set(CollisionDisableReason.ConnectionGhost, true), Is.False);
        Assert.That(state.Enabled, Is.False);
    }

    [Test]
    public void ClearingAReasonThatIsNotSetIsNoChange()
    {
        var state = new CollisionState();

        Assert.That(state.Set(CollisionDisableReason.CarReset, false), Is.False);
        Assert.That(state.Enabled, Is.True);
    }

    [Test]
    public void EndingCarResetDoesNotEndGhost()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.CarReset, true);

        Assert.That(state.Set(CollisionDisableReason.ConnectionGhost, true), Is.False);
        Assert.That(state.Set(CollisionDisableReason.CarReset, false), Is.False);
        Assert.That(state.Enabled, Is.False);
        Assert.That(state.Reasons, Is.EqualTo(CollisionDisableReason.ConnectionGhost));

        Assert.That(state.Set(CollisionDisableReason.ConnectionGhost, false), Is.True);
        Assert.That(state.Enabled, Is.True);
    }

    [Test]
    public void EndingGhostDoesNotEndCarReset()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.ConnectionGhost, true);
        state.Set(CollisionDisableReason.CarReset, true);

        Assert.That(state.Set(CollisionDisableReason.ConnectionGhost, false), Is.False);
        Assert.That(state.Reasons, Is.EqualTo(CollisionDisableReason.CarReset));
    }

    [Test]
    public void PluginDisabledCollisionsStayOffAfterGhostEnds()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.Manual, true);
        state.Set(CollisionDisableReason.ConnectionGhost, true);
        state.Set(CollisionDisableReason.ConnectionGhost, false);

        Assert.That(state.Enabled, Is.False);
        Assert.That(state.Reasons, Is.EqualTo(CollisionDisableReason.Manual));
    }

    [Test]
    public void ManualEnableDoesNotEndGhost()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.ConnectionGhost, true);

        Assert.That(state.Set(CollisionDisableReason.Manual, false), Is.False);
        Assert.That(state.Enabled, Is.False);
    }

    [Test]
    public void OnlyEffectiveChangesAreReported()
    {
        var state = new CollisionState();
        (CollisionDisableReason Reason, bool Disabled)[] steps =
        [
            (CollisionDisableReason.Manual, true),
            (CollisionDisableReason.CarReset, true),
            (CollisionDisableReason.ConnectionGhost, true),
            (CollisionDisableReason.Manual, false),
            (CollisionDisableReason.CarReset, false),
            (CollisionDisableReason.ConnectionGhost, false),
            (CollisionDisableReason.ConnectionGhost, false),
            (CollisionDisableReason.CarReset, true),
            (CollisionDisableReason.CarReset, false)
        ];

        var changes = steps.Select(step => state.Set(step.Reason, step.Disabled)).ToArray();

        Assert.That(changes, Is.EqualTo(new[] { true, false, false, false, false, true, false, true, true }));
    }
}
