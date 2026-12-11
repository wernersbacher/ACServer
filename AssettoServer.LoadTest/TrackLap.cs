using System.Numerics;
using FastLaneUtils;

namespace AssettoServer.LoadTest;

internal readonly record struct LapSample(Vector3 Position, Vector3 Tangent, float SpeedMs, float Gas, float Brake, float Camber,
    float Normalized);

/// <summary>A path that a simulated driver follows by advancing a distance along it.</summary>
internal interface IDrivePath
{
    LapSample Sample(double distance);
}

internal sealed class TrackLap : IDrivePath
{
    private readonly Vector3[] _positions;
    private readonly float[] _distances;
    private readonly float[] _speedMs;
    private readonly float[] _gas;
    private readonly float[] _brake;
    private readonly float[] _camber;

    public float Length { get; }

    private TrackLap(Vector3[] positions, float[] distances, float[] speedMs, float[] gas, float[] brake, float[] camber)
    {
        _positions = positions;
        _distances = distances;
        _speedMs = speedMs;
        _gas = gas;
        _brake = brake;
        _camber = camber;
        Length = distances[^1] + Vector3.Distance(positions[^1], positions[0]);
    }

    public static TrackLap Load(string contentRoot, string trackName, string trackConfig)
    {
        string trackId = trackName.StartsWith("csp/", StringComparison.Ordinal)
            ? trackName[(trackName.LastIndexOf('/') + 1)..]
            : trackName;
        string trackPath = Path.Join(contentRoot, "content/tracks", trackId);
        string[] candidates = string.IsNullOrEmpty(trackConfig)
            ? [Path.Join(trackPath, "ai/fast_lane.ai")]
            : [Path.Join(trackPath, trackConfig, "ai/fast_lane.ai"), Path.Join(trackPath, "ai/fast_lane.ai")];

        string? path = candidates.FirstOrDefault(File.Exists);
        if (path == null)
            throw new IOException($"No ai/fast_lane.ai found for {trackId} in {contentRoot}. Run without --drive or add the track's AI line.");

        FastLane lane;
        try
        {
            lane = FastLane.FromFile(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            throw new IOException($"Could not read the AI line {path}: {ex.Message}");
        }

        if (lane.Points.Count < 2)
            throw new IOException($"The AI line {path} contains fewer than two points.");

        int count = lane.Points.Count;
        var positions = new Vector3[count];
        var distances = new float[count];
        var speedMs = new float[count];
        var gas = new float[count];
        var brake = new float[count];
        var camber = new float[count];

        for (int i = 0; i < count; i++)
        {
            var point = lane.Points[i];
            positions[i] = point.Position;
            speedMs[i] = MathF.Max(point.Speed / 3.6f, 1f);
            gas[i] = Math.Clamp(point.Gas, 0f, 1f);
            brake[i] = Math.Clamp(point.Brake, 0f, 1f);
            camber[i] = point.Camber;
            if (i > 0)
                distances[i] = distances[i - 1] + Vector3.Distance(positions[i - 1], positions[i]);
        }

        return new TrackLap(positions, distances, speedMs, gas, brake, camber);
    }

    public LapSample Sample(double distance)
    {
        double d = distance % Length;
        if (d < 0)
            d += Length;

        int low = 0;
        int high = _positions.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (_distances[mid] <= d)
                low = mid;
            else
                high = mid - 1;
        }

        int next = (low + 1) % _positions.Length;
        float segment = next == 0
            ? (float)(Length - _distances[low])
            : _distances[next] - _distances[low];
        float t = segment > 0f ? Math.Clamp((float)((d - _distances[low]) / segment), 0f, 1f) : 0f;

        var position = Vector3.Lerp(_positions[low], _positions[next], t);
        var direction = _positions[next] - _positions[low];
        var tangent = direction.LengthSquared() > 0f ? Vector3.Normalize(direction) : Vector3.UnitZ;

        return new LapSample(position, tangent,
            Lerp(_speedMs[low], _speedMs[next], t),
            Lerp(_gas[low], _gas[next], t),
            Lerp(_brake[low], _brake[next], t),
            Lerp(_camber[low], _camber[next], t),
            (float)(d / Length));
    }

    private static float Lerp(float from, float to, float t) => from + (to - from) * t;
}
