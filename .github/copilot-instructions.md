# Copilot Instructions — Kaleidoscope

## Project Overview

Kaleidoscope is a **Dalamud plugin** (FFXIV) for tracking game data across multiple characters. It targets `net10.0-windows` using `Dalamud.NET.Sdk/15.0.0`. The solution has three projects: **Kaleidoscope** (the plugin), **OtterGui** (DI + UI utilities) and **Kaleidoscope.Tests** (xUnit). `OtterGui` and `FFXIVClientStructs` are git submodules — **do not modify them**. ImGui/ImPlot widgets (graph, table, combo, tree, date picker) live directly in `Kaleidoscope/Gui/Widgets/`.

Text files use LF line endings everywhere; `.gitattributes` enforces it.

---

## Architecture

### Plugin Lifecycle (`Kaleidoscope/Core/KaleidoscopePlugin.cs`)
1. Constructor receives `IDalamudPluginInterface` from Dalamud.
2. `StaticServiceManager.CreateProvider()` builds the DI container: Dalamud services first (`DalamudServices.AddServices`), then assembly-scanned services.
3. Light synchronous init: `LogService.Initialize()`, then `ConfigurationService` is resolved and handed to `FilenameService` and `LogService`.
4. `DeferredStartupService` (`Core/`) resolves every `IRequiredService` on a background thread while a `Framework.Update` handler shows a progress notification.
5. Constructor wraps everything in try/catch and disposes on failure before rethrowing. `Dispose()` tears down startup, then the service provider.

### Dependency Injection
- Uses **OtterGui's `ServiceManager`**. Services are auto-discovered by marker interface — never registered explicitly.
- `IService` → lazy singleton (resolved on first request). `IRequiredService` → eager singleton (resolved during deferred startup).
- Dalamud-provided interfaces (`ICommandManager`, `IGameGui`, `IClientState`, `IFramework`, etc.) are registered in `Services/DalamudServices.cs`.
- `ToolFactory` discovers tools via `[ToolType]` attributes and instantiates them with `ActivatorUtilities.CreateInstance` (full constructor DI).

### Static Escape Hatches
Only two static classes exist for contexts where DI is unavailable:
- **`LogService`** — logging facade (`Initialize()` / `SetConfiguration()` / `Cleanup()`).
- **`ConfigStatic`** — compile-time `const` values only.

`GameStateService` (unsafe game memory reads) is a regular `IService`. Prefer **constructor injection everywhere else**.

---

## Database (`KaleidoscopeDbService`, `Kaleidoscope/Services/Database/`)

### File Split

| File | Domain |
|------|--------|
| `KaleidoscopeDbService.cs` | Core: constructor, connections, WAL, schema, versioned migrations |
| `.Characters.cs` | Character names, display names, colors; available characters per variable |
| `.Series.cs` | Legacy time-series reads (variable/character points), served from `resource_history` |
| `.Resources.cs` | Unified resources: writer factory, migrations into `resources`/`resource_history` |
| `.Resources.Reads.cs` | Reads from the resources tables (owner names, inventory caches, history points) |
| `.Prices.cs` | Item prices (`item_prices`), stale-price detection, inventory value snapshots |
| `.Sales.cs` | Sale records: batch save, recent-sale lookups, deletion, retention cleanup |
| `.Data.cs` | Bulk ops: clear/delete character data and tables |
| `.Export.cs` | CSV export |
| `.Maintenance.cs` | Integrity checks, WAL checkpoint, VACUUM |
| `.Query.cs` | Developer tools: raw SQL execution, table/schema introspection |
| `MigrationSql.cs`, `StorageSql.cs` | SQL text shared with the unit tests |

### Schema
`resources` (current state per item/container/owner) + `resource_history`, `owner_names`, `character_names`, `item_prices`, `inventory_value_history`, `sale_records`, and `schema_version`.

