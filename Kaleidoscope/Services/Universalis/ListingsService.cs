using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Kaleidoscope.Models.Universalis;
using OtterGui.Services;
using Kaleidoscope.Services.Inventory;

namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Service for caching lowest listings for items across worlds.
/// Receives real-time updates from the WebSocket and backfills stale/missing data from the API.
/// </summary>
public sealed class ListingsService : IDisposable, IService
{
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromMinutes(10);
    private const int MaxBackfillBatchSize = 100;

    // Multi-world requests cost Universalis more per item, and region-wide requests for 100 items
    // time out, so the batch shrinks as the scope grows.
    private const int DataCenterBackfillBatchSize = 50;
    private const int RegionBackfillBatchSize = 20;
    private const int MaxWorldsForDataCenterBatch = 12;

    /// <summary>Delay between API batches to avoid rate limiting.</summary>
    private const int BackfillBatchDelayMs = 200;

    // Items whose request still failed after splitting down to single items are retried later
    // with backoff instead of staying without listings until the next restart.
    private static readonly TimeSpan RetryCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(30);

    // Bound on (item, world) entries. Entries for worlds outside the tracking scope are dropped
    // first, then the least recently updated ones, sparing items the characters hold.
    private const int MaxListingsCacheEntries = 100_000;

    private readonly IPluginLog _log;
    private readonly IFramework _framework;
    private readonly ConfigurationService _configService;
    private readonly UniversalisService _universalisService;
    private readonly UniversalisWebSocketService _webSocketService;
    private readonly InventoryCacheService _inventoryCacheService;

    // In-memory cache: (itemId, worldId) -> ListingsCacheEntry
    private readonly ConcurrentDictionary<(int itemId, int worldId), ListingsCacheEntry> _listingsCache = new();

    private PriceTrackingSettings Settings => _configService.Config.PriceTracking;

    private volatile bool _disposed;
    private volatile bool _initialized;
    private CancellationTokenSource? _backfillCts;

    // Worlds in the tracking scope (null = every world), set by PriceTrackingService.
    private volatile HashSet<int>? _scopeWorldIds;

    // Items the characters hold, from the last backfill; kept when the cache is trimmed.
    private volatile HashSet<int> _inventoryItemIds = new();

    private sealed class PendingRetry
    {
        public required string Scope { get; init; }
        public required int[] WorldIds { get; init; }
        public HashSet<int> ItemIds { get; } = new();
        public int Attempts { get; set; }
        public DateTime NextAttempt { get; set; }
    }

    private readonly Dictionary<string, PendingRetry> _pendingRetries = new();
    private readonly object _retryLock = new();
    private Task? _retryLoop;

    public bool IsInitialized => _initialized;
    public int CacheCount => _listingsCache.Count;
    public event Action<int, int>? OnListingUpdated;

    public ListingsService(
        IPluginLog log,
        IFramework framework,
        ConfigurationService configService,
        UniversalisService universalisService,
        UniversalisWebSocketService webSocketService,
        InventoryCacheService inventoryCacheService)
    {
        _log = log;
        _framework = framework;
        _configService = configService;
        _universalisService = universalisService;
        _webSocketService = webSocketService;
        _inventoryCacheService = inventoryCacheService;

        _webSocketService.OnPriceUpdate += OnPriceUpdate;

        LogService.Debug(LogCategory.Listings, "[ListingsService] Service initialized");
    }

    /// <summary>
    /// Initializes the service by backfilling stale/missing listings from the API.
    /// Should be called after PriceTrackingService has loaded world data and marketable items.
    /// </summary>
    public async Task InitializeAsync(UniversalisWorldData? worldData, IReadOnlySet<int>? marketableItems)
    {
        if (_disposed || _initialized) return;

        try
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] Starting initialization and backfill");
            _backfillCts = new CancellationTokenSource();
            var ct = _backfillCts.Token;

            await BackfillStaleListingsAsync(worldData, marketableItems, ct);

            _retryLoop ??= Task.Run(() => RetryFailedBackfillsLoopAsync(ct));

