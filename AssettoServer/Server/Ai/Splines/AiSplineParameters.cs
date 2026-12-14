using System.IO;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Server.Ai.Splines;

/// <summary>
/// What the conversion of the AI spline files into the cached spline depends on besides the files themselves.
/// <see cref="Track"/> is the track folder name the spline's config.yml is checked against.
/// </summary>
public sealed record AiSplineParameters(float LaneWidthMeters, bool TwoWayTraffic, bool SmoothCamber, string Track)
{
    public static AiSplineParameters FromConfiguration(ACServerConfiguration configuration) => new(
        configuration.Extra.AiParams.LaneWidthMeters,
        configuration.Extra.AiParams.TwoWayTraffic,
        configuration.Extra.AiParams.SmoothCamber,
        Path.GetFileName(configuration.Server.Track));

    /// <summary>The defaults of <see cref="AiParams"/> for the values not given</summary>
    public static AiSplineParameters ForTrack(string track, float? laneWidthMeters = null, bool twoWayTraffic = false)
    {
        var defaults = new AiParams();
        return new AiSplineParameters(
            laneWidthMeters ?? defaults.LaneWidthMeters,
            twoWayTraffic,
            defaults.SmoothCamber,
            Path.GetFileName(track));
    }
}
