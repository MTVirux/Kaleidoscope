using Kaleidoscope.Models;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Resources.Adapters;
using OtterGui.Services;
using System.Collections.Concurrent;
using Kaleidoscope.Services.Characters;

namespace Kaleidoscope.Services;

/// <summary>
/// High-performance in-memory cache for time-series data.
/// Provides instant read access for UI components while background DB writes continue.
/// </summary>
/// <remarks>
/// Key design principles:
/// 1. All reads come from cache (no DB queries during graph rendering)
/// 2. Writes update cache immediately, then queue DB write
/// 3. Cache is populated from DB on startup/first access
/// 4. Memory bounded via sliding window and LRU eviction
/// </remarks>
public sealed class TimeSeriesCacheService : IDisposable, IRequiredService
{
    private readonly ConfigurationService _configService;
    private readonly KaleidoscopeDbService _dbService;
    private readonly CharacterDataCacheService _characterDataCache;
    private readonly Kaleidoscope.Services.Resources.ResourceStore? _resourceStore;

    private readonly ConcurrentDictionary<CacheKey, TimeSeriesCache> _cache = new();

    private long _cacheHits;
    private long _cacheMisses;
    private long _version;

    public event Action<string, ulong>? OnCacheUpdated;

    /// <summary>
    /// Monotonically increasing version counter. Incremented on every cache mutation.
    /// Consumers can compare against a stored version to detect changes without polling.
    /// </summary>
    public long Version => Volatile.Read(ref _version);

    public TimeSeriesCacheConfig CacheConfig => _configService.Config.TimeSeriesCacheConfig;
    public long CacheHits => _cacheHits;
    public long CacheMisses => _cacheMisses;
    public long TotalCachedPoints => _cache.Values.Sum(c => c.PointCount);

    public TimeSeriesCacheService(ConfigurationService configService, KaleidoscopeDbService dbService, CharacterDataCacheService characterDataCache,
        Kaleidoscope.Services.Resources.ResourceStore? resourceStore = null)
    {
        _configService = configService;
        _dbService = dbService;
        _characterDataCache = characterDataCache;
        _resourceStore = resourceStore;
        LogService.Debug(LogCategory.Cache, "[TimeSeriesCacheService] Initialized");
    }

    public IReadOnlyList<(ulong characterId, DateTime timestamp, long value)> GetAllCachedPoints(string variable)
    {
        return GetAllCachedPoints(variable, null);
    }

    /// <summary>
    /// Gets all cached points across all characters for a variable, optionally filtered by time.
    /// </summary>
    /// <param name="variable">The variable name to query.</param>
    /// <param name="since">Optional: only return points after this timestamp.</param>
    /// <returns>List of (characterId, timestamp, value) tuples sorted by timestamp.</returns>
    public IReadOnlyList<(ulong characterId, DateTime timestamp, long value)> GetAllCachedPoints(string variable, DateTime? since)
    {
        var result = new List<(ulong, DateTime, long)>();
        var foundAny = false;

        foreach (var kvp in _cache)
        {
            if (kvp.Key.Variable != variable) continue;
            foundAny = true;

            var characterId = kvp.Key.CharacterId;
            var points = since.HasValue
                ? kvp.Value.GetPointsSince(since.Value)
                : kvp.Value.GetPoints();
            foreach (var (ts, val) in points)
            {
                result.Add((characterId, ts, val));
            }
        }

        if (foundAny)
        {
            Interlocked.Increment(ref _cacheHits);
            LogService.Verbose(LogCategory.Cache, $"[Cache HIT] GetAllCachedPoints({variable}) - {result.Count} points");
        }
        else
        {
            Interlocked.Increment(ref _cacheMisses);
            LogService.Verbose(LogCategory.Cache, $"[Cache MISS] GetAllCachedPoints({variable})");
        }

        result.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        return result;
    }

