using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Kaleidoscope.Gui.Common;
using Kaleidoscope.Services;
using System.Numerics;
using System.Text;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Kaleidoscope.Services.Database;

namespace Kaleidoscope.Gui.ConfigWindow.ConfigCategories;

/// <summary>
/// Developer category for executing raw SQL queries against the plugin database.
/// Provides a SQL editor, table browser, and query results display.
/// </summary>
public sealed class SqlQueryCategory : IConfigCategory
{
    private readonly CurrencyTrackerService _currencyTrackerService;

    private KaleidoscopeDbService DbService => _currencyTrackerService.DbService;

    // SQL editor state
    private string _sqlQuery = "SELECT * FROM sqlite_master WHERE type='table' ORDER BY name;";
    private int _maxRows = 1000;

    // RawSqlClassifier.MayChangeData for _classifiedQuery, recomputed only when the text changes
    private string? _classifiedQuery;
    private bool _queryMayChangeData;

    // Query result state. Queries, table lists and schemas load on a background thread and are
    // swapped in by reference; the draw thread only reads them.
    private volatile KaleidoscopeDbService.RawQueryResult? _lastResult;
    private volatile bool _queryRunning;
    private DateTime _queryStartedUtc;
    private string? _selectedTable;
    private volatile List<string>? _tableNames;
    private volatile bool _tableNamesLoading;
    private volatile List<(string Name, string Type, bool NotNull, string? DefaultValue, bool IsPrimaryKey)>? _tableSchema;
    private volatile bool _schemaLoading;

