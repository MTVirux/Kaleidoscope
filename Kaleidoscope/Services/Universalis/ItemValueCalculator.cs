namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Pure item market-value maths over recorded sales and current listings.
/// Dalamud-free so the test project can compile it.
/// </summary>
public static class ItemValueCalculator
{
    /// <summary>How many of the newest sales are used when none fall inside the window.</summary>
    public const int FallbackSaleCount = 5;

    /// <summary>How many of the cheapest listings feed the listing value.</summary>
    public const int ListingSampleCount = 5;

    /// <summary>Effective (decayed) sale count at which sales and listings weigh the same.</summary>
    public const double FreshnessPivot = 2.0;

    /// <summary>
    /// Weighted median price. Ignores samples with a non-positive price or weight.
    /// Returns 0 when there are no usable samples.
    /// </summary>
    public static int WeightedMedian(IReadOnlyList<(int Price, double Weight)> samples)
    {
        var sorted = samples
            .Where(s => s.Price > 0 && s.Weight > 0)
            .OrderBy(s => s.Price)
            .ToList();
        if (sorted.Count == 0) return 0;

        var half = sorted.Sum(s => s.Weight) / 2;
        var tolerance = half * 1e-9;
        double cumulative = 0;
        for (var i = 0; i < sorted.Count - 1; i++)
        {
            cumulative += sorted[i].Weight;
            if (Math.Abs(cumulative - half) <= tolerance)
                return Midpoint(sorted[i].Price, sorted[i + 1].Price);
            if (cumulative > half)
                return sorted[i].Price;
        }

        return sorted[^1].Price;
    }

    /// <summary>
    /// Sales value: median weighted by quantity and by recency (halving every
    /// <paramref name="halfLifeTicks"/>) over sales inside the window, or over the newest
    /// <see cref="FallbackSaleCount"/> sales when none are that recent. EffectiveCount is the sum of
    /// the recency weights, so it grows with both how many sales there are and how fresh they are.
    /// </summary>
    public static (int Value, double EffectiveCount) SalesValue(
        IEnumerable<(int Price, int Quantity, long TimestampTicks)> sales,
        long nowTicks, long windowTicks, long halfLifeTicks)
    {
        var valid = sales.Where(s => s.Price > 0).ToList();
        var cutoff = nowTicks - windowTicks;
        var chosen = valid.Where(s => s.TimestampTicks >= cutoff).ToList();
        if (chosen.Count == 0)
            chosen = valid.OrderByDescending(s => s.TimestampTicks).Take(FallbackSaleCount).ToList();
        if (chosen.Count == 0) return (0, 0);

        // Median weights are relative to the newest sale so very old fallback sales don't decay to zero.
        var newest = chosen.Max(s => s.TimestampTicks);
        var samples = new List<(int Price, double Weight)>(chosen.Count);
        double effectiveCount = 0;
        foreach (var sale in chosen)
        {
            effectiveCount += Decay(nowTicks - sale.TimestampTicks, halfLifeTicks);
            samples.Add((sale.Price, Math.Max(sale.Quantity, 1) * Decay(newest - sale.TimestampTicks, halfLifeTicks)));
        }

        return (WeightedMedian(samples), effectiveCount);
    }

    /// <summary>
    /// Listing value: quantity-weighted median of the <see cref="ListingSampleCount"/> cheapest
    /// listings, so a single outlier listing can't drag it down. Returns 0 without listings.
    /// </summary>
    public static int ListingValue(IEnumerable<(int Price, int Quantity)> listings)
    {
        var cheapest = listings
            .Where(l => l.Price > 0)
            .OrderBy(l => l.Price)
            .Take(ListingSampleCount)
            .Select(l => (l.Price, Weight: (double)Math.Max(l.Quantity, 1)))
            .ToList();
        return WeightedMedian(cheapest);
    }

    /// <summary>Share of the value that comes from sales: n / (n + pivot).</summary>
    public static double SalesWeight(double effectiveCount)
        => effectiveCount <= 0 ? 0 : effectiveCount / (effectiveCount + FreshnessPivot);

    /// <summary>
    /// Item value: blends the sales value and the listing value by sales freshness, never above the
    /// listing value. Uses whichever exists when only one does; 0 when neither does.
    /// </summary>
    public static int ComputeValue(
        IEnumerable<(int Price, int Quantity, long TimestampTicks)> sales,
        IEnumerable<(int Price, int Quantity)> listings,
        long nowTicks, long windowTicks, long halfLifeTicks)
    {
        var (salesValue, effectiveCount) = SalesValue(sales, nowTicks, windowTicks, halfLifeTicks);
        var listingValue = ListingValue(listings);

        if (listingValue <= 0) return salesValue;
        if (salesValue <= 0) return listingValue;

        var salesWeight = SalesWeight(effectiveCount);
        var blended = salesWeight * salesValue + (1 - salesWeight) * listingValue;
        return (int)Math.Round(Math.Min(blended, listingValue), MidpointRounding.AwayFromZero);
    }

    private static double Decay(long ageTicks, long halfLifeTicks)
        => halfLifeTicks <= 0 ? 1 : Math.Pow(0.5, Math.Max(ageTicks, 0) / (double)halfLifeTicks);

    private static int Midpoint(int a, int b)
        => (int)Math.Round((a + (long)b) / 2.0, MidpointRounding.AwayFromZero);
}
