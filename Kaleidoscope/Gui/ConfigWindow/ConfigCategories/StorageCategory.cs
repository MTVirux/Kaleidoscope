using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Kaleidoscope.Gui.Common;
using Kaleidoscope.Gui.Widgets;
using Kaleidoscope.Gui.Widgets.Combo;
using Kaleidoscope.Models;
using Kaleidoscope.Services;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Inventory;
using Kaleidoscope.Gui.Widgets.DatePicker;
using OtterGui.Classes;
using Kaleidoscope.Services.Universalis;

namespace Kaleidoscope.Gui.ConfigWindow.ConfigCategories;

/// <summary>
/// Data type mode for cleanup operations.
/// </summary>
public enum CleanupDataMode
{
    Currencies,
    Items
}

/// <summary>
/// Storage &amp; Cache configuration category in the config window.
/// Centralizes all database and memory cache size settings with detailed tooltips.
/// </summary>
public sealed class StorageCategory : IConfigCategory, IDisposable
{
    private readonly ConfigurationService _configService;
    private readonly CurrencyTrackerService _currencyTrackerService;
    private readonly ITextureProvider _textureProvider;
    private readonly IDataManager _dataManager;
    private readonly FavoritesService _favoritesService;
    private readonly MessageService _messageService;
    private readonly AutoRetainerService? _autoRetainerService;
    private readonly PriceTrackingService? _priceTrackingService;
    
    // Data Cleanup Section state
    private CleanupDataMode _cleanupDataMode = CleanupDataMode.Currencies;
    private CurrencyComboDropdown? _cleanupCurrencyCombo;
    private ItemComboDropdown? _cleanupItemCombo;
    private CharacterCombo? _cleanupCharacterCombo;
    private DatePickerWidget? _startDatePicker;
    private DatePickerWidget? _endDatePicker;
    private List<(ulong characterId, DateTime timestamp, long value)> _previewPoints = new();
    private int _previewCurrentPage;
    private const int PreviewPageSize = 50;
    private bool _backupBeforeDelete;
    private bool _vacuumAfterDelete;
    private bool _deleteConfirmationOpen;
    private (int count, long estimatedBytes) _deleteStats;
    private (DateTime? earliest, DateTime? latest) _cachedDataRange;
    private string? _lastBackupPath;
    private int _lastDeletedCount;
    private bool _showDeleteResult;

    // The preview and the backup/delete/compaction run on a background thread. A finished preview
    // is handed over as one object and applied on the draw thread; notifications are queued for the
    // draw thread as well.
    private sealed class PreviewResult
    {
        public required List<(ulong characterId, DateTime timestamp, long value)> Points { get; init; }
        public required int Count { get; init; }
        public required long EstimatedBytes { get; init; }
        public required DateTime? Earliest { get; init; }
        public required DateTime? Latest { get; init; }
        public required bool KeepDeleteResult { get; init; }
    }

    private PreviewResult? _pendingPreview;
    private int _previewGeneration;
    private volatile bool _previewLoading;
    private volatile bool _deleteRunning;
    private volatile string? _deleteProgress;
    private DateTime _deleteStartedUtc;
    private volatile bool _refreshPreviewAfterDelete;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _uiActions = new();

    // Manual retention cleanup state
    private bool _retentionCleanupRunning;
    private string? _retentionCleanupResult;
    private string? _retentionCleanupError;
    private DateTime _retentionCleanupResultTime;

    // Table size breakdown state
    private List<KaleidoscopeDbService.TableSizeInfo>? _tableSizes;
    private long _tableSizeTotalBytes;
    private DateTime _tableSizeLastRefresh = DateTime.MinValue;
    private bool _tableSizeLoading;
    private static readonly TimeSpan TableSizeRefreshInterval = TimeSpan.FromSeconds(10);

    // Database health state
    private KaleidoscopeDbService.IntegrityCheckResult? _integrityResult;
    private bool _integrityCheckRunning;
    private bool _backupRunning;
    private (bool Success, string? Path, long SizeBytes)? _lastBackupResult;
    private bool _repairRunning;
    private (bool Success, string Message)? _lastRepairResult;

    public StorageCategory(
        ConfigurationService configService,
        CurrencyTrackerService currencyTrackerService,
        ITextureProvider textureProvider,
        IDataManager dataManager,
        FavoritesService favoritesService,
        MessageService messageService,
        AutoRetainerService? autoRetainerService = null,
        PriceTrackingService? priceTrackingService = null)
    {
        _configService = configService;
        _currencyTrackerService = currencyTrackerService;
        _textureProvider = textureProvider;
        _dataManager = dataManager;
        _favoritesService = favoritesService;
        _messageService = messageService;
        _autoRetainerService = autoRetainerService;
        _priceTrackingService = priceTrackingService;
        
        InitializeCleanupWidgets();
    }

    public string Label => "Storage";
    public bool IsDeveloper => false;

    public void Draw()
    {
        ImGui.TextUnformatted("Storage & Cache Settings");
        ImGui.Separator();
        ImGui.TextWrapped("Configure database and memory cache sizes. Larger caches improve performance but use more RAM.");
        ImGui.Spacing();

        DrawDatabaseSection();
        DrawMemoryCacheSection();
        DrawPriceDataRetentionSection();
        DrawLiveFeedSection();
        DrawDataCleanupSection();
    }
    
    public void Dispose()
    {
        _cleanupCurrencyCombo?.Dispose();
        _cleanupItemCombo?.Dispose();
        _cleanupCharacterCombo?.Dispose();
    }
    
    private void InitializeCleanupWidgets()
    {
        // Initialize currency combo
        _cleanupCurrencyCombo = new CurrencyComboDropdown(
            _textureProvider,
            _currencyTrackerService.Registry,
            _favoritesService,
            "##cleanupCurrency",
            null,
            false);
        
        // Initialize item combo
        _cleanupItemCombo = new ItemComboDropdown(
            _textureProvider,
            _dataManager,
            _favoritesService,
            null,
            "##cleanupItem",
            marketableOnly: false,
            configService: _configService,
            trackedDataRegistry: _currencyTrackerService.Registry,
            excludeCurrencies: true,
            multiSelect: false);
        
        // Initialize character combo
        _cleanupCharacterCombo = new CharacterCombo(
            _currencyTrackerService,
            _favoritesService,
            _configService,
            "##cleanupCharacter",
            false,
            _autoRetainerService,
            _priceTrackingService);
        
        // Initialize date pickers with default range (last 30 days to now)
        var now = DateTime.Now;
        _startDatePicker = new DatePickerWidget("##cleanupStartDate", true, now.AddDays(-30));
        _endDatePicker = new DatePickerWidget("##cleanupEndDate", true, now);
        
        // Subscribe to selection changes to refresh preview
        _cleanupCurrencyCombo.SelectionChanged += _ => RefreshPreview();
        _cleanupItemCombo.SelectionChanged += _ => RefreshPreview();
        _cleanupCharacterCombo.SelectionChanged += (_, _) => RefreshPreview();
        _startDatePicker.DateTimeChanged += _ => RefreshPreview();
        _endDatePicker.DateTimeChanged += _ => RefreshPreview();
    }
    
