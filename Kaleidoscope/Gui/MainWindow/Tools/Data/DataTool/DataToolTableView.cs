using Kaleidoscope.Gui.Widgets;
using Kaleidoscope.Models;
using Kaleidoscope.Services;
using Kaleidoscope.Services.Characters;
using Kaleidoscope.Services.Inventory;
using Kaleidoscope.Services.Universalis;
using Kaleidoscope.Services.Resources;

namespace Kaleidoscope.Gui.MainWindow.Tools.Data;

/// <summary>
/// Owns the table view's cached data and rendering. Constructed by and delegated to from
/// <see cref="DataTool"/>, which retains the shared settings, data-source plumbing, and view-mode switch.
/// </summary>
internal sealed class DataToolTableView : IDisposable
{
    private readonly CurrencyTrackerService _currencyTrackerService;
    private readonly ConfigurationService _configService;
    private readonly InventoryCacheService? _inventoryCacheService;
    private readonly AutoRetainerService? _autoRetainerService;
    private readonly PriceTrackingService? _priceTrackingService;
    private readonly ResourceObservationService? _observations;
    private readonly ItemTableWidget _tableWidget;
    private readonly Action<string> _logDebug;

    // Completed table data, published by the background rebuild and consumed by the render thread.
    // Reference assignment/read is atomic; the draw path reads it into a local each frame.
    private volatile PreparedItemTableData? _cachedTableData;

    // Refresh triggers/state. _pendingRefresh is a settings/manual trigger that bypasses the version
    // debounce; change-driven refreshes are rate-limited to RefreshDebounce. Only one background
    // rebuild runs at a time; a trigger arriving mid-flight is remembered and run once afterwards.
    private volatile bool _pendingRefresh = true;
    private volatile bool _refreshInFlight;
    private bool _pendingVersionRefresh;
    private DateTime _lastRefreshLaunchUtc = DateTime.MinValue;
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromSeconds(2);

    // Change detection. Only changes to what the table shows trigger a rebuild: a resource change for
    // one of its items or currencies, character names, AutoRetainer worlds/order, or the name format
    // and sort settings. After a relevant change the table follows database flushes for a short
    // window, so rows written in later flush batches are picked up too.
    private const long RelevantChangeWindowMs = 10_000;
    private const long InventorySettleMs = 3_000;
    private volatile RelevanceFilter? _relevance;
    private long _lastRelevantChangeTicks;
    private long _lastInventoryChangeTicks;
    private long _dbVersionAtLastLaunch = -1;
    private (long Character, long Layout, CharacterNameFormat NameFormat, CharacterSortOrder SortOrder) _lastTriggerState;

    // Inventory snapshot reused between rebuilds while none of the table's items changed. Touched
    // only by the background rebuild (one runs at a time); _knownRetainerIds is read by the
    // observation handler to notice retainers the snapshot has not seen yet.
    private List<Kaleidoscope.Models.Inventory.InventoryCacheEntry>? _inventorySnapshot;
    private HashSet<uint>? _inventorySnapshotItems;
    private long _inventorySnapshotTicks;
    private bool _inventorySnapshotSettled;
    private volatile HashSet<ulong>? _knownRetainerIds;

    private TimeSeriesCacheService CacheService => _currencyTrackerService.CacheService;
    private CharacterDataCacheService CharacterDataCache => _currencyTrackerService.CharacterDataCache;

    public DataToolTableView(
        CurrencyTrackerService currencyTrackerService,
        ConfigurationService configService,
        InventoryCacheService? inventoryCacheService,
        AutoRetainerService? autoRetainerService,
        PriceTrackingService? priceTrackingService,
        ResourceObservationService? observations,
        ItemTableWidget tableWidget,
        Action<string> logDebug)
    {
        _currencyTrackerService = currencyTrackerService;
        _configService = configService;
        _inventoryCacheService = inventoryCacheService;
        _autoRetainerService = autoRetainerService;
        _priceTrackingService = priceTrackingService;
        _observations = observations;
        _tableWidget = tableWidget;
        _logDebug = logDebug;

        if (_observations != null)
            _observations.ObservationCommitted += OnObservationCommitted;
    }

