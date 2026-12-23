using System.Runtime.CompilerServices;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

public class NetworkConfigurationValidatorTests
{
    // ACServerConfiguration can only be constructed from files on disk, so the validator runs on an uninitialized
    // instance and only the errors of the extra configuration are looked at
    private static List<string> ValidateExtra(ACExtraConfiguration extra)
    {
        var configuration = (ACServerConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(ACServerConfiguration));
        typeof(ACServerConfiguration).GetProperty(nameof(ACServerConfiguration.Extra))!.SetValue(configuration, extra);

        return new ACServerConfigurationValidator().Validate(configuration).Errors
            .Select(e => e.PropertyName)
            .Where(p => p.StartsWith("Extra"))
            .ToList();
    }

    private static List<string> ValidateNetwork(NetworkConfiguration network) => ValidateExtra(new ACExtraConfiguration { Network = network });

    [Test]
    public void ValidationWorksWithTheServersDisplayNameResolver()
    {
        // The server installs its own resolver at startup; it must cope with rules on the whole object (no member)
        var previous = FluentValidation.ValidatorOptions.Global.DisplayNameResolver;
        FluentValidation.ValidatorOptions.Global.DisplayNameResolver = Program.ResolveDisplayName;
        try
        {
            Assert.That(ValidateExtra(new ACExtraConfiguration()), Is.Empty);
        }
        finally
        {
            FluentValidation.ValidatorOptions.Global.DisplayNameResolver = previous;
        }
    }