    /// <summary>
    /// Gets a character's display name from cache (display_name if set, otherwise game name).
    /// </summary>
    public string? GetCharacterName(ulong characterId)
    {
        return _characterDataCache.GetCharacterName(characterId);
    }

    public uint? GetCharacterTimeSeriesColor(ulong characterId)
    {
        return _characterDataCache.GetCharacterTimeSeriesColor(characterId);
    }

    /// <summary>
    /// Gets a formatted character name based on the current name format setting.
    /// Returns display_name if set (unformatted), otherwise formats the game name.
    /// </summary>
    public string? GetFormattedCharacterName(ulong characterId)
    {
        return _characterDataCache.GetFormattedCharacterName(characterId);
    }

    /// <summary>
    /// Gets disambiguated display names for a set of character IDs.
    /// When multiple characters have the same formatted name, appends a short identifier.
    /// </summary>
    /// <param name="characterIds">The character IDs to get names for.</param>
    /// <returns>Dictionary mapping character ID to disambiguated display name.</returns>
    public Dictionary<ulong, string> GetDisambiguatedNames(IEnumerable<ulong> characterIds)
    {
        return _characterDataCache.GetDisambiguatedNames(characterIds);
    }

    /// <summary>
    /// Gets the latest cached value for each character for a given variable.
    /// Special cases for variables that require parent-owner aggregation or multi-itemId summing
    /// are dispatched directly to resources-table queries. Everything else falls through to the
    /// legacy translator path via resource_history.
    /// </summary>
    /// <returns>Dictionary of characterId -> latest value.</returns>
    public Dictionary<ulong, long> GetLatestValuesForVariable(string variable)
    {
        // Special cases: these variables cannot be resolved through the single-(item,container,owner)
        // translator path because they either span multiple owners (retainer gil → parent_owner_id)
        // or multiple item IDs (crystals). Query the resources table directly.
        // Player-scoped single-item currencies (Gil, MGP, Wolf Marks, Allied Seals) share one read
        // path: the in-memory store when available, else the resources-table fallback.
        if (PlayerScopedVariableItemIds.TryGetValue(variable, out var playerScopedItemId))
            return PlayerScopedSum(playerScopedItemId);

        switch (variable)
        {
            case "RetainerGil":
                return _dbService.GetRetainerGilPerCharacter();
            case "FreeCompanyGil":
                // FC gil is stored per FC; it is shown on the character who last saw it (parent owner).
                return _dbService.GetFreeCompanyGilPerCharacter();
            case "FreeCompanyCredits":
                // Current-state read (last-write-wins), NOT timestamp-ordered history: a stale live
                // history point (stamped UtcNow) would otherwise shadow an imported value stamped with
                // AutoRetainer's older FCPointsLastUpdate. FC credits are keyed by the holding
                // character's content id under OwnerKind.FreeCompany — a distinct owner scope from the
                // Player-scoped currencies above, so this case stays explicit.
                if (_resourceStore != null)
                    return _resourceStore.GetPerOwnerSum(
                        Kaleidoscope.Services.Resources.ResourceCatalog.FCCreditsItemId,
                        Kaleidoscope.Models.Resources.OwnerKind.FreeCompany);
                return _dbService.GetFreeCompanyCreditsPerCharacter();
            case "FireCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Fire));
            case "IceCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Ice));
            case "WindCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Wind));
            case "EarthCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Earth));
            case "LightningCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Lightning));
            case "WaterCrystals":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetCrystalItemIdsForElement(CrystalElement.Water));
            case "CrystalsTotal":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(
                    SpecialGroupingHelper.GetAllCrystalItemIds());
            case "Ventures":
                return _dbService.GetItemSumPerCharacterIncludingRetainers(new uint[] { 21072 });
        }

