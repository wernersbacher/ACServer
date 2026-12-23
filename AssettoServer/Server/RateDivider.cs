using System;

namespace AssettoServer.Server;

/// <summary>
/// Picks the ticks of the main loop on which work with a lower rate is due, e.g. AI traffic at the client send rate while
/// the loop runs faster. The picked ticks are spread evenly, also when the rates do not divide.
/// </summary>
public sealed class RateDivider
{
    private readonly int _tickRateHz;
    private readonly int _rateHz;
    private int _accumulated;

    /// <param name="tickRateHz">Rate of the main loop</param>
    /// <param name="rateHz">Rate of the work; at or above the tick rate it is due on every tick</param>
    public RateDivider(int tickRateHz, int rateHz)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tickRateHz, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rateHz, 1);

        _tickRateHz = tickRateHz;
        _rateHz = Math.Min(rateHz, tickRateHz);
        _accumulated = tickRateHz - _rateHz;
    }

    /// <summary>Call once per tick. The first tick is always due.</summary>
    public bool Next()
    {
        _accumulated += _rateHz;
        if (_accumulated < _tickRateHz) return false;

        _accumulated -= _tickRateHz;
        return true;
    }
}
