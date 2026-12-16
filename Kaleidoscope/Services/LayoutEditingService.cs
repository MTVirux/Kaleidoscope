using Dalamud.Plugin.Services;
using Kaleidoscope.Gui.MainWindow;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using OtterGui.Services;
using System.Timers;

namespace Kaleidoscope.Services;

/// <summary>
/// Pending action blocked due to unsaved layout changes.
/// </summary>
public sealed class PendingLayoutAction
{
    public string Description { get; set; } = string.Empty;
    public Action? ContinueAction { get; set; }
    public Action? CancelAction { get; set; }
}

/// <summary>
/// Manages layout editing with explicit save semantics (like a file editor).
/// Changes are applied immediately but only persisted on explicit Save.
/// </summary>
/// <remarks>
/// <para>
/// This follows the "dirty flag" pattern common in document editors. The working
/// layout is kept in memory and a snapshot is persisted to disk for crash recovery.
/// </para>
/// <para><b>Threading contract:</b></para>
/// <list type="bullet">
///   <item>All public methods except <see cref="FlushDirtySnapshot"/> and
///   <see cref="GetStatistics"/> must be called on the <b>main (framework) thread</b>.</item>
///   <item><c>_snapshotLock</c> protects <c>_workingLayout</c>/<c>_workingGridSettings</c>
///   cloning during snapshot serialization (timer thread) and <c>FlushDirtySnapshot</c>.</item>
///   <item>Timer callbacks: snapshot timer acquires <c>_snapshotLock</c>; auto-save timer
///   marshals to framework thread via <c>RunOnFrameworkThread</c>.</item>
///   <item><c>_isDirty</c> is <c>volatile</c> for cross-thread visibility; TOCTOU races are
///   benign because the auto-save timer re-checks on the framework thread.</item>
/// </list>
/// </remarks>
public sealed class LayoutEditingService : IDisposable, IService
{
    private readonly IPluginLog _log;
    private readonly ConfigurationService _configService;
    private readonly FilenameService _filenameService;
    private readonly IFramework _framework;

    private volatile bool _isDirty;
    private List<ToolLayoutState>? _workingLayout;
    private LayoutGridSettings? _workingGridSettings;
    private volatile string _currentLayoutName = string.Empty;
    private LayoutType _currentLayoutType = LayoutType.Windowed;
    private LayoutArrangement _workingArrangement = LayoutArrangement.Grid;
    private PendingLayoutAction? _pendingAction;
    private bool _showUnsavedChangesDialog;

    // Phase 6: Debounced snapshot saves
    private System.Timers.Timer? _snapshotDebounceTimer;
    private readonly object _snapshotLock = new();
    private const int SnapshotDebounceMs = 1000; // Wait 1s before writing snapshot
    
    // Debounced auto-save: avoids synchronous disk I/O on every MarkDirty call
    private System.Timers.Timer? _autoSaveDebounceTimer;
    private const int AutoSaveDebounceMs = 500;
    
    // Throttle rapid MarkDirty calls during drag/resize (reduces CloneToolList overhead).
    // A throttled call keeps its state in _pendingTools/_pendingGridSettings, which is applied
    // before anything reads or persists the working layout, so the last change is never lost.
    private DateTime _lastDirtyMarkTime = DateTime.MinValue;
    private const int DirtyThrottleMs = 100;
    private List<ToolLayoutState>? _pendingTools;
    private LayoutGridSettings? _pendingGridSettings;
    private volatile bool _hasPendingChanges;

    // Unsaved edits restored from the crash-recovery snapshot at startup. They are applied when
    // their layout is initialized (see InitializeFromPersisted), so the user sees them before saving.
    private DirtySnapshot? _recoveredSnapshot;
    
    // Phase 6: Tool lookup cache
    private Dictionary<string, ToolLayoutState>? _toolByNameCache;
    private bool _toolCacheValid;
    
    // Phase 6: Pre-computed grid dimensions cache
    private (int Columns, int Rows, float AspectWidth, float AspectHeight)? _cachedGridDimensions;
    
    // Phase 6: Statistics
    private long _saveCount;
    private long _discardCount;
    private long _snapshotWriteCount;
    private long _snapshotSkippedCount;
    private long _dirtyMarkCount;
    private DateTime? _lastSaveTime;
    private DateTime? _lastSnapshotTime;

