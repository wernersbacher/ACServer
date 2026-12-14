using System;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using AssettoServer.Server.Configuration;
using Serilog;
using SerilogTimings;

namespace AssettoServer.Server.Ai.Splines;

public class AiSplineLocator
{
    /// <summary>Directory of the <c>.aic</c> files; unset or empty: <see cref="ConfigurationLocations.CacheDirectory"/></summary>
    public const string CacheDirectoryEnvironmentVariable = "AI_CACHE_DIRECTORY";
    public const string DefaultContentPath = "content";
    // CM renames the content folder to content~tmp when enabling the "Disable integrity verification" checkbox. We still need to load an AI spline from there, even when checksums are disabled
    private const string ContentPathCMWorkaround = "content~tmp";

    private readonly ACServerConfiguration _configuration;
    private readonly FastLaneParser _parser;
    private readonly AiSplineWriter _writer;

    public AiSplineLocator(ACServerConfiguration configuration, FastLaneParser parser, AiSplineWriter writer)
    {
        _configuration = configuration;
        _parser = parser;
        _writer = writer;
    }

    public static string CacheDirectory
    {
        get
        {
            var directory = Environment.GetEnvironmentVariable(CacheDirectoryEnvironmentVariable);
            return string.IsNullOrEmpty(directory) ? ConfigurationLocations.CacheDirectory : directory;
        }
    }

    public AiSpline Locate()
    {
        try
        {
            return LocateInternal(_configuration.Server.Track, _configuration.Server.TrackConfig);
        }
        catch (Exception)
        {
            if (_configuration.CSPTrackOptions.MinimumCSPVersion.HasValue)
            {
                return LocateInternal(_configuration.CSPTrackOptions.Track, _configuration.Server.TrackConfig);
            }

            throw;
        }
    }

    private AiSpline LocateInternal(string track, string trackConfig)
    {
        var aiFolder = ResolveAiFolder(ResolveContentPath(null), track, trackConfig);
        var cachePath = EnsureCache(aiFolder, AiSplineParameters.FromConfiguration(_configuration), _parser, _writer, CacheDirectory);
        return new AiSpline(cachePath);
    }

    /// <summary><paramref name="contentPath"/> as given, or the default <c>content</c> (<c>content~tmp</c> if only that exists)</summary>
    public static string ResolveContentPath(string? contentPath)
    {
        if (!string.IsNullOrEmpty(contentPath)) return contentPath;

        if (!Directory.Exists(DefaultContentPath) && Directory.Exists(ContentPathCMWorkaround))
        {
            return ContentPathCMWorkaround;
        }

        return DefaultContentPath;
    }

    /// <summary>The ai folder of the layout if it exists, else the one of the track</summary>
    public static string ResolveAiFolder(string contentPath, string track, string? trackConfig)
    {
        string mapAiBasePath = Path.Join(contentPath, $"tracks/{track}/ai/");
        if (!string.IsNullOrEmpty(trackConfig)
            && Path.Join(contentPath, $"tracks/{track}/{trackConfig}/ai/") is var mapAiLayoutPath
            && Directory.Exists(mapAiLayoutPath))
        {
            mapAiBasePath = mapAiLayoutPath;
        }

        return mapAiBasePath;
    }

    /// <summary>
    /// Path of the cache file of the AI spline in <paramref name="aiFolder"/>: an existing valid one is reused (and its
    /// modification time set to now, so age based clean-ups keep caches in use), otherwise it is generated.
    /// </summary>
    public static string EnsureCache(string aiFolder, AiSplineParameters parameters, FastLaneParser parser, AiSplineWriter writer, string cacheDirectory)
    {
        var cacheKey = GenerateCacheKey(aiFolder, parameters.LaneWidthMeters, parameters.TwoWayTraffic);
        Directory.CreateDirectory(cacheDirectory);
        var cachePath = Path.Join(cacheDirectory, $"{cacheKey}.aic");
        if (File.Exists(cachePath))
        {
            if (AiSpline.TryValidateFile(cachePath, out var reason))
            {
                Touch(cachePath);
                return cachePath;
            }

            Log.Warning("Cached AI spline {Path} is invalid ({Reason}). Generating cache...", cachePath, reason);
        }
        else
        {
            Log.Information("Cached AI spline not found. Generating cache...");
        }

        using var t = Operation.Time("Generating cache");
        var aiPackage = parser.FromFiles(aiFolder, parameters);
        writer.ToFile(aiPackage, cachePath);
        return cachePath;
    }

    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not update the modification time of cached AI spline {Path}", path);
        }
    }

    internal static string GenerateCacheKey(string folder, float laneWidth, bool twoWayTraffic)
    {
        var hash = new XxHash3();

        var splineParams = $"version:{AiSpline.SupportedVersion}\nlaneWidth:{laneWidth}\ntwoWayTraffic:{twoWayTraffic}\n";
        hash.Append(Encoding.UTF8.GetBytes(splineParams));

        string aipPath = Path.Join(folder, "fast_lane.aip");
        if (File.Exists(aipPath))
        {
            using var stream = File.OpenRead(aipPath);
            hash.Append(stream);
            return Convert.ToHexString(hash.GetCurrentHash());
        }

        string configPath = Path.Join(folder, "config.yml");
        if (File.Exists(configPath))
        {
            using var stream = File.OpenRead(configPath);
            hash.Append(stream);
        }

        if (!Directory.Exists(folder))
        {
            throw new ConfigurationException($"No ai folder found. Please put at least one AI spline fast_lane.ai(p) into {Path.GetFullPath(folder)}");
        }

        foreach (string file in Directory.EnumerateFiles(folder, "fast_lane*.ai").OrderBy(f => f))
        {
            using var stream = File.OpenRead(file);
            hash.Append(stream);
        }

        return Convert.ToHexString(hash.GetCurrentHash());
    }
}
