using System;

namespace AssettoServer.Server;

/// <summary>
/// Estimates round trip time and clock offset of a client from ping/pong samples.
/// The offset is taken from the sample with the lowest round trip time in a sliding window, because it is the
/// least distorted by queueing, and the published offset follows it by at most <see cref="MaxSlewMs"/> per sample.
/// A persistent offset change that cannot be explained by latency (e.g. the client clock jumped) is applied at once
/// after <see cref="StepConfirmSamples"/> consecutive samples agree on it.
/// All timestamps are milliseconds; server times may wrap around 32 bits like the times sent over the network.
/// </summary>
public sealed class ClockSync
{
    public const int DefaultWindowSize = 16;
    public const int DefaultMaxSlewMs = 4;
    public const int MaxRoundTripTimeMs = 10_000;
    public const int StepConfirmSamples = 3;
    /// <summary>
    /// Extra tolerance on top of half the round trip time before a sample counts as inconsistent with the current offset.
    /// </summary>
    public const int StepToleranceMs = 50;
    /// <summary>
    /// Number of samples <see cref="RecentPing"/> is the median of.
    /// </summary>
    public const int RecentPingSamples = 3;

    private readonly Sample[] _window;
    private readonly Sample[] _stepCandidates = new Sample[StepConfirmSamples];
    private readonly int[] _medianBuffer;
    private readonly int[] _recentRoundTripTimes = new int[RecentPingSamples];
    private int _recentNext;
    private int _windowCount;
    private int _windowNext;
    private int _stepCount;
    private int _stepSign;
    private uint _lastSendTime;

    public int WindowSize { get; }
    /// <summary>
    /// Maximum change of the published offset per sample, 0 or less means unlimited.
    /// </summary>
    public int MaxSlewMs { get; }
    public bool HasEstimate { get; private set; }
    /// <summary>
    /// Median round trip time of the samples in the window.
    /// </summary>
    public int RoundTripTimeMs { get; private set; }
    public ushort Ping => (ushort)Math.Clamp(RoundTripTimeMs, 0, ushort.MaxValue);
    /// <summary>
    /// Median round trip time of the last <see cref="RecentPingSamples"/> accepted samples, including step candidates.
    /// Follows a changed latency after two samples, while a single spike never shows. Missing samples count as 0, so it
    /// is 0 after the first sample and the lower of the two after the second.
    /// </summary>
    public ushort RecentPing { get; private set; }
    /// <summary>
    /// Server time minus client time, wrapping like the 32 bit network timestamps.
    /// </summary>
    public int Offset { get; private set; }
    public int AcceptedSamples { get; private set; }
    /// <summary>
    /// Round trip time of the last accepted sample, unsmoothed (ACPitwall's connection_quality takes its maximum and jitter).
    /// </summary>
    public int LastRoundTripTimeMs { get; private set; }

    public ClockSync(int windowSize = DefaultWindowSize, int maxSlewMs = DefaultMaxSlewMs)
    {
        WindowSize = Math.Max(1, windowSize);
        MaxSlewMs = maxSlewMs;
        _window = new Sample[WindowSize];
        _medianBuffer = new int[WindowSize];
    }

    public void Reset()
    {
        _windowCount = 0;
        _windowNext = 0;
        _stepCount = 0;
        _stepSign = 0;
        _lastSendTime = 0;
        HasEstimate = false;
        RoundTripTimeMs = 0;
        Offset = 0;
        AcceptedSamples = 0;
        LastRoundTripTimeMs = 0;
        Array.Clear(_recentRoundTripTimes);
        _recentNext = 0;
        RecentPing = 0;
    }

