using System.Collections.Generic;
using System.Linq;

namespace AssettoServer.Server;

public class CSPFeatureManager
{
    public Dictionary<string, CSPFeature> Features { get; } = new();
    public IEnumerable<string> RequiredFeatures => Features.Values.Where(feature => feature.Mandatory).Select(feature => feature.Name);

    public void Add(CSPFeature feature)
    {
        Features.Add(feature.Name, feature);
    }

    public bool ValidateHandshake(List<string> features) => !GetMissingRequiredFeatures(features).Any();

    public IEnumerable<string> GetMissingRequiredFeatures(List<string> features) =>
        RequiredFeatures.Where(feature => !features.Contains(feature));
}

public class CSPFeature
{
    /// <summary>
    /// Name as it appears in the client handshake and in Content Manager.
    /// </summary>
    public required string Name { get; init; }
    /// <summary>
    /// When true, disconnect clients that don't advertise support for this feature in the handshake.
    /// </summary>
    public bool Mandatory { get; init; }
}
