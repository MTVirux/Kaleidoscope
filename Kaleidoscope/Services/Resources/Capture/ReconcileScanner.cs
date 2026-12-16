using Dalamud.Plugin.Services;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Inventory;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// Full-container scans triggered whenever the selected retainer changes. Catches drift from offline changes
/// (returned ventures, market sales) that occurred while the container wasn't loaded.
/// After a successful scan, the relevant (owner, container) entries are added to
/// LoadedContainerSet; on retainer close, they're removed but the cached snapshot is
/// preserved.
/// The Free Company chest has its own reconcile in FreeCompanyChestCapture, and the player's own
/// containers are rescanned at login by PlayerLoginReconcile; all three share
/// InventorySlotMapper.ScanContainer.
/// </summary>
public sealed class ReconcileScanner : IDisposable, IRequiredService
{
    private readonly InventoryChangeService _changes;
    private readonly LoadedContainerSet _loaded;
    private readonly ResourceObservationService _service;
    private readonly KaleidoscopeDbService _db;
    private readonly GameStateService _gameState;

    public ReconcileScanner(InventoryChangeService changes, LoadedContainerSet loaded, ResourceObservationService service, KaleidoscopeDbService db, GameStateService gameState)
    {
        _changes = changes;
        _loaded = loaded;
        _service = service;
        _db = db;
        _gameState = gameState;
        _changes.OnRetainerInventoryReady += OnRetainerReady;
        _changes.OnRetainerClosed         += OnRetainerClosed;
    }

    private unsafe void OnRetainerReady()
    {
        var im = _gameState.InventoryManagerInstance();
        if (im == null) return;
        var rid = _gameState.GetActiveRetainerId();
        if (rid == 0) return;

        // Persist the retainer's name so the data table can display it. Off-thread: this runs
        // inside the framework tick and the write lock may be held by a background batch flush.
        var retainerName = _gameState.GetActiveRetainerName();
        if (!string.IsNullOrEmpty(retainerName))
            _ = Task.Run(() => _db.UpsertOwnerName(rid, OwnerKind.Retainer, retainerName));

        // Accumulate every slot across all containers into one batch so the whole retainer sweep
        // commits under a single observation-lock acquisition rather than ~350 of them.
        var batch = new List<ResourceObservation>();
        var parentOwnerId = _gameState.PlayerContentId;
        foreach (var type in InventoryConstants.RetainerScanContainers)
        {
            if (!ResourceCatalog.TryMapContainer((int)type, out var container)) continue;
            InventorySlotMapper.ScanContainer(_service.Store, im, type, container, rid, OwnerKind.Retainer, parentOwnerId, batch);
            _loaded.Add(rid, container);
        }

        _service.RecordObservations(batch);
    }

    private void OnRetainerClosed(ulong rid)
    {
        foreach (var type in InventoryConstants.RetainerScanContainers)
        {
            if (ResourceCatalog.TryMapContainer((int)type, out var container))
                _loaded.Remove(rid, container);
        }
    }

    public void Dispose()
    {
        _changes.OnRetainerInventoryReady -= OnRetainerReady;
        _changes.OnRetainerClosed         -= OnRetainerClosed;
    }
}
