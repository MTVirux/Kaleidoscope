using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Resources;
using Kaleidoscope.Tests.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Gil, MGP, Wolf Marks and Allied Seals used to share slot -1 of SpecialPlayer, so storing one overwrote another
/// in the resources table. These cover the fix (each counter has its own slot) and the repair from history.
/// </summary>
public sealed class CounterSlotRepairTests
{
    private const ulong Character = 4242;

    private static SqliteConnection Conn()
    {
        var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = ResourceDbWriterTests.SchemaSql;
        cmd.ExecuteNonQuery();
        return c;
    }

    /// <summary>An observation exactly as MemoryPoller sends it: every counter on slot -1.</summary>
    private static ResourceObservation Counter(uint itemId, long qty, int minute = 0) => new()
    {
        Key = new ResourceKey
        {
            OwnerId = Character,
            OwnerKind = OwnerKind.Player,
            Container = Container.SpecialPlayer,
            ItemId = itemId,
            Slot = -1,
        },
        Quantity = qty,
        UpdatedAt = new DateTime(2026, 12, 1, 12, minute, 0, DateTimeKind.Utc),
    };

    private static Dictionary<uint, (int Slot, long Qty)> StoredCounters(SqliteConnection conn, ulong owner = Character)
    {
        var rows = new Dictionary<uint, (int, long)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_id, slot, quantity FROM resources WHERE owner_id = $o AND container = 90000";
        cmd.Parameters.AddWithValue("$o", (long)owner);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Assert.False(rows.ContainsKey((uint)r.GetInt64(0)), "a counter is stored twice");
            rows[(uint)r.GetInt64(0)] = (r.GetInt32(1), r.GetInt64(2));
        }
        return rows;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void History(SqliteConnection conn, ulong owner, uint item, long ts, long qty, int container = 90000, int kind = 0) =>
        Exec(conn, $@"INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp, quantity, change_amount)
                      VALUES ({owner}, {kind}, {container}, {item}, {ts}, {qty}, 1)");

    [Fact]
    public void StoringTwoCurrencies_ForOneCharacter_KeepsBoth()
    {
        using var conn = Conn();
        var store = new ResourceStore();
        var writer = new ResourceDbWriter(conn);
        var svc = new ResourceObservationService(store, writer, new SourceTagSink());

        svc.RecordObservation(Counter(ResourceCatalog.GilItemId, 1_000_000));
        svc.RecordObservation(Counter(ResourceCatalog.MGPItemId, 500, minute: 1));
        writer.FlushOnce();

        var rows = StoredCounters(conn);
        Assert.Equal(2, rows.Count);
        Assert.Equal((-1, 1_000_000L), rows[ResourceCatalog.GilItemId]);
        Assert.Equal((-2, 500L), rows[ResourceCatalog.MGPItemId]);

        Assert.Equal(1_000_000, store.GetSumForOwner(Character, OwnerKind.Player, ResourceCatalog.GilItemId));
        Assert.Equal(500, store.GetSumForOwner(Character, OwnerKind.Player, ResourceCatalog.MGPItemId));
    }

    [Fact]
    public void StoringAllFourCounters_ThenUpdatingOne_LeavesTheOthersIntact()
    {
        using var conn = Conn();
        var store = new ResourceStore();
        var writer = new ResourceDbWriter(conn);
        var svc = new ResourceObservationService(store, writer, new SourceTagSink());

        svc.RecordObservation(Counter(ResourceCatalog.GilItemId, 100));
        svc.RecordObservation(Counter(ResourceCatalog.MGPItemId, 200));
        svc.RecordObservation(Counter(ResourceCatalog.WolfMarksItemId, 300));
        svc.RecordObservation(Counter(ResourceCatalog.AlliedSealsItemId, 400));
        writer.FlushOnce();
        svc.RecordObservation(Counter(ResourceCatalog.GilItemId, 150, minute: 5));
        writer.FlushOnce();

        var rows = StoredCounters(conn);
        Assert.Equal(150, rows[ResourceCatalog.GilItemId].Qty);
        Assert.Equal(200, rows[ResourceCatalog.MGPItemId].Qty);
        Assert.Equal(300, rows[ResourceCatalog.WolfMarksItemId].Qty);
        Assert.Equal(400, rows[ResourceCatalog.AlliedSealsItemId].Qty);
    }

    [Fact]
    public void Writer_PutsCounterOnItsOwnSlot_EvenWhenGivenSlotMinusOne()
    {
        using var conn = Conn();
        var writer = new ResourceDbWriter(conn);
        foreach (var (item, qty) in new[] { (ResourceCatalog.GilItemId, 1L), (ResourceCatalog.AlliedSealsItemId, 2L) })
        {
            writer.Enqueue(new ResourceWrite { Resource = Counter(item, qty).ToResource(), ChangeAmount = qty });
        }
        writer.FlushOnce();

        var rows = StoredCounters(conn);
        Assert.Equal((-1, 1L), rows[ResourceCatalog.GilItemId]);
        Assert.Equal((-4, 2L), rows[ResourceCatalog.AlliedSealsItemId]);
    }

    [Fact]
    public void RestoreCounterSlots_RecoversOverwrittenCurrenciesFromHistory()
    {
        using var conn = Conn();
        // The collision left one row per character: Allied Seals sitting on gil's slot.
        Exec(conn, $@"INSERT INTO resources (owner_id, owner_kind, container, item_id, slot, quantity, updated_at)
                      VALUES ({Character}, 0, 90000, {ResourceCatalog.AlliedSealsItemId}, -1, 7, 40)");
        History(conn, Character, ResourceCatalog.GilItemId, ts: 10, qty: 100);
        History(conn, Character, ResourceCatalog.GilItemId, ts: 30, qty: 150);
        History(conn, Character, ResourceCatalog.MGPItemId, ts: 20, qty: 40);
        History(conn, Character, ResourceCatalog.WolfMarksItemId, ts: 25, qty: 900);
        History(conn, Character, ResourceCatalog.AlliedSealsItemId, ts: 40, qty: 7);
        // A second character whose only row is MGP on gil's slot, with no gil history at all.
        Exec(conn, $@"INSERT INTO resources (owner_id, owner_kind, container, item_id, slot, quantity, updated_at)
                      VALUES (77, 0, 90000, {ResourceCatalog.MGPItemId}, -1, 12, 50)");
        History(conn, 77, ResourceCatalog.MGPItemId, ts: 50, qty: 12);

        CounterRepairResult result;
        using (var tx = conn.BeginTransaction())
        {
            result = DataRepairs.RestoreCounterSlots(conn, tx);
            tx.Commit();
        }

        var rows = StoredCounters(conn);
        Assert.Equal((-1, 150L), rows[ResourceCatalog.GilItemId]);
        Assert.Equal((-2, 40L), rows[ResourceCatalog.MGPItemId]);
        Assert.Equal((-3, 900L), rows[ResourceCatalog.WolfMarksItemId]);
        Assert.Equal((-4, 7L), rows[ResourceCatalog.AlliedSealsItemId]);

        var other = StoredCounters(conn, 77);
        Assert.Single(other);
        Assert.Equal((-2, 12L), other[ResourceCatalog.MGPItemId]);

        Assert.Equal(5, result.Restored.Count);
        Assert.Equal(1, result.MisplacedRowsRemoved);
    }

    [Fact]
    public void RestoreCounterSlots_KeepsNewerLiveValue_AndIsIdempotent()
    {
        using var conn = Conn();
        // Written live after the fix: newer than anything in history.
        Exec(conn, $@"INSERT INTO resources (owner_id, owner_kind, container, item_id, slot, quantity, updated_at)
                      VALUES ({Character}, 0, 90000, {ResourceCatalog.MGPItemId}, -2, 999, 100)");
        History(conn, Character, ResourceCatalog.MGPItemId, ts: 20, qty: 40);
        History(conn, Character, ResourceCatalog.GilItemId, ts: 20, qty: 5);

        using (var tx = conn.BeginTransaction())
        {
            DataRepairs.RestoreCounterSlots(conn, tx);
            tx.Commit();
        }
        CounterRepairResult second;
        using (var tx = conn.BeginTransaction())
        {
            second = DataRepairs.RestoreCounterSlots(conn, tx);
            tx.Commit();
        }

        var rows = StoredCounters(conn);
        Assert.Equal(999, rows[ResourceCatalog.MGPItemId].Qty);
        Assert.Equal(5, rows[ResourceCatalog.GilItemId].Qty);
        Assert.Empty(second.Restored);
        Assert.Equal(0, second.MisplacedRowsRemoved);
    }

    [Fact]
    public void RestoreCounterSlots_LeavesOtherContainersAndOwnerKindsAlone()
    {
        using var conn = Conn();
        Exec(conn, $@"INSERT INTO resources (owner_id, owner_kind, container, item_id, slot, quantity, updated_at) VALUES
                      (500, 1, 12000, {ResourceCatalog.GilItemId}, -1, 123, 1),
                      ({Character}, 2, 90001, {ResourceCatalog.FCCreditsItemId}, -1, 456, 1),
                      ({Character}, 0, 0, 5057, 3, 9, 1)");
        History(conn, 500, ResourceCatalog.GilItemId, ts: 99, qty: 1, container: 12000, kind: 1);

        using (var tx = conn.BeginTransaction())
        {
            var result = DataRepairs.RestoreCounterSlots(conn, tx);
            tx.Commit();
            Assert.Empty(result.Restored);
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM resources WHERE (container = 12000 AND quantity = 123) OR (container = 90001 AND slot = -1 AND quantity = 456) OR (container = 0 AND quantity = 9)";
        Assert.Equal(3L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void ApplyIfNewer_LoadsRestoredValue_ButNeverOverridesANewerLiveOne()
    {
        var store = new ResourceStore();
        var mgp = Counter(ResourceCatalog.MGPItemId, 40, minute: 0).ToResource();
        var restoredKey = ResourceCatalog.NormalizeKey(mgp.Key);

        Assert.True(store.ApplyIfNewer(mgp with { Key = restoredKey }));
        Assert.Equal(40, store.GetSumForOwner(Character, OwnerKind.Player, ResourceCatalog.MGPItemId));

        var live = mgp with { Key = restoredKey, Quantity = 75, UpdatedAt = mgp.UpdatedAt.AddMinutes(10) };
        store.ApplyWithAggregate(live);
        Assert.False(store.ApplyIfNewer(mgp with { Key = restoredKey }));
        Assert.Equal(75, store.GetSumForOwner(Character, OwnerKind.Player, ResourceCatalog.MGPItemId));
    }

    [Fact]
    public void CounterSlots_AreDistinct_AndGilKeepsMinusOne()
    {
        var slots = ResourceCatalog.PlayerCounterItemIds.Select(ResourceCatalog.CounterSlot).ToList();
        Assert.Equal(slots.Count, slots.Distinct().Count());
        Assert.Equal(-1, ResourceCatalog.CounterSlot(ResourceCatalog.GilItemId));

        var inventoryKey = new ResourceKey { OwnerId = 1, Container = Container.Inventory1, ItemId = 5057, Slot = 7 };
        Assert.Equal(inventoryKey, ResourceCatalog.NormalizeKey(inventoryKey));
        var fcCredits = new ResourceKey { OwnerId = 1, OwnerKind = OwnerKind.FreeCompany, Container = Container.SpecialFreeCompany, ItemId = ResourceCatalog.FCCreditsItemId, Slot = -1 };
        Assert.Equal(fcCredits, ResourceCatalog.NormalizeKey(fcCredits));
    }
}