    public void Dispose()
    {
        if (_observations != null)
            _observations.ObservationCommitted -= OnObservationCommitted;
        _inventorySnapshot = null;
    }

    /// <summary>The most recently prepared table data (read by the settings panel for merge/hide options).</summary>
    public PreparedItemTableData? CachedTableData => _cachedTableData;

    /// <summary>Marks the cached table data as stale so it is rebuilt on the next draw.</summary>
    public void RequestRefresh() => _pendingRefresh = true;

    /// <summary>
    /// Item IDs the table reads, so the observation handler can ignore every other change.
    /// </summary>
    private sealed class RelevanceFilter
    {
        /// <summary>Items read from the inventory snapshot (item columns, crystal and venture columns).</summary>
        public required HashSet<uint> InventoryItemIds { get; init; }

        /// <summary>Every resource item the table reads, including currencies.</summary>
        public required HashSet<uint> AllItemIds { get; init; }

        /// <summary>True when a currency column could not be mapped to items; any change is then relevant.</summary>
        public required bool AnyChange { get; init; }
    }

    private static RelevanceFilter BuildRelevanceFilter(IReadOnlyList<ItemColumnConfig> columns)
    {
        var inventoryItems = new HashSet<uint>();
        var allItems = new HashSet<uint>();
        var anyChange = false;

        foreach (var column in columns)
        {
            if (!column.IsCurrency)
            {
                inventoryItems.Add(column.Id);
                allItems.Add(column.Id);
                continue;
            }

            var type = (TrackedDataType)column.Id;
            if (CrystalColumnAggregator.TryGetItemIds(type, out var crystalIds))
            {
                inventoryItems.UnionWith(crystalIds);
                allItems.UnionWith(crystalIds);
            }
            else if (Kaleidoscope.Services.Resources.ResourceCatalog.TryGetMappingForTrackedDataType(type, out var mapping))
            {
                allItems.Add(mapping.ItemId);
            }
            else if (Kaleidoscope.Services.Resources.ResourceCatalog.TryGetHistoryCoordinates(type.ToString(), out var itemId, out _, out _))
            {
                allItems.Add(itemId);
            }
            else
            {
                anyChange = true;
            }
        }

        return new RelevanceFilter { InventoryItemIds = inventoryItems, AllItemIds = allItems, AnyChange = anyChange };
    }

    /// <summary>
    /// Runs on whichever thread records an observation; only stamps the time of relevant changes.
    /// </summary>
    private void OnObservationCommitted(Kaleidoscope.Models.Resources.ResourceKey key)
    {
        var filter = _relevance;
        if (filter == null)
            return;

        var now = Environment.TickCount64;
        var inventoryChange = filter.InventoryItemIds.Contains(key.ItemId)
            || (filter.InventoryItemIds.Count > 0
                && key.OwnerKind == Kaleidoscope.Models.Resources.OwnerKind.Retainer
                && _knownRetainerIds is { } known
                && !known.Contains(key.OwnerId));

        if (inventoryChange)
        {
            Volatile.Write(ref _lastInventoryChangeTicks, now);
            Volatile.Write(ref _lastRelevantChangeTicks, now);
        }
        else if (filter.AnyChange || filter.AllItemIds.Contains(key.ItemId))
        {
            Volatile.Write(ref _lastRelevantChangeTicks, now);
        }
    }

    /// <summary>
    /// Detects, on the render thread, changes that affect the table's contents.
    /// </summary>
    private bool HasRelevantChange()
    {
        var config = _configService.Config;
        var state = (CharacterDataCache.Version,
            _autoRetainerService?.CharacterLayoutVersion ?? 0,
            config.CharacterNameFormat,
            config.CharacterSortOrder);
        var changed = false;
        if (state != _lastTriggerState)
        {
            _lastTriggerState = state;
            changed = true;
        }

        // Rows reach the database about a second after the change is observed, so follow database
        // flushes for a while after each relevant change instead of reacting to the change itself.
        var lastRelevant = Volatile.Read(ref _lastRelevantChangeTicks);
        if (lastRelevant != 0
            && Environment.TickCount64 - lastRelevant <= RelevantChangeWindowMs
            && (_observations?.DbVersion ?? 0) != _dbVersionAtLastLaunch)
        {
            changed = true;
        }

        return changed;
    }

