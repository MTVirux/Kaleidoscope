using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using OtterGui.Services;
using Kaleidoscope.Services.Database;

namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Cache service for sale price and item value lookups with TTL support.
/// Provides cache-first access to <see cref="KaleidoscopeDbService.GetMostRecentSalePrice"/>,
/// <see cref="KaleidoscopeDbService.GetMostRecentSalePriceForWorld"/>, and item values computed by
/// <see cref="ItemValueCalculator"/> to avoid repeated DB queries.
/// </summary>
/// <remarks>
/// <para>
/// The most-recent-sale lookups feed outlier filtering during render loops. These lookups were
/// previously hitting the DB directly on every frame, causing significant performance overhead.
/// </para>
/// <para>
/// Item values (used for inventory valuation) blend recorded sales with current listings, and are
/// cached per item and per scope, where the scope is the sale window, the sale half-life and the
/// world filters. Different price-match modes therefore never share an entry.
/// </para>
/// <para>
/// Cache entries have a configurable TTL (default 30 seconds) after which they become stale.
/// Stale entries are refreshed on next access. WebSocket sale events can update the most-recent-sale
/// caches directly and invalidate the affected item values. Listing changes are picked up via the TTL.
/// </para>
/// </remarks>
public sealed class SalePriceCacheService : IService, IDisposable
{
    private readonly IPluginLog _log;
    private readonly KaleidoscopeDbService _dbService;
    private readonly ListingsService _listingsService;
    private readonly ConfigurationService _configService;

    private readonly ConcurrentDictionary<(int ItemId, bool IsHq), SalePriceCacheEntry> _globalSaleCache = new();
    private readonly ConcurrentDictionary<(int ItemId, int WorldId, bool IsHq), SalePriceCacheEntry> _worldSaleCache = new();
    private readonly ConcurrentDictionary<(int ItemId, string Scope), ItemValueCacheEntry> _itemValueCache = new();
    private readonly ConcurrentDictionary<(int ItemId, bool IsHq), byte> _globalRefreshInFlight = new();
    private readonly ConcurrentDictionary<(int ItemId, int WorldId, bool IsHq), byte> _worldRefreshInFlight = new();
    
    private long _cacheHits;
    private long _cacheMisses;
    private long _dbFetches;
    private long _version;
    
    private const int DefaultTtlSeconds = 30;
    private const int MaxCacheEntries = 20000;
    
    public int TtlSeconds { get; set; } = DefaultTtlSeconds;
    
    public SalePriceCacheService(
        IPluginLog log,
        KaleidoscopeDbService dbService,
        ListingsService listingsService,
        ConfigurationService configService)
    {
        _log = log;
        _dbService = dbService;
        _listingsService = listingsService;
        _configService = configService;
        LogService.Debug(LogCategory.Cache, "[SalePriceCache] Service initialized");
    }
    
    public long CacheHits => Interlocked.Read(ref _cacheHits);
    
    public long CacheMisses => Interlocked.Read(ref _cacheMisses);
    
    public long DbFetches => Interlocked.Read(ref _dbFetches);

    /// <summary>
    /// Monotonic content version. Bumped whenever cached prices change so memoized consumers
    /// can rebuild once a background refresh lands.
    /// </summary>
    public long Version => Interlocked.Read(ref _version);
    
    public int GlobalCacheCount => _globalSaleCache.Count;
    
    public int WorldCacheCount => _worldSaleCache.Count;
    
    public int BatchCacheCount => _itemValueCache.Count;
    
    /// <summary>Cache hit rate as a percentage (0-100).</summary>
    public double HitRate
    {
        get
        {
            var total = CacheHits + CacheMisses;
            return total > 0 ? (CacheHits * 100.0 / total) : 0;
        }
    }
    
