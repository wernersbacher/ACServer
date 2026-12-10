using System.Security.Cryptography;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;
using AssettoServer.Shared.Utils;

namespace AssettoServer.LoadTest;

internal static class LocalContent
{
    public static ChecksumPacket BuildChecksums(string root, HandshakeResponse handshake)
    {
        var hashes = new byte[(handshake.ChecksumCount + 1) * MD5.HashSizeInBytes];
        var trackPrefix = $"content/tracks/{handshake.TrackName}/";
        bool cspTrack = handshake.TrackName.StartsWith("csp/", StringComparison.Ordinal);
        string surfacesPath = string.IsNullOrEmpty(handshake.TrackConfig)
            ? "data/surfaces.ini"
            : $"{handshake.TrackConfig}/data/surfaces.ini";
        int offset = 0;
        foreach (var requestedPath in handshake.ChecksumPaths ?? [])
        {
            bool isTrackFile = requestedPath.StartsWith(trackPrefix, StringComparison.Ordinal);
            string path = Resolve(root, requestedPath);
            if (cspTrack && isTrackFile && !File.Exists(path))
            {
                string trackId = handshake.TrackName[(handshake.TrackName.LastIndexOf('/') + 1)..];
                path = Resolve(root, $"content/tracks/{trackId}/{requestedPath[trackPrefix.Length..]}");
            }

            bool surfaceFix = cspTrack && requestedPath == trackPrefix + surfacesPath;
            ContentChecksum.Compute(path, surfaceFix).CopyTo(hashes, offset);
            offset += MD5.HashSizeInBytes;
        }

        ContentChecksum.Compute(Resolve(root, $"content/cars/{handshake.CarModel}/data.acd")).CopyTo(hashes, offset);
        return new ChecksumPacket { Checksum = hashes };
    }

    private static string Resolve(string root, string path)
    {
        if (Path.IsPathRooted(path))
            throw new IOException($"Expected a relative checksum path, got '{path}'.");

        string fullPath = Path.GetFullPath(path, root);
        string relative = Path.GetRelativePath(root, fullPath);
        if (relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new IOException($"Checksum path is outside the local content root: '{path}'.");

        return fullPath;
    }
}
