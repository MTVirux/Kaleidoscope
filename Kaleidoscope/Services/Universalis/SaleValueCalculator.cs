namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Pure market-value maths over recorded sales. Dalamud-free so the test project can compile it.
/// </summary>
public static class SaleValueCalculator
{
    /// <summary>How many of the newest sales are used when none fall inside the window.</summary>
    public const int FallbackSaleCount = 5;

    /// <summary>
    /// Quantity-weighted median unit price. Ignores sales with a non-positive price and treats a
    /// non-positive quantity as 1. Returns 0 when there are no usable sales.
    /// </summary>
    public static int WeightedMedian(IReadOnlyList<(int Price, int Quantity)> sales)
    {
        var sorted = sales
            .Where(s => s.Price > 0)
            .Select(s => (s.Price, Quantity: Math.Max(s.Quantity, 1)))
            .OrderBy(s => s.Price)
            .ToList();
        if (sorted.Count == 0) return 0;

        var total = sorted.Sum(s => (long)s.Quantity);
        long cumulative = 0;
        for (var i = 0; i < sorted.Count - 1; i++)
        {
            cumulative += sorted[i].Quantity;
            if (cumulative * 2 > total)
                return sorted[i].Price;
            if (cumulative * 2 == total)
                return (int)Math.Round((sorted[i].Price + (long)sorted[i + 1].Price) / 2.0, MidpointRounding.AwayFromZero);
        }

        return sorted[^1].Price;
    }

    /// <summary>
    /// Value of an item from its sales: the weighted median of sales at or after
    /// <paramref name="cutoffTicks"/>, or of the newest <see cref="FallbackSaleCount"/> sales
    /// when none are that recent. Returns 0 when there are no sales.
    /// </summary>
    public static int ComputeValue(IEnumerable<(int Price, int Quantity, long TimestampTicks)> sales, long cutoffTicks)
    {
        var valid = sales.Where(s => s.Price > 0).ToList();
        var inWindow = valid.Where(s => s.TimestampTicks >= cutoffTicks).ToList();
        var chosen = inWindow.Count > 0
            ? inWindow
            : valid.OrderByDescending(s => s.TimestampTicks).Take(FallbackSaleCount).ToList();

        return WeightedMedian(chosen.Select(s => (s.Price, s.Quantity)).ToList());
    }
}
