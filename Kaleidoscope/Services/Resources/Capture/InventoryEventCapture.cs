using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;
using Kaleidoscope.Models.Resources;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// Subscribes to IGameInventory.InventoryChangedRaw and forwards each per-slot change
/// to ResourceObservationService.RecordObservation. Containers not tracked by the plugin
/// (e.g. Cosmopouch1/2) fail TryMapContainer and are dropped. Free Company chest containers are
/// left to FreeCompanyChestCapture (see <see cref="CaptureRules.ShouldRecordInventoryEvent"/>).
/// </summary>
public sealed class InventoryEventCapture : IDisposable, IRequiredService
{
    private readonly IGameInventory _gameInventory;
    private readonly IClientState _clientState;
    private readonly ResourceObservationService _service;
    private readonly GameStateService _gameState;

    public InventoryEventCapture(IGameInventory gameInventory, IClientState clientState, ResourceObservationService service, GameStateService gameState)
    {
        _gameInventory = gameInventory;
        _clientState = clientState;
        _service = service;
        _gameState = gameState;
        _gameInventory.InventoryChangedRaw += OnInventoryChangedRaw;
    }

    private void OnInventoryChangedRaw(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (!_clientState.IsLoggedIn) return;

        foreach (var e in events)
        {
            var gameType = (int)e.Item.ContainerType;
            if (!CaptureRules.ShouldRecordInventoryEvent(gameType)) continue;
            if (!ResourceCatalog.TryMapContainer(gameType, out var container)) continue;

            var ownerKind = CaptureRules.ResolveOwnerKind(gameType);
            var ownerId = ownerKind == OwnerKind.Retainer ? _gameState.GetActiveRetainerId() : _gameState.PlayerContentId;
            if (ownerId == 0) continue;

            var slot = (short)e.Item.InventorySlot;
            var parentId = ownerKind == OwnerKind.Player ? 0UL : _gameState.PlayerContentId;

            // BaseItemId, not ItemId: ItemId carries the HQ/collectable offset, which the store keeps
            // in Flags (ids >= 1,000,000 are reserved for synthetic counters).
            var itemId = e.Item.BaseItemId;

            // A Removed event carries the item that LEFT the slot (old id and quantity), not an empty
            // slot, so it must be recorded as zero rather than re-recorded as-is.
            if (e.Type == GameInventoryEvent.Removed || itemId == 0)
            {
                var removedItemId = itemId != 0
                    ? itemId
                    : _service.Store.GetItemIdForSlot(ownerId, ownerKind, container, slot);
                if (removedItemId is { } id)
                    RecordCleared(ownerId, ownerKind, container, slot, id, parentId);
                continue;
            }

            // A different item replaced the slot's previous occupant: zero the old one first.
            if (e is InventoryItemChangedArgs changed && changed.OldItemState.BaseItemId != itemId && changed.OldItemState.BaseItemId != 0)
                RecordCleared(ownerId, ownerKind, container, slot, changed.OldItemState.BaseItemId, parentId);

            var isCollectable = e.Item.IsCollectable;
            var (spiritbond, collectability) = CaptureRules.SplitSpiritbondOrCollectability((ushort)e.Item.SpiritbondOrCollectability, isCollectable);

            _service.RecordObservation(new ResourceObservation
            {
                Key = new ResourceKey
                {
                    OwnerId   = ownerId,
                    OwnerKind = ownerKind,
                    Container = container,
                    ItemId    = itemId,
                    Slot      = slot,
                },
                Quantity       = e.Item.Quantity,
                Flags          = CaptureRules.BuildFlags(e.Item.IsHq, isCollectable),
                Spiritbond     = spiritbond,
                Collectability = collectability,
                Condition      = (ushort)e.Item.Condition,
                GlamourId      = e.Item.GlamourId,
                UpdatedAt      = DateTime.UtcNow,
                ParentOwnerId  = parentId,
            });
        }
    }

    private void RecordCleared(ulong ownerId, OwnerKind ownerKind, Container container, short slot, uint itemId, ulong parentId)
    {
        var key = new ResourceKey
        {
            OwnerId   = ownerId,
            OwnerKind = ownerKind,
            Container = container,
            ItemId    = itemId,
            Slot      = slot,
        };
        if (_service.Store.Get(key) is not { Quantity: > 0 }) return;

        _service.RecordObservation(new ResourceObservation
        {
            Key           = key,
            Quantity      = 0,
            Flags         = ResourceFlags.None,
            UpdatedAt     = DateTime.UtcNow,
            ParentOwnerId = parentId,
        });
    }

    public void Dispose() => _gameInventory.InventoryChangedRaw -= OnInventoryChangedRaw;
}
