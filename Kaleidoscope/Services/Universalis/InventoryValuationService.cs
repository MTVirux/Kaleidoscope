using Kaleidoscope.Models.Universalis;
using OtterGui.Services;
using Kaleidoscope.Services.Characters;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Inventory;
using Kaleidoscope.Services.Resources;

namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Values character/retainer inventories from cached item values (recent sales blended with current
/// listings, see <see cref="ItemValueCalculator"/>), writes periodic and event-driven value snapshots, and
/// computes top-items-by-value listings. Resolves the effective price-match mode
/// (World/DC/Region/Global) for a character's world. Collaborator of
/// <see cref="PriceTrackingService"/>, which orchestrates when snapshots are taken.
/// </summary>
public sealed class InventoryValuationService : IService, IDisposable
{
    private readonly ConfigurationService _configService;
    private readonly InventoryCacheService _inventoryCacheService;
    private readonly SalePriceCacheService _salePriceCacheService;
    private readonly TimeSeriesCacheService _cacheService;
    private readonly KaleidoscopeDbService _dbService;
    private readonly CharacterDataCacheService _characterDataCache;
    private readonly CurrencyTrackerService _currencyTrackerService;
    private readonly WorldDataProvider _worldDataProvider;
    private readonly ResourceObservationService _resourceObservationService;

    private volatile bool _disposed;

    private InventoryValueSettings ValueSettings => _configService.Config.InventoryValue;

    public InventoryValuationService(
        ConfigurationService configService,
        InventoryCacheService inventoryCacheService,
        SalePriceCacheService salePriceCacheService,
        TimeSeriesCacheService cacheService,
        KaleidoscopeDbService dbService,
        CharacterDataCacheService characterDataCache,
        CurrencyTrackerService currencyTrackerService,
        WorldDataProvider worldDataProvider,
        ResourceObservationService resourceObservationService)
    {
        _resourceObservationService = resourceObservationService;
        _configService = configService;
        _inventoryCacheService = inventoryCacheService;
        _salePriceCacheService = salePriceCacheService;
        _cacheService = cacheService;
        _dbService = dbService;
        _characterDataCache = characterDataCache;
        _currencyTrackerService = currencyTrackerService;
        _worldDataProvider = worldDataProvider;
    }

    /// <summary>
    /// Gets the effective price match mode for a given world, considering the hierarchy:
    /// World override > DC override > Region override > Default.
    /// </summary>
    /// <param name="worldId">The world ID to get the price match mode for.</param>
    /// <returns>The effective price match mode.</returns>
    public PriceMatchMode GetEffectivePriceMatchMode(int worldId)
    {
        var settings = ValueSettings;

        if (settings.WorldPriceMatchModes.TryGetValue(worldId, out var worldMode))
            return worldMode;

        var worldData = _worldDataProvider.WorldData;
        if (worldData != null)
        {
            var dc = worldData.GetDataCenterForWorldId(worldId);
            if (dc?.Name != null && settings.DataCenterPriceMatchModes.TryGetValue(dc.Name, out var dcMode))
                return dcMode;

            if (dc?.Region != null && settings.RegionPriceMatchModes.TryGetValue(dc.Region, out var regionMode))
                return regionMode;
        }

        return settings.DefaultPriceMatchMode;
    }

    /// <summary>
    /// Gets the set of world IDs to include in inventory value calculations for a specific character's world.
    /// Returns null if all worlds should be included (Global mode).
    /// </summary>
    /// <param name="characterWorldId">The world ID of the character whose inventory is being valued.</param>
    /// <returns>Set of world IDs to include, or null for global (all worlds).</returns>
    private HashSet<int>? GetValueCalculationWorldIds(int characterWorldId)
    {
        var worldData = _worldDataProvider.WorldData;
        if (worldData == null) return null;

        var mode = GetEffectivePriceMatchMode(characterWorldId);
        return worldData.GetWorldIdsForPriceMatchMode(characterWorldId, mode);
    }

    /// <summary>
    /// Calculates the liquid value of a character's inventory.
    /// Uses in-memory cache for efficiency - offline characters' data is static.
    /// The price match mode is determined by the character's world.
    /// </summary>
    /// <returns>Tuple of (TotalValue, GilValue, ItemValue, ItemContributions).</returns>
    public async Task<(long TotalValue, long GilValue, long ItemValue, List<(int ItemId, long Quantity, int UnitPrice)> ItemContributions)> CalculateInventoryValueAsync(ulong characterId, bool includeRetainers = true)
    {
        var caches = _inventoryCacheService.GetInventoriesForCharacter(characterId);
        if (caches.Count == 0)
        {
            return (0, 0, 0, new List<(int, long, int)>());
        }

        var characterWorldId = GetCharacterWorldId(caches);

        long gilValue = 0;
        long itemValue = 0;
        var itemContributions = new List<(int ItemId, long Quantity, int UnitPrice)>();

        var itemQuantities = new Dictionary<int, long>();

        var marketableItems = _worldDataProvider.MarketableItems;

        foreach (var cache in caches)
        {
            if (!includeRetainers && cache.SourceType == Models.Inventory.InventorySourceType.Retainer)
                continue;

            gilValue += cache.Gil;

            foreach (var item in cache.Items)
            {
                if (marketableItems != null && !marketableItems.Contains((int)item.ItemId))
                    continue;

                // Skip bound items — they cannot be sold on the market board
                if (item.IsBound)
                    continue;

                if (!itemQuantities.ContainsKey((int)item.ItemId))
                    itemQuantities[(int)item.ItemId] = 0;

                itemQuantities[(int)item.ItemId] += item.Quantity;
            }
        }

        // Get values for all items using market data filtered by the character's world
        if (itemQuantities.Count > 0)
        {
            // Get included worlds based on the character's world and price match mode
            var includedWorldIds = characterWorldId.HasValue
                ? GetValueCalculationWorldIds(characterWorldId.Value)
                : null;

            var itemValues = _salePriceCacheService.GetItemValues(itemQuantities.Keys, includedWorldIds);

            foreach (var (itemId, quantity) in itemQuantities)
            {
                if (itemValues.TryGetValue(itemId, out var unitPrice))
                {
                    itemValue += unitPrice * quantity;

                    itemContributions.Add((itemId, quantity, unitPrice));
                }
            }
        }

        return (gilValue + itemValue, gilValue, itemValue, itemContributions);
    }

    /// <summary>
    /// Gets the world ID for a character from their inventory cache entries.
    /// </summary>
    private int? GetCharacterWorldId(List<Models.Inventory.InventoryCacheEntry> caches)
    {
        var worldData = _worldDataProvider.WorldData;
        if (worldData == null) return null;

        // Find the player cache entry (not retainer) to get the world
        var playerCache = caches.FirstOrDefault(c => c.SourceType == Models.Inventory.InventorySourceType.Player);
        if (playerCache?.World == null) return null;

        return worldData.GetWorldId(playerCache.World);
    }

    /// <summary>
    /// Takes value snapshots for all known characters.
    /// Uses parallel processing to distribute CPU load across cores.
    /// Also queues samples to the standard time-series tracking.
    /// </summary>
    public async Task TakeValueSnapshotsAsync()
    {
        if (_disposed) return;

        try
        {
            var characterData = _characterDataCache.GetAllCharacterNames();
            var characterIds = characterData
                .Select(c => c.characterId)
                .Distinct()
                .ToList();

            if (characterIds.Count == 0) return;

            var characterNames = characterData.ToDictionary(c => c.characterId, c => c.name);

            var includeRetainers = _configService.Config.InventoryValue.IncludeRetainers;

            var tasks = characterIds.Select(async charId =>
            {
                var (total, gil, item, contributions) = await CalculateInventoryValueAsync(charId, includeRetainers);
                characterNames.TryGetValue(charId, out var name);
                return (charId, total, gil, item, contributions, name);
            }).ToList();

            var results = await Task.WhenAll(tasks);

            // Save results to database (must be sequential due to SQLite single-writer)
            foreach (var (charId, total, gil, item, contributions, characterName) in results)
            {
                _dbService.SaveInventoryValueHistory(charId, total, gil, item);

                // Also queue to standard time-series tracking
                // Only item value - Gil is tracked via Gil currency, Total can be merged in UI
                _currencyTrackerService.QueueInventoryValueSample(charId, item, characterName);
            }

            // Re-populate the full cache on background thread so main thread doesn't block
            PopulateInventoryValueCache();

            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Saved value snapshots for {characterIds.Count} characters (parallel)");
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Error taking value snapshots: {ex.Message}");
        }
    }

    /// <summary>
    /// Market-relevant holdings of one character (player plus retainers), read from the DB once
    /// and reused until the resources table changes.
    /// </summary>
    private sealed class CharacterHoldings
    {
        public int? WorldId { get; init; }
        public Dictionary<int, (long Player, long Retainers)> Items { get; } = new();
    }

    private sealed record HoldingsIndex(
        long DbVersion,
        Dictionary<ulong, CharacterHoldings> ByCharacter,
        Dictionary<int, List<ulong>> HoldersByItem);

    private HoldingsIndex? _holdingsIndex;
    private readonly object _holdingsLock = new();

    /// <summary>
    /// Returns the holdings of every character, rebuilding it from the DB only when the resources
    /// table changed since the last build (tracked by the flushed resources version).
    /// </summary>
    private HoldingsIndex GetHoldingsIndex()
    {
        lock (_holdingsLock)
        {
            var dbVersion = _resourceObservationService.DbVersion;
            if (_holdingsIndex != null && _holdingsIndex.DbVersion == dbVersion)
                return _holdingsIndex;

            var worldData = _worldDataProvider.WorldData;
            var byCharacter = new Dictionary<ulong, CharacterHoldings>();
            var cachesByCharacter = _inventoryCacheService.GetAllInventories().GroupBy(c => c.CharacterId);

            foreach (var group in cachesByCharacter)
            {
                if (group.Key == 0) continue;

                var playerCache = group.FirstOrDefault(c => c.SourceType == Models.Inventory.InventorySourceType.Player);
                var holdings = new CharacterHoldings
                {
                    WorldId = playerCache?.World != null ? worldData?.GetWorldId(playerCache.World) : null,
                };

                foreach (var cache in group)
                {
                    var isRetainer = cache.SourceType == Models.Inventory.InventorySourceType.Retainer;
                    foreach (var item in cache.Items)
                    {
                        // Bound items cannot be sold on the market board
                        if (item.IsBound) continue;

                        var itemId = (int)item.ItemId;
                        holdings.Items.TryGetValue(itemId, out var qty);
                        holdings.Items[itemId] = isRetainer
                            ? (qty.Player, qty.Retainers + item.Quantity)
                            : (qty.Player + item.Quantity, qty.Retainers);
                    }
                }

                byCharacter[group.Key] = holdings;
            }

            var holdersByItem = new Dictionary<int, List<ulong>>();
            foreach (var (charId, holdings) in byCharacter)
            {
                foreach (var itemId in holdings.Items.Keys)
                {
                    if (!holdersByItem.TryGetValue(itemId, out var holders))
                    {
                        holders = new List<ulong>(1);
                        holdersByItem[itemId] = holders;
                    }
                    holders.Add(charId);
                }
            }

            _holdingsIndex = new HoldingsIndex(dbVersion, byCharacter, holdersByItem);
            return _holdingsIndex;
        }
    }

    /// <summary>
    /// Takes value snapshots after sales of <paramref name="soldItemIds"/>. Only characters holding
    /// one of those items are revalued; everyone else's value did not change.
    /// Writes only to the time-series tables (not inventory_value_history), which is still updated
    /// on the 15-minute interval.
    /// </summary>
    public Task TakeEventDrivenValueSnapshotsAsync(IReadOnlyCollection<int> soldItemIds)
    {
        if (_disposed || soldItemIds.Count == 0) return Task.CompletedTask;

        try
        {
            var includeRetainers = _configService.Config.InventoryValue.IncludeRetainers;
            var index = GetHoldingsIndex();

            var affected = new HashSet<ulong>();
            foreach (var itemId in soldItemIds)
            {
                if (!index.HoldersByItem.TryGetValue(itemId, out var holders)) continue;
                foreach (var charId in holders)
                {
                    var qty = index.ByCharacter[charId].Items[itemId];
                    if (qty.Player > 0 || (includeRetainers && qty.Retainers > 0))
                        affected.Add(charId);
                }
            }

            if (affected.Count == 0) return Task.CompletedTask;

            var characterNames = _characterDataCache.GetAllCharacterNamesDict();
            var marketableItems = _worldDataProvider.MarketableItems;
            var sampled = 0;

            foreach (var charId in affected)
            {
                // Same set of characters as before: only those known to the character cache.
                if (!characterNames.TryGetValue(charId, out var characterName)) continue;

                var holdings = index.ByCharacter[charId];
                var quantities = new Dictionary<int, long>(holdings.Items.Count);
                foreach (var (itemId, qty) in holdings.Items)
                {
                    if (marketableItems != null && !marketableItems.Contains(itemId)) continue;
                    var quantity = qty.Player + (includeRetainers ? qty.Retainers : 0);
                    if (quantity > 0) quantities[itemId] = quantity;
                }

                var includedWorldIds = holdings.WorldId.HasValue
                    ? GetValueCalculationWorldIds(holdings.WorldId.Value)
                    : null;
                var itemValues = _salePriceCacheService.GetItemValues(quantities.Keys, includedWorldIds);

                long itemValue = 0;
                foreach (var (itemId, quantity) in quantities)
                {
                    if (itemValues.TryGetValue(itemId, out var unitPrice))
                        itemValue += unitPrice * quantity;
                }

                // Only item value - Gil is tracked via Gil currency, Total can be merged in UI
                _currencyTrackerService.QueueInventoryValueSample(charId, itemValue, characterName);
                sampled++;
            }

            LogService.Verbose(LogCategory.PriceTracking, $"[PriceTracking] Event-driven value samples for {sampled} character(s) holding {soldItemIds.Count} sold item(s)");
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Error taking event-driven value snapshots: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Populates the in-memory inventory value cache from the database.
    /// This runs on the background thread so the main thread never hits the DB.
    /// </summary>
    public void PopulateInventoryValueCache()
    {
        try
        {
            var historyData = _dbService.GetAllInventoryValueHistory();
            _cacheService.SetInventoryValueCache(historyData);
            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Populated inventory value cache with {historyData.Count} records");
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Error populating inventory value cache: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets the top items by value for a character or all characters.
    /// When a specific character is specified, uses their world's price match mode.
    /// When all characters are requested, uses global prices.
    /// </summary>
    public async Task<List<(int ItemId, long Quantity, long Value)>> GetTopItemsByValueAsync(
        ulong? characterId = null,
        int maxItems = 100,
        bool includeRetainers = true)
    {
        var result = new List<(int, long, long)>();

        try
        {
            List<Models.Inventory.InventoryCacheEntry> caches;
            int? characterWorldId = null;

            if (characterId.HasValue)
            {
                caches = _inventoryCacheService.GetInventoriesForCharacter(characterId.Value);
                characterWorldId = GetCharacterWorldId(caches);
            }
            else
            {
                caches = _inventoryCacheService.GetAllInventories().ToList();
            }

            // Aggregate item quantities
            var itemQuantities = new Dictionary<int, long>();

            var marketableItems = _worldDataProvider.MarketableItems;

            foreach (var cache in caches)
            {
                if (!includeRetainers && cache.SourceType == Models.Inventory.InventorySourceType.Retainer)
                    continue;

                foreach (var item in cache.Items)
                {
                    if (marketableItems != null && !marketableItems.Contains((int)item.ItemId))
                        continue;

                    // Skip bound items — they cannot be sold on the market board
                    if (item.IsBound)
                        continue;

                    if (!itemQuantities.ContainsKey((int)item.ItemId))
                        itemQuantities[(int)item.ItemId] = 0;

                    itemQuantities[(int)item.ItemId] += item.Quantity;
                }
            }

            // Get values using market data filtered by the character's world (or global for all)
            var includedWorldIds = characterWorldId.HasValue
                ? GetValueCalculationWorldIds(characterWorldId.Value)
                : null; // Use global prices for multi-character view
            var itemValues = _salePriceCacheService.GetItemValues(itemQuantities.Keys, includedWorldIds);

            foreach (var (itemId, quantity) in itemQuantities)
            {
                if (itemValues.TryGetValue(itemId, out var unitPrice))
                {
                    var value = unitPrice * quantity;
                    result.Add((itemId, quantity, value));
                }
            }

            // Sort by value descending and take top N
            result = result
                .OrderByDescending(x => x.Item3)
                .Take(maxItems)
                .ToList();
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.PriceTracking, $"[PriceTracking] Error getting top items: {ex.Message}");
        }

        return result;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