    public void Draw(DataToolSettings settings)
    {
        using (ProfilerService.BeginStaticChildScope("TableView"))
        {
            MaybeStartRefresh(settings);

            // Render the most recently completed snapshot; the background rebuild swaps in new data.
            var data = _cachedTableData;
            using (ProfilerService.BeginStaticChildScope("DrawTable"))
            {
                _tableWidget.Draw(data, settings);
            }
        }
    }

    /// <summary>
    /// Decides on the render thread whether to launch a background rebuild, snapshots the inputs it
    /// needs (mutating settings collections and framework-thread-only AutoRetainer data), and runs the
    /// heavy DB work off the render thread. Only one rebuild runs at a time; a trigger arriving while a
    /// rebuild is in flight is remembered and run once afterwards. Version-driven refreshes are
    /// debounced; settings/manual refreshes (via <see cref="RequestRefresh"/>) bypass the debounce.
    /// </summary>
    private void MaybeStartRefresh(DataToolSettings settings)
    {
        if (HasRelevantChange())
            _pendingVersionRefresh = true;

        if (_refreshInFlight)
            return;

        var versionRefreshDue = _pendingVersionRefresh &&
            (DateTime.UtcNow - _lastRefreshLaunchUtc) >= RefreshDebounce;
        if (!_pendingRefresh && !versionRefreshDue)
            return;

        var input = BuildTableRefreshInput(settings);
        _relevance = BuildRelevanceFilter(input.Columns);

        _pendingRefresh = false;
        _pendingVersionRefresh = false;
        _lastRefreshLaunchUtc = DateTime.UtcNow;
        _dbVersionAtLastLaunch = _observations?.DbVersion ?? 0;
        _refreshInFlight = true;

        _ = Task.Run(() =>
        {
            try
            {
                using (ProfilerService.BeginStaticChildScope("RefreshTableData"))
                {
                    var data = BuildTableData(input);
                    if (data != null)
                        _cachedTableData = data;
                }
            }
            catch (Exception ex)
            {
                _logDebug($"RefreshTableData error: {ex.Message}");
            }
            finally
            {
                _refreshInFlight = false;
            }
        });
    }

    /// <summary>
    /// Captures, on the render thread, an immutable snapshot of everything a rebuild reads: the
    /// mutable settings collections (copied so the background never enumerates a mutating list) and
    /// the shared AutoRetainer world map and registration order.
    /// </summary>
    private TableRefreshInput BuildTableRefreshInput(DataToolSettings settings)
    {
        var sg = settings.SpecialGrouping;
        var sgCopy = new SpecialGroupingSettings
        {
            Enabled = sg.Enabled,
            ActiveGrouping = sg.ActiveGrouping,
            EnabledElements = new HashSet<CrystalElement>(sg.EnabledElements),
            EnabledTiers = new HashSet<CrystalTier>(sg.EnabledTiers),
            AllGilEnabled = sg.AllGilEnabled,
            MergeGilCurrencies = sg.MergeGilCurrencies,
            AllCrystalsEnabled = sg.AllCrystalsEnabled
        };

        HashSet<ulong>? allowed = null;
        if (settings.UseCharacterFilter && settings.SelectedCharacterIds.Count > 0)
            allowed = settings.SelectedCharacterIds.ToHashSet();

        // AutoRetainer world map (CID -> world) and registration order come from the snapshot the
        // service shares between all tools, so a refresh never calls AutoRetainer.
        var arSnapshot = _autoRetainerService is { IsAvailable: true } ar ? ar.Snapshot : AutoRetainerSnapshot.Empty;
        var characterWorlds = arSnapshot.CharacterWorlds;

        // AutoRetainer registration order (used only by the AutoRetainer sort).
        var sortOrder = _configService.Config.CharacterSortOrder;
        Dictionary<ulong, int>? arOrderLookup = null;
        if (sortOrder == CharacterSortOrder.AutoRetainer)
        {
            var arOrder = arSnapshot.RegisteredCids;
            if (arOrder.Count > 0)
            {
                arOrderLookup = new Dictionary<ulong, int>(arOrder.Count);
                for (var i = 0; i < arOrder.Count; i++)
                    arOrderLookup[arOrder[i]] = i;
            }
        }

        return new TableRefreshInput
        {
            Columns = settings.Columns.ToList(),
            SpecialGrouping = sgCopy,
            AllowedCharacters = allowed,
            IncludeRetainers = settings.IncludeRetainers,
            ShowRetainerBreakdown = settings.ShowRetainerBreakdown,
            CharacterWorlds = characterWorlds,
            SortOrder = sortOrder,
            ArOrderLookup = arOrderLookup
        };
    }