    private string DirtySnapshotPath => Path.Combine(_filenameService.ConfigDirectory, "layout_dirty_snapshot.json");

    public event Action<bool>? OnDirtyStateChanged;
    public event Action? OnShowUnsavedChangesDialog;
    
    /// <summary>
    /// Raised when the layout is reverted to persisted state (e.g., after Discard).
    /// UI should refresh to reflect the reverted layout.
    /// </summary>
    public event Action? OnLayoutReverted;

    public bool IsDirty => _isDirty;
    public bool ShowUnsavedChangesDialog => _showUnsavedChangesDialog;
    public PendingLayoutAction? PendingAction => _pendingAction;
    public string CurrentLayoutName => _currentLayoutName;
    public LayoutType CurrentLayoutType => _currentLayoutType;

    /// <summary>
    /// The current auto-layout arrangement. Set by the container when an arrangement
    /// is applied or reset to Grid on manual override. Persisted on save.
    /// </summary>
    public LayoutArrangement WorkingArrangement
    {
        get => _workingArrangement;
        set => _workingArrangement = value;
    }
    public List<ToolLayoutState>? WorkingLayout
    {
        get
        {
            ApplyPendingChanges();
            return _workingLayout;
        }
    }

    public LayoutGridSettings? WorkingGridSettings
    {
        get
        {
            // Read every frame (tool padding), so only the cheap grid half of a throttled change
            // is applied here; the tool list is cloned when something actually needs it.
            ApplyPendingGridSettings();
            return _workingGridSettings;
        }
    }