            _initialized = true;
            LogService.Debug(LogCategory.Listings, "[ListingsService] Initialization complete");
        }
        catch (OperationCanceledException)
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] Backfill cancelled");
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Listings, $"[ListingsService] Initialization failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sets the worlds in the tracking scope (null = every world). Live updates for other worlds
    /// are ignored and their cached entries are dropped on the next <see cref="TrimCache"/>.
    /// </summary>
    public void SetScopeWorlds(IReadOnlySet<int>? worldIds)
        => _scopeWorldIds = worldIds == null ? null : new HashSet<int>(worldIds);

    /// <summary>
    /// Keeps the cache bounded. Returns the number of entries removed.
    /// </summary>
    public int TrimCache()
    {
        var removed = 0;

        var scope = _scopeWorldIds;
        if (scope != null)
        {
            foreach (var key in _listingsCache.Keys)
            {
                if (!scope.Contains(key.worldId) && _listingsCache.TryRemove(key, out _))
                    removed++;
            }
        }

        var excess = _listingsCache.Count - MaxListingsCacheEntries;
        if (excess > 0)
        {
            // Trim to 90% of the cap; entries for held items go last.
            var held = _inventoryItemIds;
            var toRemove = _listingsCache
                .OrderBy(kvp => held.Contains(kvp.Key.itemId))
                .ThenBy(kvp => kvp.Value.LastUpdated)
                .Take(excess + MaxListingsCacheEntries / 10)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in toRemove)
            {
                if (_listingsCache.TryRemove(key, out _))
                    removed++;
            }
        }

        return removed;
    }

    private void OnPriceUpdate(PriceFeedEntry entry)
    {
        try
        {
            var scope = _scopeWorldIds;
            if (scope != null && !scope.Contains(entry.WorldId))
                return;

            var changed = entry.EventType switch
            {
                "Listing Added" => AddListingFromWebSocket(entry),
                "Listing Removed" => RemoveListingFromWebSocket(entry),
                _ => false
            };

            if (changed)
                OnListingUpdated?.Invoke(entry.ItemId, entry.WorldId);
        }
        catch (Exception ex)
        {
            LogService.Verbose(LogCategory.Listings, $"[ListingsService] Error processing price update: {ex.Message}");
        }
    }

    private bool AddListingFromWebSocket(PriceFeedEntry feed)
    {
        if (feed.PricePerUnit <= 0) return false;

        var entry = _listingsCache.GetOrAdd((feed.ItemId, feed.WorldId), CreateEntry);
        return entry.AddListing(feed.ListingId, feed.PricePerUnit, feed.Quantity, feed.IsHq);
    }

    /// <summary>
    /// Removing from a lowest-k list keeps the remaining prefix correct; only the true k-th
    /// listing is unknown until the next add or backfill.
    /// </summary>
    private bool RemoveListingFromWebSocket(PriceFeedEntry feed)
    {
        return _listingsCache.TryGetValue((feed.ItemId, feed.WorldId), out var entry)
            && entry.RemoveListing(feed.ListingId, feed.PricePerUnit, feed.Quantity, feed.IsHq);
    }

    private static ListingsCacheEntry CreateEntry((int itemId, int worldId) key)
        => new() { ItemId = key.itemId, WorldId = key.worldId };

    /// <summary>
    /// Applies the listings from API market data to each world in the given scope. Each listing is
    /// attributed to its own world; worlds without listings in the response get empty lists.
    /// Falls back to the min prices only when the response has no listings at all.
    /// </summary>
    private void ApplyMarketDataToListings(int itemId, MarketBoardData marketData, IReadOnlyCollection<int> worldIds)
    {
        if (marketData.Listings == null)
        {
            var nq = MinPriceFallback(marketData.MinPriceNQ);
            var hq = MinPriceFallback(marketData.MinPriceHQ);
            foreach (var worldId in worldIds)
            {
                SetWorldListings(itemId, worldId, nq, hq);
            }
            return;
        }

        // World responses omit the world on each listing. Listings that stay unattributed land
        // under the null key, which no world looks up.
        int? defaultWorldId = marketData.WorldId ?? (worldIds.Count == 1 ? worldIds.First() : (int?)null);
        var listingsByWorld = marketData.Listings.ToLookup(l => l.WorldId ?? defaultWorldId);

        foreach (var worldId in worldIds)
        {
            var listings = listingsByWorld[worldId];
            SetWorldListings(itemId, worldId, ToCacheListings(listings, isHq: false), ToCacheListings(listings, isHq: true));
        }
    }

    private static List<(string? ListingId, int Price, int Quantity)> MinPriceFallback(int minPrice)
    {
        var listings = new List<(string? ListingId, int Price, int Quantity)>();
        if (minPrice > 0) listings.Add((null, minPrice, 1));
        return listings;
    }

    private static IEnumerable<(string? ListingId, int Price, int Quantity)> ToCacheListings(IEnumerable<MarketListing> listings, bool isHq)
        => listings.Where(l => l.IsHq == isHq).Select(l => (l.ListingId, Price: l.PricePerUnit, l.Quantity));

    private void SetWorldListings(
        int itemId,
        int worldId,
        IEnumerable<(string? ListingId, int Price, int Quantity)> nqListings,
        IEnumerable<(string? ListingId, int Price, int Quantity)> hqListings)
    {
        var entry = _listingsCache.GetOrAdd((itemId, worldId), CreateEntry);
        entry.SetListings(nqListings, isHq: false);
        entry.SetListings(hqListings, isHq: true);
    }

    /// <summary>
    /// Collects the cached listings (HQ and NQ combined) per item across the worlds that pass the
    /// filter. Inclusion takes precedence over exclusion; null or empty means no filter.
    /// Items without listings are omitted.
    /// </summary>
    public Dictionary<int, List<(int Price, int Quantity)>> GetListingSamples(
        IReadOnlyCollection<int> itemIds,
        IReadOnlyCollection<int>? includedWorldIds,
        IReadOnlyCollection<int>? excludedWorldIds)
    {
        var result = new Dictionary<int, List<(int Price, int Quantity)>>();
        if (itemIds.Count == 0) return result;

        var items = new HashSet<int>(itemIds);
        var included = includedWorldIds is { Count: > 0 } ? new HashSet<int>(includedWorldIds) : null;
        var excluded = included == null && excludedWorldIds is { Count: > 0 } ? new HashSet<int>(excludedWorldIds) : null;

        foreach (var kvp in _listingsCache)
        {
            var (itemId, worldId) = kvp.Key;
            if (!items.Contains(itemId)) continue;
            if (included != null && !included.Contains(worldId)) continue;
            if (excluded != null && excluded.Contains(worldId)) continue;

            var listings = kvp.Value.GetListings();
            if (listings.Count == 0) continue;

            if (!result.TryGetValue(itemId, out var samples))
            {
                samples = new List<(int Price, int Quantity)>();
                result[itemId] = samples;
            }
            samples.AddRange(listings);
        }

        return result;
    }

    /// <summary>
    /// Gets the cached listing for an item on a specific world.
    /// Returns null if not cached.
    /// </summary>
    public ListingsCacheEntry? GetListing(int itemId, int worldId)
    {
        return _listingsCache.TryGetValue((itemId, worldId), out var entry) ? entry : null;
    }

    /// <summary>
    /// Gets the cached listing for an item on any world (returns the lowest price across all worlds).
    /// Returns null if not cached.
    /// </summary>
    public ListingsCacheEntry? GetLowestListingAcrossWorlds(int itemId)
    {
        ListingsCacheEntry? lowest = null;
        var lowestPrice = int.MaxValue;

        foreach (var kvp in _listingsCache)
        {
            if (kvp.Key.itemId != itemId) continue;
            
            var entry = kvp.Value;
            var price = entry.LowestPrice;
            if (price > 0 && price < lowestPrice)
            {
                lowestPrice = price;
                lowest = entry;
            }
        }

        return lowest;
    }

    /// <summary>
    /// Gets all cached listings for an item across all worlds.
    /// </summary>
    public IEnumerable<ListingsCacheEntry> GetListingsForItem(int itemId)
    {
        foreach (var kvp in _listingsCache)
        {
            if (kvp.Key.itemId == itemId)
            {
                yield return kvp.Value;
            }
        }
    }

    /// <summary>
    /// Gets all cached listings for a specific world.
    /// </summary>
    public IEnumerable<ListingsCacheEntry> GetListingsForWorld(int worldId)
    {
        foreach (var kvp in _listingsCache)
        {
            if (kvp.Key.worldId == worldId)
            {
                yield return kvp.Value;
            }
        }
    }

    /// <summary>
    /// Checks if an item has fresh (non-stale) listing data.
    /// </summary>
    public bool HasFreshListing(int itemId, int worldId)
    {
        if (!_listingsCache.TryGetValue((itemId, worldId), out var entry))
            return false;

        return !entry.IsStale(StaleThreshold);
    }

    /// <summary>
    /// Gets item IDs that need to be fetched from the API (missing or stale).
    /// </summary>
    /// <param name="itemIds">Item IDs to check.</param>
    /// <param name="worldId">World ID to check listings for.</param>
    /// <returns>List of item IDs that are missing or have stale listings.</returns>
    public List<int> GetStaleOrMissingItems(IEnumerable<int> itemIds, int worldId)
    {
        var staleItems = new List<int>();

        foreach (var itemId in itemIds)
        {
            var key = (itemId, worldId);
            if (!_listingsCache.TryGetValue(key, out var entry) || entry.IsStale(StaleThreshold))
            {
                staleItems.Add(itemId);
            }
        }

        return staleItems;
    }

    /// <summary>
    /// Backfills stale or missing listings from the Universalis API.
    /// Called at startup and can be called periodically.
    /// Uses the same scope configuration as the WebSocket subscription.
    /// </summary>
    private async Task BackfillStaleListingsAsync(
        UniversalisWorldData? worldData,
        IReadOnlySet<int>? marketableItems,
        CancellationToken ct)
    {
        if (worldData == null)
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] No world data available for backfill");
            return;
        }

        // Get inventory items on the framework thread
        var inventoryItems = new List<int>();
        await _framework.RunOnFrameworkThread(() =>
        {
            var caches = _inventoryCacheService.GetAllInventories();
            foreach (var cache in caches)
            {
                foreach (var item in cache.Items)
                {
                    if (marketableItems == null || marketableItems.Contains((int)item.ItemId))
                    {
                        inventoryItems.Add((int)item.ItemId);
                    }
                }
            }
        });

        var allItemIds = inventoryItems.Distinct().ToList();
        _inventoryItemIds = new HashSet<int>(allItemIds);

        if (allItemIds.Count == 0)
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] No inventory items to backfill");
            return;
        }

        // Use the WebSocket subscription scope settings for backfill
        var settings = Settings;
        var scopeAndWorldIds = GetBackfillScopesFromSettings(settings, worldData);

        if (scopeAndWorldIds.Count == 0)
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] No scope configured for backfill");
            return;
        }

        var fetched = 0;

        // Backfill for each scope (world/DC/region)
        foreach (var (scope, worldIds) in scopeAndWorldIds)
        {
            if (ct.IsCancellationRequested) break;

            // Find items that are stale or missing for any of the worlds in this scope
            var itemsToFetch = new HashSet<int>();
            foreach (var worldId in worldIds)
            {
                foreach (var itemId in GetStaleOrMissingItems(allItemIds, worldId))
                {
                    itemsToFetch.Add(itemId);
                }
            }

            if (itemsToFetch.Count == 0)
            {
                LogService.Debug(LogCategory.Listings, $"[ListingsService] All inventory items have fresh listings for scope '{scope}'");
                continue;
            }

            LogService.Debug(LogCategory.Listings, $"[ListingsService] Backfilling {itemsToFetch.Count} stale/missing listings for scope '{scope}'...");

            var (applied, failed) = await FetchListingsAsync(scope, itemsToFetch.ToList(), worldIds, ct);
            fetched += applied;

            if (failed.Count > 0)
                QueueRetry(scope, worldIds, failed);
        }

        LogService.Debug(LogCategory.Listings, $"[ListingsService] Backfill complete, fetched {fetched} listings from API");
    }

    private static int GetBatchSize(int worldCount)
        => worldCount <= 1 ? MaxBackfillBatchSize
            : worldCount <= MaxWorldsForDataCenterBatch ? DataCenterBackfillBatchSize
            : RegionBackfillBatchSize;

    /// <summary>
    /// Fetches listings for <paramref name="itemIds"/> in batches sized for the scope. A batch that
    /// fails (timeout or error) is split in half and each half retried, down to single items.
    /// Returns how many items were applied and the items that still failed on their own.
    /// </summary>
    private async Task<(int Applied, List<int> Failed)> FetchListingsAsync(
        string scope,
        IReadOnlyList<int> itemIds,
        IReadOnlyCollection<int> worldIds,
        CancellationToken ct)
    {
        var applied = 0;
        var failed = new List<int>();

        var pending = new Stack<int[]>();
        foreach (var chunk in itemIds.Chunk(GetBatchSize(worldIds.Count)).Reverse())
            pending.Push(chunk);

        var requests = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = pending.Pop();

            if (requests++ > 0)
                await Task.Delay(BackfillBatchDelayMs, ct);

            var ok = false;
            try
            {
                if (batch.Length == 1)
                {
                    // A single-item request returns the item itself rather than an "items" map.
                    var data = await _universalisService.GetMarketBoardDataAsync(
                        scope,
                        (uint)batch[0],
                        listings: ListingsCacheEntry.MaxPricesPerType,
                        entries: 0,
                        cancellationToken: ct);

                    if (data != null)
                    {
                        ApplyMarketDataToListings(batch[0], data, worldIds);
                        applied++;
                        ok = true;
                    }
                }
                else
                {
                    var data = await _universalisService.GetMarketBoardDataAsync(
                        scope,
                        batch.Select(i => (uint)i),
                        listings: ListingsCacheEntry.MaxPricesPerType, // Get 5 listings for averaging
                        entries: 0,  // No history needed
                        cancellationToken: ct);

                    if (data?.Items != null)
                    {
                        foreach (var kvp in data.Items)
                        {
                            if (int.TryParse(kvp.Key, out var itemId))
                            {
                                ApplyMarketDataToListings(itemId, kvp.Value, worldIds);
                                applied++;
                            }
                        }
                        ok = true;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogService.Warning(LogCategory.Listings, $"[ListingsService] Error fetching {batch.Length} item(s) for scope '{scope}': {ex.Message}");
            }

            ct.ThrowIfCancellationRequested();
            if (ok) continue;

            if (batch.Length > 1)
            {
                var half = batch.Length / 2;
                LogService.Debug(LogCategory.Listings, $"[ListingsService] Batch of {batch.Length} failed for scope '{scope}', retrying as {half} + {batch.Length - half}");
                pending.Push(batch[half..]);
                pending.Push(batch[..half]);
            }
            else
            {
                failed.Add(batch[0]);
            }
        }

        if (failed.Count > 0)
            LogService.Warning(LogCategory.Listings, $"[ListingsService] {failed.Count} item(s) still failed for scope '{scope}'; retrying later");

        return (applied, failed);
    }

    private void QueueRetry(string scope, IReadOnlyCollection<int> worldIds, IEnumerable<int> itemIds)
    {
        lock (_retryLock)
        {
            if (!_pendingRetries.TryGetValue(scope, out var retry))
            {
                retry = new PendingRetry { Scope = scope, WorldIds = worldIds.ToArray() };
                _pendingRetries[scope] = retry;
            }

            retry.ItemIds.UnionWith(itemIds);
            var delay = TimeSpan.FromTicks(Math.Min(
                InitialRetryDelay.Ticks * (1L << Math.Min(retry.Attempts, 10)),
                MaxRetryDelay.Ticks));
            retry.NextAttempt = DateTime.UtcNow + delay;
            retry.Attempts++;
        }
    }

    /// <summary>
    /// Retries items whose backfill failed, with a backoff that grows to <see cref="MaxRetryDelay"/>.
    /// Runs until the service is disposed.
    /// </summary>
    private async Task RetryFailedBackfillsLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                await Task.Delay(RetryCheckInterval, ct);

                List<PendingRetry> due;
                lock (_retryLock)
                {
                    var now = DateTime.UtcNow;
                    due = _pendingRetries.Values.Where(r => r.NextAttempt <= now).ToList();
                    foreach (var retry in due)
                        _pendingRetries.Remove(retry.Scope);
                }

                foreach (var retry in due)
                {
                    LogService.Debug(LogCategory.Listings, $"[ListingsService] Retrying {retry.ItemIds.Count} item(s) for scope '{retry.Scope}' (attempt {retry.Attempts + 1})");
                    var (_, failed) = await FetchListingsAsync(retry.Scope, retry.ItemIds.ToList(), retry.WorldIds, ct);
                    if (failed.Count == 0) continue;

                    lock (_retryLock)
                    {
                        // Carry the attempt count over so the backoff keeps growing for persistent failures.
                        if (!_pendingRetries.ContainsKey(retry.Scope))
                            _pendingRetries[retry.Scope] = new PendingRetry { Scope = retry.Scope, WorldIds = retry.WorldIds, Attempts = retry.Attempts };
                    }
                    QueueRetry(retry.Scope, retry.WorldIds, failed);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Listings, $"[ListingsService] Backfill retry loop stopped: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets the scopes and corresponding world IDs for backfilling based on WebSocket subscription settings.
    /// </summary>
    private List<(string scope, List<int> worldIds)> GetBackfillScopesFromSettings(
        PriceTrackingSettings settings,
        UniversalisWorldData worldData)
    {
        var result = new List<(string scope, List<int> worldIds)>();

        switch (settings.ScopeMode)
        {
            case PriceTrackingScopeMode.All:
                // For "All" mode, use the default configured scope from UniversalisService
                var defaultScope = _universalisService.GetConfiguredScope();
                if (!string.IsNullOrEmpty(defaultScope))
                {
                    var worldId = worldData.GetWorldId(defaultScope);
                    if (worldId.HasValue)
                    {
                        result.Add((defaultScope, new List<int> { worldId.Value }));
                    }
                    else
                    {
                        // It might be a DC or region name, get all world IDs for it
                        var worldIds = GetWorldIdsForScope(defaultScope, worldData);
                        if (worldIds.Count > 0)
                        {
                            result.Add((defaultScope, worldIds));
                        }
                    }
                }
                break;

            case PriceTrackingScopeMode.ByWorld:
                foreach (var worldId in settings.SelectedWorldIds)
                {
                    var worldName = worldData.GetWorldName(worldId);
                    if (!string.IsNullOrEmpty(worldName))
                    {
                        result.Add((worldName, new List<int> { worldId }));
                    }
                }
                break;

            case PriceTrackingScopeMode.ByDataCenter:
                foreach (var dcName in settings.SelectedDataCenters)
                {
                    var dc = worldData.DataCenters.FirstOrDefault(d => d.Name == dcName);
                    if (dc?.Worlds != null && dc.Worlds.Count > 0)
                    {
                        result.Add((dcName, dc.Worlds.ToList()));
                    }
                }
                break;

            case PriceTrackingScopeMode.ByRegion:
                foreach (var regionName in settings.SelectedRegions)
                {
                    var worldIds = new List<int>();
                    foreach (var dc in worldData.GetDataCentersForRegion(regionName))
                    {
                        if (dc.Worlds != null)
                        {
                            worldIds.AddRange(dc.Worlds);
                        }
                    }
                    if (worldIds.Count > 0)
                    {
                        result.Add((regionName, worldIds));
                    }
                }
                break;
        }

        return result;
    }

    /// <summary>
    /// Gets all world IDs for a scope string (which could be a world name, DC name, or region name).
    /// </summary>
    private List<int> GetWorldIdsForScope(string scope, UniversalisWorldData worldData)
    {
        var worldIds = new List<int>();

        // Check if it's a world name
        var worldId = worldData.GetWorldId(scope);
        if (worldId.HasValue)
        {
            worldIds.Add(worldId.Value);
            return worldIds;
        }

        // Check if it's a data center name
        var dc = worldData.DataCenters.FirstOrDefault(d => d.Name == scope);
        if (dc?.Worlds != null)
        {
            worldIds.AddRange(dc.Worlds);
            return worldIds;
        }

        // Check if it's a region name
        foreach (var regionDc in worldData.GetDataCentersForRegion(scope))
        {
            if (regionDc.Worlds != null)
            {
                worldIds.AddRange(regionDc.Worlds);
            }
        }

        return worldIds;
    }

    /// <summary>
    /// Manually triggers a backfill for specific items.
    /// Uses the world name for the given world ID as the scope.
    /// </summary>
    public async Task BackfillItemsAsync(IEnumerable<int> itemIds, int worldId, UniversalisWorldData? worldData = null, CancellationToken ct = default)
    {
        // Try to get the world name for the scope, or fall back to the configured scope
        string? scope = null;
        if (worldData != null)
        {
            scope = worldData.GetWorldName(worldId);
        }
        scope ??= _universalisService.GetConfiguredScope();

        if (string.IsNullOrEmpty(scope))
        {
            LogService.Debug(LogCategory.Listings, "[ListingsService] No scope configured for manual backfill");
            return;
        }

        var itemList = itemIds.ToList();
        if (itemList.Count == 0) return;

        LogService.Debug(LogCategory.Listings, $"[ListingsService] Manual backfill for {itemList.Count} items from API...");

        try
        {
            var worldIds = new[] { worldId };
            var (_, failed) = await FetchListingsAsync(scope, itemList, worldIds, ct);
            if (failed.Count > 0)
                QueueRetry(scope, worldIds, failed);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the caller
        }
    }

    /// <summary>
    /// Clears all cached listings.
    /// </summary>
    public void ClearCache()
    {
        _listingsCache.Clear();
        LogService.Debug(LogCategory.Listings, "[ListingsService] Cache cleared");
    }

    public void Dispose()
    {
        _disposed = true;

        _webSocketService.OnPriceUpdate -= OnPriceUpdate;

        try { _backfillCts?.Cancel(); }
        catch (Exception) { /* Ignore */ }

        try { _backfillCts?.Dispose(); }
        catch (Exception) { /* Ignore */ }

        LogService.Debug(LogCategory.Listings, "[ListingsService] Disposed");
    }
}
