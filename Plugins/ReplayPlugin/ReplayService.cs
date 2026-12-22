using System.Threading.Channels;
using AssettoServer.Server;
using Microsoft.Extensions.Hosting;
using Serilog;
using SerilogTimings;

namespace ReplayPlugin;

public class ReplayService : BackgroundService, IStewardReplaySaver
{
    /// <summary>Saves that wait for their window to end or for the writer; one more is answered "busy".</summary>
    internal const int MaxPendingSaves = 10;
    /// <summary>A request may name an event this far ahead of the server time.</summary>
    internal const long MaxFutureMs = 10_000;
    /// <summary>The oldest segment may start this long after the window start (the buffer begins with a frame).</summary>
    internal const long StartToleranceMs = 1_000;
    /// <summary>A requested save waits this long after the end of its window: the position updates of its last moment are still on their way.</summary>
    internal const long LateUpdatesMs = 250;
    private static readonly TimeSpan WindowPoll = TimeSpan.FromMilliseconds(50);

    private readonly ReplayWriter _replayWriter;
    private readonly ReplaySegmentManager _segmentManager;
    private readonly SessionManager _sessionManager;
    private readonly string _outputDirectory;
    private readonly int _maxSavedReplays;
    private readonly int _bufferMs;
    private readonly Lock _holdLock = new();
    private int _holds;
    private int _pendingRequests;
    private readonly HashSet<string> _requestedIds = [];
    private CancellationToken _stoppingToken;
    private readonly Lock _nameLock = new();
    private readonly HashSet<string> _reservedPaths = [];
    
    private Thread _writerLoopThread = null!;
    private readonly Channel<ReplayWriterJob> _writerJobChannel = Channel.CreateBounded<ReplayWriterJob>(new BoundedChannelOptions(10)
    {
        FullMode = BoundedChannelFullMode.Wait
    });
    
    public ReplayService(ReplayWriter replayWriter, ReplaySegmentManager segmentManager, SessionManager sessionManager,
        ReplayConfiguration configuration)
    {
        _replayWriter = replayWriter;
        _segmentManager = segmentManager;
        _sessionManager = sessionManager;
        _outputDirectory = Path.GetFullPath(configuration.OutputDirectory);
        _maxSavedReplays = configuration.MaxSavedReplays;
        _bufferMs = configuration.ReplayDurationMilliseconds;
    }

    public int BufferMilliseconds => _bufferMs;