    public LayoutEditingService(IPluginLog log, ConfigurationService configService, FilenameService filenameService, IFramework framework)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _filenameService = filenameService ?? throw new ArgumentNullException(nameof(filenameService));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));

        _snapshotDebounceTimer = new System.Timers.Timer(SnapshotDebounceMs);
        _snapshotDebounceTimer.Elapsed += OnSnapshotDebounceElapsed;
        _snapshotDebounceTimer.AutoReset = false;

        _autoSaveDebounceTimer = new System.Timers.Timer(AutoSaveDebounceMs);
        _autoSaveDebounceTimer.Elapsed += OnAutoSaveDebounceElapsed;
        _autoSaveDebounceTimer.AutoReset = false;

        TryRestoreDirtySnapshot();
        LogService.Debug(LogCategory.Layout, "LayoutEditingService initialized with debounced snapshot saves");
    }

    private void OnSnapshotDebounceElapsed(object? sender, ElapsedEventArgs e)
    {
        lock (_snapshotLock)
        {
            if (_isDirty)
            {
                SaveDirtySnapshotInternal();
            }
        }
    }

    private void OnAutoSaveDebounceElapsed(object? sender, ElapsedEventArgs e)
    {
        if (_isDirty)
        {
            // Marshal to the main thread to avoid concurrent mutation of Config.Layouts
            _framework.RunOnFrameworkThread(() =>
            {
                if (_isDirty)
                {
                    Save();
                    LogService.Debug(LogCategory.Layout, $"Layout auto-saved for '{_currentLayoutName}'");
                }
            });
        }
    }

    /// <summary>
    /// Schedules a debounced auto-save.
    /// </summary>
    private void ScheduleAutoSave()
    {
        _autoSaveDebounceTimer?.Stop();
        _autoSaveDebounceTimer?.Start();
    }

    /// <summary>
    /// Initializes the working layout from persisted state.
    /// </summary>
    /// <returns>
    /// True when unsaved edits recovered after a crash belong to this layout. The working layout
    /// then holds those edits (and is dirty), and the caller must show them by applying
    /// <see cref="WorkingLayout"/> and <see cref="WorkingGridSettings"/> to the window.
    /// </returns>
    public bool InitializeFromPersisted(string layoutName, LayoutType layoutType, List<ToolLayoutState>? tools, LayoutGridSettings? gridSettings)
    {
        var recovered = _recoveredSnapshot;
        if (recovered != null && recovered.LayoutName == layoutName && recovered.LayoutType == layoutType)
        {
            _recoveredSnapshot = null;
            _currentLayoutName = layoutName;
            _currentLayoutType = layoutType;
            lock (_snapshotLock)
            {
                ClearPendingChanges();
                _workingLayout = recovered.Tools ?? (tools != null ? CloneToolList(tools) : new List<ToolLayoutState>());
                _workingGridSettings = recovered.GridSettings ?? gridSettings?.Clone();
            }
            InvalidateToolCache();
            InvalidateGridCache();

            var wasDirty = _isDirty;
            _isDirty = true;
            if (!wasDirty)
                OnDirtyStateChanged?.Invoke(true);

            LogService.Info(LogCategory.Layout, $"Restored unsaved changes to layout '{layoutName}' from the last session");
            return true;
        }

        // Unsaved state belongs to the layout being replaced; callers only get here after it was
        // saved, discarded, or deliberately overwritten (e.g. "Save layout as").
        if (_isDirty)
        {
            LogService.Debug(LogCategory.Layout, $"Resetting dirty state for '{_currentLayoutName}' ({_currentLayoutType}) — initializing '{layoutName}' ({layoutType})");
            _isDirty = false;
            _autoSaveDebounceTimer?.Stop();
            ClearDirtySnapshot();
            OnDirtyStateChanged?.Invoke(false);
        }

        _currentLayoutName = layoutName;
        _currentLayoutType = layoutType;
        List<ToolLayoutState> working;
        lock (_snapshotLock)
        {
            ClearPendingChanges();
            working = tools != null ? CloneToolList(tools) : new List<ToolLayoutState>();
            _workingLayout = working;
            _workingGridSettings = gridSettings?.Clone();
        }
        InvalidateToolCache();
        InvalidateGridCache();

        LogService.Debug(LogCategory.Layout, $"Initialized from persisted layout '{layoutName}' ({working.Count} tools)");
        return false;
    }

    /// <summary>
    /// Marks the working layout as changed.
    /// If auto-save is enabled, saves immediately instead of marking dirty.
    /// </summary>
    public void MarkDirty(List<ToolLayoutState>? currentTools, LayoutGridSettings? currentGridSettings)
    {
        // Recovered edits for another layout can't be kept once this one is edited: the
        // crash-recovery snapshot they came from is about to be overwritten.
        var recovered = _recoveredSnapshot;
        if (recovered != null && (recovered.LayoutName != _currentLayoutName || recovered.LayoutType != _currentLayoutType))
        {
            LogService.Warning(LogCategory.Layout, $"Dropping unsaved changes to layout '{recovered.LayoutName}' recovered from the last session, because '{_currentLayoutName}' is being edited");
            _recoveredSnapshot = null;
        }

        // Throttle rapid calls (e.g., during drag/resize) to reduce CloneToolList overhead.
        // A throttled call still records its state; it is cloned lazily (ApplyPendingChanges)
        // before the working layout is read, snapshotted or saved, so the final change of a
        // burst (such as the last keystroke typed into a label) is never dropped.
        var now = DateTime.UtcNow;
        var throttled = (now - _lastDirtyMarkTime).TotalMilliseconds < DirtyThrottleMs;
        lock (_snapshotLock)
        {
            if (throttled)
            {
                if (currentTools != null) _pendingTools = currentTools;
                if (currentGridSettings != null) _pendingGridSettings = currentGridSettings;
                _hasPendingChanges = _pendingTools != null || _pendingGridSettings != null;
            }
            else
            {
                _lastDirtyMarkTime = now;
                ClearPendingChanges();
                _workingLayout = currentTools != null ? CloneToolList(currentTools) : _workingLayout;
                _workingGridSettings = currentGridSettings?.Clone() ?? _workingGridSettings;
            }
        }

        // Auto-save if enabled: use debounce to avoid disk I/O on every change
        if (_configService.Config.AutoSaveLayoutChanges)
        {
            _isDirty = true;
            Interlocked.Increment(ref _dirtyMarkCount);
            InvalidateToolCache();
            InvalidateGridCache();
            ScheduleAutoSave();
            return;
        }

        if (!_isDirty)
        {
            _isDirty = true;
            LogService.Debug(LogCategory.Layout, $"Layout marked dirty for '{_currentLayoutName}'");
            OnDirtyStateChanged?.Invoke(true);
        }

        Interlocked.Increment(ref _dirtyMarkCount);
        InvalidateToolCache();
        InvalidateGridCache();
        ScheduleDirtySnapshot();
    }

    /// <summary>
    /// Applies the state recorded by throttled <see cref="MarkDirty"/> calls to the working layout.
    /// </summary>
    private void ApplyPendingChanges()
    {
        if (!_hasPendingChanges) return;
        lock (_snapshotLock)
        {
            ApplyPendingChangesLocked();
        }
    }

    /// <summary>Same as <see cref="ApplyPendingChanges"/>; the caller must hold <c>_snapshotLock</c>.</summary>
    private void ApplyPendingChangesLocked()
    {
        if (!_hasPendingChanges) return;
        if (_pendingTools != null)
            _workingLayout = CloneToolList(_pendingTools);
        if (_pendingGridSettings != null)
            _workingGridSettings = _pendingGridSettings.Clone();
        ClearPendingChanges();
        InvalidateToolCache();
        InvalidateGridCache();
    }

    /// <summary>Applies only the grid settings of a throttled change (cheap; safe to call every frame).</summary>
    private void ApplyPendingGridSettings()
    {
        if (!_hasPendingChanges) return;
        lock (_snapshotLock)
        {
            if (_pendingGridSettings == null) return;
            _workingGridSettings = _pendingGridSettings.Clone();
            _pendingGridSettings = null;
            _hasPendingChanges = _pendingTools != null;
            InvalidateGridCache();
        }
    }

    /// <summary>Drops throttled state superseded by a newer full update. The caller must hold <c>_snapshotLock</c>.</summary>
    private void ClearPendingChanges()
    {
        _pendingTools = null;
        _pendingGridSettings = null;
        _hasPendingChanges = false;
    }

    /// <summary>
    /// Updates the working layout without marking dirty.
    /// </summary>
    public void UpdateWorkingLayout(List<ToolLayoutState>? tools, LayoutGridSettings? gridSettings)
    {
        lock (_snapshotLock)
        {
            // Apply throttled state first so a partial update (tools or grid only) keeps the other half.
            ApplyPendingChangesLocked();
            _workingLayout = tools != null ? CloneToolList(tools) : _workingLayout;
            _workingGridSettings = gridSettings?.Clone() ?? _workingGridSettings;
        }
        InvalidateToolCache();
        InvalidateGridCache();

        if (_isDirty)
            ScheduleDirtySnapshot();
    }

    /// <summary>
    /// Saves the current working layout to persistent storage.
    /// </summary>
    public void Save()
    {
        if (!_isDirty)
        {
            LogService.Debug(LogCategory.Layout, "Save called but layout is not dirty");
            return;
        }

        // Include the last throttled change before persisting.
        ApplyPendingChanges();

        try
        {
            var layouts = _configService.Config.Layouts ??= new List<ContentLayoutState>();
            var existing = layouts.Find(x => x.Name == _currentLayoutName && x.Type == _currentLayoutType);

            if (existing == null)
            {
                existing = new ContentLayoutState { Name = _currentLayoutName, Type = _currentLayoutType };
                layouts.Add(existing);
            }

            existing.Tools = _workingLayout != null ? CloneToolList(_workingLayout) : new List<ToolLayoutState>();
            _workingGridSettings?.ApplyToLayoutState(existing);
            existing.Arrangement = _workingArrangement;

            // For windowed layouts, persist the current window position/size
            if (_currentLayoutType == LayoutType.Windowed)
            {
                existing.WindowedPos = _configService.Config.MainWindowPos;
                existing.WindowedSize = _configService.Config.MainWindowSize;
            }

            // Update active layout name
            if (_currentLayoutType == LayoutType.Windowed)
            {
                _configService.Config.ActiveWindowedLayoutName = _currentLayoutName;
            }
            else
            {
                _configService.Config.ActiveFullscreenLayoutName = _currentLayoutName;
            }
                
            _configService.Save();
            _configService.SaveLayouts();
            
            _isDirty = false;
            ClearDirtySnapshot();
            
            Interlocked.Increment(ref _saveCount);
            _lastSaveTime = DateTime.UtcNow;
            
            LogService.Info(LogCategory.Layout, $"LayoutEditingService: Saved layout '{_currentLayoutName}' ({existing.Tools.Count} tools)");
            OnDirtyStateChanged?.Invoke(false);
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Layout, $"LayoutEditingService: Failed to save layout: {ex.Message}");
        }
    }
        
        /// <summary>
        /// Discards unsaved changes and reverts to the persisted layout.
        /// </summary>
        public void DiscardChanges()
        {
            if (!_isDirty)
            {
                LogService.Debug(LogCategory.Layout, "LayoutEditingService: DiscardChanges called but layout is not dirty");
                return;
            }
            
            Interlocked.Increment(ref _discardCount);
            
            try
            {
                // Reload from persisted
                var layouts = _configService.Config.Layouts ?? new List<ContentLayoutState>();
                var persisted = layouts.Find(x => x.Name == _currentLayoutName && x.Type == _currentLayoutType);

                lock (_snapshotLock)
                {
                    ClearPendingChanges();
                    if (persisted != null)
                    {
                        _workingLayout = persisted.Tools != null ? CloneToolList(persisted.Tools) : new List<ToolLayoutState>();
                        _workingGridSettings = LayoutGridSettings.FromLayoutState(persisted);
                    }
                    else
                    {
                        _workingLayout = new List<ToolLayoutState>();
                        _workingGridSettings = new LayoutGridSettings();
                    }
                }
                _autoSaveDebounceTimer?.Stop();
                InvalidateToolCache();
                InvalidateGridCache();

                _isDirty = false;
                ClearDirtySnapshot();
                
                LogService.Info(LogCategory.Layout, $"LayoutEditingService: Discarded changes, reverted to persisted layout '{_currentLayoutName}'");
                OnDirtyStateChanged?.Invoke(false);
                OnLayoutReverted?.Invoke();
            }
            catch (Exception ex)
            {
                LogService.Error(LogCategory.Layout, $"LayoutEditingService: Failed to discard changes: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Attempts to perform an action that would discard unsaved changes.
        /// If dirty, blocks the action and shows the unsaved changes dialog.
        /// Returns true if the action proceeded immediately (not dirty).
        /// </summary>
        /// <remarks>
        /// If a pending action already exists (re-entrant call), the previous
        /// pending action's cancel callback is invoked before being replaced.
        /// </remarks>
        public bool TryPerformDestructiveAction(string description, Action continueAction, Action? cancelAction = null)
        {
            if (!_isDirty)
            {
                // Not dirty, invoke action immediately and return true
                continueAction();
                return true;
            }
            
            // Cancel any previously pending action before replacing it
            if (_pendingAction != null)
            {
                LogService.Debug(LogCategory.Layout, $"LayoutEditingService: Cancelling previous pending action '{_pendingAction.Description}' due to new action '{description}'");
                _pendingAction.CancelAction?.Invoke();
            }
            
            // Block the action and show dialog
            _pendingAction = new PendingLayoutAction
            {
                Description = description,
                ContinueAction = continueAction,
                CancelAction = cancelAction
            };
            _showUnsavedChangesDialog = true;
            OnShowUnsavedChangesDialog?.Invoke();
            
            LogService.Debug(LogCategory.Layout, $"LayoutEditingService: Blocked destructive action '{description}' due to unsaved changes");
            return false;
        }
        
        /// <summary>
        /// Handles the user's choice in the unsaved changes dialog.
        /// </summary>
        public void HandleUnsavedChangesChoice(UnsavedChangesChoice choice)
        {
            var pending = _pendingAction;
            _pendingAction = null;
            _showUnsavedChangesDialog = false;
            
            switch (choice)
            {
                case UnsavedChangesChoice.Save:
                    Save();
                    pending?.ContinueAction?.Invoke();
                    LogService.Debug(LogCategory.Layout, "LayoutEditingService: User chose Save, continuing action");
                    break;
                    
                case UnsavedChangesChoice.Discard:
                    DiscardChanges();
                    pending?.ContinueAction?.Invoke();
                    LogService.Debug(LogCategory.Layout, "LayoutEditingService: User chose Discard, continuing action");
                    break;
                    
                case UnsavedChangesChoice.Cancel:
                    pending?.CancelAction?.Invoke();
                    LogService.Debug(LogCategory.Layout, "LayoutEditingService: User chose Cancel, action aborted");
                    break;
            }
        }
        
        /// <summary>
        /// Closes the unsaved changes dialog without taking action.
        /// </summary>
        public void CloseUnsavedChangesDialog()
        {
            _pendingAction?.CancelAction?.Invoke();
            _pendingAction = null;
            _showUnsavedChangesDialog = false;
        }
        
        /// <summary>
        /// Switches to a different layout. If dirty, prompts to save first.
        /// </summary>
        public bool TrySwitchLayout(string newLayoutName, LayoutType newLayoutType, Action applyLayoutAction)
        {
            if (newLayoutName == _currentLayoutName && newLayoutType == _currentLayoutType)
            {
                // Same layout, no need to switch
                return true;
            }
            
            return TryPerformDestructiveAction(
                $"switch to layout '{newLayoutName}'",
                () =>
                {
                    // Save pre-switch state in case applyLayoutAction throws
                    ApplyPendingChanges();
                    var prevName = _currentLayoutName;
                    var prevType = _currentLayoutType;
                    var prevDirty = _isDirty;
                    var prevLayout = _workingLayout;
                    var prevGrid = _workingGridSettings;
                    
                    // Clear current state
                    _currentLayoutName = newLayoutName;
                    _currentLayoutType = newLayoutType;
                    _isDirty = false;
                    _workingLayout = null;
                    _workingGridSettings = null;
                    ClearDirtySnapshot();
                    
                    // Apply the new layout
                    try
                    {
                        applyLayoutAction();
                    }
                    catch (Exception ex)
                    {
                        // Restore pre-switch state so the service isn't left inconsistent
                        LogService.Error(LogCategory.Layout, $"TrySwitchLayout: applyLayoutAction failed, reverting to '{prevName}': {ex.Message}");
                        _currentLayoutName = prevName;
                        _currentLayoutType = prevType;
                        _isDirty = prevDirty;
                        _workingLayout = prevLayout;
                        _workingGridSettings = prevGrid;
                    }
                }
            );
        }
        
        private sealed class DirtySnapshot
        {
            public string LayoutName { get; set; } = string.Empty;
            public LayoutType LayoutType { get; set; } = LayoutType.Windowed;
            public List<ToolLayoutState>? Tools { get; set; }
            public LayoutGridSettings? GridSettings { get; set; }
        }

        // Same serializer as layouts.json (Newtonsoft). System.Text.Json skips fields, so Vector2/Vector4
        // values such as tool positions and background colors were lost from the snapshot.
        private static readonly JsonSerializerSettings SnapshotJsonSettings = new()
        {
            Formatting = Formatting.Indented,
            Converters = { new StringEnumConverter() },
        };
        
        /// <summary>
        /// Schedules a debounced dirty snapshot save.
        /// </summary>
        private void ScheduleDirtySnapshot()
        {
            lock (_snapshotLock)
            {
                _snapshotDebounceTimer?.Stop();
                _snapshotDebounceTimer?.Start();
                Interlocked.Increment(ref _snapshotSkippedCount);
            }
        }
        
        /// <summary>
        /// Immediately saves the dirty snapshot (bypassing debounce).
        /// </summary>
        public void FlushDirtySnapshot()
        {
            lock (_snapshotLock)
            {
                _snapshotDebounceTimer?.Stop();
                if (_isDirty)
                {
                    SaveDirtySnapshotInternal();
                }
            }
        }
        
        private void SaveDirtySnapshotInternal()
        {
            try
            {
                // Callers hold _snapshotLock. Include the last throttled change.
                ApplyPendingChangesLocked();

                // Clone the working layout so we serialize a stable copy, not the live reference
                // that could be mutated by the main thread concurrently.
                var toolsCopy = _workingLayout != null ? CloneToolList(_workingLayout) : null;
                var gridCopy = _workingGridSettings?.Clone();
                var snapshot = new DirtySnapshot
                {
                    LayoutName = _currentLayoutName,
                    LayoutType = _currentLayoutType,
                    Tools = toolsCopy,
                    GridSettings = gridCopy
                };
                
                var json = JsonConvert.SerializeObject(snapshot, SnapshotJsonSettings);
                var tempPath = DirtySnapshotPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, DirtySnapshotPath, overwrite: true);
                
                Interlocked.Increment(ref _snapshotWriteCount);
                _lastSnapshotTime = DateTime.UtcNow;
                
                LogService.Verbose(LogCategory.Layout, "LayoutEditingService: Saved dirty snapshot");
            }
            catch (Exception ex)
            {
                LogService.Warning(LogCategory.Layout, $"LayoutEditingService: Failed to save dirty snapshot: {ex.Message}");
            }
        }
        
        private void ClearDirtySnapshot()
        {
            try
            {
                if (File.Exists(DirtySnapshotPath))
                {
                    File.Delete(DirtySnapshotPath);
                    LogService.Verbose(LogCategory.Layout, "LayoutEditingService: Cleared dirty snapshot");
                }
            }
            catch (Exception ex)
            {
                LogService.Warning(LogCategory.Layout, $"LayoutEditingService: Failed to clear dirty snapshot: {ex.Message}");
            }
        }
        
        private void TryRestoreDirtySnapshot()
        {
            try
            {
                if (!File.Exists(DirtySnapshotPath))
                    return;
                
                var json = File.ReadAllText(DirtySnapshotPath);
                var snapshot = JsonConvert.DeserializeObject<DirtySnapshot>(json, SnapshotJsonSettings);
                
                if (snapshot != null && !string.IsNullOrWhiteSpace(snapshot.LayoutName))
                {
                    // Verify the snapshot's layout still exists in the configuration.
                    // If it was deleted between sessions, discard the snapshot to avoid
                    // restoring state for a non-existent layout.
                    var layouts = _configService.Config.Layouts ?? new List<ContentLayoutState>();
                    var layoutExists = layouts.Any(x => x.Name == snapshot.LayoutName && x.Type == snapshot.LayoutType);
                    if (!layoutExists)
                    {
                        LogService.Warning(LogCategory.Layout, $"LayoutEditingService: Snapshot references deleted layout '{snapshot.LayoutName}', discarding");
                        ClearDirtySnapshot();
                        return;
                    }
                    
                    // Held until that layout is initialized (InitializeFromPersisted), so the edits
                    // are applied to the window and visible, not only to the data Save would write.
                    _recoveredSnapshot = snapshot;

                    LogService.Info(LogCategory.Layout, $"LayoutEditingService: Found unsaved changes to layout '{snapshot.LayoutName}' from the last session");
                }
            }
            catch (Exception ex)
            {
                LogService.Warning(LogCategory.Layout, $"LayoutEditingService: Failed to restore dirty snapshot: {ex.Message}");
                // Clean up corrupt snapshot
                ClearDirtySnapshot();
            }
        }
        
        private static List<ToolLayoutState> CloneToolList(List<ToolLayoutState> source)
        {
            var clone = new List<ToolLayoutState>(source.Count);
            foreach (var tool in source)
                clone.Add(tool.Clone());
            return clone;
        }
        
        /// <summary>
        /// Gets a tool by name from the working layout using a cached lookup.
        /// </summary>
        public ToolLayoutState? GetToolByName(string toolName)
        {
            EnsureToolCacheValid();
            if (_toolByNameCache != null && _toolByNameCache.TryGetValue(toolName, out var tool))
            {
                return tool;
            }
            return null;
        }
        
        /// <summary>
        /// Gets all tool names in the current layout.
        /// </summary>
        public IReadOnlyList<string> GetToolNames()
        {
            EnsureToolCacheValid();
            return _toolByNameCache?.Keys.ToList() ?? new List<string>();
        }
        
        /// <summary>
        /// Checks if a tool exists by name.
        /// </summary>
        public bool HasTool(string toolName)
        {
            EnsureToolCacheValid();
            return _toolByNameCache?.ContainsKey(toolName) ?? false;
        }
        
        private void EnsureToolCacheValid()
        {
            ApplyPendingChanges();
            if (_toolCacheValid && _toolByNameCache != null)
                return;
            
            _toolByNameCache = new Dictionary<string, ToolLayoutState>(StringComparer.OrdinalIgnoreCase);
            if (_workingLayout != null)
            {
                foreach (var tool in _workingLayout)
                {
                    if (!string.IsNullOrEmpty(tool.Title))
                    {
                        _toolByNameCache[tool.Title] = tool;
                    }
                }
            }
            _toolCacheValid = true;
        }
        
        private void InvalidateToolCache()
        {
            _toolCacheValid = false;
            _toolByNameCache = null;
        }
        
        /// <summary>
        /// Gets the effective grid dimensions (cached).
        /// </summary>
        public (int Columns, int Rows) GetEffectiveGridDimensions(float aspectWidth = 16f, float aspectHeight = 9f)
        {
            ApplyPendingGridSettings();
            if (_cachedGridDimensions.HasValue && 
                _cachedGridDimensions.Value.AspectWidth == aspectWidth &&
                _cachedGridDimensions.Value.AspectHeight == aspectHeight)
            {
                return (_cachedGridDimensions.Value.Columns, _cachedGridDimensions.Value.Rows);
            }
            
            var settings = _workingGridSettings ?? new LayoutGridSettings();
            var columns = settings.GetEffectiveColumns(aspectWidth, aspectHeight);
            var rows = settings.GetEffectiveRows(aspectWidth, aspectHeight);
            
            _cachedGridDimensions = (columns, rows, aspectWidth, aspectHeight);
            return (columns, rows);
        }
        
        private void InvalidateGridCache()
        {
            _cachedGridDimensions = null;
        }
        
        public long SaveCount => Interlocked.Read(ref _saveCount);
        
        public long DiscardCount => Interlocked.Read(ref _discardCount);
        
        public long SnapshotWriteCount => Interlocked.Read(ref _snapshotWriteCount);
        
        public long SnapshotSkippedCount => Interlocked.Read(ref _snapshotSkippedCount);
        
        public long DirtyMarkCount => Interlocked.Read(ref _dirtyMarkCount);
        
        public DateTime? LastSaveTime => _lastSaveTime;
        
        public DateTime? LastSnapshotTime => _lastSnapshotTime;
        
        public int ToolCount => _workingLayout?.Count ?? 0;
        
        public void ResetStatistics()
        {
            Interlocked.Exchange(ref _saveCount, 0);
            Interlocked.Exchange(ref _discardCount, 0);
            Interlocked.Exchange(ref _snapshotWriteCount, 0);
            Interlocked.Exchange(ref _snapshotSkippedCount, 0);
            Interlocked.Exchange(ref _dirtyMarkCount, 0);
            _lastSaveTime = null;
            _lastSnapshotTime = null;
        }
        
        public LayoutEditingStatistics GetStatistics()
        {
            return new LayoutEditingStatistics
            {
                CurrentLayoutName = _currentLayoutName,
                CurrentLayoutType = _currentLayoutType,
                IsDirty = _isDirty,
                ToolCount = ToolCount,
                SaveCount = SaveCount,
                DiscardCount = DiscardCount,
                SnapshotWriteCount = SnapshotWriteCount,
                SnapshotSkippedCount = SnapshotSkippedCount,
                DirtyMarkCount = DirtyMarkCount,
                LastSaveTime = _lastSaveTime,
                LastSnapshotTime = _lastSnapshotTime,
                SnapshotSavingsPercent = SnapshotSkippedCount > 0 
                    ? (SnapshotSkippedCount - SnapshotWriteCount) * 100.0 / SnapshotSkippedCount 
                    : 0
            };
        }
        
        /// <summary>
        /// Clears event handlers and flushes pending snapshots.
        /// </summary>
        public void Dispose()
        {
            // Stop auto-save timer
            _autoSaveDebounceTimer?.Stop();
            _autoSaveDebounceTimer?.Dispose();
            _autoSaveDebounceTimer = null;
            
            // Flush any pending snapshot
            lock (_snapshotLock)
            {
                _snapshotDebounceTimer?.Stop();
                _snapshotDebounceTimer?.Dispose();
                _snapshotDebounceTimer = null;
                
                if (_isDirty)
                {
                    SaveDirtySnapshotInternal();
                }
            }
            
            OnDirtyStateChanged = null;
            OnShowUnsavedChangesDialog = null;
            OnLayoutReverted = null;
            LogService.Debug(LogCategory.Layout, "LayoutEditingService disposed");
        }
    }
    
/// <summary>
/// Statistics for layout editing operations.
/// </summary>
public record LayoutEditingStatistics
{
    public string CurrentLayoutName { get; init; } = string.Empty;
    public LayoutType CurrentLayoutType { get; init; }
    public bool IsDirty { get; init; }
    public int ToolCount { get; init; }
    public long SaveCount { get; init; }
    public long DiscardCount { get; init; }
    public long SnapshotWriteCount { get; init; }
    public long SnapshotSkippedCount { get; init; }
    public long DirtyMarkCount { get; init; }
    public DateTime? LastSaveTime { get; init; }
    public DateTime? LastSnapshotTime { get; init; }
    public double SnapshotSavingsPercent { get; init; }
}

/// <summary>
/// User's choice in the unsaved changes dialog.
/// </summary>
public enum UnsavedChangesChoice
{
    Save,
    Discard,
    Cancel
}
