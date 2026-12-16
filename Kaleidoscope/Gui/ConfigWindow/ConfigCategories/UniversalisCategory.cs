using Dalamud.Bindings.ImGui;
using Kaleidoscope.Gui.Common;
using Kaleidoscope.Gui.Widgets;
using Kaleidoscope.Models.Universalis;
using Kaleidoscope.Services;
using Kaleidoscope.Gui.Widgets.Tree;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Kaleidoscope.Services.Universalis;

namespace Kaleidoscope.Gui.ConfigWindow.ConfigCategories;

/// <summary>
/// Universalis Integration settings category in the config window.
/// </summary>
public sealed class UniversalisCategory : IConfigCategory
{
    private readonly ConfigurationService _configService;
    private readonly PriceTrackingService? _priceTrackingService;
    private readonly UniversalisWebSocketService? _webSocketService;

    public string Label => "Universalis";
    public bool IsDeveloper => false;

    private Configuration Config => _configService.Config;

    private static readonly string[] ScopeNames = { "World", "Data Center", "Region" };

    // World selection widget for price tracking scope
    private WorldSelectionWidget? _worldSelectionWidget;
    private bool _worldSelectionWidgetInitialized = false;

    // Price match tree widget for inventory value calculation
    private PriceMatchTreeWidget? _priceMatchTreeWidget;

    // Common region names for the dropdown (for override settings)
    private static readonly string[] RegionNames = 
    {
        "",
        "Japan",
        "North-America",
        "Europe",
        "Oceania"
    };

    private bool _resetConfirmPending = false;

    public UniversalisCategory(
        ConfigurationService configService, 
        PriceTrackingService? priceTrackingService = null,
        UniversalisWebSocketService? webSocketService = null)
    {
        _configService = configService;
        _priceTrackingService = priceTrackingService;
        _webSocketService = webSocketService;
    }

    public void Draw()
    {
        ImGui.TextUnformatted("Universalis Integration");
        ImGui.Separator();
        ImGui.Spacing();

        // WebSocket Status at the top
        DrawWebSocketStatus();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Query Settings in collapsible header
        TreeHelpers.DrawCollapsingSectionWithContent("Query Settings", true, DrawQuerySettings);

        // Override Settings in collapsible header
        TreeHelpers.DrawCollapsingSectionWithContent("Override Settings", false, DrawOverrideSettings);

        // Price Tracking Section in collapsible header
        TreeHelpers.DrawCollapsingSectionWithContent("Price Tracking (WebSocket)", true, DrawPriceTrackingSection);

        // Data Management in collapsible header
        TreeHelpers.DrawCollapsingSectionWithContent("Data Management", false, DrawDataManagement);
    }

