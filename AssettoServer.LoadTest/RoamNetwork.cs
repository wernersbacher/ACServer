using System.IO.Compression;
using System.Numerics;
using System.Text;
using YamlDotNet.Serialization;

namespace AssettoServer.LoadTest;

/// <summary>
/// Drives simulated drivers along a track's AI spline network with the same road data and
/// junction rules as the server's traffic AI (<c>FastLaneParser</c>, <c>JunctionEvaluator</c> and
/// <c>AiState</c>). Freeroam maps ship a <c>fast_lane.aip</c> package with many connected splines
/// instead of a single <c>ai/fast_lane.ai</c>, so a route keeps following <c>ConnectEnd</c> links
/// and junction decisions for as long as the driver runs.
/// </summary>
internal sealed class RoamNetwork
{
    private const int MaxCandidatesPerSpline = 48;
    private const float MinimumSplineLength = 150f;
    // Same defaults as the server's AiParams: cornering speed factor, deceleration and acceleration.
    private const float CorneringSpeedFactor = 0.65f;
    private const float DecelerationMs2 = 8.5f;
    private const float AccelerationMs2 = 2.5f;
    private const float LookaheadMeters = 250f;
    private const float Gravity = 9.80665f;

    private readonly RoamPoint[] _points;
    private readonly RoamJunction[] _junctions;
    private readonly List<RoamSpline> _splines;

    private RoamNetwork(RoamPoint[] points, RoamJunction[] junctions, List<RoamSpline> splines)
    {
        _points = points;
        _junctions = junctions;
        _splines = splines;
    }

    public int SplineCount => _splines.Count;
    public int PointCount => _points.Length;
    public int JunctionCount => _junctions.Length;

    public static RoamNetwork Load(string contentRoot, string trackName, string trackConfig)
    {
        string trackId = trackName.StartsWith("csp/", StringComparison.Ordinal)
            ? trackName[(trackName.LastIndexOf('/') + 1)..]
            : trackName;
        string trackPath = Path.Join(contentRoot, "content/tracks", trackId);
        if (!Directory.Exists(trackPath))
            throw new IOException($"Track folder not found: {trackPath}.");

        string? pack = Directory.EnumerateFiles(trackPath, "fast_lane.aip", SearchOption.AllDirectories).FirstOrDefault()
                       ?? Directory.EnumerateFiles(trackPath, "*.aip", SearchOption.AllDirectories).FirstOrDefault();
        if (pack != null)
            return LoadPackage(pack);

        string[] fastLaneCandidates = string.IsNullOrEmpty(trackConfig)
            ? [Path.Join(trackPath, "ai/fast_lane.ai")]
            : [Path.Join(trackPath, trackConfig, "ai/fast_lane.ai"), Path.Join(trackPath, "ai/fast_lane.ai")];
        string? fastLane = fastLaneCandidates.FirstOrDefault(File.Exists);
        if (fastLane == null)
            throw new IOException($"No AI spline data found for {trackId} in {contentRoot}. "
                                  + "Run without --roam or add the track's ai/fast_lane.ai or fast_lane.aip.");

        using var file = File.OpenRead(fastLane);
        RoamPoint[]? points = ParsePoints(file, 0);
        if (points == null)
            throw new IOException($"Could not parse the AI line {fastLane}.");

        var splines = new List<RoamSpline> { new("fast_lane.ai", 0, points.Length) };
        Link(points, splines);
        return new RoamNetwork(points, [], splines);
    }

    private static RoamNetwork LoadPackage(string path)
    {
        using var zip = ZipFile.OpenRead(path);

        AipConfiguration? configuration = null;
        ZipArchiveEntry? configEntry = zip.GetEntry("config.yml");
        if (configEntry != null)
        {
            using Stream configStream = configEntry.Open();
            using var reader = new StreamReader(configStream);
            configuration = new DeserializerBuilder()
                .IgnoreUnmatchedProperties()
                .Build()
                .Deserialize<AipConfiguration>(reader);
        }

        var points = new List<RoamPoint>();
        var splines = new List<RoamSpline>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (!entry.Name.EndsWith(".ai", StringComparison.OrdinalIgnoreCase))
                continue;

            using Stream stream = entry.Open();
            RoamPoint[]? parsed = ParsePoints(stream, points.Count);
            if (parsed is not { Length: >= 2 })
                continue;

            splines.Add(new RoamSpline(entry.Name, points.Count, parsed.Length));
            points.AddRange(parsed);
        }