    /// <summary>
    /// Gets the most recent sale price for an item.
    /// Serves cached (possibly stale) values and refreshes from DB off-thread; never blocks the caller.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <param name="isHq">Whether to get HQ price.</param>
    /// <returns>The most recent sale price, or 0 if not found or not yet cached.</returns>
    public int GetMostRecentSalePrice(int itemId, bool isHq)
    {
        var key = (itemId, isHq);

        if (_globalSaleCache.TryGetValue(key, out var entry))
        {
            if (!entry.IsExpired(TtlSeconds))
            {
                Interlocked.Increment(ref _cacheHits);
                return entry.Price;
            }

            // Stale - serve the old value and refresh off-thread so draw paths never block on the DB.
            Interlocked.Increment(ref _cacheMisses);
            RefreshGlobalPriceAsync(key);
            return entry.Price;
        }

        Interlocked.Increment(ref _cacheMisses);
        RefreshGlobalPriceAsync(key);
        return 0;
    }

    private void RefreshGlobalPriceAsync((int ItemId, bool IsHq) key)
    {
        if (_dbService == null) return;
        if (!_globalRefreshInFlight.TryAdd(key, 0)) return;

        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Increment(ref _dbFetches);
                var price = _dbService.GetMostRecentSalePrice(key.ItemId, key.IsHq);
                _globalSaleCache[key] = new SalePriceCacheEntry(price);
                Interlocked.Increment(ref _version);

                if (_globalSaleCache.Count > MaxCacheEntries)
                    EvictOldestEntries(_globalSaleCache, MaxCacheEntries / 10);
            }
            finally
            {
                _globalRefreshInFlight.TryRemove(key, out _);
            }
        });
    }
    
    /// <summary>
    /// Updates the global sale price cache directly (e.g., from WebSocket events).
    /// </summary>
    public void UpdateGlobalSalePrice(int itemId, bool isHq, int price)
    {
        if (price <= 0) return;
        var key = (itemId, isHq);
        _globalSaleCache[key] = new SalePriceCacheEntry(price);
        Interlocked.Increment(ref _version);
    }
    
    /// <summary>
    /// Gets the most recent sale price for an item on a specific world.
    /// Serves cached (possibly stale) values and refreshes from DB off-thread; never blocks the caller.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <param name="worldId">The world ID.</param>
    /// <param name="isHq">Whether to get HQ price.</param>
    /// <returns>The most recent sale price, or 0 if not found or not yet cached.</returns>
    public int GetMostRecentSalePriceForWorld(int itemId, int worldId, bool isHq)
    {
        var key = (itemId, worldId, isHq);

        if (_worldSaleCache.TryGetValue(key, out var entry))
        {
            if (!entry.IsExpired(TtlSeconds))
            {
                Interlocked.Increment(ref _cacheHits);
                return entry.Price;
            }

            // Stale - serve the old value and refresh off-thread so draw paths never block on the DB.
            Interlocked.Increment(ref _cacheMisses);
            RefreshWorldPriceAsync(key);
            return entry.Price;
        }

        Interlocked.Increment(ref _cacheMisses);
        RefreshWorldPriceAsync(key);
        return 0;
    }

    private void RefreshWorldPriceAsync((int ItemId, int WorldId, bool IsHq) key)
    {
        if (_dbService == null) return;
        if (!_worldRefreshInFlight.TryAdd(key, 0)) return;

        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Increment(ref _dbFetches);
                var price = _dbService.GetMostRecentSalePriceForWorld(key.ItemId, key.WorldId, key.IsHq);
                _worldSaleCache[key] = new SalePriceCacheEntry(price);
                Interlocked.Increment(ref _version);

                if (_worldSaleCache.Count > MaxCacheEntries)
                    EvictOldestEntries(_worldSaleCache, MaxCacheEntries / 10);
            }
            finally
            {
                _worldRefreshInFlight.TryRemove(key, out _);
            }
        });
    }
    
    /// <summary>
    /// Updates the world-specific sale price cache directly (e.g., from WebSocket events).
    /// </summary>
    public void UpdateWorldSalePrice(int itemId, int worldId, bool isHq, int price)
    {
        if (price <= 0) return;
        var key = (itemId, worldId, isHq);
        _worldSaleCache[key] = new SalePriceCacheEntry(price);
        Interlocked.Increment(ref _version);
    }
    
    /// <summary>
    /// Gets the market value of multiple items, blending recent sales (NQ and HQ combined) with
    /// current listings via <see cref="ItemValueCalculator"/>.
    /// Cache-first: returns cached values if within TTL, computes missing/expired ones synchronously
    /// from the DB, so only call this from background threads.
    /// </summary>
    /// <param name="itemIds">Item IDs to get values for.</param>
    /// <param name="includedWorldIds">Optional world filter.</param>
    /// <param name="excludedWorldIds">Optional world exclusion filter.</param>
    /// <returns>Dictionary of itemId -> value, only for items with a value above 0.</returns>
    public Dictionary<int, int> GetItemValues(
        IEnumerable<int> itemIds,
        IEnumerable<int>? includedWorldIds = null,
        IEnumerable<int>? excludedWorldIds = null)
    {
        var result = new Dictionary<int, int>();
        var settings = _configService.Config.PriceTracking;
        var windowDays = Math.Clamp(settings.SaleValueWindowDays, 1, 30);
        var halfLifeDays = Math.Clamp(settings.SaleHalfLifeDays, 0.5, 30);
        var included = NormalizeWorldIds(includedWorldIds);
        var excluded = NormalizeWorldIds(excludedWorldIds);
        var scope = $"{windowDays}|h:{halfLifeDays}|i:{FormatWorldIds(included)}|e:{FormatWorldIds(excluded)}";
        var missingItems = new List<int>();

        foreach (var itemId in itemIds)
        {
            if (_itemValueCache.TryGetValue((itemId, scope), out var entry) && !entry.IsExpired(TtlSeconds))
            {
                if (entry.Value > 0)
                    result[itemId] = entry.Value;
                Interlocked.Increment(ref _cacheHits);
            }
            else
            {
                missingItems.Add(itemId);
                Interlocked.Increment(ref _cacheMisses);
            }
        }

        if (missingItems.Count > 0 && _dbService != null)
        {
            Interlocked.Increment(ref _dbFetches);
            var sales = _dbService.GetSaleSamples(missingItems, included, excluded);
            var listings = _listingsService.GetListingSamples(missingItems, included, excluded);
            var nowTicks = DateTime.UtcNow.Ticks;
            var windowTicks = TimeSpan.FromDays(windowDays).Ticks;
            var halfLifeTicks = TimeSpan.FromDays(halfLifeDays).Ticks;

            // Items without data are cached as 0 so they are not refetched on every call
            foreach (var itemId in missingItems)
            {
                var value = ItemValueCalculator.ComputeValue(
                    sales.GetValueOrDefault(itemId) ?? [],
                    listings.GetValueOrDefault(itemId) ?? [],
                    nowTicks, windowTicks, halfLifeTicks);
                _itemValueCache[(itemId, scope)] = new ItemValueCacheEntry(value);
                if (value > 0)
                    result[itemId] = value;
            }
        }

        if (_itemValueCache.Count > MaxCacheEntries)
        {
            EvictOldestItemValueEntries(MaxCacheEntries / 10);
        }

        return result;
    }

    /// <summary>
    /// Drops cached item values for the given items in every scope (e.g., after new sales are recorded).
    /// </summary>
    public void InvalidateItemValues(IEnumerable<int> itemIds)
    {
        var ids = itemIds.ToHashSet();
        if (ids.Count == 0) return;

        var removed = false;
        foreach (var key in _itemValueCache.Keys)
        {
            if (ids.Contains(key.ItemId) && _itemValueCache.TryRemove(key, out _))
                removed = true;
        }

        if (removed)
            Interlocked.Increment(ref _version);
    }

    public void Clear()
    {
        _globalSaleCache.Clear();
        _worldSaleCache.Clear();
        _itemValueCache.Clear();
        Interlocked.Increment(ref _version);
        LogService.Debug(LogCategory.Cache, "[SalePriceCache] All caches cleared");
    }

    public void InvalidateItem(int itemId)
    {
        _globalSaleCache.TryRemove((itemId, false), out _);
        _globalSaleCache.TryRemove((itemId, true), out _);

        var itemValueKeysToRemove = _itemValueCache.Keys.Where(k => k.ItemId == itemId).ToList();
        foreach (var key in itemValueKeysToRemove)
        {
            _itemValueCache.TryRemove(key, out _);
        }

        var worldKeysToRemove = _worldSaleCache.Keys.Where(k => k.ItemId == itemId).ToList();
        foreach (var key in worldKeysToRemove)
        {
            _worldSaleCache.TryRemove(key, out _);
        }

        Interlocked.Increment(ref _version);
    }

    /// <summary>
    /// Evicts the oldest entries of every cache that is over its cap. The WebSocket update paths
    /// add entries without evicting, so this runs periodically. Returns the number removed.
    /// </summary>
    public int TrimCaches()
    {
        var removed = 0;
        removed += TrimToCap(_globalSaleCache);
        removed += TrimToCap(_worldSaleCache);

        var excess = _itemValueCache.Count - MaxCacheEntries;
        if (excess > 0)
        {
            var before = _itemValueCache.Count;
            EvictOldestItemValueEntries(excess + MaxCacheEntries / 10);
            removed += before - _itemValueCache.Count;
        }

        return removed;
    }

    private int TrimToCap<TKey>(ConcurrentDictionary<TKey, SalePriceCacheEntry> cache) where TKey : notnull
    {
        var excess = cache.Count - MaxCacheEntries;
        if (excess <= 0) return 0;

        var before = cache.Count;
        EvictOldestEntries(cache, excess + MaxCacheEntries / 10);
        return Math.Max(0, before - cache.Count);
    }

    public SalePriceCacheStatistics GetStatistics()
    {
        return new SalePriceCacheStatistics
        {
            GlobalCacheEntries = _globalSaleCache.Count,
            WorldCacheEntries = _worldSaleCache.Count,
            BatchCacheEntries = _itemValueCache.Count,
            CacheHits = CacheHits,
            CacheMisses = CacheMisses,
            DbFetches = DbFetches,
            HitRate = HitRate,
            TtlSeconds = TtlSeconds
        };
    }
    
    public void ResetStatistics()
    {
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _cacheMisses, 0);
        Interlocked.Exchange(ref _dbFetches, 0);
    }
    
    private void EvictOldestEntries<TKey>(ConcurrentDictionary<TKey, SalePriceCacheEntry> cache, int count) where TKey : notnull
    {
        var toRemove = cache
            .OrderBy(kvp => kvp.Value.Timestamp)
            .Take(count)
            .Select(kvp => kvp.Key)
            .ToList();
        
        foreach (var key in toRemove)
        {
            cache.TryRemove(key, out _);
        }
    }
    
    private void EvictOldestItemValueEntries(int count)
    {
        var toRemove = _itemValueCache
            .OrderBy(kvp => kvp.Value.Timestamp)
            .Take(count)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in toRemove)
        {
            _itemValueCache.TryRemove(key, out _);
        }
    }

    private static List<int>? NormalizeWorldIds(IEnumerable<int>? worldIds)
    {
        var list = worldIds?.Distinct().OrderBy(id => id).ToList();
        return list is { Count: > 0 } ? list : null;
    }

    private static string FormatWorldIds(List<int>? worldIds)
        => worldIds == null ? "*" : string.Join(',', worldIds);

    public void Dispose()
    {
        _globalSaleCache.Clear();
        _worldSaleCache.Clear();
        _itemValueCache.Clear();
    }
}

public sealed class SalePriceCacheEntry
{
    public int Price { get; }
    public DateTime Timestamp { get; }
    
    public SalePriceCacheEntry(int price)
    {
        Price = price;
        Timestamp = DateTime.UtcNow;
    }
    
    public bool IsExpired(int ttlSeconds) => (DateTime.UtcNow - Timestamp).TotalSeconds > ttlSeconds;
}

public sealed class ItemValueCacheEntry
{
    public int Value { get; }
    public DateTime Timestamp { get; }

    public ItemValueCacheEntry(int value)
    {
        Value = value;
        Timestamp = DateTime.UtcNow;
    }
    
    public bool IsExpired(int ttlSeconds) => (DateTime.UtcNow - Timestamp).TotalSeconds > ttlSeconds;
}

public record SalePriceCacheStatistics
{
    public int GlobalCacheEntries { get; init; }
    public int WorldCacheEntries { get; init; }
    public int BatchCacheEntries { get; init; }
    public long CacheHits { get; init; }
    public long CacheMisses { get; init; }
    public long DbFetches { get; init; }
    public double HitRate { get; init; }
    public int TtlSeconds { get; init; }
}
