using Kaleidoscope.Models.Inventory;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Gui.Widgets;

/// <summary>
/// What an inventory row stands for: the character's own bags, or one of the storages listed
/// under it.
/// </summary>
public enum ItemInventoryRowKind
{
    Character,
    Retainer,
    GlamourDresser,
    Armoire,
    FreeCompanyChest,
}

/// <summary>
/// Data for a single inventory row showing item distribution per character/retainer.
/// </summary>
public sealed class ItemInventoryRow
{
    public ulong CharacterId { get; set; }
    public string CharacterName { get; set; } = string.Empty;
    public string? WorldName { get; set; }
    public ItemInventoryRowKind Kind { get; set; } = ItemInventoryRowKind.Character;
    public bool IsRetainer => Kind == ItemInventoryRowKind.Retainer;
    public ulong RetainerId { get; set; }
    public string? RetainerName { get; set; }
    /// <summary>Free Company name for <see cref="ItemInventoryRowKind.FreeCompanyChest"/> rows.</summary>
    public string? FreeCompanyName { get; set; }
    public int Quantity { get; set; }
    public long UnitPrice { get; set; }
    public long TotalValue { get; set; }

    /// <summary>Label for rows listed under a character (retainers and storages).</summary>
    public string SubRowLabel => Kind switch
    {
        ItemInventoryRowKind.Retainer         => RetainerName ?? "Unknown Retainer",
        ItemInventoryRowKind.GlamourDresser   => "Glamour Dresser",
        ItemInventoryRowKind.Armoire          => "Armoire",
        ItemInventoryRowKind.FreeCompanyChest => string.IsNullOrEmpty(FreeCompanyName) ? "Free Company Chest" : $"Free Company Chest ({FreeCompanyName})",
        _                                     => CharacterName,
    };
}

/// <summary>
/// Aggregated inventory distribution for a single item across all characters and retainers.
/// </summary>
public sealed class ItemInventoryAggregation
{
    public List<ItemInventoryRow> Rows { get; init; } = new();
    public long UnitPrice { get; init; }
    public int TotalQuantity { get; init; }
    /// <summary>Part of <see cref="TotalQuantity"/> sitting in the Glamour Dresser or Armoire (not valued).</summary>
    public int GlamourStorageQuantity { get; init; }
    public long TotalValue { get; init; }
}

