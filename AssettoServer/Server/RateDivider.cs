using System;

namespace AssettoServer.Server;

/// <summary>
/// Picks the ticks of the main loop on which work with a lower rate is due, e.g. AI traffic while the loop runs faster.
/// The ticks of each item are spread evenly, also when the rates do not divide, and consecutive items are due on
/// different ticks, so that every tick gets about the same share of the work.
/// </summary>
public sealed class RateDivider
{
    private readonly int _tickRateHz;
    private readonly int _rateHz;
    private int _phase;

    /// <param name="tickRateHz">Rate of the main loop</param>
    /// <param name="rateHz">Rate of the work; at or above the tick rate it is due on every tick</param>
    public RateDivider(int tickRateHz, int rateHz)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tickRateHz, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rateHz, 1);

        _tickRateHz = tickRateHz;
        _rateHz = Math.Min(rateHz, tickRateHz);
        _phase = tickRateHz - _rateHz;
    }

    /// <summary>Call once at the start of every tick.</summary>
    public void NextTick() => _phase = (_phase + _rateHz) % _tickRateHz;

    /// <summary>Whether an item is due on the current tick. Number the items consecutively from 0; item 0 is due on the first tick.</summary>
    public bool IsDue(int item) => (_phase + (long)item * _rateHz) % _tickRateHz < _rateHz;
}
