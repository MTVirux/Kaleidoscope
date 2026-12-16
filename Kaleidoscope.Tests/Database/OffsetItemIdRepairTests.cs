using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Resources;
using Kaleidoscope.Tests.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Before inventory events used base item ids, HQ stacks were stored as item + 1,000,000 (collectables
/// + 500,000), so they counted as a different item. The repair rewrites them to the base id plus a flag.
/// </summary>
public sealed class OffsetItemIdRepairTests
{
    private const long Owner = 4242;

    private static SqliteConnection Conn()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, ResourceDbWriterTests.SchemaSql);
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void Row(SqliteConnection c, int container, long item, int slot, long qty, int flags = 0, int kind = 0)
        => Exec(c, $@"INSERT INTO resources (owner_id, owner_kind, container, item_id, slot, quantity, flags, updated_at)
                      VALUES ({Owner}, {kind}, {container}, {item}, {slot}, {qty}, {flags}, 100)");

    private static void History(SqliteConnection c, int container, long item, long qty)
        => Exec(c, $@"INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp, quantity, change_amount)
                      VALUES ({Owner}, 0, {container}, {item}, 100, {qty}, {qty})");

    private static (List<(ResourceKey OldKey, Resource Corrected)>, int) Repair(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        var result = DataRepairs.CorrectOffsetItemIds(c, tx);
        tx.Commit();
        return result;
    }

    private static List<(long Item, int Slot, int Flags)> Resources(SqliteConnection c)
    {
        var list = new List<(long, int, int)>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT item_id, slot, flags FROM resources ORDER BY container, slot";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetInt32(1), r.GetInt32(2)));
        return list;
    }

    [Fact]
    public void HqAndCollectableIds_BecomeBaseIdsWithFlags()
    {
        using var c = Conn();
        Row(c, (int)Container.Inventory1, 1_005_057, slot: 0, qty: 99);           // HQ
        Row(c, (int)Container.Inventory1, 505_057, slot: 1, qty: 1);              // collectable
        Row(c, (int)Container.Inventory1, 5057, slot: 2, qty: 10);                // already base: untouched
        Row(c, (int)Container.Inventory1, 1_036_000, slot: 3, qty: 5, flags: 1);  // HQ flag already set
        History(c, (int)Container.Inventory1, 1_005_057, 99);
        History(c, (int)Container.Inventory1, 505_057, 1);

        var (rows, history) = Repair(c);

        Assert.Equal(new[] { (5057L, 0, 1), (5057L, 1, 2), (5057L, 2, 0), (36000L, 3, 1) }, Resources(c));
        Assert.Equal(3, rows.Count);
        Assert.Equal(2, history);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM resource_history WHERE item_id = 5057";
        Assert.Equal(2L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void SyntheticCountersAndAggregates_AreLeftAlone()
    {
        using var c = Conn();
        Row(c, (int)Container.SpecialPlayer, ResourceCatalog.GilItemId, slot: -1, qty: 1000);
        Row(c, (int)Container.SpecialPlayer, 1_000_007, slot: -7, qty: 5);
        Row(c, (int)Container.SpecialFreeCompany, ResourceCatalog.FCCreditsItemId, slot: -1, qty: 7, kind: 2);
        Row(c, (int)Container.RetainerGil, ResourceCatalog.GilItemId, slot: -1, qty: 3, kind: 1);
        Row(c, (int)Container.PlayerAggregate, 1_005_057, slot: 0, qty: 2);
        Row(c, (int)Container.Inventory1, 2_000_123, slot: 9, qty: 1);            // event item range, not an offset
        History(c, (int)Container.SpecialPlayer, ResourceCatalog.GilItemId, 1000);

        var (rows, history) = Repair(c);

        Assert.Empty(rows);
        Assert.Equal(0, history);
    }

    [Fact]
    public void Repair_IsIdempotent()
    {
        using var c = Conn();
        Row(c, (int)Container.RetainerPage1, 1_005_057, slot: 4, qty: 20, kind: 1);
        Repair(c);
        var (rows, history) = Repair(c);
        Assert.Empty(rows);
        Assert.Equal(0, history);
    }

    [Fact]
    public void Store_MovesTheStackToTheBaseItem_SoItIsCountedOnce()
    {
        var store = new ResourceStore();
        var oldKey = new ResourceKey { OwnerId = Owner, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 1_005_057, Slot = 0 };
        store.ApplyWithAggregate(new Resource { Key = oldKey, Quantity = 99, UpdatedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc) });
        var nq = new ResourceKey { OwnerId = Owner, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 5057, Slot = 1 };
        store.ApplyWithAggregate(new Resource { Key = nq, Quantity = 10, UpdatedAt = DateTime.UtcNow });

        var corrected = new Resource
        {
            Key = oldKey with { ItemId = 5057 },
            Quantity = 99,
            Flags = ResourceFlags.HQ,
            UpdatedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        Assert.True(store.ReplaceKey(oldKey, corrected));

        Assert.Null(store.Get(oldKey));
        Assert.Equal(0, store.GetAggregate(1_005_057));
        Assert.Equal(109, store.GetAggregate(5057));
        Assert.Equal(109, store.GetSumForOwner(Owner, OwnerKind.Player, 5057));
        Assert.Equal(5057u, store.GetItemIdForSlot(Owner, OwnerKind.Player, Container.Inventory1, 0));
    }

    [Fact]
    public void Store_DropsTheStaleEntry_WhenTheSlotNowHoldsSomethingElse()
    {
        var store = new ResourceStore();
        var oldKey = new ResourceKey { OwnerId = Owner, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 1_005_057, Slot = 0 };
        store.ApplyWithAggregate(new Resource { Key = oldKey, Quantity = 99, UpdatedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc) });
        var live = new ResourceKey { OwnerId = Owner, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 4444, Slot = 0 };
        store.ApplyWithAggregate(new Resource { Key = live, Quantity = 3, UpdatedAt = DateTime.UtcNow });

        Assert.False(store.ReplaceKey(oldKey, new Resource { Key = oldKey with { ItemId = 5057 }, Quantity = 99, Flags = ResourceFlags.HQ }));

        Assert.Equal(0, store.GetAggregate(1_005_057));
        Assert.Equal(0, store.GetAggregate(5057));
        Assert.Equal(3, store.GetAggregate(4444));
        Assert.Equal(4444u, store.GetItemIdForSlot(Owner, OwnerKind.Player, Container.Inventory1, 0));
    }
}