    /// <summary>
    /// Builds the prepared table data from a render-thread snapshot. Runs on a background thread:
    /// every service it touches (character/time-series/inventory caches, world data) is safe for
    /// concurrent reads, and all framework-thread-only inputs arrive pre-snapshotted in <paramref name="input"/>.
    /// </summary>
    private PreparedItemTableData? BuildTableData(TableRefreshInput input)
    {
        var allColumns = input.Columns;

        // Apply special grouping filter to get visible columns
        List<ItemColumnConfig> columns;
        using (ProfilerService.BeginStaticChildScope("ApplyGroupingFilter"))
        {
            columns = SpecialGroupingHelper.ApplySpecialGroupingFilter(allColumns, input.SpecialGrouping).ToList();
        }

        if (columns.Count == 0)
        {
            return new PreparedItemTableData
            {
                Rows = Array.Empty<ItemTableCharacterRow>(),
                Columns = columns
            };
        }

        // Get all character names with disambiguation (from cache, no DB access)
        IReadOnlyDictionary<ulong, string?> characterNames;
        IReadOnlyDictionary<ulong, string> disambiguatedNames;
        Dictionary<ulong, string?> gameNames;
        using (ProfilerService.BeginStaticChildScope("GetCharacterNames"))
        {
            characterNames = CharacterDataCache.GetAllCharacterNamesDict();
            disambiguatedNames = CharacterDataCache.GetDisambiguatedNames(characterNames.Keys);

            // Build game name lookup for IPC calls (e.g., Lifestream relog)
            var extendedNames = CharacterDataCache.GetAllCharacterNamesExtended();
            gameNames = extendedNames.ToDictionary(x => x.characterId, x => x.gameName);
        }
        var rows = new Dictionary<ulong, ItemTableCharacterRow>();

        // Get world data for DC/Region lookups (from PriceTrackingService; effectively immutable snapshot)
        var worldData = _priceTrackingService?.WorldData;

        // Character world info (CID -> world), snapshotted from AutoRetainer on the render thread
        var characterWorlds = input.CharacterWorlds;

        // Get character filter (if using multi-select)
        HashSet<ulong>? allowedCharacters = input.AllowedCharacters;

        // Initialize rows for all known characters (filtered if applicable)
        foreach (var (charId, name) in characterNames)
        {
            // Skip characters not in the allowed set (if filtering is enabled)
            if (allowedCharacters != null && !allowedCharacters.Contains(charId))
                continue;

            var displayName = disambiguatedNames.TryGetValue(charId, out var formatted)
                ? formatted : name ?? $"CID:{charId}";

            // Get world info for this character
            var charWorldName = characterWorlds.TryGetValue(charId, out var w) ? w : string.Empty;
            var dcName = !string.IsNullOrEmpty(charWorldName) ? worldData?.GetDataCenterForWorld(charWorldName)?.Name ?? string.Empty : string.Empty;
            var regionName = !string.IsNullOrEmpty(charWorldName) ? worldData?.GetRegionForWorld(charWorldName) ?? string.Empty : string.Empty;

            rows[charId] = new ItemTableCharacterRow
            {
                CharacterId = charId,
                Name = displayName,
                GameName = gameNames.TryGetValue(charId, out var gn) ? gn ?? displayName : displayName,
                WorldName = charWorldName,
                DataCenterName = dcName,
                RegionName = regionName,
                ItemCounts = new Dictionary<uint, long>()
            };
        }

        // Fetch inventories once for all item columns and inventory-aggregated currency columns
        // (crystals/ventures) - avoids per-column full-table DB scans.
        List<Kaleidoscope.Models.Inventory.InventoryCacheEntry>? allInventories = null;
        var needsInventories = columns.Any(c =>
            !c.IsCurrency || CrystalColumnAggregator.UsesInventoryAggregation((TrackedDataType)c.Id));
        if (needsInventories && _inventoryCacheService != null)
        {
            using (ProfilerService.BeginStaticChildScope("GetAllInventories"))
            {
                allInventories = GetInventorySnapshot(_inventoryCacheService, BuildRelevanceFilter(columns).InventoryItemIds);
            }
        }

        // Populate data for each column
        using (ProfilerService.BeginStaticChildScope("PopulateColumns"))
        {
            foreach (var column in columns)
            {
                if (column.IsCurrency)
                {
                    PopulateCurrencyData(column, rows, allInventories);
                }
                else
                {
                    PopulateItemData(column, rows, input.IncludeRetainers, input.ShowRetainerBreakdown, allInventories);
                }
            }
        }

        // Apply gil merging if enabled
        if (input.SpecialGrouping.AllGilEnabled && input.SpecialGrouping.MergeGilCurrencies)
        {
            ApplyGilMerging(rows);
        }

        // Sort rows
        List<ItemTableCharacterRow> sortedRows;
        using (ProfilerService.BeginStaticChildScope("SortRows"))
        {
            sortedRows = SortRows(rows.Values, input.SortOrder, input.ArOrderLookup);
        }

        return new PreparedItemTableData
        {
            Rows = sortedRows,
            Columns = columns
        };
    }

