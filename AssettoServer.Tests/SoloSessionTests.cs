using System.Runtime.CompilerServices;
using AssettoServer.Server;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;

namespace AssettoServer.Tests;

public class SoloSessionTests
{
    private static SoloSessionPolicy Create(params SessionType[] types) =>
        SoloSessionPolicy.Create(types, CSPVersion.V0_2_8, enableClientMessages: true, out _);

    [Test]
    public void OffByDefault()
    {
        var policy = SoloSessionPolicy.Create(new ACExtraConfiguration().SoloSessions, CSPVersion.V0_2_8, enableClientMessages: true, out var warning);

        Assert.That(policy.IsEnabled, Is.False);
        Assert.That(warning, Is.Null);
        foreach (var type in Enum.GetValues<SessionType>())
            Assert.That(policy.IsSolo(type), Is.False);
    }

    [Test]
    public void OnlyTheConfiguredSessionTypesAreSolo()
    {
        var policy = Create(SessionType.Qualifying);

        Assert.That(policy.IsSolo(SessionType.Qualifying), Is.True);
        Assert.That(policy.IsSolo(SessionType.Practice), Is.False);
        Assert.That(policy.IsSolo(SessionType.Race), Is.False);
        Assert.That(policy.IsSolo(SessionType.Booking), Is.False);
    }

    [Test]
    public void SeveralSessionTypesCanBeSolo()
    {
        var policy = Create(SessionType.Practice, SessionType.Qualifying);

        Assert.That(policy.IsSolo(SessionType.Practice), Is.True);
        Assert.That(policy.IsSolo(SessionType.Qualifying), Is.True);
        Assert.That(policy.IsSolo(SessionType.Race), Is.False);
    }

    [Test]
    public void BookingIsNeverSolo()
    {
        Assert.That(Create(SessionType.Booking).IsSolo(SessionType.Booking), Is.False);
    }

    [TestCase(null)]
    [TestCase((uint)CSPVersion.V0_2_3)]
    [TestCase((uint)(CSPVersion.V0_2_8 - 1))]
    public void NeedsCsp028ForCollisions(uint? minimumCspVersion)
    {
        var policy = SoloSessionPolicy.Create([SessionType.Qualifying], minimumCspVersion, enableClientMessages: true, out var warning);

        Assert.That(policy.IsEnabled, Is.False);
        Assert.That(policy.IsSolo(SessionType.Qualifying), Is.False);
        Assert.That(warning, Does.Contain("0.2.8"));
    }

    [Test]
    public void NeedsClientMessagesForCollisions()
    {
        var policy = SoloSessionPolicy.Create([SessionType.Qualifying], CSPVersion.V0_2_8, enableClientMessages: false, out var warning);

        Assert.That(policy.IsEnabled, Is.False);
        Assert.That(policy.IsSolo(SessionType.Qualifying), Is.False);
        Assert.That(warning, Does.Contain("EnableClientMessages"));
    }

    [Test]
    public void EnabledWithCsp028AndClientMessages()
    {
        var policy = SoloSessionPolicy.Create([SessionType.Qualifying], CSPVersion.V0_2_8, enableClientMessages: true, out var warning);

        Assert.That(policy.IsEnabled, Is.True);
        Assert.That(warning, Is.Null);
    }

    [TestCase(true, false, ExpectedResult = true)]
    [TestCase(true, true, ExpectedResult = false)]
    [TestCase(false, false, ExpectedResult = false)]
    [TestCase(false, true, ExpectedResult = false)]
    public bool ASlotWithAConnectedPlayerIsNotAiDriven(bool aiControlled, bool hasClient) =>
        SoloSessionService.IsAiDriven(aiControlled, hasClient);

