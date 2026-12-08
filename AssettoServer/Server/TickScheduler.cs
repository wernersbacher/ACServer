using System;
using System.Diagnostics;
using System.Threading;

namespace AssettoServer.Server;

public enum TickWaitKind
{
    Done,
    Sleep,
    Spin
}

public readonly record struct TickWaitStep(TickWaitKind Kind, int SleepMs = 0);

/// <summary>
/// Schedule of the main loop. Tick times are derived from an anchor that moves by exactly one second every
/// <see cref="RateHz"/> ticks instead of adding a rounded period, so the long-term rate matches the configured rate
/// exactly. A server that falls more than one period behind is realigned instead of catching up with a burst of ticks.
/// </summary>
public sealed class TickScheduler
{
    /// <summary>
    /// With a fine sleep (Linux) the loop stops waiting when less than this is left, so the tick error stays within
    /// about half a millisecond without spinning.
    /// </summary>
    public const double FineSleepToleranceMs = 0.5;

    /// <summary>
    /// With a coarse sleep (Windows) the last part of the wait yields the thread instead of sleeping.
    /// </summary>
    public const double CoarseSpinWindowMs = 2;

    public int RateHz { get; }
    public long Frequency { get; }
    public bool CoarseSleep { get; }

    private readonly Func<long> _clock;
    private readonly Action<int> _sleep;
    private readonly Action _spin;
    private long _anchor;
    private int _ticksSinceAnchor;

    public TickScheduler(int rateHz, Func<long> clock, long frequency, bool coarseSleep, Action<int> sleep, Action spin)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rateHz, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, rateHz);

        RateHz = rateHz;
        Frequency = frequency;
        CoarseSleep = coarseSleep;
        _clock = clock;
        _sleep = sleep;
        _spin = spin;
        _anchor = clock();
    }

    public static TickScheduler Create(int rateHz)
        => new(rateHz, Stopwatch.GetTimestamp, Stopwatch.Frequency, OperatingSystem.IsWindows(), Thread.Sleep, () => Thread.Yield());

    public static int GetEffectiveRateHz(int? serverTickRateHz, int refreshRateHz) => serverTickRateHz ?? refreshRateHz;

    /// <summary>
    /// Timestamp at which the next tick is due.
    /// </summary>
    public long NextTick => _anchor + _ticksSinceAnchor * Frequency / RateHz;

    /// <summary>
    /// Length of one period in clock units, rounded down.
    /// </summary>
    public long Period => Frequency / RateHz;

    public double ToMilliseconds(long duration) => duration * 1000.0 / Frequency;

    /// <summary>
    /// Makes the next tick due at <paramref name="now"/>.
    /// </summary>
    public void Reset(long now)
    {
        _anchor = now;
        _ticksSinceAnchor = 0;
    }

    public void Reset() => Reset(_clock());

    /// <summary>
    /// Marks the due tick as started at <paramref name="now"/> and schedules the following one.
    /// </summary>
    /// <returns>How far behind the schedule the server was when it had to be realigned, in clock units; 0 if it
    /// was on time or less than one period late.</returns>
    public long Advance(long now)
    {
        long late = now - NextTick;
        if (late > Period)
        {
            _anchor = now;
            _ticksSinceAnchor = 1;
            NormalizeAnchor();
            return late;
        }

        _ticksSinceAnchor++;
        NormalizeAnchor();
        return 0;
    }

    /// <summary>
    /// Decides how to wait for the next tick when <paramref name="remaining"/> clock units are left.
    /// </summary>
    public static TickWaitStep GetWaitStep(long remaining, long frequency, bool coarseSleep)
    {
        if (remaining <= 0)
            return new TickWaitStep(TickWaitKind.Done);

        double remainingMs = remaining * 1000.0 / frequency;
        if (coarseSleep)
        {
            double sleepMs = Math.Floor(remainingMs - CoarseSpinWindowMs);
            return sleepMs >= 1
                ? new TickWaitStep(TickWaitKind.Sleep, (int)Math.Min(sleepMs, int.MaxValue))
                : new TickWaitStep(TickWaitKind.Spin);
        }

        if (remainingMs < FineSleepToleranceMs)
            return new TickWaitStep(TickWaitKind.Done);

        return new TickWaitStep(TickWaitKind.Sleep, (int)Math.Min(Math.Round(remainingMs, MidpointRounding.AwayFromZero), int.MaxValue));
    }

    /// <summary>
    /// Waits until the next tick is due and schedules the one after it.
    /// </summary>
    /// <returns>See <see cref="Advance"/>.</returns>
    public long WaitForNextTick()
    {
        while (true)
        {
            long now = _clock();
            long remaining = NextTick - now;

            // A legitimate schedule is never more than one period ahead, so the clock must have jumped backwards
            if (remaining > 2 * Period)
            {
                Reset(now);
                remaining = 0;
            }

            var step = GetWaitStep(remaining, Frequency, CoarseSleep);
            switch (step.Kind)
            {
                case TickWaitKind.Done:
                    return Advance(now);
                case TickWaitKind.Sleep:
                    _sleep(step.SleepMs);
                    break;
                default:
                    _spin();
                    break;
            }
        }
    }

    private void NormalizeAnchor()
    {
        if (_ticksSinceAnchor >= RateHz)
        {
            _anchor += Frequency;
            _ticksSinceAnchor -= RateHz;
        }
    }
}
