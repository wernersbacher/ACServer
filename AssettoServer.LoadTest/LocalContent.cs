using System.Security.Cryptography;
using AssettoServer.Shared.Network.Packets.Incoming;
using AssettoServer.Shared.Network.Packets.Outgoing.Handshake;
using AssettoServer.Shared.Utils;

namespace AssettoServer.LoadTest;

internal sealed class LocalContent(string root, bool allowMissingCarData = false)
{
    private readonly Dictionary<(string Path, bool SurfaceFix), byte[]> _hashes = new();

    public ChecksumPacket BuildChecksums(HandshakeResponse handshake)
    {
        var hashes = new byte[(handshake.ChecksumCount + 1) * MD5.HashSizeInBytes];
        var trackPrefix = $"content/tracks/{handshake.TrackName}/";
        bool cspTrack = handshake.TrackName.StartsWith("csp/", StringComparison.Ordinal);
        string trackId = cspTrack ? handshake.TrackName[(handshake.TrackName.LastIndexOf('/') + 1)..] : handshake.TrackName;
        if (!IsFileName(trackId) || !IsFileName(handshake.CarModel)
            || (handshake.TrackConfig.Length > 0 && !IsFileName(handshake.TrackConfig)))
            throw new IOException("Expected plain track, layout and car identifiers in the server handshake.");

        string surfacesPath = string.IsNullOrEmpty(handshake.TrackConfig)
            ? "data/surfaces.ini"
            : $"{handshake.TrackConfig}/data/surfaces.ini";
        string modelsPath = string.IsNullOrEmpty(handshake.TrackConfig) ? "models.ini" : $"models_{handshake.TrackConfig}.ini";
        var carPath = $"content/cars/{handshake.CarModel}";
        int offset = 0;
        foreach (var requestedPath in handshake.ChecksumPaths ?? [])
        {
            string path;
            bool surfaceFix = false;
            if (requestedPath == "system/data/surfaces.ini" || requestedPath == $"{carPath}/collider.kn5")
            {
                path = requestedPath;
            }
            else if (requestedPath.StartsWith(trackPrefix, StringComparison.Ordinal))
            {
                string file = requestedPath[trackPrefix.Length..];
                if (file != surfacesPath && file != modelsPath && file != "surfaces.ini"
                    && !(file.EndsWith(".kn5", StringComparison.Ordinal) && IsFileName(file)))
                    throw new IOException($"Unexpected track checksum file '{requestedPath}'.");

                path = $"content/tracks/{trackId}/{file}";
                surfaceFix = cspTrack && (file == surfacesPath || (handshake.TrackConfig.Length > 0 && file == modelsPath));
            }
            else
            {
                throw new IOException($"Unexpected checksum file '{requestedPath}'.");
            }

            GetHash(path, surfaceFix).CopyTo(hashes, offset);
            offset += MD5.HashSizeInBytes;
        }

        // A server allowed to run without a car's data.acd (IgnoreConfigurationErrors.MissingCarChecksums) accepts any checksum
        if (!allowMissingCarData || File.Exists(Path.Join(root, $"{carPath}/data.acd")))
            GetHash($"{carPath}/data.acd", surfaceFix: false).CopyTo(hashes, offset);
        return new ChecksumPacket { Checksum = hashes };
    }

    private byte[] GetHash(string path, bool surfaceFix)
    {
        var key = (path, surfaceFix);
        if (!_hashes.TryGetValue(key, out var hash))
            _hashes.Add(key, hash = ContentChecksum.Compute(Path.Join(root, path), surfaceFix));

        return hash;
    }

    internal static bool IsFileName(string name) => !string.IsNullOrWhiteSpace(name) && !name.EndsWith('.') && !name.EndsWith(' ')
        && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
