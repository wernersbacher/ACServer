using System.CommandLine;
using AssettoServer.CliCommands;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration.Extra;

namespace AssettoServer.Tests;

[NonParallelizable] // sets AI_CACHE_DIRECTORY
public class AiSplineCacheTests
{
    private string _root = null!;
    private string _contentPath = null!;
    private string _cacheDirectory = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"aicache-test-{Guid.NewGuid():N}");
        _contentPath = Path.Join(_root, "content");
        _cacheDirectory = Path.Join(_root, "ai-cache");
        WriteFastLane(Path.Join(_contentPath, "tracks", "testtrack", "ai", "fast_lane.ai"), 0);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, null);
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // a mapped file on Windows; the temp dir is cleaned up eventually
        }
    }

    /// <summary>Version -1 spline: a straight line of points 5 m apart</summary>
    private static void WriteFastLane(string path, float xOffset, int count = 50)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(-1);
        writer.Write(count);
        for (int i = 0; i < count; i++)
        {
            writer.Write(xOffset);
            writer.Write(0f);
            writer.Write(i * 5f);
            writer.Write(1000f); // radius
            writer.Write(0f); // camber
        }
    }

    private string AiFolder(string? layout = null) =>
        AiSplineLocator.ResolveAiFolder(_contentPath, "testtrack", layout);

    private string Ensure(float laneWidth = 3, bool twoWayTraffic = false) =>
        AiSplineLocator.EnsureCache(AiFolder(), AiSplineParameters.ForTrack("testtrack", laneWidth, twoWayTraffic),
            new FastLaneParser(), new AiSplineWriter(), _cacheDirectory);

    [Test]
    public void CacheKeyIsUnchanged()
    {
        // Computed with the key code before the cache rework: a changed key would make every server rebuild its caches
        Assert.That(AiSplineLocator.GenerateCacheKey(AiFolder(), 3.0f, false), Is.EqualTo("9DB11A10FA6A6749"));
        Assert.That(AiSplineLocator.GenerateCacheKey(AiFolder(), 3.0f, true), Is.EqualTo("BEBB48A082FFCF57"));
        Assert.That(Path.GetFileName(Ensure()), Is.EqualTo("9DB11A10FA6A6749.aic"));
    }

    [Test]
    public void GeneratesAValidCacheWithoutLeavingTempFiles()
    {
        var path = Ensure();

        Assert.That(File.Exists(path), Is.True);
        Assert.That(AiSpline.TryValidateFile(path, out var reason), Is.True, reason);
        Assert.That(Directory.GetFiles(_cacheDirectory), Is.EquivalentTo(new[] { path }));
        using var spline = new AiSpline(path);
        Assert.That(spline.Points.Length, Is.EqualTo(50));
    }

    [Test]
    public void ReuseTouchesTheCacheFile()
    {
        var path = Ensure();
        var old = DateTime.UtcNow.AddDays(-30);
        File.SetLastWriteTimeUtc(path, old);
        var size = new FileInfo(path).Length;

        Assert.That(Ensure(), Is.EqualTo(path));

        Assert.That(File.GetLastWriteTimeUtc(path), Is.GreaterThan(DateTime.UtcNow.AddMinutes(-1)));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(size));
    }

    [Test]
    public void EnvironmentVariableSetsTheCacheDirectory()
    {
        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, null);
        Assert.That(AiSplineLocator.CacheDirectory, Is.EqualTo(Server.Configuration.ConfigurationLocations.CacheDirectory));

        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, _cacheDirectory);
        Assert.That(AiSplineLocator.CacheDirectory, Is.EqualTo(_cacheDirectory));

        var output = new StringWriter();
        Assert.That(GenerateAiCacheCommand.Run("testtrack", null, 3, false, _contentPath, output), Is.Zero);
        var expected = Path.GetFullPath(Path.Join(_cacheDirectory, "9DB11A10FA6A6749.aic"));
        Assert.That(output.ToString(), Is.EqualTo($"AI_CACHE {expected}{Environment.NewLine}"));
        Assert.That(File.Exists(expected), Is.True);

        // already present: same line, exit code 0
        output = new StringWriter();
        Assert.That(GenerateAiCacheCommand.Run("testtrack", null, 3, false, _contentPath, output), Is.Zero);
        Assert.That(output.ToString(), Is.EqualTo($"AI_CACHE {expected}{Environment.NewLine}"));
    }

    [TestCase(0)]
    [TestCase(10)]
    [TestCase(-7)] // cut into the lanes section
    public void BrokenCacheIsRegenerated(int length)
    {
        var path = Ensure();
        var good = File.ReadAllBytes(path);
        File.WriteAllBytes(path, good.AsSpan(0, length < 0 ? good.Length + length : length).ToArray());
        Assert.That(AiSpline.TryValidateFile(path, out _), Is.False);

        Assert.That(Ensure(), Is.EqualTo(path));

        Assert.That(File.ReadAllBytes(path), Is.EqualTo(good));
        Assert.That(Directory.GetFiles(_cacheDirectory), Has.Length.EqualTo(1));
    }

    [Test]
    public void CacheOfAnotherVersionIsRegenerated()
    {
        var path = Ensure();
        var good = File.ReadAllBytes(path);
        var bad = good.ToArray();
        BitConverter.TryWriteBytes(bad.AsSpan(0, 4), AiSpline.SupportedVersion - 1);
        File.WriteAllBytes(path, bad);

        Ensure();

        Assert.That(File.ReadAllBytes(path), Is.EqualTo(good));
    }

    [Test]
    public void LayoutAiFolderIsPreferred()
    {
        Assert.That(AiFolder("layout"), Is.EqualTo(Path.Join(_contentPath, "tracks/testtrack/ai/")));
        WriteFastLane(Path.Join(_contentPath, "tracks", "testtrack", "layout", "ai", "fast_lane.ai"), 100);
        Assert.That(AiFolder("layout"), Is.EqualTo(Path.Join(_contentPath, "tracks/testtrack/layout/ai/")));

        var output = new StringWriter();
        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, _cacheDirectory);
        Assert.That(GenerateAiCacheCommand.Run("testtrack", "layout", 3, false, _contentPath, output), Is.Zero);
        Assert.That(output.ToString(), Does.Not.Contain("9DB11A10FA6A6749"));
    }

    [Test]
    public void MissingAiFolderFails()
    {
        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, _cacheDirectory);
        var output = new StringWriter();
        Assert.That(GenerateAiCacheCommand.Run("nosuchtrack", null, 3, false, _contentPath, output), Is.Not.Zero);
        Assert.That(output.ToString(), Is.Empty);
    }

    [Test]
    public void BrokenSplineFails()
    {
        File.WriteAllBytes(Path.Join(_contentPath, "tracks", "testtrack", "ai", "fast_lane.ai"), [0xff, 0xff, 0xff, 0xff, 10, 0]);
        Environment.SetEnvironmentVariable(AiSplineLocator.CacheDirectoryEnvironmentVariable, _cacheDirectory);
        var output = new StringWriter();
        Assert.That(GenerateAiCacheCommand.Run("testtrack", null, 3, false, _contentPath, output), Is.Not.Zero);
        Assert.That(Directory.Exists(_cacheDirectory) ? Directory.GetFiles(_cacheDirectory) : [], Is.Empty);
    }

    [Test]
    public void CommandDefaultsFollowAiParams()
    {
        var command = GenerateAiCacheCommand.CreateCommand();
        var parseResult = command.Parse(["--track", "testtrack"]);
        Assert.That(parseResult.Errors, Is.Empty);
        Assert.That(parseResult.GetValue<float>("--lane-width"), Is.EqualTo(new AiParams().LaneWidthMeters));
        Assert.That(parseResult.GetValue<bool>("--two-way-traffic"), Is.False);
        Assert.That(command.Parse([]).Errors, Is.Not.Empty, "--track is required");
    }

    [Test]
    public void LaneWidthIsParsedInvariant()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var command = GenerateAiCacheCommand.CreateCommand();
            var parseResult = command.Parse(["--track", "t", "--lane-width", "2.5"]);
            Assert.That(parseResult.Errors, Is.Empty);
            Assert.That(parseResult.GetValue<float>("--lane-width"), Is.EqualTo(2.5f));
            Assert.That(command.Parse(["--track", "t", "--lane-width", "2,5"]).Errors, Is.Not.Empty);
            Assert.That(command.Parse(["--track", "t", "--lane-width", "-1"]).Errors, Is.Not.Empty);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }
}
