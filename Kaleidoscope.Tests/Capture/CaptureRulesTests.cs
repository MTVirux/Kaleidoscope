using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Resources;
using Kaleidoscope.Services.Resources.Capture;
using Xunit;

namespace Kaleidoscope.Tests.Capture;

public class CaptureRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0,     OwnerKind.Player)]       // Inventory1
    [InlineData(1000,  OwnerKind.Player)]       // EquippedItems
    [InlineData(2000,  OwnerKind.Player)]       // Currency
    [InlineData(3500,  OwnerKind.Player)]       // ArmoryMainHand
    [InlineData(4101,  OwnerKind.Player)]       // PremiumSaddleBag2
    [InlineData(9999,  OwnerKind.Player)]
    [InlineData(10000, OwnerKind.Retainer)]     // RetainerPage1
    [InlineData(11000, OwnerKind.Retainer)]     // RetainerEquippedItems
    [InlineData(12002, OwnerKind.Retainer)]     // RetainerMarket
    [InlineData(12999, OwnerKind.Retainer)]
    [InlineData(13000, OwnerKind.Player)]
    [InlineData(20000, OwnerKind.FreeCompany)]  // FreeCompanyPage1
    [InlineData(20004, OwnerKind.FreeCompany)]  // FreeCompanyPage5
    [InlineData(22000, OwnerKind.FreeCompany)]  // FreeCompanyGil
    [InlineData(22001, OwnerKind.FreeCompany)]  // FreeCompanyCrystals
    [InlineData(22999, OwnerKind.FreeCompany)]
    [InlineData(23000, OwnerKind.Player)]
    public void ResolveOwnerKind_UsesGameContainerRanges(int gameType, OwnerKind expected)
        => Assert.Equal(expected, CaptureRules.ResolveOwnerKind(gameType));

    [Theory]
    [InlineData(0,     true)]
    [InlineData(2000,  true)]
    [InlineData(10000, true)]
    [InlineData(12001, true)]
    [InlineData(20000, false)]
    [InlineData(20003, false)]
    [InlineData(22000, false)]
    [InlineData(22001, false)]
    public void ShouldRecordInventoryEvent_LeavesFreeCompanyContainersToTheChestCapture(int gameType, bool expected)
        => Assert.Equal(expected, CaptureRules.ShouldRecordInventoryEvent(gameType));

    [Fact]
    public void EveryMappedFreeCompanyContainer_IsOwnedByTheFreeCompany()
    {
        foreach (var gameType in new[] { 20000, 20001, 20002, 20003, 20004, 22000, 22001 })
        {
            Assert.True(ResourceCatalog.TryMapContainer(gameType, out _));
            Assert.Equal(OwnerKind.FreeCompany, CaptureRules.ResolveOwnerKind(gameType));
        }
    }

    [Theory]
    [InlineData(false, false, ResourceFlags.None)]
    [InlineData(true,  false, ResourceFlags.HQ)]
    [InlineData(false, true,  ResourceFlags.Collectable)]
    [InlineData(true,  true,  ResourceFlags.HQ | ResourceFlags.Collectable)]
    public void BuildFlags_MapsHqAndCollectableBits(bool hq, bool collectable, ResourceFlags expected)
        => Assert.Equal(expected, CaptureRules.BuildFlags(hq, collectable));

    [Fact]
    public void SplitSpiritbondOrCollectability_RegularItem_IsSpiritbond()
    {
        var (spiritbond, collectability) = CaptureRules.SplitSpiritbondOrCollectability(4321, isCollectable: false);
        Assert.Equal(4321, spiritbond);
        Assert.Equal(0, collectability);
    }

    [Fact]
    public void SplitSpiritbondOrCollectability_Collectable_IsCollectability()
    {
        var (spiritbond, collectability) = CaptureRules.SplitSpiritbondOrCollectability(650, isCollectable: true);
        Assert.Equal(0, spiritbond);
        Assert.Equal(650, collectability);
    }

    [Theory]
    [InlineData(0u,         0u,     ResourceFlags.None)]
    [InlineData(39_000u,    39_000u, ResourceFlags.None)]
    [InlineData(999_999u,   999_999u, ResourceFlags.None)]
    [InlineData(1_000_000u, 0u,     ResourceFlags.HQ)]
    [InlineData(1_039_000u, 39_000u, ResourceFlags.HQ)]
    public void DemuxPrismBoxItemId_StripsTheHqOffset(uint raw, uint expectedItemId, ResourceFlags expectedFlags)
    {
        var (itemId, flags) = CaptureRules.DemuxPrismBoxItemId(raw);
        Assert.Equal(expectedItemId, itemId);
        Assert.Equal(expectedFlags, flags);
    }

    [Theory]
    [InlineData(0L,         false)]
    [InlineData(1L,         true)]
    [InlineData(999_999_999L, true)]
    public void ShouldRecordPlayerGil_SkipsTheNotLoadedZeroRead(long gil, bool expected)
        => Assert.Equal(expected, CaptureRules.ShouldRecordPlayerGil(gil));

    [Theory]
    // container not loaded: never trusted, whatever the value
    [InlineData(false, 0L,      false, false)]
    [InlineData(false, 0L,      true,  false)]
    [InlineData(false, 50_000L, false, false)]
    [InlineData(false, 50_000L, true,  false)]
    // loaded with gil: trusted with or without the chest open
    [InlineData(true,  50_000L, false, true)]
    [InlineData(true,  50_000L, true,  true)]
    // loaded with zero: only believed while the chest window is open
    [InlineData(true,  0L,      false, false)]
    [InlineData(true,  0L,      true,  true)]
    public void ShouldRecordFreeCompanyGil_OnlyTrustsLoadedReads(bool loaded, long gil, bool chestOpen, bool expected)
        => Assert.Equal(expected, CaptureRules.ShouldRecordFreeCompanyGil(loaded, gil, chestOpen));

    [Fact]
    public void AppendStaleSlotClears_ZeroesSlotsNoLongerSeen()
    {
        var stored = new List<(short Slot, uint ItemId)> { (0, 5057), (1, 5058), (2, 5059) };
        var seen = new HashSet<(short Slot, uint ItemId)> { (0, 5057), (2, 5059) };
        var batch = new List<ResourceObservation>();

        var added = CaptureRules.AppendStaleSlotClears(stored, seen, 42, OwnerKind.Player, Container.Inventory1, 0, Now, batch);

        Assert.Equal(1, added);
        var clear = Assert.Single(batch);
        Assert.Equal(new ResourceKey { OwnerId = 42, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 5058, Slot = 1 }, clear.Key);
        Assert.Equal(0, clear.Quantity);
        Assert.Equal(ResourceFlags.None, clear.Flags);
        Assert.Equal(Now, clear.UpdatedAt);
    }

    [Fact]
    public void AppendStaleSlotClears_SlotNowHoldingADifferentItem_ZeroesTheOldItem()
    {
        // Slot 3 used to hold item 100; a fresh scan finds item 200 there.
        var stored = new List<(short Slot, uint ItemId)> { (3, 100) };
        var seen = new HashSet<(short Slot, uint ItemId)> { (3, 200) };
        var batch = new List<ResourceObservation>();

        CaptureRules.AppendStaleSlotClears(stored, seen, 7, OwnerKind.Retainer, Container.RetainerPage1, 99, Now, batch);

        var clear = Assert.Single(batch);
        Assert.Equal(100u, clear.Key.ItemId);
        Assert.Equal((short)3, clear.Key.Slot);
        Assert.Equal(0, clear.Quantity);
        Assert.Equal(99UL, clear.ParentOwnerId);
    }

    [Fact]
    public void AppendStaleSlotClears_EverythingStillPresent_AddsNothing()
    {
        var stored = new List<(short Slot, uint ItemId)> { (0, 1), (1, 2) };
        var seen = new HashSet<(short Slot, uint ItemId)> { (0, 1), (1, 2), (5, 9) };
        var batch = new List<ResourceObservation>();

        var added = CaptureRules.AppendStaleSlotClears(stored, seen, 1, OwnerKind.FreeCompany, Container.FreeCompanyPage1, 5, Now, batch);

        Assert.Equal(0, added);
        Assert.Empty(batch);
    }

    [Fact]
    public void AppendStaleSlotClears_AppliedToTheStore_ZeroesTheStaleEntry()
    {
        // End to end with the real store: a stale slot recorded earlier is zeroed by the clear,
        // and the live row recorded after it keeps the slot index pointing at the new occupant.
        var store = new ResourceStore();
        var oldKey = new ResourceKey { OwnerId = 1, OwnerKind = OwnerKind.Player, Container = Container.Inventory2, ItemId = 100, Slot = 4 };
        store.ApplyWithAggregate(new Resource { Key = oldKey, Quantity = 20, UpdatedAt = Now });

        var newKey = oldKey with { ItemId = 200 };
        var batch = new List<ResourceObservation>();
        CaptureRules.AppendStaleSlotClears(
            store.GetOccupiedSlots(1, OwnerKind.Player, Container.Inventory2),
            new HashSet<(short Slot, uint ItemId)> { (4, 200) },
            1, OwnerKind.Player, Container.Inventory2, 0, Now, batch);
        batch.Add(new ResourceObservation { Key = newKey, Quantity = 3, UpdatedAt = Now });

        foreach (var obs in batch)
            store.ApplyWithAggregate(obs.ToResource());

        Assert.Equal(0, store.Get(oldKey)!.Value.Quantity);
        Assert.Equal(3, store.Get(newKey)!.Value.Quantity);
        Assert.Equal(200u, store.GetItemIdForSlot(1, OwnerKind.Player, Container.Inventory2, 4));
        Assert.Equal(0, store.GetSumForOwner(1, OwnerKind.Player, 100));
    }
}
