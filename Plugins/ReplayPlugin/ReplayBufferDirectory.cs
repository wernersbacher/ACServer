using Serilog;

namespace ReplayPlugin;

internal sealed class ReplayBufferDirectory : IDisposable
{
    private const string LeaseExtension = ".lease";
    private static readonly TimeSpan LegacyQuietPeriod = TimeSpan.FromHours(1);
    private readonly FileStream _lease;

    public string DirectoryPath { get; }

    public ReplayBufferDirectory(string cachePath)
    {
        var cache = Directory.CreateDirectory(cachePath);
        CleanOrphans(cache);

        DirectoryPath = Path.Join(cache.FullName, Guid.NewGuid().ToString());
        // Reserve the name before publishing a directory another process can see.
        _lease = File.Open(DirectoryPath + LeaseExtension, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Directory.CreateDirectory(DirectoryPath);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    private static void CleanOrphans(DirectoryInfo cache)
    {
        var legacyCutoff = DateTime.UtcNow - LegacyQuietPeriod;
        try
        {
            var entries = cache.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint });
            foreach (var entry in entries)
            {
                try
                {
                    if (entry is FileInfo { Extension: LeaseExtension } lease &&
                        Guid.TryParseExact(Path.GetFileNameWithoutExtension(lease.Name), "D", out _))
                    {
                        CleanLeasedBuffer(lease, new DirectoryInfo(Path.Join(cache.FullName, Path.GetFileNameWithoutExtension(lease.Name))));
                    }
                    else if (entry is DirectoryInfo directory && Guid.TryParseExact(directory.Name, "D", out _) &&
                             !File.Exists(directory.FullName + LeaseExtension))
                    {
                        TryDeleteBuffer(directory, legacyCutoff);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Could not clean replay cache entry {Path}", entry.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not scan replay cache {Path}", cache.FullName);
        }
    }

    private static void CleanLeasedBuffer(FileInfo lease, DirectoryInfo directory)
    {
        FileStream ownership;
        try
        {
            ownership = lease.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            // A live writer holds the lease, or another instance already removed it.
            return;
        }

        using (ownership)
        {
            if (directory.Exists && !TryDeleteBuffer(directory))
                return;
        }

        lease.Delete();
    }

    private static bool TryDeleteBuffer(DirectoryInfo directory, DateTime? legacyCutoff = null)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;

        var files = directory.GetFileSystemInfos();
        if (files.Any(file => file is not FileInfo || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                              file.Extension != ".rs1" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "D", out _)))
            return false;

        if (legacyCutoff is { } cutoff)
        {
            if (directory.LastWriteTimeUtc > cutoff || files.Any(file => file.LastWriteTimeUtc > cutoff))
                return false;

            // Older versions have no lease. Leave the entire buffer alone if any segment is still mapped.
            foreach (var file in files)
            {
                try
                {
                    using var segment = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (IOException)
                {
                    return false;
                }
            }
        }

        foreach (var file in files)
            file.Delete();
        directory.Delete();
        return true;
    }

    public void Dispose() => _lease.Dispose();
}
