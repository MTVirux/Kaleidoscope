using System.Collections.Generic;
using Kaleidoscope.Models.Inventory;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Services.Resources.Adapters;

/// <summary>
/// Translates a ResourceStore snapshot into the List&lt;InventoryCacheEntry&gt; shape that
/// legacy consumers expect. Lets every read consumer (DataTool, PriceTrackingService,
/// CacheSizeTool, etc.) keep its existing call site while the underlying storage moves
/// to the unified resources tables. The shaping rules (<see cref="SourceTypeFor"/>,
/// <see cref="IsGilRow"/>, <see cref="IsGlamourStorage"/>) are shared with the DB-backed reader
/// in KaleidoscopeDbService so both produce the same entries.
/// </summary>
public static class ResourceToLegacyAdapter
{
    /// <summary>Inventory source type for an owner kind.</summary>
    public static InventorySourceType SourceTypeFor(OwnerKind kind) => kind switch
    {
        OwnerKind.Retainer    => InventorySourceType.Retainer,
        OwnerKind.FreeCompany => InventorySourceType.FreeCompany,
        _                     => InventorySourceType.Player,
    };

    /// <summary>
    /// Whether a row is an owner's gil (player, retainer or FC gil container holding the synthetic
    /// gil id). Gil rows fill the entry's Gil field instead of becoming items.
    /// </summary>
    public static bool IsGilRow(int container, uint itemId)
        => itemId == ResourceCatalog.GilItemId
           && container is (int)Container.SpecialPlayer or (int)Container.RetainerGil or (int)Container.FreeCompanyGil;

    /// <summary>Glamour Dresser and Armoire rows: shown in inventory views, kept out of Items.</summary>
    public static bool IsGlamourStorage(int container)
        => container is (int)Container.GlamourChest or (int)Container.Armoire;

    /// <summary>
    /// Project a snapshot into one InventoryCacheEntry per (OwnerId, OwnerKind) pair.
    /// Items go into the entry's Items list as InventoryItemSnapshot; Glamour Dresser and Armoire
    /// rows go into GlamourStorageItems; gil rows fill the Gil field. The in-memory store has no
    /// parent owner, so retainer and FC entries carry CharacterId 0 here.
    /// </summary>
    public static List<InventoryCacheEntry> Adapt(ResourceStore store)
    {
        var byOwner = new Dictionary<(ulong OwnerId, OwnerKind Kind), InventoryCacheEntry>();

        foreach (var r in store.Snapshot())
        {
            var key = (r.Key.OwnerId, r.Key.OwnerKind);
            if (!byOwner.TryGetValue(key, out var entry))
            {
                entry = new InventoryCacheEntry
                {
                    CharacterId = r.Key.OwnerKind == OwnerKind.Player ? r.Key.OwnerId : 0,
                    RetainerId = r.Key.OwnerKind == OwnerKind.Retainer ? r.Key.OwnerId : 0,
                    FreeCompanyId = r.Key.OwnerKind == OwnerKind.FreeCompany ? r.Key.OwnerId : 0,
                    SourceType = SourceTypeFor(r.Key.OwnerKind),
                    UpdatedAt = r.UpdatedAt,
                };
                byOwner[key] = entry;
            }

            var container = (int)r.Key.Container;
            if (IsGilRow(container, r.Key.ItemId))
            {
                entry.Gil = r.Quantity;
                continue;
            }

            var isGlamourStorage = IsGlamourStorage(container);

            // Skip other synthetic rows (MGP, WolfMarks, aggregates, etc.) — the legacy schema didn't
            // carry them on InventoryCacheEntry. Synthetic containers start at Container.GlamourChest.
            if (!isGlamourStorage && container >= (int)Container.GlamourChest) continue;

            var snapshot = new InventoryItemSnapshot
            {
                ItemId = r.Key.ItemId,
                Quantity = (int)r.Quantity,
                IsHq = (r.Flags & ResourceFlags.HQ) != 0,
                IsCollectable = (r.Flags & ResourceFlags.Collectable) != 0,
                Slot = r.Key.Slot,
                ContainerType = (uint)r.Key.Container,
                SpiritbondOrCollectability = (r.Flags & ResourceFlags.Collectable) != 0 ? r.Collectability : r.Spiritbond,
                Condition = r.Condition,
                GlamourId = r.GlamourId,
            };

            if (isGlamourStorage)
                entry.GlamourStorageItems.Add(snapshot);
            else
                entry.Items.Add(snapshot);
        }

        return new List<InventoryCacheEntry>(byOwner.Values);
    }
}
