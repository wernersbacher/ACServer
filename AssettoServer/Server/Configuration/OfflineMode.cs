using System;
using System.Collections.Generic;

namespace AssettoServer.Server.Configuration;

/// <summary>
/// Offline mode (--offline or ASSETTOSERVER_OFFLINE=1): the server listens on loopback only and connects to nothing but
/// the Steward bridge, which is loopback itself (StewardAdjudicationBridge). See docs/offline-load-test.md.
/// </summary>
internal static class OfflineMode
{
    /// <summary>
    /// Switches offline mode on for a server that is started without command line arguments (ACPitwall). Not an option of
    /// extra_cfg.yml, so that it cannot reach a public server with a copied configuration.
    /// </summary>
    internal const string EnvironmentVariable = "ASSETTOSERVER_OFFLINE";

    /// <summary>The plugins without any connection of their own. All others are refused.</summary>
    internal static readonly IReadOnlySet<string> LocalPlugins =
        new HashSet<string> { "AutoModerationPlugin", "ReplayPlugin", "ScheduledWeatherPlugin" };

    internal static bool FromEnvironment() => Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static bool Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "0" or "false" => false,
        "1" or "true" => true,
        _ => throw new ConfigurationException($"{EnvironmentVariable} must be 1 or 0, not \"{value}\".")
    };
}