        // Existing translator-based path for everything else (tomestones, scrips, GC seals, etc.)
        return GetLatestValuesForVariableViaResources(variable);
    }

    /// <summary>
    /// Player-scoped single-item currencies (Gil, MGP, Wolf Marks, Allied Seals) that resolve to a
    /// per-owner sum over OwnerKind.Player. Drives the shared <see cref="PlayerScopedSum"/> path.
    /// </summary>
    private static readonly Dictionary<string, uint> PlayerScopedVariableItemIds = new(StringComparer.Ordinal)
    {
        ["Gil"]         = Kaleidoscope.Services.Resources.ResourceCatalog.GilItemId,
        ["MGP"]         = Kaleidoscope.Services.Resources.ResourceCatalog.MGPItemId,
        ["WolfMarks"]   = Kaleidoscope.Services.Resources.ResourceCatalog.WolfMarksItemId,
        ["AlliedSeals"] = Kaleidoscope.Services.Resources.ResourceCatalog.AlliedSealsItemId,
    };

    /// <summary>
    /// Latest value per character for a Player-scoped item: the in-memory ResourceStore when
    /// available (sub-frame latency vs. ~1s DB batching), otherwise the resources-table fallback.
    /// </summary>
    private Dictionary<ulong, long> PlayerScopedSum(uint itemId)
    {
        if (_resourceStore != null)
            return _resourceStore.GetPerOwnerSum(itemId, Kaleidoscope.Models.Resources.OwnerKind.Player);
        return _dbService.GetItemSumPerCharacterPlayerOnly(
            itemId, (int)Kaleidoscope.Models.Resources.Container.SpecialPlayer);
    }

    private Dictionary<ulong, long> GetLatestValuesForVariableViaResources(string variable)
    {
        if (Kaleidoscope.Services.Resources.ResourceCatalog.TryGetHistoryCoordinates(variable, out var itemId, out var container, out var isAlias))
            return isAlias ? new Dictionary<ulong, long>() : _dbService.GetLatestHistoryValuesForAllOwners(itemId, (int)container);

        var result = new Dictionary<ulong, long>();
        var pairs = _dbService.GetSeriesByVariablePrefixSuffix(variable, null);
        foreach (var (v, charId) in pairs)
        {
            if (v != variable) continue;
            var spec = LegacyVariableTranslator.Translate(variable, charId);
            if (spec == null) continue;
            var latest = _dbService.GetLatestHistoryValue(spec.Value.ItemId, spec.Value.OwnerId, (int)spec.Value.Container);
            if (latest.HasValue) result[charId] = latest.Value;
        }
        return result;
    }

    /// <summary>
    /// Gets all points for a variable from resource_history, grouped by variable name.
    /// Compatible with DbService.GetAllPointsBatch signature.
    /// </summary>
    /// <param name="variable">The variable name to query.</param>
    /// <param name="since">Only return points after this timestamp. If null, returns all points.</param>
    /// <returns>Dictionary with variable name as key and list of points as value.</returns>
    public Dictionary<string, List<(ulong characterId, DateTime timestamp, long value)>> GetAllPointsBatch(string variable, DateTime? since)
    {
        return GetPointsBatchViaResources(variable, suffix: null, since);
    }

    /// <summary>
    /// Gets all points for variables matching a prefix+suffix pattern from resource_history.
    /// Compatible with DbService.GetPointsBatchWithSuffix signature.
    /// </summary>
    /// <param name="prefix">Variable name prefix (e.g., "ItemRetainerX_").</param>
    /// <param name="suffix">Variable name suffix (e.g., "_12345").</param>
    /// <param name="since">Only return points after this timestamp. If null, returns all points.</param>
    /// <returns>Dictionary with variable name as key and list of points as value.</returns>
    public Dictionary<string, List<(ulong characterId, DateTime timestamp, long value)>> GetPointsBatchWithSuffix(string prefix, string suffix, DateTime? since)
    {
        return GetPointsBatchViaResources(prefix, suffix, since);
    }

    private Dictionary<string, List<(ulong characterId, DateTime timestamp, long value)>> GetPointsBatchViaResources(
        string prefix, string? suffix, DateTime? since)
    {
        var result = new Dictionary<string, List<(ulong, DateTime, long)>>();

        // Known variable shapes map straight to an (item, container) pair. Discovering series via
        // GetSeriesByVariablePrefixSuffix scans all of resource_history on every call.
        if (string.IsNullOrEmpty(suffix) &&
            Kaleidoscope.Services.Resources.ResourceCatalog.TryGetHistoryCoordinates(prefix, out var itemId, out var container, out var isAlias))
        {
            if (!isAlias)
                AddHistoryPoints(result, itemId, container, since, _ => prefix);
            return result;
        }
        if (prefix == "ItemRetainerX_" && suffix is ['_', ..] && uint.TryParse(suffix.AsSpan(1), out var retainerItemId))
        {
            AddHistoryPoints(result, retainerItemId, Kaleidoscope.Models.Resources.Container.RetainerPage1, since,
                retainerId => $"ItemRetainerX_{retainerId}_{retainerItemId}");
            return result;
        }

        var pairs = _dbService.GetSeriesByVariablePrefixSuffix(prefix, suffix);

        foreach (var (variable, charId) in pairs)
        {
            var spec = LegacyVariableTranslator.Translate(variable, charId);
            if (spec == null) continue;

            var points = _dbService.GetHistoryPoints(spec.Value.ItemId, spec.Value.OwnerId, (int)spec.Value.Container, since);
            if (points.Count == 0) continue;

            if (!result.TryGetValue(variable, out var list))
            {
                list = new List<(ulong, DateTime, long)>();
                result[variable] = list;
            }

            foreach (var (ts, val) in points)
                list.Add((charId, new DateTime(ts, DateTimeKind.Utc), val));
        }

        return result;
    }

    private void AddHistoryPoints(
        Dictionary<string, List<(ulong characterId, DateTime timestamp, long value)>> result,
        uint itemId, Kaleidoscope.Models.Resources.Container container, DateTime? since, Func<ulong, string> variableForOwner)
    {
        foreach (var (ownerId, ts, val) in _dbService.GetHistoryPointsForAllOwners(itemId, (int)container, since))
        {
            var variable = variableForOwner(ownerId);
            if (!result.TryGetValue(variable, out var list))
            {
                list = new List<(ulong, DateTime, long)>();
                result[variable] = list;
            }
            list.Add((ownerId, new DateTime(ts, DateTimeKind.Utc), val));
        }
    }

    public bool HasDataForVariable(string variable)
    {
        return _cache.Keys.Any(k => k.Variable == variable);
    }

    /// <summary>
    /// Adds or updates a single point in the cache.
    /// Call this immediately when new data is received (before DB write).
    /// </summary>
    /// <param name="variable">The variable name (e.g., "Gil", "TomestonePoetics").</param>
    /// <param name="characterId">The character's content ID.</param>
    /// <param name="value">The new value.</param>
    /// <param name="timestamp">Optional timestamp (defaults to UTC now).</param>
    /// <returns>True if this is a new value (different from last cached value).</returns>
    public bool AddPoint(string variable, ulong characterId, long value, DateTime? timestamp = null)
    {
        var key = new CacheKey(variable, characterId);
        var ts = timestamp ?? DateTime.UtcNow;

        var cache = _cache.GetOrAdd(key, _ => new TimeSeriesCache(CacheConfig.MaxPointsPerSeries));

        var lastPoint = cache.GetLastPoint();
        if (lastPoint.HasValue && lastPoint.Value.value == value)
        {
            return false;
        }

        cache.AddPoint(ts, value);
        Interlocked.Increment(ref _version);

        OnCacheUpdated?.Invoke(variable, characterId);

        // Apply "Max Cache Duration" as new data arrives.
        TrimOldDataIfDue();

        return true;
    }

    /// <summary>
    /// Populates the cache from database data.
    /// Call this during initialization or when cache needs to be refreshed.
    /// </summary>
    public void PopulateFromDatabase(string variable, ulong characterId, IEnumerable<(DateTime timestamp, long value)> points)
    {
        var key = new CacheKey(variable, characterId);
        var cache = _cache.GetOrAdd(key, _ => new TimeSeriesCache(CacheConfig.MaxPointsPerSeries));

        cache.Clear();
        foreach (var (ts, val) in points)
        {
            cache.AddPoint(ts, val);
        }
        Interlocked.Increment(ref _version);
    }

    public void SetCharacterName(ulong characterId, string name)
    {
        _characterDataCache.SetCharacterName(characterId, name);
    }

    public void SetCharacterDisplayName(ulong characterId, string? displayName)
    {
        _characterDataCache.SetCharacterDisplayName(characterId, displayName);
    }

    public void SetCharacterTimeSeriesColor(ulong characterId, uint? color)
    {
        _characterDataCache.SetCharacterTimeSeriesColor(characterId, color);
    }

    public void InvalidateVariable(string variable)
    {
        var keysToRemove = _cache.Keys.Where(k => k.Variable == variable).ToList();
        var removed = false;
        foreach (var key in keysToRemove)
        {
            removed |= _cache.TryRemove(key, out _);
        }

        if (removed)
            Interlocked.Increment(ref _version);
    }

    public void ClearAll()
    {
        _cache.Clear();
        _cacheHits = 0;
        _cacheMisses = 0;
        Interlocked.Increment(ref _version);
    }

    public void RemoveCharacter(ulong characterId)
    {
        var keysToRemove = _cache.Keys.Where(k => k.CharacterId == characterId).ToList();
        var removed = false;
        foreach (var key in keysToRemove)
        {
            removed |= _cache.TryRemove(key, out _);
        }

        _characterDataCache.RemoveCharacter(characterId);

        if (removed)
            Interlocked.Increment(ref _version);
    }

    /// <summary>How often <see cref="AddPoint"/> applies "Max Cache Duration" on its own.</summary>
    private static readonly TimeSpan TrimInterval = TimeSpan.FromMinutes(10);

    /// <summary>UTC ticks of the last trim (0 = never); updated with Interlocked.</summary>
    private long _lastTrimTicks;

    /// <summary>
    /// Trims old data from all cached series based on the configured time window
    /// ("Max Cache Duration"). Runs periodically on its own (see <see cref="AddPoint"/>) and
    /// when the setting changes. Each series keeps its newest point, so the current value is never lost.
    /// </summary>
    /// <returns>The number of points removed.</returns>
    public int TrimOldData()
    {
        Interlocked.Exchange(ref _lastTrimTicks, DateTime.UtcNow.Ticks);
        var cutoff = DateTime.UtcNow.AddHours(-Math.Max(1, CacheConfig.MaxCacheHours));

        var removed = 0;
        foreach (var cache in _cache.Values)
        {
            removed += cache.TrimBefore(cutoff);
        }

        var emptyKeys = _cache.Where(kvp => kvp.Value.PointCount == 0).Select(kvp => kvp.Key).ToList();
        foreach (var key in emptyKeys)
        {
            _cache.TryRemove(key, out _);
        }

        if (removed > 0)
        {
            Interlocked.Increment(ref _version);
            LogService.Debug(LogCategory.Cache, $"[TimeSeriesCacheService] Trimmed {removed} points older than {CacheConfig.MaxCacheHours}h");
        }
        return removed;
    }

    /// <summary>Runs <see cref="TrimOldData"/> if the last trim is older than <see cref="TrimInterval"/>.</summary>
    private void TrimOldDataIfDue()
    {
        var last = Interlocked.Read(ref _lastTrimTicks);
        var now = DateTime.UtcNow.Ticks;
        if (last != 0 && now - last < TrimInterval.Ticks)
            return;

        // First caller in this interval does the trim; concurrent callers skip it.
        if (Interlocked.CompareExchange(ref _lastTrimTicks, now, last) != last)
            return;

        // The first call only starts the interval: right after startup the cache holds
        // exactly what pre-population loaded.
        if (last == 0)
            return;

        try
        {
            TrimOldData();
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Cache, "[TimeSeriesCacheService] Periodic cache trim failed", ex);
        }
    }

    public CacheStatistics GetStatistics()
    {
        return new CacheStatistics
        {
            SeriesCount = _cache.Count,
            TotalPoints = TotalCachedPoints,
            CharacterCount = _characterDataCache.CachedCharacterCount,
            CacheHits = _cacheHits,
            CacheMisses = _cacheMisses,
            HitRate = _cacheHits + _cacheMisses > 0
                ? (double)_cacheHits / (_cacheHits + _cacheMisses)
                : 0.0
        };
    }

    public void Dispose()
    {
        ClearAll();
    }

    private readonly record struct CacheKey(string Variable, ulong CharacterId);
}

