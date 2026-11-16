using Kaleidoscope.Services.Universalis;
using Xunit;

namespace Kaleidoscope.Tests.Services.Universalis;

public class ItemValueCalculatorTests
{
    private static readonly long Day = TimeSpan.FromDays(1).Ticks;
    private static readonly long Now = new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly long Window = 7 * Day;
    private static readonly long HalfLife = 3 * Day;

    private static (int Price, int Quantity, long TimestampTicks) Sale(int price, double daysAgo, int quantity = 1)
        => (price, quantity, Now - (long)(daysAgo * Day));

    private static (int Price, int Quantity) Listing(int price, int quantity = 1) => (price, quantity);

    private static int Value(
        IEnumerable<(int Price, int Quantity, long TimestampTicks)> sales,
        IEnumerable<(int Price, int Quantity)> listings)
        => ItemValueCalculator.ComputeValue(sales, listings, Now, Window, HalfLife);

    // ── WeightedMedian ──────────────────────────────────────────────────

    [Fact]
    public void WeightedMedian_OddCount_ReturnsMiddlePrice()
        => Assert.Equal(200, ItemValueCalculator.WeightedMedian([(300, 1), (100, 1), (200, 1)]));

    [Fact]
    public void WeightedMedian_HeavySampleDominates()
        => Assert.Equal(50, ItemValueCalculator.WeightedMedian([(1000, 1), (900, 1), (50, 99)]));

    [Fact]
    public void WeightedMedian_ExactEvenSplit_ReturnsRoundedMidpoint()
    {
        Assert.Equal(150, ItemValueCalculator.WeightedMedian([(100, 2), (200, 2)]));
        Assert.Equal(101, ItemValueCalculator.WeightedMedian([(100, 1), (101, 1)]));
    }

    [Fact]
    public void WeightedMedian_IgnoresNonPositivePriceAndWeight()
        => Assert.Equal(500, ItemValueCalculator.WeightedMedian([(0, 10), (-5, 10), (900, 0), (500, 1)]));

    [Fact]
    public void WeightedMedian_Empty_ReturnsZero()
        => Assert.Equal(0, ItemValueCalculator.WeightedMedian([]));

    // ── SalesValue ──────────────────────────────────────────────────────

    [Fact]
    public void SalesValue_RecentSalesOutweighOlderOnes()
    {
        var (value, _) = ItemValueCalculator.SalesValue([Sale(100, 0), Sale(200, 6)], Now, Window, HalfLife);
        Assert.Equal(100, value);
    }

    [Fact]
    public void SalesValue_WithoutDecay_IsPlainQuantityWeightedMedian()
    {
        var (value, _) = ItemValueCalculator.SalesValue([Sale(100, 0), Sale(200, 6)], Now, Window, halfLifeTicks: 0);
        Assert.Equal(150, value);
    }

    [Fact]
    public void SalesValue_EffectiveCount_ReflectsCountAndFreshness()
    {
        var (_, fresh) = ItemValueCalculator.SalesValue([Sale(100, 0), Sale(100, 0)], Now, Window, HalfLife);
        var (_, halfLifeOld) = ItemValueCalculator.SalesValue([Sale(100, 3)], Now, Window, HalfLife);
        Assert.Equal(2.0, fresh, 6);
        Assert.Equal(0.5, halfLifeOld, 6);
    }

    [Fact]
    public void SalesValue_FallsBackToNewestFive_WhenWindowIsEmpty()
    {
        var sales = new[] { Sale(999, 30), Sale(300, 10), Sale(300, 11), Sale(300, 12), Sale(300, 13), Sale(300, 14) };
        var (value, effectiveCount) = ItemValueCalculator.SalesValue(sales, Now, Window, HalfLife);
        Assert.Equal(300, value);
        Assert.True(effectiveCount < 0.5);
    }

    [Fact]
    public void SalesValue_VeryOldFallbackSales_StillProduceAValue()
    {
        var (value, _) = ItemValueCalculator.SalesValue([Sale(700, 1000)], Now, Window, TimeSpan.FromHours(12).Ticks);
        Assert.Equal(700, value);
    }

    // ── ListingValue ────────────────────────────────────────────────────

    [Fact]
    public void ListingValue_SingleCheapOutlier_DoesNotDragItDown()
        => Assert.Equal(10000, ItemValueCalculator.ListingValue(
            [Listing(1), Listing(10000), Listing(10000), Listing(10000), Listing(10000)]));

    [Fact]
    public void ListingValue_IsQuantityAware()
        => Assert.Equal(9000, ItemValueCalculator.ListingValue(
            [Listing(9000, 50), Listing(10000), Listing(10000), Listing(10000), Listing(10000)]));

    [Fact]
    public void ListingValue_OnlyUsesCheapestFive()
        => Assert.Equal(100, ItemValueCalculator.ListingValue(
            [Listing(100), Listing(100), Listing(100), Listing(1000), Listing(1000), Listing(5000, 999)]));

    // ── ComputeValue ────────────────────────────────────────────────────

    [Fact]
    public void ComputeValue_NoListings_UsesSalesValue()
        => Assert.Equal(1500, Value([Sale(1500, 1)], []));

    [Fact]
    public void ComputeValue_NoSales_UsesListingValue()
        => Assert.Equal(10000, Value([], [Listing(1), Listing(10000), Listing(10000), Listing(10000), Listing(10000)]));

    [Fact]
    public void ComputeValue_NoData_ReturnsZero()
        => Assert.Equal(0, Value([], []));

    [Fact]
    public void ComputeValue_PlentyOfFreshSales_IsMostlySalesValue()
    {
        var sales = Enumerable.Range(0, 20).Select(_ => Sale(1000, 0)).ToList();
        var value = Value(sales, [Listing(1200)]);
        Assert.InRange(value, 1000, 1020);
    }

    [Fact]
    public void ComputeValue_FewStaleSales_IsMostlyListingValue()
    {
        var value = Value([Sale(500, 6.9)], [Listing(1000)]);
        Assert.InRange(value, 900, 1000);
    }

    [Fact]
    public void ComputeValue_NeverAboveListingValue()
    {
        var sales = Enumerable.Range(0, 20).Select(_ => Sale(5000, 0)).ToList();
        Assert.Equal(1000, Value(sales, [Listing(1000), Listing(1000), Listing(1000)]));
    }

    [Fact]
    public void ComputeValue_CapIgnoresSingleCheapOutlierListing()
    {
        var sales = Enumerable.Range(0, 20).Select(_ => Sale(9000, 0)).ToList();
        var value = Value(sales, [Listing(1), Listing(10000), Listing(10000), Listing(10000), Listing(10000)]);
        Assert.InRange(value, 9000, 9200);
    }
}