    /// <summary>
    /// Applies the configured character sort order to freshly built rows on the background thread.
    /// Uses the AutoRetainer order snapshotted on the render thread rather than calling AutoRetainer
    /// IPC (which is framework-thread-only); alphabetical orders are name-only and delegate to
    /// <see cref="CharacterSortHelper"/> with no AutoRetainer dependency.
    /// </summary>
    private List<ItemTableCharacterRow> SortRows(
        IEnumerable<ItemTableCharacterRow> rows,
        CharacterSortOrder sortOrder,
        Dictionary<ulong, int>? arOrderLookup)
    {
        if (sortOrder == CharacterSortOrder.AutoRetainer && arOrderLookup != null)
        {
            // Registered characters first in AR order; the rest fall to the end, ordered by name.
            return rows
                .OrderBy(r => arOrderLookup.TryGetValue(r.CharacterId, out var order) ? order : int.MaxValue)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return CharacterSortHelper.SortByCharacter(
            rows,
            _configService,
            null,
            r => r.CharacterId,
            r => r.Name).ToList();
    }

    /// <summary>
    /// Immutable snapshot of the settings and framework-thread-only data a table rebuild needs,
    /// captured on the render thread so the background rebuild never enumerates a mutating settings
    /// collection or calls AutoRetainer IPC off the framework thread.
    /// </summary>
    private sealed class TableRefreshInput
    {
        public required IReadOnlyList<ItemColumnConfig> Columns { get; init; }
        public required SpecialGroupingSettings SpecialGrouping { get; init; }
        public required HashSet<ulong>? AllowedCharacters { get; init; }
        public required bool IncludeRetainers { get; init; }
        public required bool ShowRetainerBreakdown { get; init; }
        public required IReadOnlyDictionary<ulong, string> CharacterWorlds { get; init; }
        public required CharacterSortOrder SortOrder { get; init; }
        public required Dictionary<ulong, int>? ArOrderLookup { get; init; }
    }

    /// <summary>
    /// Returns the inventories for a rebuild, reading them from the database only when one of the
    /// needed items changed (or a new retainer appeared) since the last read, the needed items grew,
    /// or the last read came too soon after a change to be sure it was flushed. Background thread.
    /// </summary>
    private List<Kaleidoscope.Models.Inventory.InventoryCacheEntry> GetInventorySnapshot(
        InventoryCacheService inventoryCacheService,
        HashSet<uint> neededItems)
    {
        var lastChange = Volatile.Read(ref _lastInventoryChangeTicks);
        if (_inventorySnapshot != null
            && _inventorySnapshotSettled
            && lastChange < _inventorySnapshotTicks
            && _inventorySnapshotItems != null
            && neededItems.IsSubsetOf(_inventorySnapshotItems))
        {
            return _inventorySnapshot;
        }

        var fetchTicks = Environment.TickCount64;
        var inventories = inventoryCacheService.GetAllInventories();

        _inventorySnapshot = inventories;
        _inventorySnapshotItems = neededItems;
        _inventorySnapshotTicks = fetchTicks;
        _inventorySnapshotSettled = lastChange == 0 || fetchTicks - lastChange >= InventorySettleMs;

        var retainers = new HashSet<ulong>();
        foreach (var entry in inventories)
        {
            if (entry.RetainerId != 0)
                retainers.Add(entry.RetainerId);
        }
        _knownRetainerIds = retainers;

        return inventories;
    }

    private void PopulateCurrencyData(
        ItemColumnConfig column,
        Dictionary<ulong, ItemTableCharacterRow> rows,
        List<Kaleidoscope.Models.Inventory.InventoryCacheEntry>? allInventories)
    {
        using (ProfilerService.BeginStaticChildScope("PopulateCurrency"))
        {
            try
            {
                var dataType = (TrackedDataType)column.Id;

                // Crystal/venture columns sum from the already-fetched inventory snapshot instead
                // of running another full-table DB aggregate under the read lock.
                if (allInventories != null && CrystalColumnAggregator.TryGetItemIds(dataType, out var itemIds))
                {
                    using (ProfilerService.BeginStaticChildScope("AggregateCrystalColumn"))
                    {
                        foreach (var (charId, value) in CrystalColumnAggregator.SumPerCharacter(allInventories, itemIds))
                        {
                            if (rows.TryGetValue(charId, out var row))
                                row.ItemCounts[column.Id] = value;
                        }
                    }
                    return;
                }

                var variableName = dataType.ToString();

                using (ProfilerService.BeginStaticChildScope("CacheGetLatestValues"))
                {
                    // Cache-first: get latest values from TimeSeriesCacheService
                    var latestValues = CacheService.GetLatestValuesForVariable(variableName);

                    foreach (var (charId, value) in latestValues)
                    {
                        if (rows.TryGetValue(charId, out var row))
                        {
                            row.ItemCounts[column.Id] = value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logDebug($"PopulateCurrencyData error: {ex.Message}");
            }
        }
    }

    private void PopulateItemData(
        ItemColumnConfig column,
        Dictionary<ulong, ItemTableCharacterRow> rows,
        bool includeRetainers,
        bool showRetainerBreakdown,
        List<Kaleidoscope.Models.Inventory.InventoryCacheEntry>? allInventories)
    {
        using (ProfilerService.BeginStaticChildScope("PopulateItem"))
        {
            try
            {
                if (allInventories == null) return;

                foreach (var cache in allInventories)
                {
                    if (!rows.TryGetValue(cache.CharacterId, out var row))
                        continue;

                    var count = cache.Items
                        .Where(i => i.ItemId == column.Id)
                        .Sum(i => (long)i.Quantity);

                    row.ItemCounts.TryAdd(column.Id, 0);

                    if (cache.SourceType == Kaleidoscope.Models.Inventory.InventorySourceType.Player)
                    {
                        // Glamour Dresser / Armoire copies are the character's own storage: they count
                        // toward the character's total (matching the Item_{id} history series) and get
                        // their own breakdown rows so the expanded view still adds up.
                        var dresserCount = SumGlamourStorage(cache, column.Id, Kaleidoscope.Models.Resources.Container.GlamourChest);
                        var armoireCount = SumGlamourStorage(cache, column.Id, Kaleidoscope.Models.Resources.Container.Armoire);

                        // Always add player inventory to total
                        row.ItemCounts[column.Id] += count + dresserCount + armoireCount;

                        // If showing breakdown, also track player-only counts
                        if (showRetainerBreakdown)
                        {
                            row.PlayerItemCounts ??= new Dictionary<uint, long>();
                            row.PlayerItemCounts.TryAdd(column.Id, 0);
                            row.PlayerItemCounts[column.Id] += count;

                            AddStorageBreakdown(row, column.Id, "Glamour Dresser", dresserCount);
                            AddStorageBreakdown(row, column.Id, "Armoire", armoireCount);
                        }
                    }
                    else if (cache.SourceType == Kaleidoscope.Models.Inventory.InventorySourceType.Retainer)
                    {
                        if (cache.RetainerId == 0) continue;

                        // Add retainer inventory to total if includeRetainers is enabled
                        if (includeRetainers)
                        {
                            row.ItemCounts[column.Id] += count;
                        }

                        // If showing breakdown, always register the retainer so it appears as a tree
                        // child even when it has 0 of this item (e.g. freshly imported retainers).
                        if (showRetainerBreakdown)
                        {
                            var retainerKey = (cache.RetainerId, cache.Name ?? $"Retainer {cache.RetainerId}");
                            row.RetainerBreakdown ??= new Dictionary<(ulong, string), Dictionary<uint, long>>();

                            if (!row.RetainerBreakdown.TryGetValue(retainerKey, out var retainerCounts))
                            {
                                retainerCounts = new Dictionary<uint, long>();
                                row.RetainerBreakdown[retainerKey] = retainerCounts;
                            }

                            retainerCounts.TryAdd(column.Id, 0);
                            if (count > 0)
                                retainerCounts[column.Id] += count;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logDebug($"PopulateItemData error: {ex.Message}");
            }
        }
    }

    private static long SumGlamourStorage(Kaleidoscope.Models.Inventory.InventoryCacheEntry cache, uint itemId, Kaleidoscope.Models.Resources.Container container)
    {
        long sum = 0;
        foreach (var item in cache.GlamourStorageItems)
        {
            if (item.ItemId == itemId && item.ContainerType == (uint)container)
                sum += item.Quantity;
        }
        return sum;
    }

    /// <summary>
    /// Adds a Glamour Dresser / Armoire child row to the breakdown. Unlike retainers these are only
    /// listed when they hold the item, so characters without stored copies don't grow empty rows.
    /// Keyed with id 0, which no real retainer uses.
    /// </summary>
    private static void AddStorageBreakdown(ItemTableCharacterRow row, uint columnId, string name, long count)
    {
        if (count <= 0) return;

        row.RetainerBreakdown ??= new Dictionary<(ulong, string), Dictionary<uint, long>>();
        var key = (0UL, name);
        if (!row.RetainerBreakdown.TryGetValue(key, out var counts))
        {
            counts = new Dictionary<uint, long>();
            row.RetainerBreakdown[key] = counts;
        }
        counts.TryGetValue(columnId, out var current);
        counts[columnId] = current + count;
    }

    private void ApplyGilMerging(Dictionary<ulong, ItemTableCharacterRow> rows)
    {
        var gilId = (uint)TrackedDataType.Gil;
        var fcGilId = (uint)TrackedDataType.FreeCompanyGil;
        var retainerGilId = (uint)TrackedDataType.RetainerGil;

        foreach (var row in rows.Values)
        {
            long totalGil = 0;

            if (row.ItemCounts.TryGetValue(gilId, out var gil))
                totalGil += gil;
            if (row.ItemCounts.TryGetValue(fcGilId, out var fcGil))
                totalGil += fcGil;
            if (row.ItemCounts.TryGetValue(retainerGilId, out var retainerGil))
                totalGil += retainerGil;

            row.ItemCounts[gilId] = totalGil;
        }
    }
}