/// <summary>
/// Thread-safe cache for a single time series (one variable for one character).
/// </summary>
internal sealed class TimeSeriesCache
{
    private readonly object _lock = new();
    private readonly List<(DateTime timestamp, long value)> _points = new();
    private readonly int _maxPoints;

    public int PointCount
    {
        get
        {
            lock (_lock)
            {
                return _points.Count;
            }
        }
    }

    public TimeSeriesCache(int maxPoints)
    {
        _maxPoints = maxPoints;
    }

    public void AddPoint(DateTime timestamp, long value)
    {
        lock (_lock)
        {
            _points.Add((timestamp, value));

            if (_points.Count > _maxPoints)
            {
                var removeCount = _points.Count - _maxPoints;
                _points.RemoveRange(0, removeCount);
            }
        }
    }

    public IReadOnlyList<(DateTime timestamp, long value)> GetPoints()
    {
        lock (_lock)
        {
            return _points.ToList();
        }
    }

    public IReadOnlyList<(DateTime timestamp, long value)> GetPointsSince(DateTime since)
    {
        lock (_lock)
        {
            return _points.Where(p => p.timestamp >= since).ToList();
        }
    }

    public (DateTime timestamp, long value)? GetLastPoint()
    {
        lock (_lock)
        {
            return _points.Count > 0 ? _points[^1] : null;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _points.Clear();
        }
    }

