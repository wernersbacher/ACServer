using System.Numerics;

namespace AssettoServer.LoadTest;

/// <summary>
/// The track of a scenario: the AI line, the grid behind the finish line and a pit lane beside the end of the lap. The server
/// knows no pit lane either, and the real one is only in the 3D model of the track. Distances are metres from the finish line
/// and go on counting over the laps.
/// </summary>
internal sealed class DrivingLine(TrackLap lap, int slots)
{
    // Shares of the lap, counted back from the finish line
    private const double PitEntry = 0.12;
    private const double PitRamp = 0.02;
    /// <summary>No pit box is farther back than this share of the lap.</summary>
    public const double LastPitBox = 0.09;
    private const float PitOffset = 12;
    // The server disconnects a car above 500 m/s
    public const float MaxSpeedMs = 490;

    private readonly double _spacing = Math.Min(8, (LastPitBox - PitRamp) * lap.Length / Math.Max(1, slots));

    public double Length => lap.Length;
    public double GridSlot(int position) => -_spacing * (position + 1);
    public double PitBox(int slot) => -PitRamp * Length - _spacing * (slot + 1);
    public double PitEntryDistance => -PitEntry * Length;

    /// <summary>The finish line at the end of a lap that starts here: the first one at least half a lap away.</summary>
    public double LapEnd(double start) => Math.Ceiling((start + Length / 2) / Length - 1e-9) * Length;

    /// <param name="leavesPits">The car comes from its pit box: beside the line up to the next finish line.</param>
    /// <param name="pitsAt">The finish line before which the car goes through the pit lane, null for none.</param>
    public CarPose Pose(double distance, double speedMs, bool leavesPits, double? pitsAt)
    {
        double offset = 0;
        if (leavesPits && distance < 0)
            offset = Math.Min(1, -distance / (PitRamp * Length));
        else if (pitsAt is { } line)
            offset = Math.Clamp(Math.Min(distance - line - PitEntryDistance, line - distance) / (PitRamp * Length), 0, 1);

        float speed = (float)Math.Clamp(speedMs, -MaxSpeedMs, MaxSpeedMs);
        var sample = lap.Sample(distance);
        sample = sample with
        {
            Position = sample.Position + Vector3.Normalize(Vector3.Cross(sample.Tangent, Vector3.UnitY)) * (float)offset * PitOffset,
            SpeedMs = MathF.Abs(speed),
            Gas = speed > 0 ? 1 : 0,
            Brake = 0
        };
        return new CarPose(sample, lap.Sample(distance + 5), speed);
    }
}
