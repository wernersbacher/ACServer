using System.Security.Cryptography;

namespace AssettoServer.Shared.Utils;

public static class ContentChecksum
{
    public static byte[] Compute(string path, bool surfaceFix = false)
    {
        if (!surfaceFix)
        {
            using var stream = File.OpenRead(path);
            return MD5.HashData(stream);
        }

        var bytes = File.ReadAllBytes(path);
        var firstSurface = bytes.AsSpan().IndexOf("SURFACE_0"u8);
        if (firstSurface > 0)
            "CSP"u8.CopyTo(bytes.AsSpan(firstSurface, 3));

        return MD5.HashData(bytes);
    }
}