### Connection Model
- **Write connection** (`_connection`): `ReadWriteCreate`, `journal_mode=WAL`, `foreign_keys=ON`, `synchronous=NORMAL`.
- **Read connection** (`_readConnection`): `ReadOnly`, opened after schema setup. WAL allows concurrent reads during writes.
- **Thread safety**: `_writeLock` guards `_connection`, `_readLock` guards `_readConnection`. When both are needed, take `_writeLock` first.
- **Dispose**: checkpoints WAL (TRUNCATE), then closes both connections.

### Migrations
Versioned. `schema_version` holds the current version and `CurrentSchemaVersion` in `KaleidoscopeDbService.cs` is the target; `RunMigrations()` applies each step whose version is above the stored one. Add a new migration by bumping `CurrentSchemaVersion` and adding a `currentVersion < N` step.

### Caches
In-memory caches are separate services: `ResourceStore` (current resource state), `TimeSeriesCacheService` (graph points per variable/character), `SalePriceCacheService`, `InventoryCacheService`, `CharacterDataCacheService`.

---

## Resources Subsystem (`Kaleidoscope/Services/Resources/`)

The unified store for everything counted per owner (currencies, items, retainer and FC holdings).
- **`ResourceObservationService`** is the single entry point: every capture source funnels observations through it into `ResourceStore` and the DB writer.
- **Capture** (`Capture/`): inventory events, memory polling, glamour chest, armoire, trade and reconcile scans. **Sources** (`Sources/`): duty rewards, retainer ventures.
- **`ResourceStore`**: in-memory current state behind one lock, safe to read from any thread.
- **`ResourceDbWriter`** batches pending writes into SQLite transactions; **`ResourceFlushTicker`** flushes it about once a second from the framework tick (the flush itself runs off-thread).
- **`ResourceStoreHydrator`** loads the store from the DB at startup.
- **Adapters** (`Adapters/`) translate resources to the legacy variable names that graphs and `TrackedDataRegistry` use.

---

## Threading Model

### Main Thread (Framework/UI)
- All `Framework.Update` callbacks — game state polling, value change detection, periodic task scheduling.
- All ImGui rendering (`WindowService` → `Draw()`).
- All direct game memory reads (unsafe `InventoryManager*`, `PlayerState*`, etc.).
- Dalamud event handlers (`Login`, `Logout`, `TerritoryChanged`).

### Background Threads
- **`Channel<T>` producer-consumer workers**: `CurrencyTrackerService` (sample writes, bounded 1k) and `PriceTrackingService` (price updates, bounded 10k), each with a dedicated background consumer.
- **Fire-and-forget `Task.Run`**: value snapshots, cleanup, world data refresh, resource flushes.
- **WebSocket receive loop**: `UniversalisWebSocketService` runs its receive loop as a long-running task.
- **HTTP requests**: Universalis REST calls run on the thread pool.

### Critical Rule: Game Data Access
**Never** access game memory from background threads:
1. Read game data on the main thread (Framework tick) and capture it into DTOs/plain values.
2. Pass the captured data to a `Channel<T>` or `Task.Run`.
3. If background code *must* read game data, marshal with `Framework.RunOnFrameworkThread()`.

### Concurrency Primitives

| Primitive | Where |
|-----------|-------|
| `Channel<T>` (bounded) | `CurrencyTrackerService`, `PriceTrackingService` — write queues |
| `SemaphoreSlim` | HTTP rate limiting, WebSocket connect/send, initialization guards |
| `ConcurrentDictionary` | Price, listing, sale and inventory caches; log writers |
| `lock` (object) | DB read/write locks, `ResourceStore`, config save, file I/O |
| `volatile bool` | Disposed flags, pending work flags |

---

## Configuration & Persistence

