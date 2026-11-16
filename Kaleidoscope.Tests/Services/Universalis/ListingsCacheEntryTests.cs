using Kaleidoscope.Models.Universalis;
using Xunit;

namespace Kaleidoscope.Tests.Services.Universalis;

public class ListingsCacheEntryTests
{
    [Fact]
    public void AddListing_KeepsCheapestFiveSorted()
    {
        var entry = new ListingsCacheEntry();
        foreach (var price in new[] { 500, 100, 700, 300, 200, 600, 400 })
            entry.AddListing($"id{price}", price, 1, isHq: false);

        Assert.Equal(new List<int> { 100, 200, 300, 400, 500 }, entry.LowestPricesNq);
        Assert.False(entry.AddListing("expensive", 900, 1, isHq: false));
        Assert.True(entry.AddListing("cheap", 50, 1, isHq: false));
        Assert.Equal(new List<int> { 50, 100, 200, 300, 400 }, entry.LowestPricesNq);
    }

    [Fact]
    public void AddListing_IgnoresInvalidPrice()
    {
        var entry = new ListingsCacheEntry();

        Assert.False(entry.AddListing("a", 0, 1, isHq: false));
        Assert.Empty(entry.GetListings());
    }

    [Fact]
    public void AddListing_DuplicateIdIsIgnored()
    {
        var entry = new ListingsCacheEntry();

        Assert.True(entry.AddListing("a", 100, 1, isHq: false));
        Assert.False(entry.AddListing("a", 90, 1, isHq: false));
        Assert.False(entry.AddListing("a", 80, 1, isHq: true));

        Assert.Equal(new List<int> { 100 }, entry.LowestPricesNq);
        Assert.Empty(entry.LowestPricesHq);
    }

    [Fact]
    public void RemoveListing_ById()
    {
        var entry = new ListingsCacheEntry();
        entry.AddListing("a", 100, 2, isHq: false);
        entry.AddListing("b", 100, 2, isHq: false);
        entry.AddListing("c", 300, 1, isHq: true);

        Assert.True(entry.RemoveListing("b", 100, 2, isHq: false));
        Assert.True(entry.RemoveListing("c", 0, 0, isHq: false));

        Assert.Equal(new List<int> { 100 }, entry.LowestPricesNq);
        Assert.Empty(entry.LowestPricesHq);

        // "a" has a different known ID, so it must not match by price and quantity.
        Assert.False(entry.RemoveListing("b", 100, 2, isHq: false));
        Assert.Equal(new List<int> { 100 }, entry.LowestPricesNq);
    }

    [Fact]
    public void RemoveListing_NullId_MatchesPriceAndQuantity()
    {
        var entry = new ListingsCacheEntry();
        entry.AddListing(null, 100, 5, isHq: false);
        entry.AddListing(null, 100, 3, isHq: false);
        entry.AddListing(null, 200, 3, isHq: false);

        Assert.False(entry.RemoveListing(null, 100, 3, isHq: true));
        Assert.True(entry.RemoveListing(null, 100, 3, isHq: false));

        Assert.Equal(new List<(int, int)> { (100, 5), (200, 3) }, entry.GetListings());
    }

    [Fact]
    public void AddListing_KeepsQuantities()
    {
        var entry = new ListingsCacheEntry();
        entry.AddListing("a", 200, 99, isHq: false);
        entry.AddListing("b", 100, 0, isHq: false);

        Assert.Equal(new List<(int, int)> { (100, 1), (200, 99) }, entry.GetListings());
    }

    [Fact]
    public void GetListings_ReturnsBothQualities()
    {
        var entry = new ListingsCacheEntry();
        entry.AddListing("nq", 100, 2, isHq: false);
        entry.AddListing("hq", 150, 4, isHq: true);

        var listings = entry.GetListings();

        Assert.Equal(2, listings.Count);
        Assert.Contains((100, 2), listings);
        Assert.Contains((150, 4), listings);
        Assert.Equal(100, entry.LowestPrice);
    }

    [Fact]
    public void SetListings_KeepsCheapestValidListings()
    {
        var entry = new ListingsCacheEntry();
        entry.SetListings(new (string?, int, int)[]
        {
            ("a", 600, 1), ("b", 0, 1), ("c", 100, 10), ("d", 500, 1),
            ("e", 200, 1), ("f", 400, 1), ("g", 300, 1)
        }, isHq: true);

        Assert.Equal(new List<int> { 100, 200, 300, 400, 500 }, entry.LowestPricesHq);
        Assert.Contains((100, 10), entry.GetListings());
    }

    [Fact]
    public void SetPrices_UsesQuantityOne()
    {
        var entry = new ListingsCacheEntry();
        entry.SetPrices(new[] { 300, 100, 200 }, isHq: false);

        Assert.Equal(new List<(int, int)> { (100, 1), (200, 1), (300, 1) }, entry.GetListings());
        Assert.Equal(100, entry.MinPriceNq);
        Assert.Equal(200, entry.MedianPriceNq);
        Assert.Equal(200, entry.AveragePriceNq);
    }
}
