namespace AssettoServer.LoadTest;

/// <summary>The car stands for a while, times in ms.</summary>
internal readonly record struct Standstill(double At, double Length);

/// <summary>
/// Where a car is during a lap. The sectors have the same length and take the given times, so the car drives each at its own
/// constant speed; standing still makes it faster for the rest of the sector.
/// </summary>
internal sealed class LapTiming
{
    private readonly double[] _sectors;
    private readonly double[] _moving;
    private readonly Standstill[] _stops;

    public double Length { get; }

    private LapTiming(double[] sectors, double[] moving, Standstill[] stops)
    {
        _sectors = sectors;
        _moving = moving;
        _stops = stops;
        Length = sectors.Sum();
    }

    /// <returns>Null if a standstill takes (nearly) all of a sector or goes on after the lap.</returns>
    public static LapTiming? Create(double[] sectors, params Standstill[] stops)
    {
        var moving = new double[sectors.Length];
        double start = 0;
        for (int i = 0; i < sectors.Length; i++)
        {
            moving[i] = sectors[i] - Standing(stops, start, start + sectors[i]);
            if (moving[i] < sectors[i] * 0.05)
                return null;
            start += sectors[i];
        }

        return stops.Any(stop => stop.At + stop.Length > start) ? null : new LapTiming(sectors, moving, stops);
    }

    /// <summary>A lap in which the car stands at a place in the last sector, given as a share of the lap.</summary>
    public static LapTiming? CreateWithStopAt(double[] sectors, double place, double length)
    {
        double share = place * sectors.Length - (sectors.Length - 1);
        double moving = sectors[^1] - length;
        if (share < 0 || moving <= 0)
            return null;
        return Create(sectors, new Standstill(sectors.Sum() - sectors[^1] + share * moving, length));
    }

    /// <summary>The first standstill of the lap (the pit stop).</summary>
    public Standstill Stop => _stops[0];

    /// <summary>When the sector (from 0) ends.</summary>
    public double SectorEnd(int sector) => _sectors.Take(sector + 1).Sum();

    /// <summary>The share of the lap driven after <paramref name="ms"/> and the speed in laps per ms.</summary>
    public (double Share, double Speed) At(double ms)
    {
        ms = Math.Clamp(ms, 0, Length);
        double start = 0;
        int sector = 0;
        while (sector < _sectors.Length - 1 && ms >= start + _sectors[sector])
            start += _sectors[sector++];

        double share = 1d / _sectors.Length;
        double driven = Math.Min(1, (ms - start - Standing(_stops, start, ms)) / _moving[sector]);
        bool stands = _stops.Any(stop => ms >= stop.At && ms < stop.At + stop.Length);
        return ((sector + driven) * share, stands ? 0 : share / _moving[sector]);
    }

    /// <summary>When the car has driven this share of the lap.</summary>
    public double TimeOf(double share)
    {
        double low = 0, high = Length;
        for (int i = 0; i < 50; i++)
        {
            double middle = (low + high) / 2;
            if (At(middle).Share < share)
                low = middle;
            else
                high = middle;
        }

        return high;
    }

    private static double Standing(Standstill[] stops, double from, double to) =>
        stops.Sum(stop => Math.Max(0, Math.Min(to, stop.At + stop.Length) - Math.Max(from, stop.At)));
}