- **Main config** (`Configuration`, partials `.cs`, `.Enums.cs`, `.Layout.cs`, `.Settings.cs`) is saved through Dalamud's plugin config.
- **Layouts** are stored separately in `layouts.json`, read and written by `Config/ConfigManager.cs`.
- Older versions kept settings in `general.json`, `windows.json` and `currencytracker.json`; `ConfigurationService` merges those into the main config on load and deletes them.

### Save Mechanics (`ConfigurationService`)
- `MarkDirty()` schedules a save with a **500ms debounce**; `Save()` saves now; `SaveImmediate()` saves now if dirty (use on shutdown); `SaveLayouts()` writes `layouts.json`.
- All saves take an `object` lock.
- Events: `OnConfigChanged`, `OnActiveLayoutChanged`.
- Tracks save, skip and access counts for the developer Caches/Profiler views.

---

## Event System

Events use `Action<T>` delegates (never `EventHandler`):
```csharp
public event Action<bool>? OnFullscreenChanged;
// Raised with: OnFullscreenChanged?.Invoke(isFullscreen);
```
- Subscribe with `+=` in constructors and unsubscribe with `-=` in `Dispose()`.
- Events raised from the Framework tick run on the main thread; WebSocket events run on the thread pool.
- Examples: `UniversalisWebSocketService.OnPriceUpdate`, `ConfigurationService.OnConfigChanged` / `OnActiveLayoutChanged`, `StateService.OnFullscreenChanged` / `OnEditModeChanged`.

---

## Key Conventions

### Adding a Service
1. Create a `sealed class` in `Kaleidoscope/Services/` implementing `IService` (lazy) or `IRequiredService` (eager) and optionally `IDisposable`.
2. Use constructor injection for all dependencies — the container resolves them automatically.
3. No manual registration needed; the assembly scanner picks it up.

### Adding a UI Tool
1. Create a class extending `ToolComponent` in `Kaleidoscope/Gui/MainWindow/Tools/<Category>/`.
2. Decorate with `[ToolType(id, label, category, description)]` — `ToolFactory` discovers and registers it automatically.
3. Declare dependencies as **constructor parameters** — `ActivatorUtilities.CreateInstance` resolves them from DI.
4. Override `RenderToolContent()` for rendering.
5. For settings, choose one of two patterns (see **Settings Patterns** below).
6. To compose with widgets: create the widget in the constructor and call `RegisterSettingsProvider(widget)` so widget settings appear in the tool's settings panel.
7. Large tools use **partial classes** split across multiple files.

#### Registration Examples
```csharp
// Simple tool
[ToolType("Label", "Label", "Utility", "A simple text label")]
public sealed class LabelTool : ToolComponent { ... }

// Multiple variants (same class, different tool IDs)
[ToolType("DataGraph", "Data Graph", "Items/Currency", "Graph view", Variant = "Graph")]
[ToolType("DataTable", "Data Table", "Items/Currency", "Table view", Variant = "Table")]
public sealed partial class DataTool : ToolComponent { ... }

// With required service gates (tool hidden if services unavailable)
[ToolType("WebsocketFeed", "Websocket Feed", "Universalis",
    RequiredServices = new[] { typeof(UniversalisWebSocketService) })]
public sealed class WebsocketFeedTool : ToolComponent { ... }
```

#### Settings Patterns
**Schema-based** — best for tools with 5+ settings, provides declarative rendering + export/import:
```csharp
private static readonly SettingsSchema<MyToolSettings> Schema = new SettingsSchema<MyToolSettings>()
    .Checkbox(s => s.ShowThing, "Show Thing", "Tooltip")
    .SliderFloat(s => s.Threshold, "Threshold", 0f, 100f, "Tooltip");

protected override bool HasToolSettings => true;
protected override object? GetToolSettingsSchema() => Schema;
protected override object? GetToolSettingsObject() => _settings;
public override Dictionary<string, object?>? ExportToolSettings() => Schema.ToDictionary(_settings)!;
public override void ImportToolSettings(Dictionary<string, object?>? settings) => Schema.FromDictionary(_settings, settings);
```