/// <summary>
/// Pure row building for the item details Inventory tab: one block per character with their own
/// bags, then the Glamour Dresser and Armoire (shown, not valued), their retainers, and any Free
/// Company chest last seen by that character. Kept free of services so it can be unit-tested.
/// </summary>
public static class ItemInventoryRowBuilder
{
    public static ItemInventoryAggregation Build(
        uint itemId,
        IReadOnlyList<InventoryCacheEntry> inventories,
        long unitPrice,
        Func<ulong, (string Name, string? World)?>? characterLookup = null)
    {
        var rows = new List<ItemInventoryRow>();
        var totalQuantity = 0;
        var storageQuantity = 0;
        var totalValue = 0L;

        var characterGroups = inventories
            .GroupBy(i => i.CharacterId)
            .OrderBy(g => (g.FirstOrDefault(c => c.SourceType == InventorySourceType.Player) ?? g.First()).Name ?? string.Empty);

        foreach (var charGroup in characterGroups)
        {
            var characterId = charGroup.Key;
            var playerCache = charGroup.FirstOrDefault(c => c.SourceType == InventorySourceType.Player);

            var (characterName, worldName) = characterLookup?.Invoke(characterId) is { } info && !string.IsNullOrEmpty(info.Name)
                ? (info.Name, info.World ?? string.Empty)
                : (playerCache?.Name ?? $"Character {characterId}", playerCache?.World ?? string.Empty);

            var playerEntries = charGroup.Where(c => c.SourceType == InventorySourceType.Player).ToList();
            var playerQuantity = playerEntries.Sum(c => SumQuantity(c.Items, itemId));
            var dresserQuantity = playerEntries.Sum(c => SumQuantity(c.GlamourStorageItems, itemId, (uint)Container.GlamourChest));
            var armoireQuantity = playerEntries.Sum(c => SumQuantity(c.GlamourStorageItems, itemId, (uint)Container.Armoire));

            var retainers = charGroup
                .Where(c => c.SourceType == InventorySourceType.Retainer)
                .Select(r => (Entry: r, Quantity: SumQuantity(r.Items, itemId)))
                .Where(r => r.Quantity > 0)
                .OrderBy(r => r.Entry.Name)
                .ToList();

            var freeCompanies = charGroup
                .Where(c => c.SourceType == InventorySourceType.FreeCompany)
                .Select(f => (Entry: f, Quantity: SumQuantity(f.Items, itemId)))
                .Where(f => f.Quantity > 0)
                .OrderBy(f => f.Entry.Name)
                .ToList();

            var totalCharQuantity = playerQuantity + dresserQuantity + armoireQuantity
                + retainers.Sum(r => r.Quantity) + freeCompanies.Sum(f => f.Quantity);
            if (totalCharQuantity == 0)
                continue;

            // Character row (player bags only). Shown with 0 when only storages/retainers hold the item.
            var playerValue = playerQuantity > 0 ? unitPrice * playerQuantity : 0;
            rows.Add(new ItemInventoryRow
            {
                CharacterId = characterId,
                CharacterName = characterName,
                WorldName = worldName,
                Kind = ItemInventoryRowKind.Character,
                Quantity = playerQuantity,
                UnitPrice = playerQuantity > 0 ? unitPrice : 0,
                TotalValue = playerValue,
            });
            totalQuantity += playerQuantity;
            totalValue += playerValue;

            // Glamour storage: display only — counted as owned, never valued.
            foreach (var (kind, quantity) in new[] { (ItemInventoryRowKind.GlamourDresser, dresserQuantity), (ItemInventoryRowKind.Armoire, armoireQuantity) })
            {
                if (quantity <= 0) continue;
                rows.Add(new ItemInventoryRow
                {
                    CharacterId = characterId,
                    CharacterName = characterName,
                    WorldName = worldName,
                    Kind = kind,
                    Quantity = quantity,
                });
                totalQuantity += quantity;
                storageQuantity += quantity;
            }

            foreach (var (entry, quantity) in retainers)
            {
                var value = unitPrice * quantity;
                rows.Add(new ItemInventoryRow
                {
                    CharacterId = characterId,
                    CharacterName = characterName,
                    WorldName = worldName,
                    Kind = ItemInventoryRowKind.Retainer,
                    RetainerId = entry.RetainerId,
                    RetainerName = entry.Name,
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    TotalValue = value,
                });
                totalQuantity += quantity;
                totalValue += value;
            }

            foreach (var (entry, quantity) in freeCompanies)
            {
                var value = unitPrice * quantity;
                rows.Add(new ItemInventoryRow
                {
                    CharacterId = characterId,
                    CharacterName = characterName,
                    WorldName = worldName,
                    Kind = ItemInventoryRowKind.FreeCompanyChest,
                    FreeCompanyName = entry.Name,
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    TotalValue = value,
                });
                totalQuantity += quantity;
                totalValue += value;
            }
        }

        return new ItemInventoryAggregation
        {
            Rows = rows,
            UnitPrice = unitPrice,
            TotalQuantity = totalQuantity,
            GlamourStorageQuantity = storageQuantity,
            TotalValue = totalValue,
        };
    }

    private static int SumQuantity(List<InventoryItemSnapshot> items, uint itemId, uint? containerType = null)
    {
        var sum = 0;
        foreach (var item in items)
        {
            if (item.ItemId != itemId) continue;
            if (containerType.HasValue && item.ContainerType != containerType.Value) continue;
            sum += item.Quantity;
        }
        return sum;
    }
}