    public event EventHandler<StewardReplaySaved>? Saved;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _writerLoopThread = new Thread(() => WriterLoop(stoppingToken))
        {
            Name = "ReplayWriterLoop",
            Priority = ThreadPriority.BelowNormal
        };
        _writerLoopThread.Start();
        return Task.CompletedTask;
    }
    
    internal async Task<string> SaveCommandReplayAsync(int timeSeconds, byte targetSessionId)
    {
        Directory.CreateDirectory(_outputDirectory);
        var path = ReserveCommandReplayPath(targetSessionId);
        try
        {
            await SaveReplayAsync(timeSeconds, targetSessionId, path);
        }
        finally
        {
            lock (_nameLock) _reservedPaths.Remove(path);
        }

        return Path.GetRelativePath(Environment.CurrentDirectory, $"{path}.zip");
    }

    // replay_<time>_<session>.acreplay, or replay_<time>_<session>_<n>.acreplay when that name is taken or being written
    private string ReserveCommandReplayPath(byte targetSessionId)
    {
        var stem = $"replay_{DateTime.Now:yyyyMMdd'T'HHmmss}_{targetSessionId}";
        lock (_nameLock)
        {
            for (var n = 1; ; n++)
            {
                var path = Path.Join(_outputDirectory, n == 1 ? $"{stem}.acreplay" : $"{stem}_{n}.acreplay");
                if (File.Exists($"{path}.zip") || !_reservedPaths.Add(path)) continue;
                return path;
            }
        }
    }

    public async Task SaveReplayAsync(int timeSeconds, byte targetSessionId, string filename)
    {
        var startTime = Math.Max(0, _sessionManager.ServerTimeMilliseconds - timeSeconds * 1000);
        var endTime = _sessionManager.ServerTimeMilliseconds;
        
        await SaveReplayAsync(startTime, endTime, targetSessionId, filename);
    }

    public async Task SaveReplayAsync(long startTime, long endTime, byte targetSessionId, string filename, IReadOnlyDictionary<int, string>? names = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filename));
        if (directory != null) Directory.CreateDirectory(directory);

        Hold();
        try
        {
            await WriteAsync(new ReplayWriterJob(filename, startTime, endTime, targetSessionId, names));
        }
        finally
        {
            Release();
        }
    }

    private async Task WriteAsync(ReplayWriterJob job)
    {
        await _writerJobChannel.Writer.WriteAsync(job);
        await job.TaskCompletionSource.Task;
    }

    // Segments are not cleaned up while a save (waiting for its window or being written) may still need them.
    private void Hold()
    {
        lock (_holdLock)
        {
            _holds++;
            _segmentManager.PauseCleanup = true;
        }
    }

    private void Release()
    {
        lock (_holdLock)
        {
            if (--_holds == 0) _segmentManager.PauseCleanup = false;
        }
    }

    public StewardReplayResponse Request(StewardReplayRequest request)
    {
        var now = _sessionManager.ServerTimeMilliseconds;
        var at = request.AtMs ?? now;
        if (at > now + MaxFutureMs)
            return new StewardReplayResponse(StewardReplayStatus.Invalid, "atMs is in the future");
        if (request.BeforeMs <= 0 || request.AfterMs <= 0 || (long)request.BeforeMs + request.AfterMs > _bufferMs)
            return new StewardReplayResponse(StewardReplayStatus.Invalid, "the window is not within the replay buffer");

        var rawStart = at - request.BeforeMs;
        var start = Math.Max(0, rawStart);
        var end = at + request.AfterMs;
        if (!_segmentManager.Segments.TryPeek(out var oldest) || (rawStart >= 0 && oldest.StartTime > start + StartToleranceMs))
            return new StewardReplayResponse(StewardReplayStatus.Failed, "the start of the window is no longer in the replay buffer");

        lock (_nameLock)
        {
            if (_pendingRequests >= MaxPendingSaves)
                return new StewardReplayResponse(StewardReplayStatus.Busy, "too many replays wait to be saved");
            if (_requestedIds.Contains(request.ReplayId) || ReplayIdFileExists(request.ReplayId))
                return new StewardReplayResponse(StewardReplayStatus.Invalid, "the replayId is already in use");
            _requestedIds.Add(request.ReplayId);
            _pendingRequests++;
        }

        Hold();
        _ = Task.Run(() => SaveRequestedAsync(request, start, end));
        return new StewardReplayResponse(StewardReplayStatus.Accepted);
    }

    private bool ReplayIdFileExists(string replayId)
    {
        try
        {
            return Directory.Exists(_outputDirectory) && Directory.EnumerateFiles(_outputDirectory, $"replay_*_{replayId}.acreplay.zip").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // waits (without holding the command channel) until server time passed the window, then saves it and reports
    private async Task SaveRequestedAsync(StewardReplayRequest request, long start, long end)
    {
        string? path = null;
        try
        {
            while (_sessionManager.ServerTimeMilliseconds < end)
                await Task.Delay(WindowPoll, _stoppingToken);

            var late = end + LateUpdatesMs - _sessionManager.ServerTimeMilliseconds;
            if (late > 0) await Task.Delay(TimeSpan.FromMilliseconds(late), _stoppingToken);

            Directory.CreateDirectory(_outputDirectory);
            path = ReserveReplayPath(request.CarId, request.ReplayId);
            await WriteAsync(new ReplayWriterJob(path, start, end, (byte)request.CarId, request.Names));

            var archive = $"{path}.zip";
            Raise(new StewardReplaySaved(request.ReplayId, request.CarId, true, Path.GetFileName(archive), new FileInfo(archive).Length, null, start, end));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not save replay {ReplayId}", request.ReplayId);
            Raise(new StewardReplaySaved(request.ReplayId, request.CarId, false, null, null, ex.Message, start, end));
        }
        finally
        {
            lock (_nameLock)
            {
                if (path != null) _reservedPaths.Remove(path);
                _requestedIds.Remove(request.ReplayId);
                _pendingRequests--;
            }

            Release();
        }
    }

    private void Raise(StewardReplaySaved saved)
    {
        try
        {
            Saved?.Invoke(this, saved);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Handling the saved replay {ReplayId} failed", saved.ReplayId);
        }
    }

    // replay_<time>_<car>_<replayId>.acreplay; the replayId is unique, so the name is too
    private string ReserveReplayPath(int carId, string replayId)
    {
        var path = Path.Join(_outputDirectory, $"replay_{DateTime.Now:yyyyMMdd'T'HHmmss}_{carId}_{replayId}.acreplay");
        lock (_nameLock)
        {
            if (File.Exists($"{path}.zip") || !_reservedPaths.Add(path))
                throw new IOException("the replay file already exists");
        }

        return path;
    }

    private void WriterLoop(CancellationToken stoppingToken)
    {
        PruneSavedReplays();
        while (!stoppingToken.IsCancellationRequested)
        {
            ReplayWriterJob? job = null;
            try
            {
                job = _writerJobChannel.Reader.ReadAsync(stoppingToken).AsTask().Result;
                var duration = (job.EndTime - job.StartTime) / 1000;
                using var _ = Operation.Time("Saving replay {Path} with requested duration {Duration} seconds", job.Path, duration);
                _replayWriter.WriteReplay(job.StartTime, job.EndTime, job.TargetSessionId, job.Path, job.Names);
                PruneSavedReplays();
                job.TaskCompletionSource.SetResult();
            }
            catch (Exception ex)
            {
                job?.TaskCompletionSource.SetException(ex);
            }
        }
    }

    private void PruneSavedReplays()
    {
        if (_maxSavedReplays == 0 || !Directory.Exists(_outputDirectory))
            return;

        try
        {
            // replays with a replayId in their name belong to ACPitwall, which prunes them itself
            var archives = new DirectoryInfo(_outputDirectory).EnumerateFiles("replay_*.acreplay.zip",
                new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(file => !ReplayDriverNames.IsManagedByAcpitwall(file.Name));
            foreach (var archive in archives.OrderByDescending(file => file.LastWriteTimeUtc)
                         .ThenByDescending(file => file.Name, StringComparer.Ordinal).Skip(_maxSavedReplays))
            {
                try
                {
                    archive.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "Could not delete old replay archive {Path}", archive.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not list replay archives in {Directory}", _outputDirectory);
        }
    }
}