    // Example queries for quick access
    private static readonly (string Name, string Query)[] ExampleQueries =
    {
        ("List all tables",            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;"),
        ("Recent history rows (100)",  "SELECT rh.item_id, rh.owner_id, rh.container, rh.timestamp, rh.quantity FROM resource_history rh ORDER BY rh.timestamp DESC LIMIT 100;"),
        ("Latest value per owner",     "SELECT item_id, owner_id, container, quantity FROM (SELECT item_id, owner_id, container, quantity, ROW_NUMBER() OVER (PARTITION BY item_id, owner_id, container ORDER BY timestamp DESC) AS rn FROM resource_history) WHERE rn = 1 ORDER BY item_id LIMIT 100;"),
        ("Database size info",         "SELECT page_count * page_size as size_bytes FROM pragma_page_count(), pragma_page_size();"),
        ("Character names",            "SELECT character_id, game_name, display_name FROM character_names ORDER BY game_name;"),
        ("Owner names",                "SELECT owner_id, owner_kind, name FROM owner_names ORDER BY owner_kind, name LIMIT 100;"),
        ("Resources (current)",        "SELECT owner_id, owner_kind, container, item_id, quantity FROM resources ORDER BY owner_id, container LIMIT 100;"),
        ("Item prices (top 50)",       "SELECT * FROM item_prices ORDER BY last_updated DESC LIMIT 50;"),
        ("Inventory value history (100)", "SELECT * FROM inventory_value_history ORDER BY timestamp DESC LIMIT 100;"),
        ("Sale records (100)",         "SELECT * FROM sale_records ORDER BY timestamp DESC LIMIT 100;"),
    };

    private static readonly Vector4 HeaderColor = new(1f, 0.8f, 0.2f, 1f);
    private static readonly Vector4 WarningColor = new(1f, 0.4f, 0.4f, 1f);
    private static readonly Vector4 SuccessColor = new(0.4f, 1f, 0.4f, 1f);
    private static readonly Vector4 InfoColor = new(0.6f, 0.8f, 1f, 1f);
    private static readonly Vector4 NullColor = new(0.5f, 0.5f, 0.5f, 1f);
    private static readonly Vector4 PkColor = new(1f, 0.9f, 0.4f, 1f);

    /// <summary>
    /// Tooltip descriptions for each database table, shown on hover in the table browser.
    /// </summary>
    private static readonly Dictionary<string, string> TableDescriptions = new()
    {
        ["resources"]              = "Current resource quantities. One row per (owner, container, item) triple — the live snapshot.",
        ["resource_history"]       = "Historical resource quantities. Append-only; one row per observed change event.",
        ["owner_names"]            = "Owner identity mapping. Stores names for players (owner_kind=0) and retainers (owner_kind=1).",
        ["character_names"]        = "Character identity mapping. Stores game name, display name, and time-series color per character ID.",
        ["item_prices"]            = "Current market prices. At most one row per (item, world) pair, updated via UPSERT from Universalis.",
        ["inventory_value_history"] = "Periodic inventory value snapshots. Stores total_value = gil_value + item_value per character per timestamp.",
        ["sale_records"]           = "Market sale records from Universalis. Self-capping ring: keeps the most recent 10 per (item, world, HQ).",
    };

    public SqlQueryCategory(CurrencyTrackerService currencyTrackerService)
    {
        _currencyTrackerService = currencyTrackerService;
    }

    public string Label => "SQL Query";

    public bool IsDeveloper => true;

    public void Draw()
    {
        ImGui.TextColored(HeaderColor, "Developer Tool - SQL Query Editor");
        ImGui.Separator();
        ImGui.Spacing();

        DrawWarning();
        ImGui.Spacing();

        // Two-column layout: left for table browser, right for query editor and results
        var availWidth = ImGui.GetContentRegionAvail().X;
        var tableBrowserWidth = 200f;

        ImGui.BeginChild("##table_browser", new Vector2(tableBrowserWidth, 0), true);
        DrawTableBrowser();
        ImGui.EndChild();

        ImGui.SameLine();

        ImGui.BeginChild("##query_area", new Vector2(availWidth - tableBrowserWidth - 10, 0), false);
        DrawQueryEditor();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawQueryResults();
        ImGui.EndChild();
    }

    private void DrawWarning()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, WarningColor);
        ImGui.TextWrapped("WARNING: Direct SQL access can corrupt your Kaleidoscope data. Use with caution. " +
                         "Modification queries (INSERT/UPDATE/DELETE) are irreversible.");
        ImGui.PopStyleColor();
    }

    private void DrawTableBrowser()
    {
        ImGui.TextUnformatted("Tables");
        ImGui.Separator();

        // Refresh button
        if (ImGui.Button("Refresh") && !_tableNamesLoading)
        {
            _tableNames = null;
            _selectedTable = null;
            _tableSchema = null;
        }

        ImGui.Spacing();

        // Load table names if needed
        var tableNames = _tableNames;
        if (tableNames == null)
        {
            if (!_tableNamesLoading)
            {
                var db = DbService;
                ConfigUiHelpers.RunBackground(
                    value => _tableNamesLoading = value,
                    () => db.GetTableNames(),
                    names => _tableNames = names,
                    ex =>
                    {
                        // Show an empty list instead of retrying every frame; Refresh tries again.
                        _tableNames = new List<string>();
                        LogService.Debug(LogCategory.Database, $"[SqlQuery] Loading table names failed: {ex.Message}");
                    });
            }
            ImGui.TextDisabled("Loading...");
            return;
        }

        // Table list
        foreach (var table in tableNames)
        {
            var isSelected = _selectedTable == table;
            if (ImGui.Selectable(table, isSelected) && !_schemaLoading)
            {
                _selectedTable = table;
                _tableSchema = null;
                var db = DbService;
                ConfigUiHelpers.RunBackground(
                    value => _schemaLoading = value,
                    () => db.GetTableSchema(table),
                    schema => { if (_selectedTable == table) _tableSchema = schema; },
                    ex => LogService.Debug(LogCategory.Database, $"[SqlQuery] Loading schema for {table} failed: {ex.Message}"));
            }

            // Hover tooltip with table description
            if (ImGui.IsItemHovered() && TableDescriptions.TryGetValue(table, out var description))
            {
                ImGui.SetTooltip(description);
            }

            // Right-click context menu
            if (ImGui.BeginPopupContextItem($"table_ctx_{table}"))
            {
                if (ImGui.MenuItem($"SELECT * FROM {table} LIMIT 100"))
                {
                    _sqlQuery = $"SELECT * FROM {table} LIMIT 100;";
                    ExecuteQuery();
                }
                if (ImGui.MenuItem($"SELECT COUNT(*) FROM {table}"))
                {
                    _sqlQuery = $"SELECT COUNT(*) as count FROM {table};";
                    ExecuteQuery();
                }
                ImGui.EndPopup();
            }
        }

        // Show schema for selected table
        var tableSchema = _tableSchema;
        if (_selectedTable != null && tableSchema == null && _schemaLoading)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("Loading schema...");
        }
        else if (_selectedTable != null && tableSchema != null)
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextColored(InfoColor, $"Schema: {_selectedTable}");
            ImGui.Spacing();

            foreach (var col in tableSchema)
            {
                var prefix = col.IsPrimaryKey ? "🔑 " : "   ";
                var nullStr = col.NotNull ? "" : "?";
                if (col.IsPrimaryKey)
                {
                    ImGui.TextColored(PkColor, $"{prefix}{col.Name}");
                }
                else
                {
                    ImGui.TextUnformatted($"{prefix}{col.Name}");
                }
                ImGui.SameLine();
                ImGui.TextColored(NullColor, $" ({col.Type}{nullStr})");
            }
        }
    }

    private void DrawQueryEditor()
    {
        ImGui.TextUnformatted("SQL Query");

        // Example queries dropdown
        ImGui.SameLine();
        if (ImGui.BeginCombo("##examples", "Examples...", ImGuiComboFlags.NoPreview))
        {
            foreach (var (name, query) in ExampleQueries)
            {
                if (ImGui.Selectable(name))
                {
                    _sqlQuery = query;
                }
            }
            ImGui.EndCombo();
        }

        ImGui.Spacing();

        // SQL input - multiline text box
        var inputHeight = 120f;
        ImGui.InputTextMultiline("##sql_input", ref _sqlQuery, 8192, new Vector2(-1, inputHeight));

        ImGui.Spacing();

        // Controls row
        ImGui.SetNextItemWidth(100);
        ImGui.InputInt("Max Rows", ref _maxRows);
        _maxRows = Math.Clamp(_maxRows, 1, 10000);

        ImGui.SameLine();

        // Queries that may delete or change data run only on Ctrl+Click; F5 runs read-only queries only.
        var mayChangeData = QueryMayChangeData();
        var queryRunning = _queryRunning;
        if (queryRunning)
            ImGui.BeginDisabled();
        var executeClicked = ImGui.Button(mayChangeData ? "Execute (Ctrl+Click)###execute" : "Execute (F5)###execute");
        if (queryRunning)
            ImGui.EndDisabled();
        if (mayChangeData)
        {
            ImGuiHelpers.CtrlClickTooltip("run this query",
                "It may delete or change data, which cannot be undone.\nF5 only runs queries that just read.");
        }
        var f5Pressed = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsKeyPressed(ImGuiKey.F5);
        if (mayChangeData ? ImGuiHelpers.IsCtrlClick(executeClicked) : (executeClicked || f5Pressed))
        {
            ExecuteQuery();
        }

        ImGui.SameLine();

        if (ImGui.Button("Clear Results") && !_queryRunning)
        {
            _lastResult = null;
        }

        ImGui.SameLine();

        if (ImGui.Button("Copy Query"))
        {
            ImGui.SetClipboardText(_sqlQuery);
        }

        // Show database path
        ImGui.SameLine();
        ImGui.TextColored(NullColor, $"DB: {DbService.DbPath ?? "N/A"}");
    }

    private bool QueryMayChangeData()
    {
        if (_classifiedQuery != _sqlQuery)
        {
            _classifiedQuery = _sqlQuery;
            _queryMayChangeData = RawSqlClassifier.MayChangeData(_sqlQuery);
        }
        return _queryMayChangeData;
    }

    /// <summary>Runs the query on a background thread so a slow query cannot freeze the game.</summary>
    private void ExecuteQuery()
    {
        if (_queryRunning)
            return;

        var db = DbService;
        var sql = _sqlQuery;
        var maxRows = _maxRows;
        _queryStartedUtc = DateTime.UtcNow;
        ConfigUiHelpers.RunBackground(
            value => _queryRunning = value,
            () => db.ExecuteRawQuery(sql, maxRows),
            result => _lastResult = result,
            ex => _lastResult = new KaleidoscopeDbService.RawQueryResult { Success = false, ErrorMessage = ex.Message });
    }

    private void DrawQueryResults()
    {
        ImGui.TextUnformatted("Results");

        if (_queryRunning)
        {
            ImGui.SameLine();
            ImGui.TextColored(InfoColor, $"Running query... ({(DateTime.UtcNow - _queryStartedUtc).TotalSeconds:F0}s)");
        }

        var result = _lastResult;
        if (result == null)
        {
            ImGui.TextColored(NullColor, "No query executed yet.");
            return;
        }

        // Status line
        if (result.Success)
        {
            if (result.IsSelectQuery)
            {
                ImGui.TextColored(SuccessColor, $"✓ {result.Rows.Count} rows returned in {result.ExecutionTimeMs:F2}ms");
            }
            else
            {
                ImGui.TextColored(SuccessColor, $"✓ {result.RowsAffected} rows affected in {result.ExecutionTimeMs:F2}ms");
            }
        }
        else
        {
            ImGui.TextColored(WarningColor, $"✗ Error: {result.ErrorMessage}");
            return;
        }

        // Copy results button
        if (result.IsSelectQuery && result.Rows.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button("Copy as TSV"))
            {
                CopyResultsAsTsv(result);
            }
        }

        ImGui.Spacing();

        // Results table
        if (result.IsSelectQuery && result.Columns.Count > 0)
        {
            DrawResultsTable(result);
        }
    }

    private void DrawResultsTable(KaleidoscopeDbService.RawQueryResult result)
    {
        if (result.Columns.Count == 0) return;

        var tableFlags = ImGuiTableFlags.Borders |
                        ImGuiTableFlags.RowBg |
                        ImGuiTableFlags.Resizable |
                        ImGuiTableFlags.ScrollX |
                        ImGuiTableFlags.ScrollY |
                        ImGuiTableFlags.Hideable;

        // Calculate available height for the table
        var availHeight = ImGui.GetContentRegionAvail().Y;

        if (ImGui.BeginTable("##results_table", result.Columns.Count, tableFlags, new Vector2(0, availHeight)))
        {
            // Setup columns
            foreach (var col in result.Columns)
            {
                ImGui.TableSetupColumn(col, ImGuiTableColumnFlags.None);
            }
            ImGui.TableSetupScrollFreeze(0, 1); // Freeze header row
            ImGui.TableHeadersRow();

            // Draw only the rows in view (a query can return up to 10,000 rows)
            unsafe
            {
                var clipper = ImGui.ImGuiListClipper();
                clipper.Begin(result.Rows.Count, -1f);
                while (clipper.Step())
                {
                    for (var rowIdx = clipper.DisplayStart; rowIdx < clipper.DisplayEnd; rowIdx++)
                    {
                        if (rowIdx >= 0 && rowIdx < result.Rows.Count)
                            DrawResultRow(result.Rows[rowIdx]);
                    }
                }
                clipper.End();
                clipper.Destroy();
            }

            ImGui.EndTable();
        }
    }

    private static void DrawResultRow(List<string?> row)
    {
        ImGui.TableNextRow();
        for (int i = 0; i < row.Count; i++)
        {
            ImGui.TableNextColumn();
            var value = row[i];
            if (value == null)
            {
                ImGui.TextColored(NullColor, "NULL");
            }
            else
            {
                // Truncate long values for display
                var displayValue = value.Length > 100 ? value[..100] + "..." : value;
                ImGui.TextUnformatted(displayValue);

                // Show full value in tooltip if truncated
                if (value.Length > 100 && ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(value);
                }
            }
        }
    }

    private static void CopyResultsAsTsv(KaleidoscopeDbService.RawQueryResult result)
    {
        if (result.Columns.Count == 0) return;

        var sb = new StringBuilder();

        // Header row
        sb.AppendLine(string.Join("\t", result.Columns));

        // Data rows
        foreach (var row in result.Rows)
        {
            var values = row.Select(v => v ?? "NULL");
            sb.AppendLine(string.Join("\t", values));
        }

        ImGui.SetClipboardText(sb.ToString());
    }
}