**Manual** — simpler for tools with 1–4 settings or complex types:
```csharp
protected override bool HasToolSettings => true;
protected override void DrawToolSettings() { /* ImGui calls */ }
public override Dictionary<string, object?>? ExportToolSettings() =>
    new() { ["MaxEntries"] = _maxEntries, ["ShowHqOnly"] = _showHqOnly };
public override void ImportToolSettings(Dictionary<string, object?>? settings) {
    _maxEntries = GetSetting(settings, "MaxEntries", 100);
    _showHqOnly = GetSetting(settings, "ShowHqOnly", false);
}
```

### Adding a Config Window Tab
Add an `IConfigCategory` in `Kaleidoscope/Gui/ConfigWindow/ConfigCategories/` and register it in `ConfigWindow`. Developer categories (`IsDeveloper`) are shown while **CTRL+ALT** is held with the config window focused, or always when `Config.DeveloperModeEnabled` is on. The Tests, SQL Query, Profiler, Caches and Logging pages live in the separate `Gui/DeveloperWindow/DeveloperWindow.cs`, opened from the developer section of the config sidebar.

### Adding a Window
Create under `Kaleidoscope/Gui/`, extend Dalamud's `Window`, and register it in `WindowService`.

---

## Tool System (`Kaleidoscope/Gui/MainWindow/`)

### ToolComponent (Base Class)
Abstract base for all tools. Key members:
- **`RenderToolContent()`** — abstract, draws tool content each frame.
- **`ExportToolSettings()` / `ImportToolSettings()`** — virtual, layout persistence.
- **`GetToolSettingsSchema()` / `GetToolSettingsObject()`** — virtual, declarative settings via `SettingsSchema<T>`.
- **`DrawToolSettings()`** — virtual, imperative settings fallback.
- **`GetContextMenuOptions()`** — virtual, custom right-click items.
- **`RegisterSettingsProvider(ISettingsProvider)`** — register widget settings providers.
- Properties: `Id`, `Title`, `CustomTitle`, `DisplayTitle`, `Position`, `Size`, `Visible`, `BackgroundEnabled`, `BackgroundColor`, `HeaderVisible`, `OutlineEnabled`, grid coordinates (`GridCol/GridRow/GridColSpan/GridRowSpan`).
- Helpers: `GetSetting<T>()`, `ExportColor()`, `ImportColor()`, `ExportHashSet<T>()`, `ImportHashSet<T>()`, `NotifyToolSettingsChanged()`, `LogDebug()`.

### ToolTypeAttribute
`[ToolType(id, label, category, description)]` — marks a `ToolComponent` subclass for auto-discovery.
- **`AllowMultiple = true`** — one class can register multiple tool IDs with different `Variant` values.
- **`RequiredServices`** — `Type[]` of services that must be available; the tool is hidden from menus if any are missing.
- **`Variant`** — post-creation config key (e.g., `"Graph"` vs `"Table"` for `DataTool`).
- Current categories: `"Help"`, `"Universalis"`, `"Utility"`, `"AutoRetainer"`, `"Items/Currency"`, `"FFXIVMT"`.

### ToolFactory (`IService`)
Discovers all `[ToolType]` classes by assembly scan and creates instances with `ActivatorUtilities.CreateInstance()`. Handles legacy ID resolution, required service checks and variant actions.
- **`Create(string id, Vector2? position)`** — instantiate a tool by registered ID.
- **`GetAvailableDefinitionsByCategory()`** — for building "Add Tool" menus.
- Variant actions are registered in `RegisterVariantActions()` (e.g., `"Graph"` → sets `ViewMode`).