        if (splines.Count == 0)
            throw new IOException($"No AI splines found in {path}.");

        RoamPoint[] pointArray = points.ToArray();
        Link(pointArray, splines);
        RoamJunction[] junctions = ApplyConfiguration(pointArray, splines, configuration);
        return new RoamNetwork(pointArray, junctions, splines);
    }

    /// <summary>
    /// Places drivers in a few groups across the network, the same way <c>--spread</c> places
    /// stationary drivers, and gives every driver its own never-ending route from there.
    /// </summary>
    public IDrivePath[] BuildRoutes(int count)
    {
        List<Cluster> clusters = PickClusters(count);
        var routes = new IDrivePath[count];
        int driver = 0;
        foreach (Cluster cluster in clusters)
        {
            for (int i = 0; i < cluster.Size && driver < count; i++)
            {
                double offset = (i - (cluster.Size - 1) / 2d) * cluster.Spacing;
                int startId = WalkPointId(cluster.AnchorPointId, offset);
                // Traffic-like spread: 50–80 km/h top speed so the group fans out instead of convoying.
                float maxSpeedMs = 14f + (float)Random.Shared.NextDouble() * 8f;
                routes[driver++] = new RoamRoute(this, startId, maxSpeedMs);
            }
        }

        return routes;
    }

    private List<Cluster> PickClusters(int count)
    {
        List<Candidate> candidates = BuildCandidates();
        if (candidates.Count == 0)
            throw new IOException("The AI spline data contains no roads long enough to place drivers.");

        int clusterCount = Math.Clamp(count / 9, 2, 7);
        int[] sizes = ClusterSizes(count, clusterCount);
        List<Candidate> anchors = PickAnchors(candidates, clusterCount);

        var clusters = new List<Cluster>(clusterCount);
        for (int c = 0; c < clusterCount; c++)
            clusters.Add(new Cluster(anchors[c].PointId, sizes[c], 4.5f + c * 2.5f));

        return clusters;
    }

    private List<Candidate> BuildCandidates()
    {
        var candidates = new List<Candidate>();
        for (int s = 0; s < _splines.Count; s++)
        {
            RoamSpline spline = _splines[s];
            float length = 0f;
            for (int i = spline.StartId + 1; i < spline.StartId + spline.Count; i++)
                length += Vector3.Distance(_points[i - 1].Position, _points[i].Position);
            if (length < MinimumSplineLength)
                continue;

            int samples = Math.Min(MaxCandidatesPerSpline, spline.Count);
            for (int i = 0; i < samples; i++)
            {
                double fraction = 0.2 + 0.6 * i / Math.Max(1, samples - 1);
                int local = (int)Math.Round(fraction * (spline.Count - 1));
                candidates.Add(new Candidate(spline.StartId + local));
            }
        }

        return candidates;
    }

    private List<Candidate> PickAnchors(List<Candidate> candidates, int count)
    {
        var anchors = new List<Candidate>(count) { candidates[Random.Shared.Next(candidates.Count)] };
        while (anchors.Count < count)
        {
            Candidate best = default;
            float bestDistance = -1f;
            foreach (Candidate candidate in candidates)
            {
                Vector3 position = _points[candidate.PointId].Position;
                float nearest = float.MaxValue;
                foreach (Candidate anchor in anchors)
                {
                    float distance = Vector3.DistanceSquared(position, _points[anchor.PointId].Position);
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

    private int WalkPointId(int anchorPointId, double offset)
    {
        if (offset == 0d)
            return anchorPointId;

        int direction = offset > 0d ? 1 : -1;
        double remaining = Math.Abs(offset);
        int pointId = anchorPointId;
        while (true)
        {
            int next = direction > 0 ? _points[pointId].NextId : _points[pointId].PreviousId;
            if (next < 0)
                return pointId;

            float segment = Vector3.Distance(_points[pointId].Position, _points[next].Position);
            if (segment >= remaining)
                return pointId;

            remaining -= segment;
            pointId = next;
        }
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

    /// <summary>
    /// Mirrors <c>FastLaneParser</c>: splines are linear with <c>NextId</c>/<c>PreviousId</c>
    /// chaining inside the spline, loops are only closed when both ends are less than 50 m apart,
    /// and the last point of a point-to-point spline gets a straight radius.
    /// </summary>
    private static void Link(RoamPoint[] points, List<RoamSpline> splines)
    {
        foreach (RoamSpline spline in splines)
        {
            int first = spline.StartId;
            int last = spline.StartId + spline.Count - 1;
            for (int id = first; id <= last; id++)
            {
                points[id].PreviousId = id == first ? last : id - 1;
                points[id].NextId = id == last ? first : id + 1;
            }

            bool closedLoop = Vector3.Distance(points[first].Position, points[last].Position) < 50f;
            if (!closedLoop)
            {
                points[first].PreviousId = -1;
                points[last].NextId = -1;
            }

            if (points[last].Radius < 1f)
                points[last].Radius = 1000f;
        }
    }

    /// <summary>Mirrors <c>MutableAiSpline.ApplyConfiguration</c>.</summary>
    private static RoamJunction[] ApplyConfiguration(RoamPoint[] points, List<RoamSpline> splineList,
        AipConfiguration? configuration)
    {
        var splines = splineList.ToDictionary(spline => spline.Name, StringComparer.Ordinal);
        var junctions = new List<RoamJunction>();
        if (configuration == null)
            return [];

        foreach (AipSplineConfiguration configSpline in configuration.Splines)
        {
            if (!splines.TryGetValue(configSpline.Name, out RoamSpline? spline))
                continue;

            if (!string.IsNullOrWhiteSpace(configSpline.ConnectEnd))
            {
                int startPointId = spline.StartId + spline.Count - 1;
                int endPointId = ResolveIdentifier(points, splines, configSpline.ConnectEnd);
                if (endPointId >= 0)
                    AddJunction(points, junctions, startPointId, endPointId, 1f);
            }

            foreach (AipJunctionConfiguration junction in configSpline.Junctions)
            {
                if (junction.Start < 0 || junction.Start >= spline.Count)
                    continue;

                int startPointId = spline.StartId + junction.Start;
                int endPointId = ResolveIdentifier(points, splines, junction.End);
                if (endPointId >= 0)
                    AddJunction(points, junctions, startPointId, endPointId, junction.Probability);
            }
        }

        return junctions.ToArray();
    }

    private static int ResolveIdentifier(RoamPoint[] points, Dictionary<string, RoamSpline> splines, string identifier)
    {
        int separator = identifier.IndexOf('@');
        if (separator <= 0 || !int.TryParse(identifier[(separator + 1)..], out int localId))
            return -1;

        string splineName = identifier[..separator];
        if (!splines.TryGetValue(splineName, out RoamSpline? spline) || localId < 0 || localId >= spline.Count)
            return -1;

        int globalId = spline.StartId + localId;
        return globalId < points.Length ? globalId : -1;
    }

    private static void AddJunction(RoamPoint[] points, List<RoamJunction> junctions, int startPointId, int endPointId,
        float probability)
    {
        int id = junctions.Count;
        junctions.Add(new RoamJunction(startPointId, endPointId, probability));
        points[startPointId].JunctionStartId = id;
        points[endPointId].JunctionEndId = id;
    }

    private static RoamPoint[]? ParsePoints(Stream stream, int idOffset)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int version = reader.ReadInt32();
        if (version is not (7 or -1))
            return null;

        int pointCount = reader.ReadInt32();
        if (pointCount is < 2 or > 10_000_000)
            return null;

        var points = new RoamPoint[pointCount];
        if (version == 7)
        {
            reader.ReadInt32(); // LapTime
            reader.ReadInt32(); // SampleCount
            for (int i = 0; i < pointCount; i++)
            {
                points[i] = new RoamPoint
                {
                    Position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
                    JunctionStartId = -1,
                    JunctionEndId = -1
                };
                reader.ReadSingle(); // Length
                reader.ReadInt32(); // Id
            }

            int extraCount = reader.ReadInt32();
            if (extraCount != pointCount)
                return null;

            for (int i = 0; i < pointCount; i++)
            {
                reader.ReadSingle(); // Speed
                reader.ReadSingle(); // Gas
                reader.ReadSingle(); // Brake
                reader.ReadSingle(); // ObsoleteLatG
                points[i].Radius = reader.ReadSingle();
                reader.ReadSingle(); // SideLeft
                reader.ReadSingle(); // SideRight
                points[i].Camber = reader.ReadSingle() * reader.ReadSingle();
                reader.ReadSingle(); // Normal.X
                reader.ReadSingle(); // Normal.Y
                reader.ReadSingle(); // Normal.Z
                reader.ReadSingle(); // DetailLength
                reader.ReadSingle(); // Forward.X
                reader.ReadSingle(); // Forward.Y
                reader.ReadSingle(); // Forward.Z
                reader.ReadSingle(); // Tag
                reader.ReadSingle(); // Grade
            }
        }
        else
        {
            for (int i = 0; i < pointCount; i++)
            {
                points[i] = new RoamPoint
                {
                    Position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
                    Radius = reader.ReadSingle(),
                    Camber = reader.ReadSingle(),
                    JunctionStartId = -1,
                    JunctionEndId = -1
                };
            }
        }

        for (int i = 0; i < pointCount; i++)
            points[i].Id = idOffset + i;

        return points;
    }

    private struct RoamPoint
    {
        public int Id;
        public Vector3 Position;
        public float Radius;
        public float Camber;
        public int PreviousId;
        public int NextId;
        public int JunctionStartId;
        public int JunctionEndId;
    }

    private readonly record struct RoamJunction(int StartPointId, int EndPointId, float Probability);

    private sealed record RoamSpline(string Name, int StartId, int Count);

    private readonly record struct Candidate(int PointId);

    private readonly record struct Cluster(int AnchorPointId, int Size, float Spacing);

    /// <summary>
    /// One driver's infinite route through the spline graph. The route is built lazily while the
    /// driver moves, so it keeps following <c>ConnectEnd</c> links and junctions. At a dead end it
    /// turns around instead of stopping, which keeps a freeroam bot moving for the whole run.
    /// </summary>
    private sealed class RoamRoute(RoamNetwork network, int startPointId, float maxSpeedMs) : IDrivePath
    {
        private readonly List<Vector3> _positions = [network._points[startPointId].Position];
        private readonly List<float> _distances = [0f];
        private readonly List<float> _camber = [network._points[startPointId].Camber];
        private readonly List<float> _radius = [network._points[startPointId].Radius];
        private readonly Dictionary<int, bool> _junctionChoices = [];
        private int _pointId = startPointId;
        private int _nextId = -2;
        private bool _forward = true;

        public LapSample Sample(double distance)
        {
            if (_nextId == -2)
                _nextId = StepFrom(_pointId);

            Ensure(distance + LookaheadMeters);
            if (_positions.Count < 2)
            {
                return new LapSample(_positions[0], Vector3.UnitZ, 0f, 0f, 0f, _camber[0], 0f);
            }

            double clamped = Math.Clamp(distance, 0d, _distances[^1]);
            int index = Math.Min(IndexAt(clamped), _positions.Count - 2);
            float segment = _distances[index + 1] - _distances[index];
            float t = segment > 0f ? Math.Clamp((float)((clamped - _distances[index]) / segment), 0f, 1f) : 0f;

            Vector3 position = Vector3.Lerp(_positions[index], _positions[index + 1], t);
            Vector3 direction = _positions[index + 1] - _positions[index];
            Vector3 tangent = direction.LengthSquared() > 0f ? Vector3.Normalize(direction) : Vector3.UnitZ;
            float camber = _camber[index] + (_camber[index + 1] - _camber[index]) * t;

            float speedLimit = SpeedLimitAt(clamped);
            float aheadLimit = SpeedLimitAt(clamped + 10d);
            float acceleration = (aheadLimit * aheadLimit - speedLimit * speedLimit) / 20f;
            float gas = Math.Clamp(acceleration / AccelerationMs2, 0f, 1f);
            float brake = Math.Clamp(-acceleration / DecelerationMs2, 0f, 1f);

            return new LapSample(position, tangent, speedLimit, gas, brake, camber, 0f);
        }

        private float SpeedLimitAt(double distance)
        {
            Ensure(distance + LookaheadMeters);
            float limit = maxSpeedMs;
            int start = IndexAt(Math.Clamp(distance, 0d, _distances[^1])) + 1;
            for (int i = start; i < _positions.Count; i++)
            {
                float ahead = MathF.Max(0f, (float)(_distances[i] - distance));
                if (ahead > LookaheadMeters)
                    break;

                float corner = MathF.Sqrt(Gravity * MathF.Max(_radius[i], 5f) * CorneringSpeedFactor);
                // Leave enough room to brake from the current limit down to the corner limit.
                float allowed = MathF.Sqrt(corner * corner + 2f * DecelerationMs2 * ahead);
                if (allowed < limit)
                    limit = allowed;
            }

            if (_nextId < 0 && distance >= _distances[^1] - 1f)
                limit = 0f;

            return limit;
        }

        private void Ensure(double target)
        {
            for (int guard = 0; _distances[^1] < target && _nextId >= 0 && guard < 500_000; guard++)
            {
                RoamPoint from = network._points[_pointId];
                RoamPoint to = network._points[_nextId];
                float segment = Vector3.Distance(from.Position, to.Position);
                if (segment > 0.01f)
                {
                    _distances.Add(_distances[^1] + segment);
                    _positions.Add(to.Position);
                    _camber.Add(to.Camber);
                    _radius.Add(to.Radius);
                }

                Advance();
            }
        }

        private void Advance()
        {
            if (_nextId < 0)
                return;

            _pointId = _nextId;
            _nextId = StepFrom(_pointId);
        }

        private int StepFrom(int pointId)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int next = Choose(pointId);
                if (next >= 0)
                    return next;

                // Dead end: drive back the way we came instead of stopping for the rest of the run.
                _forward = !_forward;
            }

            return -1;
        }

        private int Choose(int pointId)
        {
            RoamPoint point = network._points[pointId];
            if (_forward)
            {
                if (point.JunctionStartId >= 0)
                {
                    RoamJunction junction = network._junctions[point.JunctionStartId];
                    return Takes(point.JunctionStartId) ? junction.EndPointId : point.NextId;
                }

                return point.NextId;
            }

            if (point.JunctionEndId >= 0)
            {
                RoamJunction junction = network._junctions[point.JunctionEndId];
                return Takes(point.JunctionEndId) ? junction.StartPointId : point.PreviousId;
            }

            return point.PreviousId;
        }

        private bool Takes(int junctionId)
        {
            if (!_junctionChoices.TryGetValue(junctionId, out bool take))
            {
                take = Random.Shared.NextDouble() < network._junctions[junctionId].Probability;
                _junctionChoices[junctionId] = take;
            }

            return take;
        }

        private int IndexAt(double distance)
        {
            int low = 0;
            int high = _distances.Count - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (_distances[mid] <= distance)
                    low = mid;
                else
                    high = mid - 1;
            }

            return low;
        }
    }

    private sealed class AipConfiguration
    {
        public List<AipSplineConfiguration> Splines { get; set; } = [];
    }

    private sealed class AipSplineConfiguration
    {
        public string Name { get; set; } = "";
        public string? ConnectEnd { get; set; }
        public List<AipJunctionConfiguration> Junctions { get; set; } = [];
    }

    private sealed class AipJunctionConfiguration
    {
        public string Name { get; set; } = "";
        public int Start { get; set; }
        public string End { get; set; } = "";
        public float Probability { get; set; } = 1f;
    }
}
