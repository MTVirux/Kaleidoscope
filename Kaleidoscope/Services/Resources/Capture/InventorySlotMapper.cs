using FFXIVClientStructs.FFXIV.Client.Game;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// Shared mapping from a raw <see cref="InventoryItem"/> slot to a <see cref="ResourceObservation"/>.
/// Single home for reading a slot so the direct InventoryManager scanners (ReconcileScanner,
/// TradeReconcileCapture, FreeCompanyChestCapture, PlayerLoginReconcile) don't each copy it; the flag
/// and spiritbond/collectability rules themselves live in <see cref="CaptureRules"/>. The caller
/// supplies the resource key (so empty-slot reconciles can carry the previous item id) and the
/// parent owner id.
/// </summary>
internal static class InventorySlotMapper
{
    public static unsafe ResourceObservation FromInventorySlot(InventoryItem* slot, ResourceKey key, ulong parentOwnerId)
    {
        var isHq  = (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
        var isCol = (slot->Flags & InventoryItem.ItemFlags.Collectable) != 0;
        var (spiritbond, collectability) = CaptureRules.SplitSpiritbondOrCollectability(slot->SpiritbondOrCollectability, isCol);

        return new ResourceObservation
        {
            Key            = key,
            Quantity       = slot->Quantity,
            Flags          = CaptureRules.BuildFlags(isHq, isCol),
            Spiritbond     = spiritbond,
            Collectability = collectability,
            Condition      = slot->Condition,
            GlamourId      = slot->GlamourId,
            UpdatedAt      = DateTime.UtcNow,
            ParentOwnerId  = parentOwnerId,
        };
    }

    /// <summary>
    /// Full scan of one game container for one owner: appends a zero for every stored slot that no
    /// longer holds the same item, then the live slots. Skips (and returns false for) a container
    /// that is missing or not loaded, so a partial view never clears stored data.
    /// </summary>
    public static unsafe bool ScanContainer(
        ResourceStore store,
        InventoryManager* im,
        InventoryType type,
        Container container,
        ulong ownerId,
        OwnerKind kind,
        ulong parentOwnerId,
        List<ResourceObservation> batch)
    {
        var c = im->GetInventoryContainer(type);
        if (c == null || !c->IsLoaded) return false;

        var seen = new HashSet<(short Slot, uint ItemId)>();
        var live = new List<ResourceObservation>();
        for (var i = 0; i < c->GetSize(); i++)
        {
            var slot = c->GetInventorySlot(i);
            if (slot == null || slot->ItemId == 0) continue;

            var key = new ResourceKey { OwnerId = ownerId, OwnerKind = kind, Container = container, ItemId = slot->ItemId, Slot = slot->Slot };
            live.Add(FromInventorySlot(slot, key, parentOwnerId));
            seen.Add((slot->Slot, slot->ItemId));
        }

        // Clears are queued before the live rows so the store's slot index ends up pointing at the
        // current occupant.
        CaptureRules.AppendStaleSlotClears(
            store.GetOccupiedSlots(ownerId, kind, container), seen,
            ownerId, kind, container, parentOwnerId, DateTime.UtcNow, batch);
        batch.AddRange(live);
        return true;
    }
}
