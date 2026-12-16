using Kaleidoscope.Gui.Widgets;
using Kaleidoscope.Models.Inventory;
using Kaleidoscope.Models.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Inventory;

public class ItemInventoryRowBuilderTests
{
    private const uint Item = 5057;
    private const uint Other = 5058;
    private const long Price = 100;

    private static InventoryItemSnapshot Snap(uint itemId, int qty, Container container, short slot = 0)
        => new() { ItemId = itemId, Quantity = qty, ContainerType = (uint)container, Slot = slot };

    private static InventoryCacheEntry Player(ulong cid, string name, params InventoryItemSnapshot[] items)
    {
        var e = InventoryCacheEntry.ForPlayer(cid, name, "Gilgamesh");
        e.Items.AddRange(items);
        return e;
    }

    private static InventoryCacheEntry Retainer(ulong cid, ulong rid, string name, params InventoryItemSnapshot[] items)
    {
        var e = InventoryCacheEntry.ForRetainer(cid, rid, name);
        e.Items.AddRange(items);
        return e;
    }

    private static InventoryCacheEntry FreeCompany(ulong observerCid, ulong fcId, string name, params InventoryItemSnapshot[] items)
    {
        var e = new InventoryCacheEntry
        {
            CharacterId = observerCid,
            FreeCompanyId = fcId,
            SourceType = InventorySourceType.FreeCompany,
            Name = name,
        };
        e.Items.AddRange(items);
        return e;
    }

    [Fact]
    public void PlayerBagsAndRetainers_AreValued()
    {
        var inventories = new List<InventoryCacheEntry>
        {
            Player(1, "Alice", Snap(Item, 5, Container.Inventory1), Snap(Other, 99, Container.Inventory1)),
            Retainer(1, 10, "Bob", Snap(Item, 3, Container.RetainerPage1)),
        };

        var result = ItemInventoryRowBuilder.Build(Item, inventories, Price);

        Assert.Equal(new[] { ItemInventoryRowKind.Character, ItemInventoryRowKind.Retainer }, result.Rows.Select(r => r.Kind));
        Assert.Equal(8, result.TotalQuantity);
        Assert.Equal(800, result.TotalValue);
        Assert.Equal(0, result.GlamourStorageQuantity);
        Assert.Equal("Bob", result.Rows[1].SubRowLabel);
    }

    [Fact]
    public void GlamourStorage_IsShownAndCountedButNotValued()
    {
        var alice = Player(1, "Alice", Snap(Item, 2, Container.Inventory1));
        alice.GlamourStorageItems.Add(Snap(Item, 1, Container.GlamourChest, 0));
        alice.GlamourStorageItems.Add(Snap(Item, 1, Container.GlamourChest, 1));
        alice.GlamourStorageItems.Add(Snap(Item, 1, Container.Armoire));
        alice.GlamourStorageItems.Add(Snap(Other, 1, Container.Armoire, 1));

        var result = ItemInventoryRowBuilder.Build(Item, new[] { alice }, Price);

        Assert.Equal(
            new[] { ItemInventoryRowKind.Character, ItemInventoryRowKind.GlamourDresser, ItemInventoryRowKind.Armoire },
            result.Rows.Select(r => r.Kind));
        var dresser = result.Rows[1];
        Assert.Equal(2, dresser.Quantity);
        Assert.Equal(0, dresser.TotalValue);
        Assert.Equal("Glamour Dresser", dresser.SubRowLabel);
        Assert.Equal(1, result.Rows[2].Quantity);
        Assert.Equal("Armoire", result.Rows[2].SubRowLabel);

        Assert.Equal(5, result.TotalQuantity);
        Assert.Equal(3, result.GlamourStorageQuantity);
        Assert.Equal(200, result.TotalValue);    // only the 2 in the bags
    }

    [Fact]
    public void ItemOnlyInGlamourStorage_StillListsTheCharacter()
    {
        var alice = Player(1, "Alice");
        alice.GlamourStorageItems.Add(Snap(Item, 1, Container.Armoire));

        var result = ItemInventoryRowBuilder.Build(Item, new[] { alice }, Price);

        Assert.Equal(new[] { ItemInventoryRowKind.Character, ItemInventoryRowKind.Armoire }, result.Rows.Select(r => r.Kind));
        Assert.Equal(0, result.Rows[0].Quantity);
        Assert.Equal(0, result.Rows[0].UnitPrice);
        Assert.Equal(0, result.TotalValue);
    }

    [Fact]
    public void FreeCompanyChest_IsListedUnderTheObservingCharacterAndValued()
    {
        var inventories = new List<InventoryCacheEntry>
        {
            Player(1, "Alice", Snap(Item, 1, Container.Inventory1)),
            FreeCompany(1, 777, "Moogle Mafia", Snap(Item, 50, Container.FreeCompanyPage1), Snap(Item, 25, Container.FreeCompanyPage3)),
        };

        var result = ItemInventoryRowBuilder.Build(Item, inventories, Price);

        var fc = Assert.Single(result.Rows, r => r.Kind == ItemInventoryRowKind.FreeCompanyChest);
        Assert.Equal(75, fc.Quantity);
        Assert.Equal(7500, fc.TotalValue);
        Assert.Equal("Free Company Chest (Moogle Mafia)", fc.SubRowLabel);
        Assert.Equal(1UL, fc.CharacterId);
        Assert.Equal(76, result.TotalQuantity);
    }

    [Fact]
    public void FreeCompanyWithoutName_HasAGenericLabel()
        => Assert.Equal("Free Company Chest", new ItemInventoryRow { Kind = ItemInventoryRowKind.FreeCompanyChest }.SubRowLabel);

    [Fact]
    public void CharactersWithoutTheItem_AreLeftOut()
    {
        var inventories = new List<InventoryCacheEntry>
        {
            Player(1, "Alice", Snap(Other, 5, Container.Inventory1)),
            Player(2, "Carol", Snap(Item, 1, Container.Inventory1)),
            Retainer(1, 10, "Bob", Snap(Other, 3, Container.RetainerPage1)),
        };

        var result = ItemInventoryRowBuilder.Build(Item, inventories, Price);

        var row = Assert.Single(result.Rows);
        Assert.Equal("Carol", row.CharacterName);
    }

    [Fact]
    public void CharacterLookup_OverridesTheCachedName()
    {
        var inventories = new[] { Player(1, "cached", Snap(Item, 1, Container.Inventory1)) };

        (string Name, string? World)? Lookup(ulong id) => id == 1 ? ("Alice Smith", "Sargatanas") : null;

        var result = ItemInventoryRowBuilder.Build(Item, inventories, Price, Lookup);

        Assert.Equal("Alice Smith", result.Rows[0].CharacterName);
        Assert.Equal("Sargatanas", result.Rows[0].WorldName);
    }

    [Fact]
    public void CharactersAreOrderedByName()
    {
        var inventories = new[]
        {
            Player(2, "Zed", Snap(Item, 1, Container.Inventory1)),
            Player(1, "Amy", Snap(Item, 1, Container.Inventory1)),
        };

        var result = ItemInventoryRowBuilder.Build(Item, inventories, Price);

        Assert.Equal(new[] { "Amy", "Zed" }, result.Rows.Select(r => r.CharacterName));
    }
}