    /// <summary>
    /// Gets the variable name for the currently selected data type based on mode.
    /// For items, only returns the player inventory variable (use GetSelectedVariableNames for all).
    /// </summary>
    private string? GetSelectedVariableName()
    {
        return _cleanupDataMode switch
        {
            CleanupDataMode.Currencies when _cleanupCurrencyCombo?.SelectedType != default
                => _cleanupCurrencyCombo!.SelectedType.ToString(),
            CleanupDataMode.Items when _cleanupItemCombo?.SelectedItemId > 0
                => $"Item_{_cleanupItemCombo!.SelectedItemId}",
            _ => null
        };
    }
    
    /// <summary>
    /// Gets all variable names for the currently selected data type.
    /// For items, this includes both player inventory and retainer inventory variables.
    /// </summary>
    private List<string> GetSelectedVariableNames()
    {
        var result = new List<string>();
        
        switch (_cleanupDataMode)
        {
            case CleanupDataMode.Currencies when _cleanupCurrencyCombo?.SelectedType != default:
                result.Add(_cleanupCurrencyCombo!.SelectedType.ToString());
                break;
                
            case CleanupDataMode.Items when _cleanupItemCombo?.SelectedItemId > 0:
                var itemId = _cleanupItemCombo!.SelectedItemId;
                result.Add($"Item_{itemId}");
                result.Add($"ItemRetainer_{itemId}");
                break;
        }
        
        return result;
    }
    
    /// <summary>
    /// Gets a display-friendly name for the currently selected data type.
    /// </summary>
    private string GetSelectedDisplayName()
    {
        return _cleanupDataMode switch
        {
            CleanupDataMode.Currencies when _cleanupCurrencyCombo?.SelectedType != default
                => _cleanupCurrencyCombo!.SelectedType.ToString(),
            CleanupDataMode.Items when _cleanupItemCombo?.SelectedItemId > 0
                => _cleanupItemCombo!.SelectedItem?.Name ?? $"Item {_cleanupItemCombo.SelectedItemId}",
            _ => "None"
        };
    }
    
    /// <summary>
    /// Checks if a valid data type is selected based on current mode.
    /// </summary>
    private bool HasValidSelection()
    {
        return _cleanupDataMode switch
        {
            CleanupDataMode.Currencies => _cleanupCurrencyCombo?.SelectedType != default,
            CleanupDataMode.Items => _cleanupItemCombo?.SelectedItemId > 0,
            _ => false
        };
    }

    private void DrawDatabaseSection()
    {
        if (!ImGui.CollapsingHeader("SQLite Database##StorageDb", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();

        var cacheSizeMb = _configService.Config.DatabaseCacheSizeMb;

        ImGui.SetNextItemWidth(150);
        if (ImGui.SliderInt("Page Cache Size (MB)##DbCache", ref cacheSizeMb, 1, 64))
        {
            _configService.Config.DatabaseCacheSizeMb = cacheSizeMb;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            _configService.Save();
        ImGuiHelpers.HelpMarker(
            "SQLite page cache stored in RAM per database connection.\n\n" +
            "• Higher values: Faster database reads, more RAM usage\n" +
            "• Lower values: Slower reads, less RAM usage\n\n" +
            "The plugin uses 2 database connections, so total RAM usage\n" +
            "is approximately this value × 2.\n\n" +
            "Recommended: 4-16 MB for most users.\n" +
            "High-end: 32-64 MB for large datasets.\n\n" +
            "⚠ Requires plugin reload to take effect.", sameLine: true, wrapMultiplier: 25f);

        var totalCacheMb = cacheSizeMb * 2;
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
            $"Estimated RAM: ~{totalCacheMb} MB (2 connections × {cacheSizeMb} MB)");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawTableSizeBreakdown();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawDatabaseHealthSection();

        ImGui.Unindent();
        ImGui.Spacing();
    }

    private void DrawTableSizeBreakdown()
    {
        var dbService = _currencyTrackerService.DbService;
        if (dbService == null)
        {
            ImGui.TextDisabled("Database not available.");
            return;
        }

        // Auto-refresh on interval
        var now = DateTime.UtcNow;
        if (_tableSizes == null && !_tableSizeLoading)
        {
            RefreshTableSizes(dbService);
        }
        else if (!_tableSizeLoading && now - _tableSizeLastRefresh >= TableSizeRefreshInterval)
        {
            RefreshTableSizes(dbService);
        }

        ImGui.TextUnformatted("Table Size Breakdown");
        ImGui.SameLine();
        if (_tableSizeLoading)
        {
            ImGui.TextDisabled("(loading...)");
        }
        else
        {
            if (ImGui.SmallButton("Refresh##TableSizes"))
                RefreshTableSizes(dbService);
        }

        if (_tableSizes == null || _tableSizes.Count == 0)
        {
            if (!_tableSizeLoading)
                ImGui.TextDisabled("No table data available.");
            return;
        }

        if (ImGui.BeginTable("##TableSizeBreakdown", 3,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Table", ImGuiTableColumnFlags.WidthStretch, 2.0f);
            ImGui.TableSetupColumn("Rows", ImGuiTableColumnFlags.WidthFixed, 80);
            ImGui.TableSetupColumn("Est. Size", ImGuiTableColumnFlags.WidthFixed, 80);
            ImGui.TableHeadersRow();

            foreach (var table in _tableSizes)
            {
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(table.TableName);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(table.RowCount.ToString("N0"));

                ImGui.TableNextColumn();
                var sizeColor = UiColors.GetSizeColor(table.SizeBytes,
                    smallThreshold: 1 * 1024 * 1024,
                    normalThreshold: 10 * 1024 * 1024,
                    largeThreshold: 50 * 1024 * 1024);
                ImGui.TextColored(sizeColor, FormatUtils.FormatByteSize(table.SizeBytes));
            }

            // Total row
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Separator();
            ImGui.TextUnformatted("Total");

            ImGui.TableNextColumn();
            ImGui.Separator();
            var totalRows = 0L;
            foreach (var t in _tableSizes) totalRows += t.RowCount;
            ImGui.TextUnformatted(totalRows.ToString("N0"));

            ImGui.TableNextColumn();
            ImGui.Separator();
            var totalColor = UiColors.GetSizeColor(_tableSizeTotalBytes);
            ImGui.TextColored(totalColor, FormatUtils.FormatByteSize(_tableSizeTotalBytes));

            ImGui.EndTable();
        }

        // Show overhead note
        var estimatedDataBytes = 0L;
        foreach (var t in _tableSizes) estimatedDataBytes += t.SizeBytes;
        var overhead = _tableSizeTotalBytes - estimatedDataBytes;
        if (overhead > 0)
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.5f, 0.5f, 0.5f, 1f),
                $"Indexes & overhead: ~{FormatUtils.FormatByteSize(overhead)}");
        }
    }