### SettingsSchema<T> (`Kaleidoscope/Models/Settings/`)
Fluent builder for declarative tool settings:
- **Builder**: `.Checkbox()`, `.SliderFloat()`, `.SliderInt()`, `.Combo<TEnum>()`, `.RadioGroup<TEnum>()`, `.ColorEdit()`, `.TextInput()`, `.TextMultiline()`, `.Separator()`, `.Spacing()`, `.Header()`.
- **Persistence**: `ToDictionary(settings)` / `FromDictionary(settings, dict)` for layout export/import.
- **Rendering**: `SettingsSchemaRenderer.Draw<T>()` renders all definitions as ImGui controls.
- Uses compiled expression trees for getter/setter — no per-frame reflection.

---

## Layout System

### ILayoutHost (`Kaleidoscope/Gui/MainWindow/ILayoutHost.cs`)
Typed contract between `WindowContentContainer` and `MainWindow`, used by `WindowContentContainer`, `DialogManager`, `ToolInteractionManager` and `ContextMenuManager`: layout persistence, dirty state and the unsaved-changes dialog, presets, and window interaction state.

### LayoutEditingService (`Kaleidoscope/Services/`)
Layout editing with **explicit save semantics** (like a file editor): changes apply in memory immediately and persist only on Save.
- **Dirty tracking**: `MarkDirty()` with a 100ms throttle, `OnDirtyStateChanged` event.
- **Crash recovery**: the working layout is written to `layout_dirty_snapshot.json` with a 1000ms debounce (temp file + rename) and restored on startup.
- **Auto-save**: optional, 500ms debounce, marshalled to the framework thread.
- **Destructive action guards**: `TryPerformDestructiveAction()` / `TrySwitchLayout()` show the unsaved-changes dialog when dirty.
- **Threading**: public methods are main-thread only except `FlushDirtySnapshot()` and `GetStatistics()`; `_snapshotLock` protects the working layout while it is serialized.

### AutoLayoutEngine (`internal static class`)
Calculates grid coordinates for automatic arrangements.
- **`ApplyPreset(arrangement, tools, gridColumns, gridRows)`** — sets `GridCol/GridRow/GridColSpan/GridRowSpan` on each tool.
- Arrangements: `Grid` (manual, no-op), `SingleColumn`, `TwoColumn`, `ThreeColumn`, `SplitHorizontal`, `SplitVertical`, `Dashboard` (first tool full-width header, the rest in a grid below).

---

## Animation Framework (`Kaleidoscope/Gui/Animation/`)

### AnimationController
String-keyed tween manager with object pooling. Call `Update(deltaTime)` once per frame.
- **Float tweens**: `Start(key, from, to, duration, easing?)` / `Get(key, fallback)` / `IsAnimating(key)`.
- **Vector2 tweens**: `StartVec2(key, from, to, duration, easing?)` / `GetVec2(key, fallback)` / `IsAnimatingVec2(key)`.
- **Lifecycle**: `Cancel(key)`, `CancelAll()`, `HasActiveAnimations`.
- `WindowContentContainer` owns one for tool animations; `QuickAccessBarWidget` owns another for bar animations.

### Easing Functions (`Easing` static class)
`Linear`, `QuadIn`, `QuadOut`, `QuadInOut`, `CubicIn`, `CubicOut`, `CubicInOut`, `SmoothStep`, `Spring`.

---

## Widget Library (`Kaleidoscope/Gui/Widgets/`)

Reusable ImGui/ImPlot widgets organized into subdirectories by type.

### Graph (`Widgets/Graph/`)
- `GraphRenderer` draws series pushed each frame via `Render()` — no data binding.
- `GraphWidget` adds two-way `IGraphWidgetSettings` binding and a full settings UI.

### Table (`TableWidget<TRow>` in `Widgets/Table/`)
```csharp
var table = new TableWidget<MyRow>("tableId", "Empty message");
table.BindSettings(settings, () => Save(), "Settings Label");
// Each frame: table.Draw(columns, rows, cellRenderer, sortKeySelector, settings, height);
```
- `ItemTableWidget` (partial files) adds character rows, item columns, retainer breakdown, merged rows/columns and grouping.

