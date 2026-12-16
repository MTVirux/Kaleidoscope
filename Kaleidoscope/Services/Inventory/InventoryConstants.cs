using FFXIVClientStructs.FFXIV.Client.Game;

namespace Kaleidoscope.Services.Inventory;

/// <summary>
/// Shared constants for inventory container types used across the plugin.
/// Centralizes container type definitions to avoid duplication and ensure consistency.
/// </summary>
public static class InventoryConstants
{
    /// <summary>
    /// Retainer inventory pages only (excludes equipped items, crystals, and market).
    /// Used for counting item quantities in retainer storage.
    /// For the full retainer reconcile/readiness set see <see cref="RetainerScanContainers"/>.
    /// </summary>
    public static readonly InventoryType[] RetainerStoragePages =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    /// <summary>
    /// Every retainer container touched by a retainer-open reconcile: the seven storage pages plus
    /// equipped items, crystals and market. Single source shared by ReconcileScanner (the full scan)
    /// and GameStateService.AreRetainerContainersLoaded (the readiness gate) so the readiness check
    /// and the scan operate on exactly the same set.
    /// </summary>
    public static readonly InventoryType[] RetainerScanContainers =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
        InventoryType.RetainerEquippedItems,
        InventoryType.RetainerCrystals,
        InventoryType.RetainerMarket,
    ];

    /// <summary>
    /// Free Company chest item containers: the five item pages plus crystals. Each page is only
    /// sent by the server once its tab has been viewed, so FreeCompanyChestCapture scans whichever
    /// of these report IsLoaded. FC gil (InventoryType.FreeCompanyGil) is read separately.
    /// </summary>
    public static readonly InventoryType[] FreeCompanyChestContainers =
    [
        InventoryType.FreeCompanyPage1,
        InventoryType.FreeCompanyPage2,
        InventoryType.FreeCompanyPage3,
        InventoryType.FreeCompanyPage4,
        InventoryType.FreeCompanyPage5,
        InventoryType.FreeCompanyCrystals,
    ];

    /// <summary>
    /// The four main bags. PlayerLoginReconcile waits for all of them to report IsLoaded before
    /// rescanning the character's containers after login.
    /// </summary>
    public static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    /// <summary>
    /// Every player-owned container PlayerLoginReconcile rescans after login, so items that left
    /// while the plugin wasn't watching (another PC, plugin disabled, missed events) stop lingering.
    /// Only containers that report IsLoaded are scanned, so the saddlebags are skipped unless the
    /// game has them loaded.
    /// </summary>
    public static readonly InventoryType[] PlayerLoginScanContainers =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
        InventoryType.EquippedItems,
        InventoryType.Currency,
        InventoryType.Crystals,
        InventoryType.KeyItems,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
        InventoryType.ArmorySoulCrystal,
        InventoryType.ArmoryMainHand,
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];
}