    private void RefreshTableSizes(KaleidoscopeDbService dbService)
    {
        ConfigUiHelpers.RunBackground(
            value => _tableSizeLoading = value,
            () =>
            {
                var sizes = dbService.GetTableSizes();
                var totalBytes = 0L;
                // Get actual file size for the total
                var dbPath = dbService.DbPath;
                if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
                {
                    totalBytes = new FileInfo(dbPath).Length;
                    var walPath = dbPath + "-wal";
                    if (File.Exists(walPath))
                        totalBytes += new FileInfo(walPath).Length;
                }

                return (sizes, totalBytes);
            },
            result =>
            {
                _tableSizes = result.sizes;
                _tableSizeTotalBytes = result.totalBytes;
                _tableSizeLastRefresh = DateTime.UtcNow;
            },
            ex => LogService.Debug(LogCategory.Database, $"[StorageCategory] Table size refresh failed: {ex.Message}"));
    }

    private void DrawDatabaseHealthSection()
    {
        var dbService = _currencyTrackerService.DbService;
        if (dbService == null)
        {
            ImGui.TextDisabled("Database not available.");
            return;
        }

        ImGui.TextUnformatted("Database Health");
        ImGui.Spacing();

        // --- Corruption Warning Banner ---
        if (dbService.IsCorrupt)
        {
            ImGui.PushStyleColor(ImGuiCol.ChildBg, new System.Numerics.Vector4(0.5f, 0.1f, 0.1f, 0.5f));
            ImGui.BeginChild("CorruptionWarning", new System.Numerics.Vector2(-1, 60), false, ImGuiWindowFlags.None);
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.3f, 0.3f, 1f), "⚠ DATABASE CORRUPTION DETECTED");
            ImGui.TextWrapped(
                "The database is malformed. Use the Repair button below to attempt recovery. " +
                "Some data may be unavailable until the database is repaired.");
            ImGui.EndChild();
            ImGui.PopStyleColor();
            ImGui.Spacing();
        }

        // --- Integrity Check ---
        var checkDisabled = _integrityCheckRunning || _repairRunning;
        if (checkDisabled) ImGui.BeginDisabled();

        if (ImGui.Button(_integrityCheckRunning ? "Checking...##IntegrityCheck" : "Quick Check##IntegrityQuick"))
        {
            _integrityResult = null;
            ConfigUiHelpers.RunBackground(
                value => _integrityCheckRunning = value,
                () => dbService.QuickCheck(),
                result => _integrityResult = result,
                ex => _integrityResult = new KaleidoscopeDbService.IntegrityCheckResult { IsHealthy = false, Errors = { $"Exception: {ex.Message}" } });
        }
        ImGuiHelpers.HelpMarker("Runs PRAGMA quick_check to detect database corruption.\nFast — skips index verification.", sameLine: true, wrapMultiplier: 25f);

        ImGui.SameLine();
        if (ImGui.Button(_integrityCheckRunning ? "Checking...##IntegrityFull" : "Full Check##IntegrityFull"))
        {
            _integrityResult = null;
            ConfigUiHelpers.RunBackground(
                value => _integrityCheckRunning = value,
                () => dbService.FullIntegrityCheck(),
                result => _integrityResult = result,
                ex => _integrityResult = new KaleidoscopeDbService.IntegrityCheckResult { IsHealthy = false, Errors = { $"Exception: {ex.Message}" } });
        }
        ImGuiHelpers.HelpMarker("Runs PRAGMA integrity_check — thorough but can be slow on large databases.\nVerifies every page, B-tree, index, and constraint.", sameLine: true, wrapMultiplier: 25f);

        if (checkDisabled) ImGui.EndDisabled();

        // Show integrity result
        if (_integrityResult != null)
        {
            if (_integrityResult.IsHealthy)
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f), "✓ Database is healthy");
            }
            else
            {
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.3f, 0.3f, 1f),
                    $"✗ {_integrityResult.Errors.Count} error(s) detected");

                ImGui.Indent();
                foreach (var error in _integrityResult.Errors.Take(10))
                {
                    ImGui.TextColored(new System.Numerics.Vector4(1f, 0.6f, 0.6f, 1f), $"• {error}");
                }
                if (_integrityResult.Errors.Count > 10)
                    ImGui.TextDisabled($"  ...and {_integrityResult.Errors.Count - 10} more");
                ImGui.Unindent();
            }
        }

        ImGui.Spacing();

        // --- Backup ---
        var backupDisabled = _backupRunning || _repairRunning;
        if (backupDisabled) ImGui.BeginDisabled();

        if (ImGui.Button(_backupRunning ? "Backing up...##Backup" : "Backup Database##Backup"))
        {
            _lastBackupResult = null;
            ConfigUiHelpers.RunBackground(
                value => _backupRunning = value,
                () => dbService.BackupDatabase(),
                result => _lastBackupResult = result,
                ex => { _lastBackupResult = (false, null, 0); LogService.Error(LogCategory.Database, $"Backup exception: {ex.Message}", ex); });
        }
        ImGuiHelpers.HelpMarker(
            "Creates a consistent copy of the database in the backups folder using SQLite's online backup, " +
            "then verifies it (integrity check and row counts) before keeping it. The plugin keeps running meanwhile.\n\n" +
            "Automatic backups are taken daily and right before any cleanup or repair that rewrites data. " +
            "The newest backup of each of the last 7 days and of the 4 weeks before that are kept; manual backups are never deleted.",
            sameLine: true, wrapMultiplier: 25f);

        if (backupDisabled) ImGui.EndDisabled();

        var newestBackup = dbService.NewestBackup;
        ImGui.TextDisabled(newestBackup == null
            ? "No verified backup yet."
            : $"Newest verified backup: {newestBackup.TakenUtc.ToLocalTime():g} ({newestBackup.Kind}, {FormatUtils.FormatByteSize(newestBackup.SizeBytes)})");

        if (_lastBackupResult.HasValue)
        {
            var br = _lastBackupResult.Value;
            if (br.Success)
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f),
                    $"✓ Backed up ({FormatUtils.FormatByteSize(br.SizeBytes)})");
                if (!string.IsNullOrEmpty(br.Path))
                {
                    ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
                        $"  {Path.GetFileName(br.Path)}");
                }
            }
            else
            {
                ImGui.TextColored(new System.Numerics.Vector4(1f, 0.3f, 0.3f, 1f), "✗ Backup failed");
            }
        }

        ImGui.Spacing();

        // --- Repair ---
        var showRepair = dbService.IsCorrupt || _integrityResult is { IsHealthy: false } || _lastRepairResult.HasValue;
        if (showRepair)
        {
            ImGui.Separator();
            ImGui.Spacing();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.3f, 1f), "Database Repair");
            ImGui.TextWrapped(
                "Attempts to recover data from a corrupt database by copying all readable rows " +
                "into a new database file. The corrupt file is preserved as a .corrupt.bak backup.");
            ImGui.Spacing();

            var repairDisabled = _repairRunning || _integrityCheckRunning || _backupRunning;
            if (repairDisabled) ImGui.BeginDisabled();

            if (ImGui.Button(_repairRunning ? "Repairing...##Repair" : "Repair Database##Repair"))
            {
                _lastRepairResult = null;
                ConfigUiHelpers.RunBackground(
                    value => _repairRunning = value,
                    () => dbService.RepairDatabase(),
                    result => _lastRepairResult = result,
                    ex => _lastRepairResult = (false, $"Exception: {ex.Message}"));
            }
            ImGuiHelpers.HelpMarker(
                "This will:\n" +
                "1. Close all database connections\n" +
                "2. Create a new empty database\n" +
                "3. Copy all readable rows from the corrupt database\n" +
                "4. Rename the corrupt file to .corrupt.bak\n" +
                "5. Use the recovered database going forward\n\n" +
                "Some data may be lost if it was stored in corrupt pages.", sameLine: true, wrapMultiplier: 25f);

            if (repairDisabled) ImGui.EndDisabled();

            if (_lastRepairResult.HasValue)
            {
                var rr = _lastRepairResult.Value;
                if (rr.Success)
                {
                    ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f), "✓ Repair completed");
                    ImGui.TextWrapped(rr.Message);
                    // Clear integrity result since the DB has been replaced
                    _integrityResult = null;
                }
                else
                {
                    ImGui.TextColored(new System.Numerics.Vector4(1f, 0.3f, 0.3f, 1f), "✗ Repair failed");
                    ImGui.TextWrapped(rr.Message);
                }
            }
        }
    }

    private void DrawMemoryCacheSection()
    {
        if (!ImGui.CollapsingHeader("In-Memory Time Series Cache##StorageCache", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        var cacheConfig = _configService.Config.TimeSeriesCacheConfig;

        // Max points per series
        var maxPoints = cacheConfig.MaxPointsPerSeries;
        ImGui.SetNextItemWidth(150);
        if (ImGui.InputInt("Max Points per Series##CachePoints", ref maxPoints, 1000, 5000))
        {
            cacheConfig.MaxPointsPerSeries = Math.Max(100, Math.Min(100000, maxPoints));
            _configService.Save();
        }
        ImGuiHelpers.HelpMarker(
            "Maximum data points cached in memory for each time series.\n\n" +
            "Each point uses ~16 bytes (timestamp + value).\n" +
            "Memory per series ≈ MaxPoints × 16 bytes.\n\n" +
            "• 1,000 points ≈ 16 KB per series\n" +
            "• 10,000 points ≈ 160 KB per series (default)\n" +
            "• 100,000 points ≈ 1.6 MB per series\n\n" +
            "Higher values: More historical data in graphs without DB queries.\n" +
            "Lower values: Reduced RAM usage, more frequent DB reads.\n\n" +
            "Recommended: 5,000-20,000 for most users.", sameLine: true, wrapMultiplier: 25f);

        // Max cache hours
        var maxHours = cacheConfig.MaxCacheHours;
        ImGui.SetNextItemWidth(150);
        if (ImGui.InputInt("Max Cache Duration (hours)##CacheHours", ref maxHours, 24, 168))
        {
            var newHours = Math.Max(1, Math.Min(720, maxHours));
            var shortened = newHours < cacheConfig.MaxCacheHours;
            cacheConfig.MaxCacheHours = newHours;
            _configService.Save();

            // Apply a shorter duration right away; the cache also trims itself periodically.
            if (shortened)
            {
                try { _currencyTrackerService.CacheService.TrimOldData(); }
                catch (Exception ex) { LogService.Error(LogCategory.Cache, "Failed to trim cache after changing Max Cache Duration", ex); }
            }
        }
        ImGuiHelpers.HelpMarker(
            "Maximum age of data kept in memory cache.\n\n" +
            "Older data is trimmed every few minutes (and right away\n" +
            "when you lower this) but remains available in the database.\n" +
            "Each series keeps its latest value.\n\n" +
            "• 24 hours: Minimal RAM, only recent data cached\n" +
            "• 168 hours (7 days): Good balance (default)\n" +
            "• 720 hours (30 days): Maximum history in cache\n\n" +
            "Higher values improve responsiveness for historical graphs\n" +
            "but increase RAM usage.", sameLine: true, wrapMultiplier: 25f);

        ImGui.Spacing();

        // Pre-populate on startup
        ConfigUiHelpers.ConfigCheckbox("Pre-populate Cache on Startup##PrePopulate",
            () => cacheConfig.PrePopulateOnStartup,
            value => { cacheConfig.PrePopulateOnStartup = value; _configService.Save(); });
        ImGuiHelpers.HelpMarker(
            "When enabled, loads recent data from database into cache at startup.\n\n" +
            "Enabled: Graphs display immediately, slightly longer startup.\n" +
            "Disabled: Faster startup, data loads on-demand (slower first graph).\n\n" +
            "Recommended: Enabled for best user experience.", sameLine: true, wrapMultiplier: 25f);

        if (cacheConfig.PrePopulateOnStartup)
        {
            ImGui.Indent();
            var startupHours = cacheConfig.StartupLoadHours;
            ImGui.SetNextItemWidth(120);
            if (ImGui.InputInt("Startup Load Hours##StartupHours", ref startupHours, 6, 24))
            {
                cacheConfig.StartupLoadHours = Math.Max(1, Math.Min(168, startupHours));
                _configService.Save();
            }
            ImGuiHelpers.HelpMarker(
                "Hours of historical data to load from database at startup.\n\n" +
                "• 6 hours: Fast startup, limited initial history\n" +
                "• 24 hours: Good balance (default)\n" +
                "• 168 hours: Full week of history, slower startup\n\n" +
                "Additional history loads on-demand when scrolling graphs.", sameLine: true, wrapMultiplier: 25f);
            ImGui.Unindent();
        }

        // Show current cache stats if available
        // Constants for memory estimation
        const int bytesPerPoint = 16; // timestamp (8) + value (8)
        const int seriesOverhead = 200; // Dictionary entry, list overhead, etc.

        if (_currencyTrackerService.HasDb)
        {
            ImGui.Spacing();
            var stats = _currencyTrackerService.CacheService.GetStatistics();
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
                $"Current: {stats.SeriesCount} series, {stats.TotalPoints:N0} points, {stats.HitRate:P1} hit rate");

            // Estimate current memory usage based on actual tracked data
            var currentMemEstimate = (stats.TotalPoints * bytesPerPoint) + (stats.SeriesCount * seriesOverhead);
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
                $"Estimated current usage: ~{FormatUtils.FormatByteSize(currentMemEstimate)}");
        }

        // Show tracked items count
        var trackedItemsCount = _configService.Config.ItemsWithHistoricalTracking.Count;
        if (trackedItemsCount > 0)
        {
            var bytesPerSeriesTracked = cacheConfig.MaxPointsPerSeries * bytesPerPoint + seriesOverhead;
            var estimatedMemForTracked = (long)trackedItemsCount * bytesPerSeriesTracked;
            ImGui.TextColored(new System.Numerics.Vector4(0.5f, 1.0f, 0.5f, 1f),
                $"Items with tracking enabled: {trackedItemsCount}");
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
                $"Max memory if all filled: ~{FormatUtils.FormatByteSize(estimatedMemForTracked)} per character");
        }
        else
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
                "No items with historical tracking enabled.");
        }

        // Theoretical maximum memory estimate
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.8f, 0.4f, 1.0f), "Theoretical Maximum Memory");
        ImGuiHelpers.HelpMarker(
            "Estimates if ALL marketable items were tracked across multiple characters.\n\n" +
            "In practice, only items you own and track will use memory.\n" +
            "Most users track <100 items, using minimal RAM.", sameLine: true, wrapMultiplier: 25f);

        // FFXIV has ~15,000-20,000 marketable items
        // Assume worst case: all items tracked per character
        const int estimatedMarketableItems = 18000;
        var bytesPerSeries = cacheConfig.MaxPointsPerSeries * bytesPerPoint;
        var totalBytesPerSeries = bytesPerSeries + seriesOverhead;

        // Show estimates for different character counts
        var memFor1Char = (long)estimatedMarketableItems * totalBytesPerSeries;
        var memFor5Chars = memFor1Char * 5;
        var memFor10Chars = memFor1Char * 10;

        ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f),
            $"If ALL ~{estimatedMarketableItems:N0} items tracked per character:");
        ImGui.BulletText($"1 character:   ~{FormatUtils.FormatByteSize(memFor1Char)}");
        ImGui.BulletText($"5 characters:  ~{FormatUtils.FormatByteSize(memFor5Chars)}");
        ImGui.BulletText($"10 characters: ~{FormatUtils.FormatByteSize(memFor10Chars)}");
        ImGui.TextColored(new System.Numerics.Vector4(0.5f, 0.5f, 0.5f, 1f),
            "(Actual usage is much lower - only tracked items use memory)");

        ImGui.Unindent();
        ImGui.Spacing();
    }

    private void DrawPriceDataRetentionSection()
    {
        if (!ImGui.CollapsingHeader("Price Data Retention##StoragePrice", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        var settings = _configService.Config.PriceTracking;

        if (!settings.Enabled)
        {
            ImGui.TextDisabled("Price tracking is disabled. Enable it in the Universalis category.");
            ImGui.Unindent();
            return;
        }

        ImGui.TextUnformatted("Inventory value history is thinned by age:");
        ImGui.BulletText("last 7 days: every value kept");
        ImGui.BulletText("7 to 90 days old: the last value of each hour");
        ImGui.BulletText("older than 90 days: the last value of each day, kept for good");
        ImGuiHelpers.HelpMarker(
            "Covers the inventory value series written after market sales and the 15-minute value totals. " +
            "Thinning runs once a day in the background, right after the daily verified backup, so the data " +
            "as it was before each cleanup is always in a backup.\n\n" +
            "Sale records are pruned separately to the sale value window (Universalis settings), keeping the " +
            "newest 5 per item and world. Space freed by thinning is returned to disk by the automatic compaction " +
            "on the next start.", sameLine: true, wrapMultiplier: 25f);

        if (_currencyTrackerService.DbService.GetMaintenanceValue("thinning:summary") is { } lastThinning)
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X);
            ImGui.TextDisabled($"Last thinning: {lastThinning}");
            ImGui.PopTextWrapPos();
        }

        // Cleanup interval
        var cleanupInterval = settings.CleanupIntervalMinutes;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Cleanup Interval (minutes)##CleanupInterval", ref cleanupInterval, 15, 60))
        {
            settings.CleanupIntervalMinutes = Math.Max(5, Math.Min(1440, cleanupInterval));
            _configService.Save();
        }
        ImGuiHelpers.HelpMarker(
            "How often old sale records are pruned.\n\n" +
            "• 15 minutes: Aggressive, keeps size consistent\n" +
            "• 60 minutes: Good balance (default)\n" +
            "• 240+ minutes: Less overhead, temporary size growth\n\n" +
            "Value history thinning runs once a day regardless of this setting.", sameLine: true, wrapMultiplier: 25f);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Manual cleanup trigger
        var canRun = _priceTrackingService != null && !_retentionCleanupRunning;
        if (!canRun) ImGui.BeginDisabled();
        if (ImGui.Button(_retentionCleanupRunning ? "Running...##ForceRetention" : "Run Cleanup Now##ForceRetention"))
        {
            _retentionCleanupRunning = true;
            _retentionCleanupResult = null;
            _retentionCleanupError = null;
            _ = Task.Run(async () =>
            {
                try
                {
                    _retentionCleanupResult = await _priceTrackingService!.TriggerCleanupAsync();
                    _retentionCleanupResultTime = DateTime.Now;
                }
                catch (Exception ex)
                {
                    _retentionCleanupError = ex.Message;
                    _retentionCleanupResultTime = DateTime.Now;
                }
                finally
                {
                    _retentionCleanupRunning = false;
                }
            });
        }
        if (!canRun) ImGui.EndDisabled();
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker(
            "Prunes sale records older than the sale value window, then takes a verified backup and thins " +
            "inventory value history by age (the same thinning that runs daily). Can take a few minutes the " +
            "first time on a large database; the plugin keeps working meanwhile.", sameLine: true, wrapMultiplier: 25f);

        // Show result/error for a few seconds
        if (_retentionCleanupResult != null && (DateTime.Now - _retentionCleanupResultTime).TotalSeconds < 30)
        {
            ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X);
            ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f), _retentionCleanupResult);
            ImGui.PopTextWrapPos();
        }
        else if (_retentionCleanupError != null && (DateTime.Now - _retentionCleanupResultTime).TotalSeconds < 8)
        {
            ImGui.SameLine();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), $"Error: {_retentionCleanupError}");
        }

        ImGui.Unindent();
        ImGui.Spacing();
    }

    private void DrawLiveFeedSection()
    {
        if (!ImGui.CollapsingHeader("Websocket Feed Buffer##StorageFeed", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        var settings = _configService.Config.WebsocketFeed;

        var maxEntries = settings.MaxEntries;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Max Display Entries##FeedEntries", ref maxEntries, 25, 100))
        {
            settings.MaxEntries = Math.Max(10, Math.Min(1000, maxEntries));
            _configService.Save();
        }
        ImGuiHelpers.HelpMarker(
            "Maximum entries shown in the Websocket Feed tool.\n\n" +
            "This is an in-memory UI buffer, not database storage.\n" +
            "Older entries are discarded as new ones arrive.\n\n" +
            "• 50 entries: Minimal RAM, recent events only\n" +
            "• 100 entries: Good balance (default)\n" +
            "• 500+ entries: Extended history, more RAM\n\n" +
            "Each entry uses approximately 100-200 bytes.", sameLine: true, wrapMultiplier: 25f);

        // Memory estimate for live feed buffer
        // Each entry contains: item name (~50 bytes), world name (~20 bytes), prices, quantities, timestamps, etc.
        // Estimated average: ~150 bytes per entry
        const int bytesPerEntry = 150;
        var estimatedBytes = (long)settings.MaxEntries * bytesPerEntry;
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
            $"Estimated buffer size: ~{FormatUtils.FormatByteSize(estimatedBytes)}");

        ImGui.Unindent();
    }

    /// <summary>
    /// Applies work finished on background threads: queued notifications, a completed preview, and
    /// the preview refresh that follows a delete. Draw thread only.
    /// </summary>
    private void ApplyBackgroundResults()
    {
        while (_uiActions.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { LogService.Debug(LogCategory.UI, $"[StorageCategory] UI action failed: {ex.Message}"); }
        }

        var preview = Interlocked.Exchange(ref _pendingPreview, null);
        if (preview != null)
        {
            _previewPoints = preview.Points;
            _deleteStats = (preview.Count, preview.EstimatedBytes);
            _cachedDataRange = (preview.Earliest, preview.Latest);
            _previewCurrentPage = 0;
            if (!preview.KeepDeleteResult)
                _showDeleteResult = false;
        }

        if (_refreshPreviewAfterDelete)
        {
            _refreshPreviewAfterDelete = false;
            RefreshPreview(keepDeleteResult: true);
        }
    }

    private void DrawDataCleanupSection()
    {
        ApplyBackgroundResults();

        if (!ImGui.CollapsingHeader("Data Cleanup##StorageCleanup"))
            return;

        ImGui.Indent();
        
        if (!_currencyTrackerService.HasDb)
        {
            ImGui.TextDisabled("No database available. Start tracking data to use this feature.");
            ImGui.Unindent();
            return;
        }

        ImGui.TextWrapped("Delete data points within a specific date range for a tracked currency or item. Useful for cleaning up erroneous data or freeing storage.");
        ImGui.Spacing();

        // Mode Selection (Currencies vs Items)
        ImGui.TextUnformatted("Data Category:");
        ImGui.SameLine();
        var mode = (int)_cleanupDataMode;
        if (ImGui.RadioButton("Currencies##CleanupModeCurrency", ref mode, 0))
        {
            _cleanupDataMode = CleanupDataMode.Currencies;
            RefreshPreview();
        }
        ImGui.SameLine();
        if (ImGui.RadioButton("Items##CleanupModeItem", ref mode, 1))
        {
            _cleanupDataMode = CleanupDataMode.Items;
            RefreshPreview();
        }
        ImGuiHelpers.HelpMarker("Choose between currencies (Gil, Tomestones, etc.) or tracked game items.", sameLine: true, wrapMultiplier: 25f);

        // Data Type/Item Selection based on mode
        if (_cleanupDataMode == CleanupDataMode.Currencies)
        {
            ImGui.TextUnformatted("Currency:");
            ImGui.SameLine();
            if (_cleanupCurrencyCombo != null)
            {
                _cleanupCurrencyCombo.Draw(UiScale.Px(200f));
            }
            ImGuiHelpers.HelpMarker("Select the currency to delete data for (Gil, Tomestones, etc.)", sameLine: true, wrapMultiplier: 25f);
        }
        else
        {
            ImGui.TextUnformatted("Item:");
            ImGui.SameLine();
            if (_cleanupItemCombo != null)
            {
                _cleanupItemCombo.Draw(UiScale.Px(250f));
            }
            ImGuiHelpers.HelpMarker("Select the game item to delete tracking data for. Only items with historical tracking enabled will have data.", sameLine: true, wrapMultiplier: 25f);
        }

        // Character Selection
        ImGui.TextUnformatted("Character:");
        ImGui.SameLine();
        if (_cleanupCharacterCombo != null)
        {
            _cleanupCharacterCombo.Draw(UiScale.Px(200f));
        }
        ImGuiHelpers.HelpMarker("Select a specific character or 'All Characters' to delete data across all tracked characters.", sameLine: true, wrapMultiplier: 25f);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Date Range Selection
        DrawDateRangeSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Preview Section
        DrawPreviewSection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Delete Options
        DrawDeleteOptionsSection();

        // Confirmation Modal
        DrawDeleteConfirmationModal();

        // Result notification
        if (_showDeleteResult)
        {
            ImGui.Spacing();
            var resultColor = _lastDeletedCount > 0
                ? new System.Numerics.Vector4(0.4f, 1.0f, 0.4f, 1.0f)
                : new System.Numerics.Vector4(1.0f, 0.8f, 0.4f, 1.0f);
            ImGui.TextColored(resultColor, $"Deleted {_lastDeletedCount:N0} data points.");
            if (!string.IsNullOrEmpty(_lastBackupPath))
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1.0f),
                    $"Backup saved to: {_lastBackupPath}");
            }
        }

        ImGui.Unindent();
        ImGui.Spacing();
    }

    private void DrawDateRangeSection()
    {
        ImGui.TextUnformatted("Date Range");
        ImGuiHelpers.HelpMarker("Select the start and end date/time (your local time) for the data to delete. Only points within this range, including the whole end minute, will be affected.", sameLine: true, wrapMultiplier: 25f);

        // Show cached data range (refreshed via RefreshPreview, not every frame)
        if (_cachedDataRange.earliest.HasValue && _cachedDataRange.latest.HasValue)
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1.0f),
                $"Available data: {_cachedDataRange.earliest.Value.ToLocalTime():yyyy-MM-dd HH:mm} to {_cachedDataRange.latest.Value.ToLocalTime():yyyy-MM-dd HH:mm}");
            
            ImGui.SameLine();
            // The pickers hold local time; the range comes back in UTC.
            var earliestCopy = _cachedDataRange.earliest.Value.ToLocalTime();
            var latestCopy = _cachedDataRange.latest.Value.ToLocalTime();
            if (ImGui.SmallButton("Use Full Range##UseFullRange"))
            {
                _startDatePicker?.Select(earliestCopy);
                _endDatePicker?.Select(latestCopy);
                RefreshPreview();
            }
        }

        ImGui.Spacing();

        // Start Date
        ImGui.TextUnformatted("From:");
        ImGui.SameLine();
        ImGui.SetCursorPosX(80);
        _startDatePicker?.Draw(180);

        // End Date
        ImGui.TextUnformatted("To:");
        ImGui.SameLine();
        ImGui.SetCursorPosX(80);
        _endDatePicker?.Draw(180);

        // Quick range buttons
        ImGui.Spacing();
        if (ImGui.SmallButton("Last 24h"))
        {
            var now = DateTime.Now;
            _startDatePicker?.Select(now.AddHours(-24));
            _endDatePicker?.Select(now);
            RefreshPreview();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Last 7d"))
        {
            var now = DateTime.Now;
            _startDatePicker?.Select(now.AddDays(-7));
            _endDatePicker?.Select(now);
            RefreshPreview();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Last 30d"))
        {
            var now = DateTime.Now;
            _startDatePicker?.Select(now.AddDays(-30));
            _endDatePicker?.Select(now);
            RefreshPreview();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh Preview"))
        {
            RefreshPreview();
        }
    }

    private void DrawPreviewSection()
    {
        var variableNames = GetSelectedVariableNames();
        if (variableNames.Count == 0)
        {
            ImGui.TextDisabled("Select a data type to preview affected points.");
            return;
        }

        // Stats are cached and refreshed via RefreshPreview(), not queried every frame
        ImGui.TextUnformatted($"Points to Delete: {_deleteStats.count:N0}");
        ImGui.SameLine();
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1.0f),
            $"(~{FormatUtils.FormatByteSize(_deleteStats.estimatedBytes)} storage)");
        if (_previewLoading)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Updating preview...");
        }

        if (_deleteStats.count == 0)
        {
            ImGui.TextDisabled("No data points found in the selected range.");
            return;
        }

        // Collapsible preview table
        if (ImGui.CollapsingHeader($"Preview ({_previewPoints.Count:N0} points loaded)##PreviewHeader"))
        {
            DrawPreviewTable();
        }
    }

    private void DrawPreviewTable()
    {
        if (_previewPoints.Count == 0)
        {
            ImGui.TextDisabled("Click 'Refresh Preview' to load data points.");
            return;
        }

        // Pagination
        var totalPages = (_previewPoints.Count + PreviewPageSize - 1) / PreviewPageSize;
        if (totalPages > 1)
        {
            ImGui.TextUnformatted($"Page {_previewCurrentPage + 1} of {totalPages}");
            ImGui.SameLine();
            if (ImGui.SmallButton("<<##First") && _previewCurrentPage > 0)
                _previewCurrentPage = 0;
            ImGui.SameLine();
            if (ImGui.SmallButton("<##Prev") && _previewCurrentPage > 0)
                _previewCurrentPage--;
            ImGui.SameLine();
            if (ImGui.SmallButton(">##Next") && _previewCurrentPage < totalPages - 1)
                _previewCurrentPage++;
            ImGui.SameLine();
            if (ImGui.SmallButton(">>##Last") && _previewCurrentPage < totalPages - 1)
                _previewCurrentPage = totalPages - 1;
        }

        // Table
        if (ImGui.BeginTable("##PreviewTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Timestamp", ImGuiTableColumnFlags.WidthFixed, 160);
            ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthFixed, 120);
            ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            var startIndex = _previewCurrentPage * PreviewPageSize;
            var endIndex = Math.Min(startIndex + PreviewPageSize, _previewPoints.Count);

            for (var i = startIndex; i < endIndex; i++)
            {
                var point = _previewPoints[i];
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(point.timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(point.value.ToString("N0"));

                ImGui.TableNextColumn();
                var charName = _currencyTrackerService.CharacterDataCache.GetCharacterName(point.characterId);
                ImGui.TextUnformatted(charName ?? point.characterId.ToString());
            }

            ImGui.EndTable();
        }
    }

    private void DrawDeleteOptionsSection()
    {
        // Backup option
        if (ImGui.Checkbox("Backup data before deleting##BackupBeforeDelete", ref _backupBeforeDelete))
        {
            // Update size estimate
        }
        if (_backupBeforeDelete && _deleteStats.count > 0)
        {
            // Estimate CSV file size (roughly 50 bytes per row for CSV format)
            var estimatedCsvBytes = _deleteStats.count * 50L;
            ImGui.Indent();
            ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.8f, 0.4f, 1.0f),
                $"⚠ Backup will create a ~{FormatUtils.FormatByteSize(estimatedCsvBytes)} CSV file");
            ImGui.Unindent();
        }
        ImGuiHelpers.HelpMarker("Export the data to a CSV file before deleting. The backup will be saved in the plugin's data folder.", sameLine: true, wrapMultiplier: 25f);

        // Vacuum option
        if (ImGui.Checkbox("Reclaim disk space after deletion (VACUUM)##VacuumAfterDelete", ref _vacuumAfterDelete))
        {
            // Just toggle
        }
        if (_vacuumAfterDelete)
        {
            ImGui.Indent();
            ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.8f, 0.4f, 1.0f),
                "⚠ VACUUM can take a while on large databases; it runs in the background.");
            ImGui.Unindent();
        }
        ImGuiHelpers.HelpMarker(
            "SQLite does not automatically shrink the database file after deletions.\n" +
            "VACUUM rewrites the database to reclaim unused space.\n\n" +
            "• Recommended after large deletions\n" +
            "• Can be slow on large databases (100MB+)\n" +
            "• Runs in the background; saving new data waits until it finishes", sameLine: true, wrapMultiplier: 25f);

        ImGui.Spacing();

        // Progress of a running backup/delete/compaction
        var deleteProgress = _deleteProgress;
        if (_deleteRunning && deleteProgress != null)
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.8f, 1.0f, 1.0f),
                $"{deleteProgress} ({(DateTime.UtcNow - _deleteStartedUtc).TotalSeconds:F0}s)");
        }

        // Delete button
        var canDelete = _deleteStats.count > 0 && HasValidSelection() && !_deleteRunning && !_previewLoading;
        if (!canDelete)
            ImGui.BeginDisabled();

        var deleteButtonColor = new System.Numerics.Vector4(0.8f, 0.2f, 0.2f, 1.0f);
        ImGui.PushStyleColor(ImGuiCol.Button, deleteButtonColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, deleteButtonColor with { X = 0.9f });
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, deleteButtonColor with { X = 1.0f });

        if (ImGui.Button($"Delete {_deleteStats.count:N0} Data Points##DeleteButton", new System.Numerics.Vector2(200, 30)))
        {
            _deleteConfirmationOpen = true;
            ImGui.OpenPopup("##DeleteConfirmModal");
        }

        ImGui.PopStyleColor(3);

        if (!canDelete)
            ImGui.EndDisabled();
    }

    private void DrawDeleteConfirmationModal()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new System.Numerics.Vector2(0.5f, 0.5f));

        if (ImGui.BeginPopupModal("##DeleteConfirmModal", ref _deleteConfirmationOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.4f, 0.4f, 1.0f), "⚠ Confirm Deletion");
            ImGui.Separator();
            ImGui.Spacing();

            var selectedDisplayName = GetSelectedDisplayName();
            var characterText = _cleanupCharacterCombo?.IsAllSelected == true
                ? "all characters"
                : _cleanupCharacterCombo?.SelectedCharacter?.Name ?? "selected character";

            ImGui.TextWrapped($"You are about to delete {_deleteStats.count:N0} data points for {selectedDisplayName} from {characterText}.");
            ImGui.Spacing();
            ImGui.TextWrapped($"Date range: {_startDatePicker?.SelectedDateTime:yyyy-MM-dd HH:mm} to {_endDatePicker?.SelectedDateTime:yyyy-MM-dd HH:mm}");
            ImGui.Spacing();
            ImGui.TextWrapped($"This will free approximately {FormatUtils.FormatByteSize(_deleteStats.estimatedBytes)} of storage.");

            if (_backupBeforeDelete)
            {
                ImGui.Spacing();
                ImGui.TextColored(new System.Numerics.Vector4(0.4f, 1.0f, 0.4f, 1.0f), "✓ Data will be backed up before deletion.");
            }
            else
            {
                ImGui.Spacing();
                ImGui.TextColored(new System.Numerics.Vector4(1.0f, 0.6f, 0.4f, 1.0f), "⚠ No backup will be created. This action cannot be undone!");
            }

            if (_vacuumAfterDelete)
            {
                ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1.0f), "Database will be vacuumed after deletion.");
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var buttonWidth = 120f;
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var totalWidth = buttonWidth * 2 + spacing;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - totalWidth) / 2);

            var deleteColor = new System.Numerics.Vector4(0.8f, 0.2f, 0.2f, 1.0f);
            ImGui.PushStyleColor(ImGuiCol.Button, deleteColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, deleteColor with { X = 0.9f });
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, deleteColor with { X = 1.0f });

            if (ImGui.Button("Delete", new System.Numerics.Vector2(buttonWidth, 0)))
            {
                ExecuteDelete();
                ImGui.CloseCurrentPopup();
                _deleteConfirmationOpen = false;
            }

            ImGui.PopStyleColor(3);

            ImGui.SameLine();

            if (ImGui.Button("Cancel", new System.Numerics.Vector2(buttonWidth, 0)))
            {
                ImGui.CloseCurrentPopup();
                _deleteConfirmationOpen = false;
            }

            ImGui.EndPopup();
        }
    }

    /// <summary>
    /// Reloads the cleanup preview (available range, count, size and points) on a background thread.
    /// Inputs are read here on the draw thread; a newer request supersedes an older one still running.
    /// </summary>
    private void RefreshPreview(bool keepDeleteResult = false)
    {
        var generation = Interlocked.Increment(ref _previewGeneration);

        var variableNames = GetSelectedVariableNames();
        if (variableNames.Count == 0)
        {
            Volatile.Write(ref _pendingPreview, null);
            _previewLoading = false;
            _previewPoints = new List<(ulong characterId, DateTime timestamp, long value)>();
            _previewCurrentPage = 0;
            _deleteStats = (0, 0);
            _cachedDataRange = (null, null);
            return;
        }

        var characterId = _cleanupCharacterCombo?.IsAllSelected == true ? (ulong?)null : _cleanupCharacterCombo?.SelectedCharacterId;
        var start = _startDatePicker?.SelectedDateTime ?? DateTime.MinValue;
        var end = _endDatePicker?.SelectedDateTime ?? DateTime.MaxValue;
        var service = _currencyTrackerService;

        _previewLoading = true;
        _ = Task.Run(() =>
        {
            try
            {
                // Available data range
                DateTime? earliest = null;
                DateTime? latest = null;
                foreach (var varName in variableNames)
                {
                    if (generation != Volatile.Read(ref _previewGeneration))
                        return;
                    var dataRange = service.DbService.GetDataTimeRange(varName);
                    if (dataRange.HasValue)
                    {
                        if (!earliest.HasValue || dataRange.Value.earliest < earliest.Value)
                            earliest = dataRange.Value.earliest;
                        if (!latest.HasValue || dataRange.Value.latest > latest.Value)
                            latest = dataRange.Value.latest;
                    }
                }

                // Delete stats
                int totalCount = 0;
                long totalBytes = 0;
                foreach (var varName in variableNames)
                {
                    if (generation != Volatile.Read(ref _previewGeneration))
                        return;
                    var stats = service.CountPointsInRangeByVariable(varName, characterId, start, end);
                    totalCount += stats.count;
                    totalBytes += stats.estimatedBytes;
                }

                // Combine points from all variables (player + retainer), newest first
                var points = new List<(ulong characterId, DateTime timestamp, long value)>();
                foreach (var varName in variableNames)
                {
                    if (generation != Volatile.Read(ref _previewGeneration))
                        return;
                    points.AddRange(service.GetPointsInRangeByVariable(varName, characterId, start, end));
                }
                points.Sort((a, b) => b.timestamp.CompareTo(a.timestamp));

                if (generation == Volatile.Read(ref _previewGeneration))
                {
                    Volatile.Write(ref _pendingPreview, new PreviewResult
                    {
                        Points = points,
                        Count = totalCount,
                        EstimatedBytes = totalBytes,
                        Earliest = earliest,
                        Latest = latest,
                        KeepDeleteResult = keepDeleteResult,
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.Debug(LogCategory.Database, $"[StorageCategory] Cleanup preview failed: {ex.Message}");
            }
            finally
            {
                if (generation == Volatile.Read(ref _previewGeneration))
                    _previewLoading = false;
            }
        });
    }

    /// <summary>
    /// Backs up (if chosen), deletes and compacts (if chosen) on a background thread, reporting the
    /// current step under the Delete button. Inputs are read here on the draw thread.
    /// </summary>
    private void ExecuteDelete()
    {
        if (_deleteRunning) return;

        var variableNames = GetSelectedVariableNames();
        if (variableNames.Count == 0) return;

        var displayName = GetSelectedDisplayName();
        var characterId = _cleanupCharacterCombo?.IsAllSelected == true ? (ulong?)null : _cleanupCharacterCombo?.SelectedCharacterId;
        var start = _startDatePicker?.SelectedDateTime ?? DateTime.MinValue;
        var end = _endDatePicker?.SelectedDateTime ?? DateTime.MaxValue;
        var backup = _backupBeforeDelete;
        var vacuum = _vacuumAfterDelete;
        var service = _currencyTrackerService;

        _lastBackupPath = null;
        _lastDeletedCount = 0;
        _showDeleteResult = false;
        _deleteStartedUtc = DateTime.UtcNow;
        _deleteProgress = backup ? "Backing up data to CSV..." : "Deleting data points...";
        _deleteRunning = true;

        _ = Task.Run(() =>
        {
            try
            {
                // Backup if requested - export all variables to a single CSV
                string? backupPath = null;
                if (backup)
                {
                    backupPath = service.ExportPointsInRangeByVariablesToCsv(variableNames, characterId, start, end);
                    if (string.IsNullOrEmpty(backupPath))
                    {
                        _uiActions.Enqueue(() => _messageService.NotificationMessage("Failed to create backup. Deletion cancelled.", NotificationType.Error));
                        return;
                    }
                }

                // Delete from all variables (player + retainer)
                var deleted = 0;
                for (var i = 0; i < variableNames.Count; i++)
                {
                    _deleteProgress = variableNames.Count > 1
                        ? $"Deleting data points ({i + 1} of {variableNames.Count})..."
                        : "Deleting data points...";
                    deleted += service.DeletePointsInRangeByVariable(variableNames[i], characterId, start, end);
                }

                // Vacuum if requested
                if (vacuum && deleted > 0)
                {
                    _deleteProgress = "Reclaiming disk space (VACUUM)...";
                    service.Vacuum();
                }

                var message = $"Deleted {deleted:N0} data points for {displayName}.";
                if (!string.IsNullOrEmpty(backupPath))
                    message += " Backup saved.";

                _uiActions.Enqueue(() =>
                {
                    _lastBackupPath = backupPath;
                    _lastDeletedCount = deleted;
                    _showDeleteResult = true;
                    _messageService.NotificationMessage(message, NotificationType.Success);
                });
                _refreshPreviewAfterDelete = true;
            }
            catch (Exception ex)
            {
                _uiActions.Enqueue(() => _messageService.NotificationMessage(ex, "Failed to delete data points.", NotificationType.Error));
            }
            finally
            {
                _deleteProgress = null;
                _deleteRunning = false;
            }
        });
    }
}
