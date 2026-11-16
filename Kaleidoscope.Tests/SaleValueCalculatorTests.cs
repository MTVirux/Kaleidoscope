using Kaleidoscope.Services.Universalis;
using Xunit;

namespace Kaleidoscope.Tests;

public class SaleValueCalculatorTests
{
    private static int Median(params (int Price, int Quantity)[] sales)
        => SaleValueCalculator.WeightedMedian(sales);

    // ── WeightedMedian ──────────────────────────────────────────────────

    [Fact]
    public void WeightedMedian_OddCount_ReturnsMiddlePrice()
        => Assert.Equal(200, Median((300, 1), (100, 1), (200, 1)));

    [Fact]
    public void WeightedMedian_LargeStackDominates()
        => Assert.Equal(50, Median((1000, 1), (900, 1), (50, 99)));

    [Fact]
    public void WeightedMedian_ExactEvenSplit_ReturnsRoundedMidpoint()
    {
        Assert.Equal(150, Median((100, 2), (200, 2)));
        Assert.Equal(101, Median((100, 1), (101, 1)));
    }

    [Fact]
    public void WeightedMedian_IgnoresNonPositivePrices()
        => Assert.Equal(300, Median((0, 50), (-10, 50), (300, 1)));

    [Fact]
    public void WeightedMedian_NonPositiveQuantity_CountsAsOne()
        => Assert.Equal(150, Median((100, 0), (200, -5)));

    [Fact]
    public void WeightedMedian_Empty_ReturnsZero()
        => Assert.Equal(0, Median());

    // ── ComputeValue ────────────────────────────────────────────────────

    [Fact]
    public void ComputeValue_UsesOnlySalesInsideWindow()
    {
        var sales = new (int, int, long)[]
        {
            (100, 1, 1000), (110, 1, 1001), (120, 1, 1002), // in window
            (5000, 10, 500), (6000, 10, 400),               // too old
        };

        Assert.Equal(110, SaleValueCalculator.ComputeValue(sales, cutoffTicks: 1000));
    }

    [Fact]
    public void ComputeValue_NothingInWindow_FallsBackToNewestFive()
    {
        var sales = new (int, int, long)[]
        {
            (100, 1, 10), (100, 1, 9), (300, 1, 8), (300, 1, 7), (300, 1, 6), // newest five
            (1, 100, 5), (1, 100, 4),                                         // older, ignored
        };

        Assert.Equal(300, SaleValueCalculator.ComputeValue(sales, cutoffTicks: 1000));
    }

    [Fact]
    public void ComputeValue_NoSales_ReturnsZero()
        => Assert.Equal(0, SaleValueCalculator.ComputeValue([], cutoffTicks: 1000));
}