    /// <summary>
    /// Removes points older than <paramref name="cutoff"/>, except the newest of them: it holds the
    /// series' value at the cutoff (and its current value if nothing newer exists).
    /// </summary>
    /// <returns>The number of points removed.</returns>
    public int TrimBefore(DateTime cutoff)
    {
        lock (_lock)
        {
            var olderCount = 0;
            for (var i = 0; i < _points.Count; i++)
            {
                if (_points[i].timestamp >= cutoff) break;
                olderCount++;
            }

            var removeCount = olderCount - 1;
            if (removeCount > 0)
            {
                _points.RemoveRange(0, removeCount);
                return removeCount;
            }
            return 0;
        }
    }
}

public sealed class TimeSeriesCacheConfig
{
    /// <summary>
    /// Maximum number of points to cache per series.
    /// Default: 10000 points (~10KB per series).
    /// </summary>
    public int MaxPointsPerSeries { get; set; } = 10000;

    /// <summary>
    /// Maximum hours of data to keep in cache.
    /// Older data is trimmed during maintenance.
    /// Default: 168 hours (7 days).
    /// </summary>
    public int MaxCacheHours { get; set; } = 168;

    /// <summary>No longer used: the cache is not preloaded at startup. Kept so existing configs still load.</summary>
    public bool PrePopulateOnStartup { get; set; } = true;

    /// <summary>No longer used: the cache is not preloaded at startup. Kept so existing configs still load.</summary>
    public int StartupLoadHours { get; set; } = 24;
}

public readonly struct CacheStatistics
{
    public int SeriesCount { get; init; }
    public long TotalPoints { get; init; }
    public int CharacterCount { get; init; }
    public long CacheHits { get; init; }
    public long CacheMisses { get; init; }
    public double HitRate { get; init; }
}
