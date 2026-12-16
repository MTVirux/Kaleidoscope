using Dalamud.Bindings.ImGui;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Kaleidoscope.Models;
using Kaleidoscope.Services;
using Kaleidoscope.Services.Resources;

namespace Kaleidoscope.Gui.ConfigWindow.ConfigCategories;

/// <summary>
/// Data management category in the config window.
/// Provides data export, cleanup, and maintenance options.
/// </summary>
public sealed class DataCategory : IConfigCategory
{
    public string Label => "Data";
    public bool IsDeveloper => true;

    private readonly CurrencyTrackerService _currencyTrackerService;
    private readonly ConfigurationService _configService;
    private readonly ResourceStore _resourceStore;

    // Export, clear and sanitize run on a background thread; one at a time, with a status line.
    private volatile bool _operationRunning;
    private volatile string? _operationStatus;
    private DateTime _operationStartedUtc;

    public DataCategory(
        CurrencyTrackerService currencyTrackerService,
        ConfigurationService configService,
        ResourceStore resourceStore)
    {
        _currencyTrackerService = currencyTrackerService;
        _configService = configService;
        _resourceStore = resourceStore;
    }

    public void Draw()
    {
        DrawDatabaseSettings();
        
        ImGui.Spacing();
        ImGui.TextUnformatted("Data Management");
        ImGui.Separator();
        var hasDb = _currencyTrackerService.HasDb;
        var running = _operationRunning;
        if (running)
            ImGui.BeginDisabled();

        if (ImGui.Button("Export Gil CSV") && hasDb)
        {
            RunOperation("Exporting Gil CSV...", () =>
            {
                var fileName = _currencyTrackerService.ExportCsv(TrackedDataType.Gil);
                return string.IsNullOrEmpty(fileName) ? "Export produced no file." : $"Exported to {fileName}";
            }, "Failed to export CSV");
        }

        if (hasDb)
        {
            if (ImGui.Button("Clear DB"))
            {
                ImGui.OpenPopup("config_clear_db_confirm");
            }
            ImGui.SameLine();
            if (ImGui.Button("Sanitize DB Data"))
            {
                ImGui.OpenPopup("config_sanitize_db_confirm");
            }
        }

        if (running)
            ImGui.EndDisabled();

        // Status of the running or last operation
        var status = _operationStatus;
        if (status != null)
        {
            ImGui.TextDisabled(running
                ? $"{status} ({(DateTime.UtcNow - _operationStartedUtc).TotalSeconds:F0}s)"
                : status);
        }

        ConfigUiHelpers.ConfirmPopup("config_clear_db_confirm", "This will permanently delete ALL data from the database (simulating a fresh install). Proceed?", () =>
            RunOperation("Clearing all data...", () =>
            {
                _currencyTrackerService.ClearAllData();
                _resourceStore.Clear();
                LogService.Info(LogCategory.UI, "Cleared all Kaleidoscope data");
                return "Cleared all data.";
            }, "Failed to clear data"));

        ConfigUiHelpers.ConfirmPopup("config_sanitize_db_confirm", "This will remove data for characters that do not have a stored name association. Proceed?", () =>
            RunOperation("Removing unassociated characters...", () =>
            {
                var count = _currencyTrackerService.CleanUnassociatedCharacters();
                LogService.Info(LogCategory.UI, $"Cleaned {count} unassociated character records");
                return $"Cleaned {count} unassociated character records.";
            }, "Failed to sanitize data"));

    }

    /// <summary>
    /// Runs a database operation on a background thread so it cannot freeze the game, showing
    /// <paramref name="progress"/> while it runs and the returned text when it finishes.
    /// </summary>
    private void RunOperation(string progress, Func<string> work, string errorText)
    {
        if (_operationRunning)
            return;

        _operationStatus = progress;
        _operationStartedUtc = DateTime.UtcNow;
        ConfigUiHelpers.RunBackground(
            value => _operationRunning = value,
            work,
            result => _operationStatus = result,
            ex =>
            {
                _operationStatus = $"{errorText}: {ex.Message}";
                LogService.Error(LogCategory.UI, errorText, ex);
            });
    }

    private void DrawDatabaseSettings()
    {
        ImGui.TextUnformatted("Database Settings");
        ImGui.Separator();
        
        // Show count of items with historical tracking enabled
        var config = _configService.Config;
        var itemsWithTracking = config.ItemsWithHistoricalTracking.Count;
        if (itemsWithTracking > 0)
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.5f, 1f, 0.5f, 1f), 
                $"{itemsWithTracking} item(s) have historical tracking enabled.");
        }
        else
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f), 
                "No items have historical tracking enabled.");
        }
        ImGui.TextDisabled("Enable historical tracking per-item in the Data Tool settings or Items category.");
        
        ImGui.Spacing();
        
        // Reference to Storage category for cache/size settings
        var cacheMb = _configService.Config.DatabaseCacheSizeMb;
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f),
            "Database and cache size settings have been moved to the Storage category.");
        ImGui.TextDisabled($"Current cache: {cacheMb * 2} MB total (2 connections × {cacheMb} MB)");
    }
}