    /// <summary>
    /// Processes a pong.
    /// </summary>
    /// <param name="serverReceiveTime">Server time when the pong arrived</param>
    /// <param name="serverSendTime">Server send time of the ping, as echoed by the client</param>
    /// <param name="clientTime">Client time when the client answered</param>
    /// <returns>false if the sample was discarded (old, duplicate, from the future or with an absurd round trip time)</returns>
    public bool AddSample(long serverReceiveTime, uint serverSendTime, uint clientTime)
    {
        uint receiveTime = unchecked((uint)serverReceiveTime);
        int rtt = unchecked((int)(receiveTime - serverSendTime));
        if (rtt < 0 || rtt > MaxRoundTripTimeMs)
            return false;

        if (HasEstimate && unchecked((int)(serverSendTime - _lastSendTime)) <= 0)
            return false;

        _lastSendTime = serverSendTime;
        AcceptedSamples++;
        LastRoundTripTimeMs = rtt;
        UpdateRecentPing(rtt);

        var sample = new Sample(rtt, unchecked((int)(receiveTime - (uint)(rtt / 2) - clientTime)));

        if (!HasEstimate)
        {
            HasEstimate = true;
            AddToWindow(sample);
            Offset = sample.Offset;
            UpdateRoundTripTime();
            return true;
        }

        if (TryStep(sample))
            return true;

        AddToWindow(sample);
        UpdateRoundTripTime();

        int target = BestWindowSample().Offset;
        int diff = unchecked(target - Offset);
        if (MaxSlewMs > 0)
            diff = Math.Clamp(diff, -MaxSlewMs, MaxSlewMs);
        Offset = unchecked(Offset + diff);
        return true;
    }

    private bool TryStep(in Sample sample)
    {
        int deviation = unchecked(sample.Offset - Offset);
        // The true offset is within half the round trip time of a sample's offset, so a larger deviation means the current estimate is wrong
        if (Math.Abs((long)deviation) <= sample.RoundTripTime / 2 + StepToleranceMs)
        {
            // Only a sample at least as trustworthy (round trip time not higher) as a pending candidate refutes the
            // candidates. A slower sample is within tolerance merely because its tolerance is larger; letting it reset
            // the confirmation lets interleaved slow samples block a real step indefinitely.
            if (_stepCount > 0 && sample.RoundTripTime > MaxStepCandidateRoundTripTime())
                return false;

            _stepCount = 0;
            return false;
        }

        int sign = Math.Sign(deviation);
        if (_stepCount == 0 || sign != _stepSign)
        {
            _stepCount = 0;
            _stepSign = sign;
        }

        _stepCandidates[_stepCount++] = sample;
        if (_stepCount < StepConfirmSamples)
            return true;

        _windowCount = 0;
        _windowNext = 0;
        for (int i = 0; i < _stepCount; i++)
            AddToWindow(_stepCandidates[i]);
        _stepCount = 0;

        Offset = BestWindowSample().Offset;
        UpdateRoundTripTime();
        return true;
    }

    private int MaxStepCandidateRoundTripTime()
    {
        int max = 0;
        for (int i = 0; i < _stepCount; i++)
            max = Math.Max(max, _stepCandidates[i].RoundTripTime);
        return max;
    }

    private void AddToWindow(in Sample sample)
    {
        _window[_windowNext] = sample;
        _windowNext = (_windowNext + 1) % _window.Length;
        if (_windowCount < _window.Length)
            _windowCount++;
    }

    private Sample BestWindowSample()
    {
        // Iterate from oldest to newest so that the newest sample wins ties
        int start = (_windowNext - _windowCount + _window.Length) % _window.Length;
        Sample best = _window[start];
        for (int i = 1; i < _windowCount; i++)
        {
            var sample = _window[(start + i) % _window.Length];
            if (sample.RoundTripTime <= best.RoundTripTime)
                best = sample;
        }

        return best;
    }

    private void UpdateRoundTripTime()
    {
        for (int i = 0; i < _windowCount; i++)
            _medianBuffer[i] = _window[i].RoundTripTime;

        var span = _medianBuffer.AsSpan(0, _windowCount);
        span.Sort();
        RoundTripTimeMs = _windowCount % 2 == 1
            ? span[_windowCount / 2]
            : (span[_windowCount / 2 - 1] + span[_windowCount / 2]) / 2;
    }

    private void UpdateRecentPing(int rtt)
    {
        _recentRoundTripTimes[_recentNext] = rtt;
        _recentNext = (_recentNext + 1) % RecentPingSamples;

        Span<int> sorted = stackalloc int[RecentPingSamples];
        _recentRoundTripTimes.CopyTo(sorted);
        sorted.Sort();
        RecentPing = (ushort)Math.Clamp(sorted[RecentPingSamples / 2], 0, ushort.MaxValue);
    }

    private readonly record struct Sample(int RoundTripTime, int Offset);
}
