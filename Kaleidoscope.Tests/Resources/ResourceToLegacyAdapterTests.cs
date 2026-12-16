using Kaleidoscope.Models.Inventory;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Resources;
using Kaleidoscope.Services.Resources.Adapters;
using Xunit;

namespace Kaleidoscope.Tests.Resources;

public class ResourceToLegacyAdapterTests
{
    private static Resource Item(ulong owner, OwnerKind kind, Container container, uint itemId, short slot, long qty, ResourceFlags flags = ResourceFlags.None)
        => new()
        {
            Key = new ResourceKey { OwnerId = owner, OwnerKind = kind, Container = container, ItemId = itemId, Slot = slot },
            Quantity = qty,
            Flags = flags,
            UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

    [Fact]
    public void Adapt_PlayerWithItemsAndGil_ProducesOnePlayerEntry()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.Inventory1, 5057, 0, 42));
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.SpecialPlayer, ResourceCatalog.GilItemId, -1, 12345));

        var entries = ResourceToLegacyAdapter.Adapt(store);

        var player = Assert.Single(entries, e => e.SourceType == InventorySourceType.Player && e.CharacterId == 1001);
        Assert.Equal(12345, player.Gil);
        var item = Assert.Single(player.Items, i => i.ItemId == 5057);
        Assert.Equal(42, item.Quantity);
        Assert.Equal(0, item.Slot);
        Assert.Equal((uint)Container.Inventory1, item.ContainerType);
    }

    [Fact]
    public void Adapt_RetainerItems_GroupedByRetainerId()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(5001, OwnerKind.Retainer, Container.RetainerPage1, 5057, 0, 10));
        store.ApplyWithAggregate(Item(5002, OwnerKind.Retainer, Container.RetainerPage1, 5057, 0, 5));

        var entries = ResourceToLegacyAdapter.Adapt(store);

        Assert.Contains(entries, e => e.SourceType == InventorySourceType.Retainer && e.RetainerId == 5001);
        Assert.Contains(entries, e => e.SourceType == InventorySourceType.Retainer && e.RetainerId == 5002);
    }

    [Fact]
    public void Adapt_HQAndCollectableFlags_RoundTrip()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.Inventory1, 5057, 0, 1, ResourceFlags.HQ));
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.Inventory1, 5058, 1, 1, ResourceFlags.Collectable));

        var entries = ResourceToLegacyAdapter.Adapt(store);
        var player = Assert.Single(entries);
        Assert.True(player.Items.Single(i => i.ItemId == 5057).IsHq);
        Assert.True(player.Items.Single(i => i.ItemId == 5058).IsCollectable);
    }

    [Fact]
    public void Adapt_FreeCompanyChest_ProducesAFreeCompanyEntryWithItemsAndGil()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(777, OwnerKind.FreeCompany, Container.FreeCompanyPage1, 5057, 3, 99));
        store.ApplyWithAggregate(Item(777, OwnerKind.FreeCompany, Container.FreeCompanyCrystals, 2, 0, 500));
        store.ApplyWithAggregate(Item(777, OwnerKind.FreeCompany, Container.FreeCompanyGil, ResourceCatalog.GilItemId, -1, 1_234_567));

        var fc = Assert.Single(ResourceToLegacyAdapter.Adapt(store));

        Assert.Equal(InventorySourceType.FreeCompany, fc.SourceType);
        Assert.Equal(777UL, fc.FreeCompanyId);
        Assert.Equal(0UL, fc.RetainerId);
        Assert.Equal(1_234_567, fc.Gil);
        Assert.Equal(2, fc.Items.Count);
        Assert.DoesNotContain(fc.Items, i => i.ItemId == ResourceCatalog.GilItemId);
        Assert.Equal("fc_777", fc.GetCacheKey());
    }

    [Fact]
    public void Adapt_GlamourDresserAndArmoire_GoToGlamourStorageNotItems()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.Inventory1, 5057, 0, 1));
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.GlamourChest, 6000, 0, 1, ResourceFlags.HQ));
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.Armoire, 7000, 4, 1));

        var player = Assert.Single(ResourceToLegacyAdapter.Adapt(store));

        Assert.Equal(new uint[] { 5057 }, player.Items.Select(i => i.ItemId));
        Assert.Equal(2, player.GlamourStorageItems.Count);
        Assert.True(player.GlamourStorageItems.Single(i => i.ItemId == 6000).IsHq);
        Assert.Equal((uint)Container.Armoire, player.GlamourStorageItems.Single(i => i.ItemId == 7000).ContainerType);
        Assert.Equal(1, player.GetGlamourStorageCount(6000));
        Assert.Equal(0, player.GetItemCount(6000));
    }

    [Fact]
    public void Adapt_OtherSyntheticRows_AreSkipped()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.SpecialPlayer, ResourceCatalog.GilItemId, -1, 10));
        store.ApplyWithAggregate(Item(1001, OwnerKind.Player, Container.SpecialPlayer, ResourceCatalog.MGPItemId, -2, 5000));

        var player = Assert.Single(ResourceToLegacyAdapter.Adapt(store));

        Assert.Equal(10, player.Gil);
        Assert.Empty(player.Items);
        Assert.Empty(player.GlamourStorageItems);
    }

    [Fact]
    public void Adapt_RetainerGil_FillsTheRetainerEntry()
    {
        var store = new ResourceStore();
        store.ApplyWithAggregate(Item(5001, OwnerKind.Retainer, Container.RetainerGil, ResourceCatalog.GilItemId, -1, 4321));

        var retainer = Assert.Single(ResourceToLegacyAdapter.Adapt(store));

        Assert.Equal(InventorySourceType.Retainer, retainer.SourceType);
        Assert.Equal(4321, retainer.Gil);
        Assert.Empty(retainer.Items);
    }

    [Theory]
    [InlineData(OwnerKind.Player, InventorySourceType.Player)]
    [InlineData(OwnerKind.Retainer, InventorySourceType.Retainer)]
    [InlineData(OwnerKind.FreeCompany, InventorySourceType.FreeCompany)]
    public void SourceTypeFor_MapsEveryOwnerKind(OwnerKind kind, InventorySourceType expected)
        => Assert.Equal(expected, ResourceToLegacyAdapter.SourceTypeFor(kind));

    [Theory]
    [InlineData((int)Container.SpecialPlayer, true)]
    [InlineData((int)Container.RetainerGil, true)]
    [InlineData((int)Container.FreeCompanyGil, true)]
    [InlineData((int)Container.Inventory1, false)]
    [InlineData((int)Container.SpecialFreeCompany, false)]
    public void IsGilRow_OnlyGilContainersWithTheGilId(int container, bool expected)
    {
        Assert.Equal(expected, ResourceToLegacyAdapter.IsGilRow(container, ResourceCatalog.GilItemId));
        Assert.False(ResourceToLegacyAdapter.IsGilRow(container, 5057));
    }
}
