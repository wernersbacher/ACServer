using System;
using System.IO;
using AssettoServer.Utils;
using Serilog;

namespace AssettoServer.Server.Ai.Splines;

public class AiSplineWriter
{
    /// <summary>
    /// Writes the cache file atomically: into a temp file next to <paramref name="path"/>, flushed to disk, then renamed
    /// over it. An interrupted write leaves no broken file behind, and two processes writing the same key both end with a
    /// complete file (the content is the same).
    /// </summary>
    public void ToFile(MutableAiSpline map, string path)
    {
        Log.Debug("Writing cached AI spline to file");
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var tempPath = Path.Join(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Write(map, file);
                file.Flush(true);
            }

            try
            {
                File.Move(tempPath, path, true);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && AiSpline.TryValidateFile(path, out _))
            {
                // Windows refuses to replace a file another process has mapped; that one is complete, so it is used
                Log.Debug(ex, "Cached AI spline {Path} written by another process meanwhile, keeping it", path);
            }
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not delete temporary AI spline cache file {Path}", tempPath);
            }
        }
    }

    private static void Write(MutableAiSpline map, Stream file)
    {
        var treePoints = map.KdTree.InternalPointArray;
        var treeNodes = map.KdTree.InternalNodeArray;

        file.Write(new AiSplineHeader(
            AiSpline.SupportedVersion,
            map.LaneWidthMeters,
            map.TwoWayTraffic,
            map.Points.Length,
            map.Junctions.Count,
            treePoints.Length
            ));

        file.Write(map.Points);
        file.Write(map.Junctions);
        file.Write(treePoints);
        file.Write(treeNodes);

        foreach (var lanes in map.Lanes)
        {
            file.Write(lanes.Length);
            file.Write(lanes);
        }
    }
}
