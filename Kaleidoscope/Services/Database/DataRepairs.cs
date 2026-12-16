using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Resources;

namespace Kaleidoscope.Services.Database;

/// <summary>One counter row the counter-slot repair wrote back into <c>resources</c>.</summary>
public sealed record RestoredCounter(ulong OwnerId, uint ItemId, short Slot, long Quantity, long UpdatedAtTicks);

/// <summary>What the counter-slot repair changed.</summary>
public sealed record CounterRepairResult(IReadOnlyList<RestoredCounter> Restored, int MisplacedRowsRemoved);

/// <summary>
/// One-time corrections of data that earlier versions stored wrongly. Dalamud-free so the test project can
/// compile it. Every method runs inside the caller's transaction and the caller runs them only after a
/// verified backup.
/// </summary>
public static class DataRepairs
{
    /// <summary>
    /// Restores the player counters (gil, MGP, Wolf Marks, Allied Seals) that overwrote each other in
    /// <c>resources</c>. They all used slot -1 of <see cref="Container.SpecialPlayer"/>, and the table's primary key
    /// has no item id, so each character kept only whichever counter was written last. <c>resource_history</c> keeps
    /// the item id, so the newest history value of each counter is its current value: this writes it to the
    /// counter's own slot (<see cref="ResourceCatalog.CounterSlot"/>) unless a newer row for that counter is already
    /// there, then removes rows still sitting on another counter's slot. Idempotent.
    /// </summary>
    public static CounterRepairResult RestoreCounterSlots(SqliteConnection conn, SqliteTransaction tx)
    {
        const int container = (int)Container.SpecialPlayer;
        const int playerKind = (int)OwnerKind.Player;
        var counterIds = string.Join(",", ResourceCatalog.PlayerCounterItemIds);

        // Current rows, keyed by their primary-key slot.
        var existing = new Dictionary<(long Owner, int Slot), (long Item, long Qty, long Ts)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $@"SELECT owner_id, slot, item_id, quantity, updated_at FROM resources
                                 WHERE container = {container} AND owner_kind = {playerKind}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                existing[(r.GetInt64(0), r.GetInt32(1))] = (r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
        }

        // Newest known value of every counter: from history, or from a stored row when that is newer.
        var latest = new Dictionary<(long Owner, long Item), (long Qty, long Ts)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $@"
                SELECT owner_id, item_id, quantity, timestamp FROM (
                    SELECT owner_id, item_id, quantity, timestamp,
                           ROW_NUMBER() OVER (PARTITION BY owner_id, item_id ORDER BY timestamp DESC, id DESC) AS rn
                    FROM resource_history
                    WHERE item_id IN ({counterIds}) AND container = {container}
                      AND owner_kind = {playerKind} AND owner_id != 0)
                WHERE rn = 1";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                latest[(r.GetInt64(0), r.GetInt64(1))] = (r.GetInt64(2), r.GetInt64(3));
        }

        foreach (var ((owner, _), row) in existing)
        {
            if (!ResourceCatalog.PlayerCounterItemIds.Contains((uint)row.Item))
                continue;
            if (!latest.TryGetValue((owner, row.Item), out var known) || known.Ts < row.Ts)
                latest[(owner, row.Item)] = (row.Qty, row.Ts);
        }

        var restored = new List<RestoredCounter>();
        using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = $@"
                INSERT INTO resources (owner_id, owner_kind, parent_owner_id, container, item_id, slot,
                                       quantity, flags, spiritbond, collectability, condition, glamour_id, updated_at)
                VALUES ($oid, {playerKind}, 0, {container}, $iid, $slot, $qty, 0, 0, 0, 0, 0, $ts)
                ON CONFLICT(owner_id, owner_kind, container, slot) DO UPDATE SET
                    item_id = excluded.item_id, quantity = excluded.quantity, flags = 0, spiritbond = 0,
                    collectability = 0, condition = 0, glamour_id = 0, updated_at = excluded.updated_at";
            var oid = upsert.Parameters.Add("$oid", SqliteType.Integer);
            var iid = upsert.Parameters.Add("$iid", SqliteType.Integer);
            var slot = upsert.Parameters.Add("$slot", SqliteType.Integer);
            var qty = upsert.Parameters.Add("$qty", SqliteType.Integer);
            var ts = upsert.Parameters.Add("$ts", SqliteType.Integer);

