using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Inventory;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// Captures the Free Company chest into the unified resource store, owned by the FC
/// (OwnerKind.FreeCompany, owner id = FC id, parent = the character looking at it). The server only
/// sends the chest while its window is open, and only sends each item page once its tab has been
/// viewed, so scanning is gated on the FreeCompanyChest addon lifecycle and on each container's
/// IsLoaded flag: a page that hasn't been viewed is left untouched instead of being cleared.
/// While the window stays open the loaded containers are rescanned once a second to catch deposits
/// and withdrawals, and once more as the window closes. Per-slot inventory events for FC containers
/// are deliberately ignored (see <see cref="CaptureRules.ShouldRecordInventoryEvent"/>).
/// Zero idle cost: the framework tick returns immediately while the window is closed.
/// </summary>
public sealed class FreeCompanyChestCapture : IDisposable, IRequiredService
{
    private const string AddonName = "FreeCompanyChest";
    private static readonly TimeSpan StabilizationDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(1);

    private readonly IAddonLifecycle _lifecycle;
    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly ResourceObservationService _service;
    private readonly KaleidoscopeDbService _db;
    private readonly GameStateService _gameState;

    private bool _active;
    private DateTime _nextScan;
    private ulong _nameStampedFcId;

    public FreeCompanyChestCapture(IAddonLifecycle lifecycle, IFramework framework, IClientState clientState, ResourceObservationService service, KaleidoscopeDbService db, GameStateService gameState)
    {
        _lifecycle = lifecycle;
        _framework = framework;
        _clientState = clientState;
        _service = service;
        _db = db;
        _gameState = gameState;

        _lifecycle.RegisterListener(AddonEvent.PostSetup, AddonName, OnAddonSetup);
        _lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnAddonFinalize);
        _framework.Update += OnTick;
    }

    private void OnAddonSetup(AddonEvent type, AddonArgs args)
    {
        _active = true;
        _nextScan = DateTime.UtcNow + StabilizationDelay;   // let the first page arrive before trusting it
        LogService.Debug(LogCategory.Inventory, "[FreeCompanyChestCapture] FC chest opened");
    }

    private void OnAddonFinalize(AddonEvent type, AddonArgs args)
    {
        // Catch anything moved in the last second before the window closed, while the containers
        // are still loaded.
        if (_active)
            ScanSafe(chestOpen: true);
        _active = false;
        LogService.Debug(LogCategory.Inventory, "[FreeCompanyChestCapture] FC chest closed");
    }

    private void OnTick(IFramework framework)
    {
        if (!_active) return;

        var now = DateTime.UtcNow;
        if (now < _nextScan) return;
        _nextScan = now + RescanInterval;

        ScanSafe(chestOpen: true);
    }

    private void ScanSafe(bool chestOpen)
    {
        try
        {
            Scan(chestOpen);
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Inventory, $"[FreeCompanyChestCapture] Scan failed: {ex.Message}");
        }
    }

    private unsafe void Scan(bool chestOpen)
    {
        if (!_clientState.IsLoggedIn) return;

        var pid = _gameState.PlayerContentId;
        if (pid == 0) return;
        var fcId = _gameState.GetFreeCompanyId();
        if (fcId == 0) return;
        var im = _gameState.InventoryManagerInstance();
        if (im == null) return;

        StampFreeCompanyName(fcId);

        var batch = new List<ResourceObservation>();
        foreach (var type in InventoryConstants.FreeCompanyChestContainers)
        {
            if (!ResourceCatalog.TryMapContainer((int)type, out var container)) continue;
            InventorySlotMapper.ScanContainer(_service.Store, im, type, container, fcId, OwnerKind.FreeCompany, pid, batch);
        }

        // FC gil lives in slot 0 of its own container; record it in the same shape MemoryPoller uses.
        var gilContainer = im->GetInventoryContainer(InventoryType.FreeCompanyGil);
        var gilLoaded = gilContainer != null && gilContainer->IsLoaded;
        var gil = gilLoaded ? (long)im->GetFreeCompanyGil() : 0;
        if (CaptureRules.ShouldRecordFreeCompanyGil(gilLoaded, gil, chestOpen))
        {
            batch.Add(new ResourceObservation
            {
                Key = new ResourceKey
                {
                    OwnerId   = fcId,
                    OwnerKind = OwnerKind.FreeCompany,
                    Container = Container.FreeCompanyGil,
                    ItemId    = ResourceCatalog.GilItemId,
                    Slot      = -1,
                },
                Quantity      = gil,
                UpdatedAt     = DateTime.UtcNow,
                ParentOwnerId = pid,
            });
        }

        if (batch.Count > 0)
            _service.RecordObservations(batch);
    }

    /// <summary>Stores the FC's name once per FC so inventory views can label its chest.</summary>
    private void StampFreeCompanyName(ulong fcId)
    {
        if (_nameStampedFcId == fcId) return;

        var name = _gameState.GetFreeCompanyName();
        if (string.IsNullOrEmpty(name)) return;

        _nameStampedFcId = fcId;
        // Off-thread: UpsertOwnerName takes the shared write lock and must never run on the framework tick.
        _ = Task.Run(() => _db.UpsertOwnerName(fcId, OwnerKind.FreeCompany, name));
    }

    public void Dispose()
    {
        _framework.Update -= OnTick;
        _lifecycle.UnregisterListener(AddonEvent.PostSetup, AddonName, OnAddonSetup);
        _lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, OnAddonFinalize);
    }
}
