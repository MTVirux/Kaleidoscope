using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Inventory;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// Rescans the logged-in character's own containers (bags, equipped gear, currency, crystals, key
/// items, armory, and the saddlebags if loaded) once per login. Inventory events only report slots
/// that change while the plugin is watching, so an item that left a slot while it wasn't (another
/// PC, the plugin disabled, a missed event) would otherwise stay in the store forever. The scan
/// zeroes every stored (slot, item) pair the game no longer has and records the live contents.
/// <see cref="LoginReconcileGate"/> decides when: after the four bags report loaded and settle.
/// Also runs once when the plugin loads while a character is already logged in.
/// </summary>
public sealed class PlayerLoginReconcile : IDisposable, IRequiredService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly ResourceObservationService _service;
    private readonly GameStateService _gameState;
    private readonly LoginReconcileGate _gate = new();

    private DateTime _nextPoll;

    public PlayerLoginReconcile(IFramework framework, IClientState clientState, ResourceObservationService service, GameStateService gameState)
    {
        _framework = framework;
        _clientState = clientState;
        _service = service;
        _gameState = gameState;
        _framework.Update += OnTick;
    }

    private unsafe void OnTick(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now < _nextPoll) return;
        _nextPoll = now + PollInterval;

        var isLoggedIn = _clientState.IsLoggedIn;
        var pid = isLoggedIn ? _gameState.PlayerContentId : 0UL;

        // Cheap exit once this login has been handled: no InventoryManager reads until the next login.
        if (isLoggedIn && pid != 0 && pid == _gate.DoneForPid) return;

        InventoryManager* im = isLoggedIn ? _gameState.InventoryManagerInstance() : null;
        var bagsLoaded = im != null && AreBagsLoaded(im);
        if (!_gate.ShouldScan(now, isLoggedIn, pid, bagsLoaded)) return;

        try
        {
            var batch = new List<ResourceObservation>();
            var scanned = 0;
            foreach (var type in InventoryConstants.PlayerLoginScanContainers)
            {
                if (!ResourceCatalog.TryMapContainer((int)type, out var container)) continue;
                if (InventorySlotMapper.ScanContainer(_service.Store, im, type, container, pid, OwnerKind.Player, 0UL, batch))
                    scanned++;
            }

            var cleared = batch.Count(o => o.Quantity == 0);
            _service.RecordObservations(batch);
            LogService.Debug(LogCategory.Inventory, $"[PlayerLoginReconcile] Rescanned {scanned} containers at login ({cleared} stale slot(s) cleared)");
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Inventory, $"[PlayerLoginReconcile] Login rescan failed: {ex.Message}");
        }
    }

    private static unsafe bool AreBagsLoaded(InventoryManager* im)
    {
        foreach (var type in InventoryConstants.PlayerBags)
        {
            var c = im->GetInventoryContainer(type);
            if (c == null || !c->IsLoaded) return false;
        }
        return true;
    }

    public void Dispose() => _framework.Update -= OnTick;
}
