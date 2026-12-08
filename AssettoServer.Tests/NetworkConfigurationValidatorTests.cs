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
}