            foreach (var ((owner, item), value) in latest.OrderBy(kv => kv.Key.Owner).ThenBy(kv => kv.Key.Item))
            {
                var target = ResourceCatalog.CounterSlot((uint)item);
                // Skip when the counter's own slot already holds this value or a newer one.
                if (existing.TryGetValue((owner, target), out var cur) && cur.Item == item
                    && (cur.Ts > value.Ts || (cur.Ts == value.Ts && cur.Qty == value.Qty)))
                    continue;

                oid.Value = owner;
                iid.Value = item;
                slot.Value = (int)target;
                qty.Value = value.Qty;
                ts.Value = value.Ts;
                upsert.ExecuteNonQuery();
                restored.Add(new RestoredCounter((ulong)owner, (uint)item, target, value.Qty, value.Ts));
            }
        }

        // Anything left on a slot that belongs to a different counter is a leftover of the collision; its
        // value has just been written to the right slot above.
        int removed;
        using (var cleanup = conn.CreateCommand())
        {
            cleanup.Transaction = tx;
            cleanup.CommandText = $@"
                DELETE FROM resources
                WHERE container = {container} AND owner_kind = {playerKind} AND item_id IN ({counterIds})
                  AND slot != -(item_id - {ResourceCatalog.SyntheticIdBase})";
            removed = cleanup.ExecuteNonQuery();
        }

        return new CounterRepairResult(restored, removed);
    }

    /// <summary>How far after a sample row the resource writer's row for the same change can land.</summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Finds the history rows that the currency tracker wrote as duplicates of the resource writer's own rows
    /// (see <see cref="ResourceCatalog.IsRecordedByResourceWriter"/>). A row is a duplicate when it is a plain
    /// sample (change_amount 0, no source) in one of those series and either
    /// <list type="bullet">
    /// <item>repeats the quantity of the row before it in the same series (it records no change), or</item>
    /// <item>has the same quantity as the next row, which is a real change record (non-zero change) written
    /// within <see cref="DuplicateWindow"/> (the sample happened to be written first).</item>
    /// </list>
    /// Rows that are the only record of a change are never selected. Read-only; returns ids per series.
    /// </summary>
    public static Dictionary<(int Container, uint ItemId), List<long>> FindDuplicateSamples(
        SqliteConnection reader, IEnumerable<(Container Container, uint ItemId)> series)
    {
        var result = new Dictionary<(int, uint), List<long>>();
        foreach (var (container, itemId) in series)
        {
            var ids = new List<long>();
            using var cmd = reader.CreateCommand();
            cmd.CommandText = @"
                SELECT id FROM (
                    SELECT id, change_amount, source_kind, source_detail, quantity, timestamp,
                           LAG(quantity)       OVER w AS prev_qty,
                           LEAD(quantity)      OVER w AS next_qty,
                           LEAD(change_amount) OVER w AS next_change,
                           LEAD(timestamp)     OVER w AS next_ts
                    FROM resource_history
                    WHERE item_id = $item AND container = $cont
                    WINDOW w AS (PARTITION BY owner_id ORDER BY timestamp, id))
                WHERE change_amount = 0 AND source_kind = 0 AND source_detail IS NULL
                  AND (quantity = prev_qty
                       OR (quantity = next_qty AND next_change != 0 AND next_ts - timestamp <= $window))
                ORDER BY id";
            cmd.Parameters.AddWithValue("$item", (long)itemId);
            cmd.Parameters.AddWithValue("$cont", (int)container);
            cmd.Parameters.AddWithValue("$window", DuplicateWindow.Ticks);
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                    ids.Add(r.GetInt64(0));
            }
            if (ids.Count > 0)
                result[((int)container, itemId)] = ids;
        }
        return result;
    }

    /// <summary>Deletes resource_history rows by id inside the caller's transaction. Returns rows deleted.</summary>
    public static int DeleteHistoryRows(SqliteConnection conn, SqliteTransaction? tx, IReadOnlyList<long> ids)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM resource_history WHERE id IN (SELECT value FROM json_each($ids))";
        cmd.Parameters.AddWithValue("$ids", "[" + string.Join(",", ids.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]");
        return cmd.ExecuteNonQuery();
    }
}
