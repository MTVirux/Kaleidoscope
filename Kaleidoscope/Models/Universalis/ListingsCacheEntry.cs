namespace Kaleidoscope.Models.Universalis;

/// <summary>
/// Cached lowest listings for an item in a specific world.
/// Stores up to 5 cheapest listings per quality, with their quantities and listing IDs.
/// Thread-safe: written on the WebSocket thread and read from background threads.
/// </summary>
public sealed class ListingsCacheEntry
{
    /// <summary>Maximum number of listings to track per quality type.</summary>
    public const int MaxPricesPerType = 5;

    private readonly object _lock = new();
    private readonly List<(string? ListingId, int Price, int Quantity)> _listingsNq = new();
    private readonly List<(string? ListingId, int Price, int Quantity)> _listingsHq = new();
    private DateTime _lastUpdated;

    /// <summary>The item ID.</summary>
    public int ItemId { get; set; }

    /// <summary>The world ID.</summary>
    public int WorldId { get; set; }

    /// <summary>The lowest NQ listing prices (up to 5, sorted ascending). Empty if no NQ listings.</summary>
    public List<int> LowestPricesNq { get { lock (_lock) { return _listingsNq.Select(l => l.Price).ToList(); } } }

    /// <summary>The lowest HQ listing prices (up to 5, sorted ascending). Empty if no HQ listings.</summary>
    public List<int> LowestPricesHq { get { lock (_lock) { return _listingsHq.Select(l => l.Price).ToList(); } } }

    /// <summary>When this cache entry was last updated.</summary>
    public DateTime LastUpdated
    {
        get { lock (_lock) { return _lastUpdated; } }
        set { lock (_lock) { _lastUpdated = value; } }
    }

    /// <summary>The lowest NQ listing price (0 if no NQ listings).</summary>
    public int MinPriceNq { get { lock (_lock) { return GetMin(_listingsNq); } } }

    /// <summary>The lowest HQ listing price (0 if no HQ listings).</summary>
    public int MinPriceHq { get { lock (_lock) { return GetMin(_listingsHq); } } }

    /// <summary>
    /// Gets the average of the lowest prices for NQ listings.
    /// Returns 0 if no listings exist.
    /// </summary>
    public double AveragePriceNq { get { lock (_lock) { return GetAverage(_listingsNq); } } }

    /// <summary>
    /// Gets the average of the lowest prices for HQ listings.
    /// Returns 0 if no listings exist.
    /// </summary>
    public double AveragePriceHq { get { lock (_lock) { return GetAverage(_listingsHq); } } }

    /// <summary>
    /// Gets the median of the lowest prices for NQ listings.
    /// More robust against outliers than average.
    /// </summary>
    public double MedianPriceNq { get { lock (_lock) { return GetMedian(_listingsNq); } } }

    /// <summary>
    /// Gets the median of the lowest prices for HQ listings.
    /// More robust against outliers than average.
    /// </summary>
    public double MedianPriceHq { get { lock (_lock) { return GetMedian(_listingsHq); } } }

    /// <summary>
    /// Gets the absolute lowest price (either NQ or HQ).
    /// Returns 0 if no listings exist.
    /// </summary>
    public int LowestPrice
    {
        get
        {
            lock (_lock)
            {
                var nq = GetMin(_listingsNq);
                var hq = GetMin(_listingsHq);
                if (nq == 0) return hq;
                if (hq == 0) return nq;
                return Math.Min(nq, hq);
            }
        }
    }

    private static int GetMin(List<(string? ListingId, int Price, int Quantity)> listings)
        => listings.Count > 0 ? listings[0].Price : 0;

    private static double GetAverage(List<(string? ListingId, int Price, int Quantity)> listings)
        => listings.Count > 0 ? listings.Average(l => l.Price) : 0;

    private static double GetMedian(List<(string? ListingId, int Price, int Quantity)> listings)
    {
        if (listings.Count == 0) return 0;
        int mid = listings.Count / 2;
        return listings.Count % 2 == 0
            ? (listings[mid - 1].Price + listings[mid].Price) / 2.0
            : listings[mid].Price;
    }