    [Test]
    public void DefaultConfigurationIsValid()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration()), Is.Empty);
    }

    [Test]
    public void FreeroamModeIsValid()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { Mode = ServerMode.Freeroam }), Is.Empty);
    }

    [Test]
    public void UndefinedModeIsRejected()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { Mode = (ServerMode)42 }), Has.Some.EndsWith("Mode"));
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(int.MinValue)]
    public void NonPositiveOutsideNetworkBubbleRefreshRateIsRejected(int hz)
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { OutsideNetworkBubbleRefreshRateHz = hz }),
            Has.Some.EndsWith(nameof(ACExtraConfiguration.OutsideNetworkBubbleRefreshRateHz)));
    }

    [TestCase(1)]
    [TestCase(4)]
    [TestCase(60)]
    public void PositiveOutsideNetworkBubbleRefreshRateIsAccepted(int hz)
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { OutsideNetworkBubbleRefreshRateHz = hz }), Is.Empty);
    }

    [Test]
    public void NegativeNetworkBubbleDistanceIsRejected()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { NetworkBubbleDistance = -1 }),
            Has.Some.EndsWith(nameof(ACExtraConfiguration.NetworkBubbleDistance)));
    }

    [TestCase(0f)]
    [TestCase(500f)]
    public void NonNegativeNetworkBubbleDistanceIsAccepted(float distance)
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { NetworkBubbleDistance = distance }), Is.Empty);
    }

    [Test]
    public void MissingNetworkSectionIsRejected()
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { Network = null! }), Has.Some.EndsWith("Network"));
    }

    [TestCase(null)]
    [TestCase(1)]
    [TestCase(18)]
    [TestCase(60)]
    [TestCase(120)]
    public void ValidServerTickRateIsAccepted(int? hz)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { ServerTickRateHz = hz }), Is.Empty);
    }

    [TestCase(0)]
    [TestCase(-5)]
    [TestCase(121)]
    [TestCase(1000)]
    public void InvalidServerTickRateIsRejected(int hz)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { ServerTickRateHz = hz }),
            Has.Some.EndsWith(nameof(NetworkConfiguration.ServerTickRateHz)));
    }

    [TestCase(1, true)]
    [TestCase(30, true)]
    [TestCase(120, true)]
    [TestCase(0, false)]
    [TestCase(121, false)]
    public void AiUpdateRateIsValidated(int hz, bool valid)
    {
        Assert.That(ValidateExtra(new ACExtraConfiguration { AiParams = new AiParams { UpdateRateHz = hz } }),
            valid ? Is.Empty : Has.Some.EndsWith(nameof(AiParams.UpdateRateHz)));
    }

    [Test]
    public void AiTrafficRunsAt30HzByDefault() => Assert.That(new AiParams().UpdateRateHz, Is.EqualTo(30));

    [TestCase(99)]
    [TestCase(5001)]
    public void InvalidPingIntervalIsRejected(int ms)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { PingIntervalMs = ms }),
            Has.Some.EndsWith(nameof(NetworkConfiguration.PingIntervalMs)));
    }

    [TestCase(49)]
    [TestCase(5001)]
    public void InvalidSessionStartPingIntervalIsRejected(int ms)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { SessionStartPingIntervalMs = ms }),
            Has.Some.EndsWith(nameof(NetworkConfiguration.SessionStartPingIntervalMs)));
    }

    [TestCase(0)]
    [TestCase(129)]
    public void InvalidClockSyncWindowSizeIsRejected(int size)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { ClockSyncWindowSize = size }),
            Has.Some.EndsWith(nameof(NetworkConfiguration.ClockSyncWindowSize)));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void NonPositiveClockSyncMaxSlewIsRejected(int ms)
    {
        Assert.That(ValidateNetwork(new NetworkConfiguration { ClockSyncMaxSlewMs = ms }),
            Has.Some.EndsWith(nameof(NetworkConfiguration.ClockSyncMaxSlewMs)));
    }

    [Test]
    public void InvalidConnectionGhostingIsRejected()
    {
        var errors = ValidateNetwork(new NetworkConfiguration
        {
            ConnectionGhosting = new ConnectionGhostingConfiguration { UpdateTimeoutMs = 199, MaxPingMs = -1 }
        });

        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.UpdateTimeoutMs)));
        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.MaxPingMs)));
    }

    [TestCase(-0.1f)]
    [TestCase(5.1f)]
    public void ReenableClearanceSecondsOutOfRangeIsRejected(float seconds)
    {
        var errors = ValidateNetwork(new NetworkConfiguration
        {
            ConnectionGhosting = new ConnectionGhostingConfiguration { ReenableClearanceSeconds = seconds }
        });

        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.ReenableClearanceSeconds)));
    }

    [TestCase(0f)]
    [TestCase(0.5f)]
    [TestCase(5f)]
    public void ReenableClearanceSecondsInRangeIsAccepted(float seconds)
    {
        var errors = ValidateNetwork(new NetworkConfiguration
        {
            ConnectionGhosting = new ConnectionGhostingConfiguration { ReenableClearanceSeconds = seconds }
        });

        Assert.That(errors, Is.Empty);
    }

    private static List<string> ValidateGhosting(ConnectionGhostingConfiguration ghosting)
        => ValidateNetwork(new NetworkConfiguration { ConnectionGhosting = ghosting });

    [Test]
    public void DefaultConnectionGhostingIsValid()
    {
        var ghosting = new ConnectionGhostingConfiguration();

        Assert.That(ghosting.MaxPacketLossPercent, Is.EqualTo(20f));
        Assert.That(ghosting.MinUpdateRatePercent, Is.EqualTo(50f));
        Assert.That(ghosting.PacketLossWindowMs, Is.EqualTo(2_000));
        Assert.That(ghosting.PacketLossGraceMs, Is.EqualTo(2_000));
        Assert.That(ValidateGhosting(ghosting), Is.Empty);
    }

    [TestCase(0f)]
    [TestCase(0.5f)]
    [TestCase(20f)]
    [TestCase(100f)]
    public void MaxPacketLossPercentInRangeIsAccepted(float percent)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { MaxPacketLossPercent = percent }), Is.Empty);
    }

    [TestCase(-0.1f)]
    [TestCase(-20f)]
    [TestCase(100.1f)]
    [TestCase(1000f)]
    public void MaxPacketLossPercentOutOfRangeIsRejected(float percent)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { MaxPacketLossPercent = percent }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.MaxPacketLossPercent)));
    }

    [TestCase(0f)]
    [TestCase(50f)]
    [TestCase(99.9f)]
    [TestCase(100f)]
    public void MinUpdateRatePercentInRangeIsAccepted(float percent)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { MinUpdateRatePercent = percent }), Is.Empty);
    }

    [TestCase(-0.1f)]
    [TestCase(-50f)]
    [TestCase(100.1f)]
    [TestCase(150f)]
    public void MinUpdateRatePercentOutOfRangeIsRejected(float percent)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { MinUpdateRatePercent = percent }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.MinUpdateRatePercent)));
    }

    [TestCase(500)]
    [TestCase(2_000)]
    [TestCase(10_000)]
    public void PacketLossWindowInRangeIsAccepted(int ms)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossWindowMs = ms, PacketLossGraceMs = ms }), Is.Empty);
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(499)]
    [TestCase(10_001)]
    [TestCase(int.MaxValue)]
    public void PacketLossWindowOutOfRangeIsRejected(int ms)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossWindowMs = ms }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossWindowMs)));
    }

    [TestCase(2_000)]
    [TestCase(60_000)]
    public void PacketLossGraceOfAtLeastTheWindowIsAccepted(int ms)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossGraceMs = ms }), Is.Empty);
    }

    [TestCase(0)]
    [TestCase(1_000)]
    [TestCase(1_999)]
    public void PacketLossGraceShorterThanTheWindowIsRejected(int ms)
    {
        // A single short dropout would make a ghost
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossGraceMs = ms }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossGraceMs)));
    }

    [TestCase(500, 500)]
    [TestCase(5_000, 5_000)]
    [TestCase(1_000, 3_000)]
    public void PacketLossGraceIsCheckedAgainstTheConfiguredWindow(int windowMs, int graceMs)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossWindowMs = windowMs, PacketLossGraceMs = graceMs }),
            Is.Empty);
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossWindowMs = windowMs, PacketLossGraceMs = windowMs - 1 }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossGraceMs)));
    }

    [TestCase(-1)]
    [TestCase(int.MinValue)]
    public void NegativePacketLossGraceIsRejected(int ms)
    {
        Assert.That(ValidateGhosting(new ConnectionGhostingConfiguration { PacketLossGraceMs = ms }),
            Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossGraceMs)));
    }

    [Test]
    public void AllInvalidPacketLossOptionsAreReportedTogether()
    {
        var errors = ValidateGhosting(new ConnectionGhostingConfiguration
        {
            MaxPacketLossPercent = 101,
            MinUpdateRatePercent = -1,
            PacketLossWindowMs = 100,
            PacketLossGraceMs = -5
        });

        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.MaxPacketLossPercent)));
        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.MinUpdateRatePercent)));
        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossWindowMs)));
        Assert.That(errors, Has.Some.EndsWith(nameof(ConnectionGhostingConfiguration.PacketLossGraceMs)));
    }
}