    [Test]
    public void AJoinerWaitingForTheChecksumIsHiddenInASoloSessionEvenWithVisibleAi()
    {
        // AiMode.Auto slot: still AI-controlled until the checksum passed, but the player is connected
        var aiDriven = SoloSessionService.IsAiDriven(aiControlled: true, hasClient: true);

        Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiDriven, hideAiCars: false, soloSession: true), Is.EqualTo(CSPCarVisibility.Invisible));
    }

    [Test]
    public void NoWarningWhenNotConfiguredAndCspIsOld()
    {
        SoloSessionPolicy.Create([], null, enableClientMessages: false, out var warning);

        Assert.That(warning, Is.Null);
    }

    [Test]
    public void APlayerAlwaysSeesTheirOwnCar()
    {
        foreach (var ai in new[] { false, true })
        foreach (var hideAi in new[] { false, true })
        foreach (var solo in new[] { false, true })
            Assert.That(SoloSessionPolicy.Visibility(ownCar: true, ai, hideAi, solo), Is.EqualTo(CSPCarVisibility.Visible));
    }

    [Test]
    public void OtherPlayersAreInvisibleOnlyInASoloSession()
    {
        foreach (var hideAi in new[] { false, true })
        {
            Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiControlled: false, hideAi, soloSession: true), Is.EqualTo(CSPCarVisibility.Invisible));
            Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiControlled: false, hideAi, soloSession: false), Is.EqualTo(CSPCarVisibility.Visible));
        }
    }

    [Test]
    public void HiddenAiCarsStayHiddenWhenASoloSessionEnds()
    {
        Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiControlled: true, hideAiCars: true, soloSession: true), Is.EqualTo(CSPCarVisibility.Invisible));
        Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiControlled: true, hideAiCars: true, soloSession: false), Is.EqualTo(CSPCarVisibility.Invisible));
    }

    [Test]
    public void ASoloSessionDoesNotHideVisibleAiCars()
    {
        Assert.That(SoloSessionPolicy.Visibility(ownCar: false, aiControlled: true, hideAiCars: false, soloSession: true), Is.EqualTo(CSPCarVisibility.Visible));
    }

    [Test]
    public void TransitionsOnlyWhenTheSoloStateChanges()
    {
        var policy = Create(SessionType.Qualifying);
        bool applied = false;
        var sessions = new[] { SessionType.Practice, SessionType.Qualifying, SessionType.Qualifying, SessionType.Race, SessionType.Race, SessionType.Qualifying };
        var transitions = sessions.Select(type => SoloSessionService.IsTransition(ref applied, policy.IsSolo(type))).ToList();

        Assert.That(transitions, Is.EqualTo(new[] { false, true, false, true, false, true }));
        Assert.That(applied, Is.True);
    }

    [Test]
    public void AFirstSoloSessionIsATransition()
    {
        bool applied = false;

        Assert.That(SoloSessionService.IsTransition(ref applied, Create(SessionType.Qualifying).IsSolo(SessionType.Qualifying)), Is.True);
        Assert.That(applied, Is.True);
    }

    [Test]
    public void TheSoloReasonKeepsCollisionsOffUntilItIsClearedAndOtherReasonsAreGone()
    {
        var state = new CollisionState();

        Assert.That(state.Set(CollisionDisableReason.SoloSession, true), Is.True);
        state.Set(CollisionDisableReason.Steward, true);
        // the driver leaves: the Steward reason is cleared, the session is still solo
        Assert.That(state.Set(CollisionDisableReason.Steward, false), Is.False);
        Assert.That(state.Enabled, Is.False);
        Assert.That(state.Set(CollisionDisableReason.SoloSession, false), Is.True);
        Assert.That(state.Enabled, Is.True);
    }

    [Test]
    public void EndingASoloSessionKeepsOtherReasons()
    {
        var state = new CollisionState();
        state.Set(CollisionDisableReason.Manual, true);
        state.Set(CollisionDisableReason.SoloSession, true);

        Assert.That(state.Set(CollisionDisableReason.SoloSession, false), Is.False);
        Assert.That(state.Reasons, Is.EqualTo(CollisionDisableReason.Manual));
    }

    private static List<string> ValidateExtra(ACExtraConfiguration extra)
    {
        var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, extra);

        return new ACServerConfigurationValidator().Validate(configuration).Errors
            .Select(e => e.PropertyName)
            .Where(p => p.StartsWith("Extra"))
            .ToList();
    }

    [Test]
    public void SoloSessionTypesAreValid()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { SoloSessions = [SessionType.Practice, SessionType.Qualifying, SessionType.Race] }), Is.Empty);
    }

    [TestCase(SessionType.Booking)]
    [TestCase((SessionType)42)]
    public void OtherSessionTypesAreRejected(SessionType type)
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { SoloSessions = [type] }), Has.Some.Contains(nameof(ACExtraConfiguration.SoloSessions)));
    }
}