    /// <summary>
    /// Adds a listing to the appropriate quality list, keeping it sorted by price and capped at
    /// <see cref="MaxPricesPerType"/>.
    /// </summary>
    /// <returns>True if the listing was kept.</returns>
    public bool AddListing(string? listingId, int price, int quantity, bool isHq)
    {
        if (price <= 0) return false;
        if (quantity <= 0) quantity = 1;

        lock (_lock)
        {
            if (listingId != null && (IndexOfId(_listingsNq, listingId) >= 0 || IndexOfId(_listingsHq, listingId) >= 0))
                return false;

            var list = isHq ? _listingsHq : _listingsNq;
            var index = list.FindIndex(l => l.Price > price);
            if (index < 0) index = list.Count;
            list.Insert(index, (listingId, price, quantity));

            while (list.Count > MaxPricesPerType)
            {
                list.RemoveAt(list.Count - 1);
            }

            _lastUpdated = DateTime.UtcNow;
            return index < MaxPricesPerType;
        }
    }

    /// <summary>
    /// Removes a listing by ID, or else the first listing of that quality with the same price and quantity.
    /// </summary>
    /// <returns>True if a listing was removed.</returns>
    public bool RemoveListing(string? listingId, int price, int quantity, bool isHq)
    {
        if (quantity <= 0) quantity = 1;

        lock (_lock)
        {
            if (listingId != null)
            {
                if (RemoveAt(_listingsNq, IndexOfId(_listingsNq, listingId))) return true;
                if (RemoveAt(_listingsHq, IndexOfId(_listingsHq, listingId))) return true;
            }

            // A cached listing with a different known ID is a different listing.
            var list = isHq ? _listingsHq : _listingsNq;
            var index = list.FindIndex(l =>
                l.Price == price && l.Quantity == quantity && (listingId == null || l.ListingId == null));
            return RemoveAt(list, index);
        }
    }

    private static int IndexOfId(List<(string? ListingId, int Price, int Quantity)> listings, string listingId)
        => listings.FindIndex(l => l.ListingId == listingId);

    private static bool RemoveAt(List<(string? ListingId, int Price, int Quantity)> listings, int index)
    {
        if (index < 0) return false;
        listings.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// Replaces the listings of one quality (e.g., from an API response), keeping the cheapest valid ones.
    /// </summary>
    public void SetListings(IEnumerable<(string? ListingId, int Price, int Quantity)> listings, bool isHq)
    {
        var lowest = listings
            .Where(l => l.Price > 0)
            .Select(l => (l.ListingId, l.Price, Quantity: Math.Max(l.Quantity, 1)))
            .OrderBy(l => l.Price)
            .Take(MaxPricesPerType)
            .ToList();

        lock (_lock)
        {
            var list = isHq ? _listingsHq : _listingsNq;
            list.Clear();
            list.AddRange(lowest);
            _lastUpdated = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Adds a price with quantity 1 and no listing ID.
    /// </summary>
    /// <returns>True if the price was kept.</returns>
    public bool AddPrice(int price, bool isHq) => AddListing(null, price, 1, isHq);

    /// <summary>
    /// Replaces the prices of one quality, each with quantity 1 and no listing ID.
    /// </summary>
    public void SetPrices(IEnumerable<int> prices, bool isHq)
        => SetListings(prices.Select(p => (ListingId: (string?)null, Price: p, Quantity: 1)), isHq);

    /// <summary>
    /// Returns a snapshot of the cached listings of both qualities.
    /// </summary>
    public List<(int Price, int Quantity)> GetListings()
    {
        lock (_lock)
        {
            var result = new List<(int Price, int Quantity)>(_listingsNq.Count + _listingsHq.Count);
            foreach (var l in _listingsNq) result.Add((l.Price, l.Quantity));
            foreach (var l in _listingsHq) result.Add((l.Price, l.Quantity));
            return result;
        }
    }

    /// <summary>
    /// Returns whether this entry is stale (older than the specified threshold).
    /// </summary>
    public bool IsStale(TimeSpan threshold)
    {
        lock (_lock)
        {
            return DateTime.UtcNow - _lastUpdated > threshold;
        }
    }
}
