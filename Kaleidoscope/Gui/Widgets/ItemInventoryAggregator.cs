using Kaleidoscope.Services.Characters;
using Kaleidoscope.Services.Inventory;
using Kaleidoscope.Services.Universalis;

namespace Kaleidoscope.Gui.Widgets;

/// <summary>
/// Aggregation of cached inventories into per-character/retainer rows for an item.
/// Rendering-free: consumed by <see cref="ItemDetailsPopup"/>'s inventory tab. Fetches the
/// inventories, price and character names, then hands off to <see cref="ItemInventoryRowBuilder"/>.
/// </summary>
public static class ItemInventoryAggregator
{
    /// <summary>
    /// Builds the per-character/retainer distribution rows and totals for an item.
    /// </summary>
    public static ItemInventoryAggregation Aggregate(
        uint itemId,
        InventoryCacheService inventoryCacheService,
        SalePriceCacheService? salePriceCacheService,
        CharacterDataService? characterDataService)
    {
        // Get all inventories across all characters
        var allInventories = inventoryCacheService.GetAllInventories();

        // Get the current global item value for this item using cache
        long unitPrice = 0;
        if (salePriceCacheService != null)
        {
            var itemValues = salePriceCacheService.GetItemValues(new[] { (int)itemId });
            if (itemValues.TryGetValue((int)itemId, out var value))
            {
                unitPrice = value;
            }
        }

        Func<ulong, (string Name, string? World)?>? lookup = null;
        if (characterDataService != null)
        {
            lookup = characterId => characterDataService.GetCharacter(characterId) is { } info
                ? (info.Name, info.WorldName)
                : null;
        }

        return ItemInventoryRowBuilder.Build(itemId, allInventories, unitPrice, lookup);
    }
}