    private void DrawWebSocketStatus()
    {
        ImGui.TextUnformatted("WebSocket Status:");
        ImGui.SameLine();

        if (_webSocketService != null && _webSocketService.IsConnected)
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.3f, 0.9f, 0.3f, 1f), "Connected");
        }
        else if (_priceTrackingService != null && Config.PriceTracking.Enabled)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.3f, 1f), "Connecting...");
        }
        else
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f), "Disconnected");
        }

        if (_priceTrackingService != null && _priceTrackingService.IsInitialized)
        {
            var worldData = _priceTrackingService.WorldData;
            if (worldData != null)
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"({worldData.Worlds?.Count ?? 0} worlds, {worldData.DataCenters?.Count ?? 0} DCs)");
            }
            
            var marketable = _priceTrackingService.MarketableItems;
            if (marketable != null)
            {
                ImGui.TextDisabled($"{marketable.Count} marketable items loaded");
            }
        }
    }

    private void DrawQuerySettings()
    {
        ImGui.TextWrapped("Configure how market data is fetched from Universalis. " +
            "A wider scope (Region > Data Center > World) will show more listings but may include items from other worlds.");
        ImGui.Spacing();

        // Scope selector
        var scopeIndex = (int)Config.UniversalisQueryScope;
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("Query Scope##UniversalisScope", ref scopeIndex, ScopeNames, ScopeNames.Length))
        {
            Config.UniversalisQueryScope = (UniversalisScope)scopeIndex;
            _configService.Save();
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("World: Only your current world\nData Center: All worlds in your DC\nRegion: All worlds in your region");

        ImGui.Spacing();

        // Display current effective scope
        ImGui.TextUnformatted("Effective Query Target:");
        ImGui.SameLine();
        var effectiveTarget = GetEffectiveTarget();
        ImGui.TextColored(new System.Numerics.Vector4(0.5f, 0.8f, 1.0f, 1.0f), effectiveTarget);
    }

    private void DrawOverrideSettings()
    {
        ImGui.TextWrapped("Leave empty to use your current character's location. " +
            "Use these to query a specific world/DC/region regardless of where you are.");
        ImGui.Spacing();

        var worldData = _priceTrackingService?.WorldData;

        // World override - use dropdown if world data available
        if (worldData != null && worldData.Worlds.Count > 0)
        {
            // Convert world name to ID for the selector
            var currentWorldId = worldData.GetWorldId(Config.UniversalisWorldOverride) ?? 0;
            if (WorldSelectionWidget.DrawSingleWorldSelector(worldData, "World Override##UniversalisWorld", ref currentWorldId, 200f, true))
            {
                Config.UniversalisWorldOverride = currentWorldId == 0 ? "" : worldData.GetWorldName(currentWorldId) ?? "";
                _configService.Save();
            }
        }
        else
        {
            // Fallback to text input if data not loaded
            var worldOverride = Config.UniversalisWorldOverride;
            ImGui.SetNextItemWidth(200);
            if (ImGui.InputText("World Override##UniversalisWorld", ref worldOverride, 64))
            {
                Config.UniversalisWorldOverride = worldOverride.Trim();
                _configService.Save();
            }
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("e.g., Gilgamesh, Cactuar, Tonberry");

        // Data Center override - use dropdown if world data available
        if (worldData != null && worldData.DataCenters.Count > 0)
        {
            var dcOverride = Config.UniversalisDataCenterOverride;
            if (WorldSelectionWidget.DrawSingleDataCenterSelector(worldData, "Data Center Override##UniversalisDC", ref dcOverride, 200f, true))
            {
                Config.UniversalisDataCenterOverride = dcOverride;
                _configService.Save();
            }
        }
        else
        {
            // Fallback to text input if data not loaded
            var dcOverride = Config.UniversalisDataCenterOverride;
            ImGui.SetNextItemWidth(200);
            if (ImGui.InputText("Data Center Override##UniversalisDC", ref dcOverride, 64))
            {
                Config.UniversalisDataCenterOverride = dcOverride.Trim();
                _configService.Save();
            }
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("e.g., Aether, Crystal, Primal, Chaos, Light, Elemental, Gaia, Mana, Meteor, Dynamis, Materia");

        // Region override (combo for convenience)
        ImGui.SetNextItemWidth(200);
        var regionOverride = Config.UniversalisRegionOverride;
        var regionIndex = Array.IndexOf(RegionNames, regionOverride);
        if (regionIndex < 0) regionIndex = 0;
        if (ImGui.Combo("Region Override##UniversalisRegion", ref regionIndex, RegionNames, RegionNames.Length))
        {
            Config.UniversalisRegionOverride = RegionNames[regionIndex];
            _configService.Save();
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Select a region or leave empty to use your character's region");
    }

    private void DrawPriceTrackingSection()
    {
        var settings = Config.PriceTracking;

        ImGui.TextWrapped("Enable real-time price tracking via Universalis WebSocket. " +
            "This allows tracking item prices over time and calculating inventory value.");
        ImGui.Spacing();

        // Enable toggle
        ConfigUiHelpers.ConfigCheckbox("Enable Price Tracking##PriceTrackingEnabled", () => settings.Enabled, v =>
        {
            settings.Enabled = v;
            _configService.Save();

            // Start/stop the service if available
            if (_priceTrackingService != null)
            {
                _ = _priceTrackingService.SetEnabledAsync(v);
            }
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("When enabled, connects to Universalis WebSocket for real-time price updates.");

        if (!settings.Enabled)
        {
            ImGui.TextDisabled("Price tracking is disabled.");
            return;
        }

        ImGui.Spacing();

        // Data Retention - reference to Storage category
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f), 
            "Price data retention settings have been moved to the Storage category.");
        ImGui.TextDisabled("Value history: every value for 7 days, hourly to 90 days, daily after that.");

        ImGui.Spacing();

        // Sub-sections as collapsible groups
        TreeHelpers.DrawCollapsingSectionWithContent("Connection & Channels", true, () => DrawConnectionAndChannels(settings));
        TreeHelpers.DrawCollapsingSectionWithContent("Tracking Scope", true, () => DrawTrackingScope(settings));
        TreeHelpers.DrawCollapsingSectionWithContent("Sale Filtering", false, () => DrawSaleFiltering(settings));
        TreeHelpers.DrawCollapsingSectionWithContent("Inventory Value", true, () => DrawInventoryValue(settings));
    }

    private void DrawConnectionAndChannels(PriceTrackingSettings settings)
    {
        ImGui.TextWrapped("Select which WebSocket events to subscribe to. Disabling channels reduces network traffic but limits available data.");
        ImGui.Spacing();

        ConfigUiHelpers.ConfigCheckbox("Listings Added##SubscribeListingsAdd", () => settings.SubscribeListingsAdd, v =>
        {
            settings.SubscribeListingsAdd = v;
            _configService.Save();
            if (_priceTrackingService != null && settings.Enabled)
            {
                _ = _priceTrackingService.ReconnectWebSocketAsync();
            }
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Receive notifications when new listings are added to the market board.");

        ConfigUiHelpers.ConfigCheckbox("Listings Removed##SubscribeListingsRemove", () => settings.SubscribeListingsRemove, v =>
        {
            settings.SubscribeListingsRemove = v;
            _configService.Save();
            if (_priceTrackingService != null && settings.Enabled)
            {
                _ = _priceTrackingService.ReconnectWebSocketAsync();
            }
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Receive notifications when listings are removed from the market board.");

        ConfigUiHelpers.ConfigCheckbox("Sales##SubscribeSalesAdd", () => settings.SubscribeSalesAdd, v =>
        {
            settings.SubscribeSalesAdd = v;
            _configService.Save();
            if (_priceTrackingService != null && settings.Enabled)
            {
                _ = _priceTrackingService.ReconnectWebSocketAsync();
            }
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Receive notifications when items are sold on the market board.");

        if (!settings.SubscribeListingsAdd && !settings.SubscribeListingsRemove && !settings.SubscribeSalesAdd)
        {
            ImGui.Spacing();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.3f, 1f), "Warning: No channels selected - no real-time data will be received!");
        }
    }

    private void DrawTrackingScope(PriceTrackingSettings settings)
    {
        ImGui.TextWrapped("Choose which worlds, data centers, or regions to track prices for.");
        ImGui.Spacing();

        DrawWorldSelectionWidget(settings);
    }

    private void DrawSaleFiltering(PriceTrackingSettings settings)
    {
        ImGui.TextWrapped("Filter out outlier sales to prevent price manipulation from affecting inventory value calculations.");
        ImGui.Spacing();

        ConfigUiHelpers.ConfigCheckbox("Filter outlier sales##FilterSalesByListing", () => settings.FilterSalesByListingPrice, v =>
        {
            settings.FilterSalesByListingPrice = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Ignore sales that deviate significantly from the reference price.\n" +
            "Reference = avg(average of lowest 5 listings, average of last 5 sales) for that world.\n" +
            "This prevents price manipulation and outliers from affecting inventory value calculations.");

        if (!settings.FilterSalesByListingPrice)
            return;

        ImGui.Spacing();

        // Thresholds
        var threshold = settings.SaleDiscrepancyThreshold;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Discrepancy threshold %##SaleDiscrepancy", ref threshold))
        {
            if (threshold < 0) threshold = 0;
            settings.SaleDiscrepancyThreshold = threshold;
            _configService.Save();
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker($"Sales priced more than {threshold}% above or below the reference price will be ignored.\n" +
            $"Reference = avg(median of lowest 5 listings, median of last 5 sales) for that world.\n" +
            $"At {threshold}%: a sale must be between {100 - threshold}% and {100 + threshold}% of the reference price.");

        var minPrice = settings.SaleFilterMinimumPrice;
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Minimum price for filter##SaleMinPrice", ref minPrice))
        {
            if (minPrice < 0) minPrice = 0;
            settings.SaleFilterMinimumPrice = minPrice;
            _configService.Save();
        }
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker($"Sales with a unit price below {minPrice:N0} gil will skip the discrepancy filter.\n" +
            "Low-value items often have high price variance, so filtering them can cause missed data.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Advanced Outlier Detection
        ImGui.TextUnformatted("Advanced Outlier Detection");
        ImGui.Spacing();

        ConfigUiHelpers.ConfigCheckbox("Use median for reference##UseMedian", () => settings.UseMedianForReference, v =>
        {
            settings.UseMedianForReference = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Use median instead of average for reference price calculation.\n" +
            "Median is more robust against outliers within the reference data itself.\n" +
            "Recommended: ON");

        ConfigUiHelpers.ConfigCheckbox("Adjust threshold for bulk sales##AdjustBulk", () => settings.AdjustForBulkSales, v =>
        {
            settings.AdjustForBulkSales = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Allow more price variance for large stack sales.\n" +
            "Bulk purchases often have lower per-unit prices (bulk discounts).\n" +
            "Recommended: ON");

        if (settings.AdjustForBulkSales)
        {
            var bulkLeniency = (float)settings.BulkSaleMaxLeniency;
            ImGui.SetNextItemWidth(100);
            if (ImGui.SliderFloat("Max bulk leniency##BulkLeniency", ref bulkLeniency, 1.0f, 2.0f, "%.1fx"))
            {
                settings.BulkSaleMaxLeniency = bulkLeniency;
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
                _configService.Save();
            ImGui.SameLine();
            ImGuiHelpers.HelpMarker($"Maximum leniency multiplier for bulk sales.\n" +
                $"At {bulkLeniency:F1}x: a 100-stack sale can deviate {(int)(threshold * bulkLeniency)}% instead of {threshold}%.");
        }

        ConfigUiHelpers.ConfigCheckbox("Use standard deviation filter##UseStdDev", () => settings.UseStdDevFilter, v =>
        {
            settings.UseStdDevFilter = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Use statistical standard deviation instead of fixed percentage.\n" +
            "More accurate but requires at least 2 recent sales for reference.\n" +
            "Falls back to percentage threshold if insufficient data.");

        if (settings.UseStdDevFilter)
        {
            var stdDevThreshold = (float)settings.StdDevThreshold;
            ImGui.SetNextItemWidth(100);
            if (ImGui.SliderFloat("Std dev threshold##StdDevThreshold", ref stdDevThreshold, 1.0f, 4.0f, "%.1f σ"))
            {
                settings.StdDevThreshold = stdDevThreshold;
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
                _configService.Save();
            ImGui.SameLine();
            ImGuiHelpers.HelpMarker($"Number of standard deviations from mean to consider a price an outlier.\n" +
                "2.0σ = ~95% of normal prices accepted\n" +
                "3.0σ = ~99.7% of normal prices accepted");
        }
    }

    private void DrawInventoryValue(PriceTrackingSettings settings)
    {
        // Auto-fetch
        ConfigUiHelpers.ConfigCheckbox("Auto-fetch inventory prices on startup##AutoFetch", () => settings.AutoFetchInventoryPrices, v =>
        {
            settings.AutoFetchInventoryPrices = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Automatically fetch prices from API for items in your inventory when the plugin starts.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Sale value window
        var windowDays = settings.SaleValueWindowDays;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Sale value window##SaleValueWindow", ref windowDays, 1, 30, "%d days"))
        {
            settings.SaleValueWindowDays = Math.Clamp(windowDays, 1, 30);
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            _configService.Save();
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Item value blends a recency-weighted, quantity-weighted median of sales in this window (HQ and NQ combined)\n" +
            "with the median of the cheapest 5 current listings.\n" +
            "The more and fresher the sales, the more they count.\n" +
            "The value is never above that listing median, and uses sales or listings alone when only one exists.\n" +
            "Sales older than the window are pruned, keeping the newest 5 per item and world.");

        var halfLifeDays = (float)settings.SaleHalfLifeDays;
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat("Sale half-life##SaleHalfLife", ref halfLifeDays, 0.5f, 14f, "%.1f days"))
        {
            settings.SaleHalfLifeDays = Math.Round(Math.Clamp(halfLifeDays, 0.5f, 14f), 1);
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            _configService.Save();
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("How quickly older sales lose weight in the item value.\n" +
            "A sale this many days old counts half as much as a new one.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Recalculation interval
        ImGui.TextUnformatted("Recalculation Interval");
        ImGui.Spacing();
        ImGui.TextWrapped("Controls how frequently inventory values are recalculated when new price data arrives via WebSocket. " +
            "Lower intervals provide more responsive updates but increase CPU and database load.");
        ImGui.Spacing();

        ConfigUiHelpers.ConfigCheckbox("Recalculate on every price update##RecalcEveryUpdate", () => settings.ValueRecalcOnEveryUpdate, v =>
        {
            settings.ValueRecalcOnEveryUpdate = v;
            _configService.Save();
        });
        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Recalculate inventory values immediately on every price update without any throttling.\n" +
            "Most responsive but may impact performance on busy servers with frequent price updates.");

        if (!settings.ValueRecalcOnEveryUpdate)
        {
            var intervalMs = settings.ValueRecalcIntervalMs;
            ImGui.SetNextItemWidth(200);
            if (ImGui.SliderInt("Recalc interval (ms)##RecalcInterval", ref intervalMs, 50, 60000, "%d ms"))
            {
                settings.ValueRecalcIntervalMs = Math.Max(50, intervalMs);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
                _configService.Save();
            ImGui.SameLine();
            ImGuiHelpers.HelpMarker("Minimum time between event-driven inventory value recalculations.\n" +
                "Default: 30000ms (30 seconds). Minimum: 50ms.\n" +
                "Lower values = more responsive, higher CPU/DB usage.");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // Price Match
        ImGui.TextUnformatted("Price Matching");
        ImGui.Spacing();
        ImGui.TextWrapped("Configure which worlds' sales data to use when calculating inventory values for each character. " +
            "Each world/DC/region can have its own setting, with children inheriting from their parent unless overridden.");
        ImGui.Spacing();

        DrawValueScopeWidget();
    }

    private void DrawWorldSelectionWidget(PriceTrackingSettings settings)
    {
        // Initialize or update the widget if world data is available
        var worldData = _priceTrackingService?.WorldData;
        
        if (worldData == null || worldData.DataCenters.Count == 0)
        {
            ImGui.TextDisabled("World data not yet loaded...");
            return;
        }

        if (_worldSelectionWidget == null)
        {
            _worldSelectionWidget = new WorldSelectionWidget(worldData, "PriceTrackingScope");
            _worldSelectionWidget.Width = UiScale.Px(300f);
        }

        // Initialize widget from settings on first draw
        if (!_worldSelectionWidgetInitialized)
        {
            _worldSelectionWidget.InitializeFrom(
                settings.SelectedRegions,
                settings.SelectedDataCenters,
                settings.SelectedWorldIds);

            _worldSelectionWidget.Mode = settings.ScopeMode switch
            {
                PriceTrackingScopeMode.ByRegion => WorldSelectionMode.Regions,
                PriceTrackingScopeMode.ByDataCenter => WorldSelectionMode.DataCenters,
                PriceTrackingScopeMode.ByWorld => WorldSelectionMode.Worlds,
                _ => WorldSelectionMode.Worlds
            };

            _worldSelectionWidgetInitialized = true;
        }

        if (_worldSelectionWidget.Draw("Track Markets##WorldSelection"))
        {
            // Sync widget selections back to settings
            settings.SelectedRegions.Clear();
            foreach (var r in _worldSelectionWidget.SelectedRegions)
                settings.SelectedRegions.Add(r);

            settings.SelectedDataCenters.Clear();
            foreach (var dc in _worldSelectionWidget.SelectedDataCenters)
                settings.SelectedDataCenters.Add(dc);

            settings.SelectedWorldIds.Clear();
            foreach (var w in _worldSelectionWidget.SelectedWorldIds)
                settings.SelectedWorldIds.Add(w);

            settings.ScopeMode = _worldSelectionWidget.Mode switch
            {
                WorldSelectionMode.Regions => PriceTrackingScopeMode.ByRegion,
                WorldSelectionMode.DataCenters => PriceTrackingScopeMode.ByDataCenter,
                WorldSelectionMode.Worlds => PriceTrackingScopeMode.ByWorld,
                _ => PriceTrackingScopeMode.ByWorld
            };

            _configService.Save();
        }

        var hasSelection = _worldSelectionWidget.Mode switch
        {
            WorldSelectionMode.Regions => _worldSelectionWidget.SelectedRegions.Count > 0,
            WorldSelectionMode.DataCenters => _worldSelectionWidget.SelectedDataCenters.Count > 0,
            WorldSelectionMode.Worlds => _worldSelectionWidget.SelectedWorldIds.Count > 0,
            _ => false
        };

        if (!hasSelection && settings.ScopeMode != PriceTrackingScopeMode.All)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.3f, 1f), "No selection - no data will be tracked!");
        }

        ImGui.SameLine();
        ImGuiHelpers.HelpMarker("Select which worlds, data centers, or regions to track prices for.\n" +
            "Use the mode selector inside the dropdown to switch between selection types.");
    }

    private void DrawValueScopeWidget()
    {
        var worldData = _priceTrackingService?.WorldData;

        if (worldData == null || worldData.DataCenters.Count == 0)
        {
            ImGui.TextDisabled("World data not yet loaded...");
            return;
        }

        var valueSettings = _configService.Config.InventoryValue;

        if (_priceMatchTreeWidget == null)
        {
            _priceMatchTreeWidget = new PriceMatchTreeWidget(worldData, "ValuePriceMatch");
            _priceMatchTreeWidget.Settings = valueSettings;
            _priceMatchTreeWidget.OnSettingsChanged += () => _configService.Save();
        }

        // Ensure settings reference is up to date
        _priceMatchTreeWidget.Settings = valueSettings;

        _priceMatchTreeWidget.Draw();
    }

    private void DrawDataManagement()
    {
        ImGui.TextWrapped("Manage cached Universalis data. This includes item prices, price history, and inventory value snapshots.");
        ImGui.Spacing();

        // Reset button with confirmation
        if (!_resetConfirmPending)
        {
            if (ImGui.Button("Reset Universalis Data##ResetButton"))
            {
                _resetConfirmPending = true;
            }
            ImGui.SameLine();
            ImGuiHelpers.HelpMarker("Clears all cached price data, price history, and inventory value history. This cannot be undone.");
        }
        else
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.8f, 0.3f, 1f), "Are you sure? This cannot be undone!");
            
            if (ImGui.Button("Yes, Reset All Data##ConfirmReset"))
            {
                if (_priceTrackingService != null)
                {
                    var result = _priceTrackingService.ResetAllData();
                    if (result)
                    {
                        ImGui.TextColored(new System.Numerics.Vector4(0.3f, 0.9f, 0.3f, 1f), "Data reset successfully!");
                    }
                }
                _resetConfirmPending = false;
            }
            
            ImGui.SameLine();
            
            if (ImGui.Button("Cancel##CancelReset"))
            {
                _resetConfirmPending = false;
            }
        }
    }

    private string GetEffectiveTarget()
    {
        return Config.UniversalisQueryScope switch
        {
            UniversalisScope.World => string.IsNullOrEmpty(Config.UniversalisWorldOverride)
                ? "(Current character's world)"
                : Config.UniversalisWorldOverride,
            UniversalisScope.DataCenter => string.IsNullOrEmpty(Config.UniversalisDataCenterOverride)
                ? "(Current character's data center)"
                : Config.UniversalisDataCenterOverride,
            UniversalisScope.Region => string.IsNullOrEmpty(Config.UniversalisRegionOverride)
                ? "(Current character's region)"
                : Config.UniversalisRegionOverride,
            _ => "(Unknown)"
        };
    }
}