### Combo (`ComboWidget<TItem, TId>` in `Widgets/Combo/`)
- Single/multi-select, favorites, hierarchical grouping (3 levels), search.
- Domain wrappers: `ItemComboDropdown`, `CurrencyComboDropdown`, `CharacterCombo`.

### Tree (`Widgets/Tree/`)
- Static `TreeHelpers` for collapsible sections (`DrawSection`/`EndSection`, `DrawCollapsingSection`).

### Common and DatePicker
- `Widgets/Common/`: `NumberFormatter` (K/M/B formatting) with `NumberFormatConfig`, `FlavourText`.
- `Widgets/DatePicker/`: `DatePickerWidget`.

### Settings Provider Pattern
`GraphWidget` and `ItemTableWidget` implement `ISettingsProvider`. Register via `RegisterSettingsProvider(widget)` in your tool — `ToolComponent` renders each provider's `DrawSettings()` under a collapsible header.

---

## Naming & Style

| Element | Convention | Example |
|---------|-----------|---------|
| Services | `*Service` suffix, `sealed class` | `WindowService`, `UniversalisService` |
| Widgets | `*Widget` suffix | `GraphWidget`, `ItemTableWidget` |
| Settings POCOs | `*Settings` suffix | `PriceTrackingSettings`, `DataToolSettings` |
| Private fields | `_camelCase` | `_connection`, `_writeLock` |
| Config partials | `Configuration.*.cs` | `.Enums.cs`, `.Layout.cs`, `.Settings.cs` |
| DB partials | `KaleidoscopeDbService.*.cs` | `.Characters.cs`, `.Prices.cs`, `.Query.cs` |
| Namespaces | Mirror folder structure | `Kaleidoscope.Services`, `Kaleidoscope.Gui.MainWindow.Tools` |
| Tool categories | Subfolder in `Tools/` | `Data/`, `PriceTracking/`, `Status/`, `Help/`, `AutoRetainer/` |

---

## Build & Versioning

- **Debug build**: `pwsh .\scripts\build\debug.ps1`
- **Release build**: `pwsh .\scripts\build\release.ps1`
- **Publish testing**: `pwsh .\scripts\publish\testing.ps1` (increments the latest `testing_*` tag; `-CustomVersion` overrides)
- **Publish release**: `pwsh .\scripts\publish\release.ps1` (promotes the latest testing tag; must be on `main`)
- **Check versions**: `pwsh .\scripts\publish\check_version.ps1`
- The build scripts stamp the latest release tag into the `.csproj`, `Kaleidoscope.json` and `repo.json`, build, then revert those changes. Don't hand-edit version numbers: the publish scripts commit the version bump, push it, then push the tag.
- The build scripts hold a repo-wide `build.lock` (300s timeout) so two builds can't run at once. Script discovery skips submodules and agent worktrees under `.claude/`.
- CI (GitHub Actions, `windows-latest`): `testing_*` tags run `test_release.yml`, other tags run `release.yml`. Both download Dalamud staging, build, zip the output, create a GitHub Release and update `repo.json`. Neither runs the unit tests.

---

## External Integrations

| Integration | Service | Mechanism |
|-------------|---------|-----------|
| **Universalis REST API** | `UniversalisService` | Async HTTP for prices, history, world data, marketable items |
| **Universalis WebSocket** | `UniversalisWebSocketService` | BSON messages over `wss://universalis.app/api/ws`; reconnects with exponential backoff (5s up to 60s) |
| **AutoRetainer IPC** | `AutoRetainerService` | Dalamud IPC for cross-character retainer/submersible data |
| **FFXIVMT** | `FFXIVMTService` | Gil flux data for the FFXIVMT tools |
| **FFXIVClientStructs** | `GameStateService`, resource capture | Direct unsafe game memory access (`InventoryManager*`, `PlayerState*`) |
| **Dalamud services** | `DalamudServices` | Injected via DI: `ICommandManager`, `IGameGui`, `IClientState`, `IFramework`, etc. |

