using System;
using AssettoServer.Shared.Network.Packets;
using Serilog;

namespace AssettoServer.Network.Udp;

/// <summary>
/// Whether the UDP plugin target asked for <see cref="UdpPluginProtocol.CarUpdateBatch"/> instead of one
/// <see cref="UdpPluginProtocol.CarUpdate"/> per car (<see cref="UdpPluginProtocol.EnableCarUpdateBatch"/>). Off until
/// the plugin turns it on; kept until it changes it or the server restarts.
/// </summary>
internal sealed class CarUpdateBatchMode
{
    public const byte VersionOff = 0;
    public const byte VersionBatch = 1;

    private volatile bool _enabled;

    public bool Enabled => _enabled;

    /// <summary>Applies the payload of an <see cref="UdpPluginProtocol.EnableCarUpdateBatch"/> packet (after the type byte).</summary>
    public void Apply(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            Log.Debug("UdpPlugin: ignoring EnableCarUpdateBatch without version");
            return;
        }

        bool enabled;
        switch (payload[0])
        {
            case VersionOff:
                enabled = false;
                break;
            case VersionBatch:
                enabled = true;
                break;
            default:
                Log.Debug("UdpPlugin: ignoring EnableCarUpdateBatch with unknown version {Version}", payload[0]);
                return;
        }

        if (_enabled == enabled)
            return;

        _enabled = enabled;
        Log.Information("UdpPlugin: car updates are now sent {Mode}", enabled ? "in batches" : "one per car");
    }
}
