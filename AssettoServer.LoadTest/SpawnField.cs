using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace AssettoServer.LoadTest;

internal readonly record struct SpawnPose(Vector3 Position, Vector3 Rotation);

/// <summary>
/// Builds spawn poses from a track's AI spline data. Freeroam tracks usually have no
/// <c>ai/fast_lane.ai</c> but ship an <c>fast_lane.aip</c> pack with many traffic splines; either
/// source is used to place drivers on real roads instead of at the world origin.
/// </summary>
internal static class SpawnField
{
    private const int MaxCandidatesPerSpline = 48;
    private const float MinimumSplineLength = 150f;

    public static SpawnPose[] Build(string contentRoot, string trackName, string trackConfig, int count)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count));

        string trackId = trackName.StartsWith("csp/", StringComparison.Ordinal)
            ? trackName[(trackName.LastIndexOf('/') + 1)..]
            : trackName;
        string trackPath = Path.Join(contentRoot, "content/tracks", trackId);

        List<Spline> splines = LoadSplines(trackPath, trackConfig);
        if (splines.Count == 0)
            throw new IOException($"No AI spline data found for {trackId} in {contentRoot}. "
                                  + "Run without --spread or add the track's ai/fast_lane.ai or fast_lane.aip.");

        var candidates = new List<Candidate>();
        for (int s = 0; s < splines.Count; s++)
        {
            Spline spline = splines[s];
            if (spline.Length < MinimumSplineLength)
                continue;

            int samples = Math.Min(MaxCandidatesPerSpline, spline.Points.Length);
            for (int i = 0; i < samples; i++)
            {
                double fraction = 0.2 + 0.6 * i / Math.Max(1, samples - 1);
                int index = (int)Math.Round(fraction * (spline.Points.Length - 1));
                candidates.Add(new Candidate(s, index));
            }
        }

        if (candidates.Count == 0)
            throw new IOException($"The AI spline data for {trackId} contains no usable roads long enough for spawn groups.");

        int clusters = Math.Clamp(count / 9, 2, 7);
        int[] sizes = ClusterSizes(count, clusters);
        List<Candidate> anchors = PickAnchors(splines, candidates, clusters);

        var poses = new SpawnPose[count];
        int bot = 0;
        for (int c = 0; c < clusters; c++)
        {
            Spline spline = splines[anchors[c].Spline];
            int anchor = anchors[c].Index;
            float spacing = 4.5f + c * 2.5f;
            for (int j = 0; j < sizes[c] && bot < count; j++)
            {
                double offset = (j - (sizes[c] - 1) / 2d) * spacing;
                var (position, tangent) = Walk(spline, anchor, offset);

                float lateral = j % 3 switch { 0 => 0f, 1 => 1.6f, _ => -1.6f };
                Vector3 right = new(-tangent.Z, 0f, tangent.X);
                if (right.LengthSquared() > 0f)
                    position += Vector3.Normalize(right) * lateral;

                poses[bot++] = new SpawnPose(position, Rotation(tangent));
            }
        }

        return poses;
    }

    private static int[] ClusterSizes(int count, int clusters)
    {
        var sizes = new int[clusters];
        for (int i = 0; i < clusters; i++)
            sizes[i] = count / clusters + (i < count % clusters ? 1 : 0);

        if (clusters > 1 && sizes[0] >= 5)
        {
            sizes[0] += 2;
            sizes[^1] = Math.Max(1, sizes[^1] - 2);
        }

        return sizes;
    }

    private static List<Candidate> PickAnchors(List<Spline> splines, List<Candidate> candidates, int clusters)
    {
        var anchors = new List<Candidate>(clusters) { candidates[Random.Shared.Next(candidates.Count)] };
        while (anchors.Count < clusters)
        {
            Candidate best = default;
            float bestDistance = -1f;
            foreach (Candidate candidate in candidates)
            {
                Vector3 position = splines[candidate.Spline].Points[candidate.Index];
                float nearest = float.MaxValue;
                foreach (Candidate anchor in anchors)
                {
                    float distance = Vector3.DistanceSquared(position, splines[anchor.Spline].Points[anchor.Index]);
                    if (distance < nearest)
                        nearest = distance;
                }

                if (nearest > bestDistance)
                {
                    bestDistance = nearest;
                    best = candidate;
                }
            }

            anchors.Add(best);
        }

        return anchors;
    }

    private static (Vector3 Position, Vector3 Tangent) Walk(Spline spline, int anchor, double offset)
    {
        if (offset == 0d)
            return (spline.Points[anchor], Tangent(spline, anchor, 1));

        return offset > 0d
            ? WalkDirection(spline, anchor, 1, offset)
            : WalkDirection(spline, anchor, -1, -offset);
    }

    private static (Vector3 Position, Vector3 Tangent) WalkDirection(Spline spline, int index, int direction, double distance)
    {
        double remaining = distance;
        while (true)
        {
            int next = index + direction;
            if (next < 0 || next >= spline.Points.Length)
                return (spline.Points[index], Tangent(spline, index, direction));

            Vector3 a = spline.Points[index];
            Vector3 b = spline.Points[next];
            float segment = Vector3.Distance(a, b);
            if (segment >= remaining)
            {
                float t = segment > 0f ? (float)(remaining / segment) : 0f;
                Vector3 tangent = Vector3.Normalize(direction > 0 ? b - a : a - b);
                return (Vector3.Lerp(a, b, t), tangent);
            }

            remaining -= segment;
            index = next;
        }
    }

    private static Vector3 Tangent(Spline spline, int index, int direction)
    {
        int other = Math.Clamp(index + direction, 0, spline.Points.Length - 1);
        if (other == index)
            other = Math.Clamp(index - direction, 0, spline.Points.Length - 1);

        Vector3 tangent = direction > 0
            ? spline.Points[other] - spline.Points[index]
            : spline.Points[index] - spline.Points[other];
        return tangent.LengthSquared() > 0f ? Vector3.Normalize(tangent) : Vector3.UnitZ;
    }

    private static Vector3 Rotation(Vector3 tangent) => new(
        MathF.Atan2(tangent.Z, tangent.X) - MathF.PI / 2f,
        (MathF.Atan2(new Vector2(tangent.Z, tangent.X).Length(), tangent.Y) - MathF.PI / 2f) * -1f,
        0f);

    private static List<Spline> LoadSplines(string trackPath, string trackConfig)
    {
        string[] fastLaneCandidates = string.IsNullOrEmpty(trackConfig)
            ? [Path.Join(trackPath, "ai/fast_lane.ai")]
            : [Path.Join(trackPath, trackConfig, "ai/fast_lane.ai"), Path.Join(trackPath, "ai/fast_lane.ai")];

        string? fastLane = fastLaneCandidates.FirstOrDefault(File.Exists);
        if (fastLane != null)
        {
            using var file = File.OpenRead(fastLane);
            Spline? spline = ParseSpline(file);
            return spline == null ? [] : [spline];
        }

        string? pack = Directory.EnumerateFiles(trackPath, "*.aip", SearchOption.AllDirectories).FirstOrDefault();
        if (pack == null)
            return [];

        var splines = new List<Spline>();
        using var zip = ZipFile.OpenRead(pack);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (!entry.Name.EndsWith(".ai", StringComparison.OrdinalIgnoreCase))
                continue;

            using Stream stream = entry.Open();
            Spline? spline = ParseSpline(stream);
            if (spline != null)
                splines.Add(spline);
        }

        return splines;
    }

    private static Spline? ParseSpline(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int version = reader.ReadInt32();
        if (version is not (7 or -1))
            return null;

        int pointCount = reader.ReadInt32();
        if (version == 7)
        {
            reader.ReadInt32(); // LapTime
            reader.ReadInt32(); // SampleCount
        }

        if (pointCount is < 2 or > 10_000_000)
            return null;

        var points = new Vector3[pointCount];
        for (int i = 0; i < pointCount; i++)
        {
            points[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            reader.ReadUInt64(); // Length+Id (v7) or Radius+Camber (v-1)
        }

        var length = 0f;
        for (int i = 1; i < points.Length; i++)
            length += Vector3.Distance(points[i - 1], points[i]);

        return new Spline(points, length);
    }

    private readonly record struct Candidate(int Spline, int Index);

    private sealed class Spline(Vector3[] points, float length)
    {
        public Vector3[] Points { get; } = points;
        public float Length { get; } = length;
    }
}