---

## Logging

- **Injected**: use `IPluginLog` for standard service logging.
- **Static**: use `LogService.Debug/Info/Warning/Error(LogCategory, message)` where DI is unavailable.
- **Categories**: the `LogCategory` flags enum (Database, Cache, GameState, PriceTracking, Universalis, AutoRetainer, CurrencyTracker, Inventory, Character, Layout, UI, Listings, …).
- **File logging**: main file, split by category, split by character, with size-based rotation (`RotatingFileWriter`). Configured in the developer Logging page.
- **User-facing**: `IChatGui.PrintError(...)` for in-game error messages.

---

## Testing

- **Unit tests**: `Kaleidoscope.Tests` (xUnit, plain `net10.0`). The main project targets `net10.0-windows` with the Dalamud SDK, so the test project does not reference it; it compiles a list of Dalamud-free source files directly (see the `<Compile Include>` items in `Kaleidoscope.Tests.csproj`). To test new code, keep it free of Dalamud types and add its file to that list.
- **In-game tests**: the Tests page of the developer window runs interactive checks (DB, AutoRetainer IPC, Universalis API/WebSocket, caches, tracked data registry, config).

---

## Interfaces

| Interface | Location | Purpose |
|-----------|----------|---------|
| `ISettingsProvider` | `Kaleidoscope/Interfaces/` | Widget-level settings UI: `SettingsLabel`, `HasSettings`, `DrawSettings()` |
| `ILayoutHost` | `Gui/MainWindow/` | Contract between `WindowContentContainer` and `MainWindow` |
| `IConfigCategory` | `Gui/ConfigWindow/` | One page of the config (or developer) window |
| `IGraphWidgetSettings` | `Models/` | Settings bound by `GraphWidget` |

---

## Key Directories

| Path | Purpose |
|------|---------|
| `Kaleidoscope/Core/` | Plugin entry point, deferred startup |
| `Kaleidoscope/Config/` | `ConfigManager` (JSON files such as `layouts.json`) |
| `Kaleidoscope/Services/` | All services (DI auto-discovered) |
| `Kaleidoscope/Services/Database/` | SQLite layer (`KaleidoscopeDbService` partials, shared SQL) |
| `Kaleidoscope/Services/Resources/` | Unified resources subsystem (capture, store, DB writer, adapters) |
| `Kaleidoscope/Services/Universalis/` | Price tracking, listings, sale prices, inventory valuation, Universalis clients |
| `Kaleidoscope/Gui/MainWindow/Tools/` | Tool components by category |
| `Kaleidoscope/Gui/ConfigWindow/` | Settings UI pages |
| `Kaleidoscope/Gui/DeveloperWindow/` | Developer pages (Tests, SQL Query, Profiler, Caches, Logging) |
| `Kaleidoscope/Gui/Widgets/` | Reusable UI widgets (Graph, Table, Combo, Tree, DatePicker, Common) |
| `Kaleidoscope/Gui/Animation/` | Animation framework (AnimationController, Tween, Easing) |
| `Kaleidoscope/Gui/Common/` | Shared UI utilities (colors, combos, ImGui helpers) |
| `Kaleidoscope/Gui/Helpers/` | Helper classes (AutoRetainer IPC, settings import) |
| `Kaleidoscope/Models/` | Data models |
| `Kaleidoscope/Interfaces/` | `ISettingsProvider` |
| `Kaleidoscope.Tests/` | xUnit tests for the Dalamud-free code |
| `scripts/build/` | Build scripts (`debug.ps1`, `release.ps1`, `BuildLock.ps1`) |
| `scripts/publish/` | Publish scripts (`testing.ps1`, `release.ps1`, `check_version.ps1`) |
