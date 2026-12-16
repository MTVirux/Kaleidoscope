using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace Kaleidoscope.Services.Database;

/// <summary>One price-history table that is thinned by age, described by the SQL needed to walk it.</summary>
/// <param name="Name">Name for logs.</param>
/// <param name="ListSeriesSql">Returns one column: every series key (an owner or character id).</param>
/// <param name="FirstTimestampSql">Returns the oldest timestamp of series <c>$series</c>.</param>
/// <param name="WindowSql">Returns (id, timestamp) of series <c>$series</c> with <c>$from &lt;= timestamp &lt; $to</c>, ordered by timestamp then id.</param>
/// <param name="DeleteSql">Deletes the ids in the JSON array <c>$ids</c>.</param>
public sealed record ThinningTarget(string Name, string ListSeriesSql, string FirstTimestampSql, string WindowSql, string DeleteSql);

/// <summary>What one thinning pass did to one table.</summary>
public sealed record ThinningResult(string Table, long RowsExamined, long RowsDeleted, int Series);

/// <summary>
/// Thins price history by age: every row for the last 7 days, then the last row of each UTC hour up to 90 days
/// old, then the last row of each UTC day for good. Dalamud-free so the test project can compile it.
/// </summary>
/// <remarks>
/// Reads run on a caller-supplied read connection in day-aligned windows, so no read transaction stays open
/// long (a long one would stop WAL checkpoints). Deletes go through a caller-supplied callback in batches, so
/// the plugin can hold its write lock only briefly per batch. Idempotent: re-running deletes nothing new until
/// more rows age past a boundary.
/// </remarks>
public static class HistoryThinning
{
    public static readonly TimeSpan FullDetailFor = TimeSpan.FromDays(7);
    public static readonly TimeSpan HourlyFor = TimeSpan.FromDays(90);

    /// <summary>Days of history read per query; a multiple of a day so no bucket spans two windows.</summary>
    public const int WindowDays = 7;

    /// <summary>Rows deleted per batch (one write transaction).</summary>
    public const int DeleteBatchSize = 5000;

    /// <summary>The inventory-value series written on every relevant sale (InventoryValueItems).</summary>
    public const uint InventoryValueItemId = 1_000_007;

    /// <summary>Container the inventory-value series is stored in (SpecialPlayer).</summary>
    public const int InventoryValueContainer = 90000;

    /// <summary>The per-sale inventory-value samples in resource_history: the bulk of the database.</summary>
    public static readonly ThinningTarget InventoryValueSamples = new(
        "resource_history (inventory value)",
        ListSeriesSql: $@"
            WITH RECURSIVE owners(id) AS (
                SELECT MIN(owner_id) FROM resource_history WHERE item_id = {InventoryValueItemId}
                UNION ALL
                SELECT (SELECT MIN(owner_id) FROM resource_history WHERE item_id = {InventoryValueItemId} AND owner_id > owners.id)
                FROM owners WHERE owners.id IS NOT NULL)
            SELECT id FROM owners WHERE id IS NOT NULL",
        FirstTimestampSql: $@"
            SELECT MIN(timestamp) FROM resource_history
            WHERE item_id = {InventoryValueItemId} AND owner_id = $series",
        WindowSql: $@"
            SELECT id, timestamp FROM resource_history
            WHERE item_id = {InventoryValueItemId} AND owner_id = $series
              AND container = {InventoryValueContainer} AND owner_kind = 0
              AND timestamp >= $from AND timestamp < $to
            ORDER BY timestamp, id",
        DeleteSql: "DELETE FROM resource_history WHERE id IN (SELECT value FROM json_each($ids))");

    /// <summary>The 15-minute total/gil/item value snapshots per character ("long-term totals").</summary>
    public static readonly ThinningTarget InventoryValueTotals = new(
        "inventory_value_history",
        ListSeriesSql: "SELECT DISTINCT character_id FROM inventory_value_history",
        FirstTimestampSql: "SELECT MIN(timestamp) FROM inventory_value_history WHERE character_id = $series",
        WindowSql: @"
            SELECT id, timestamp FROM inventory_value_history
            WHERE character_id = $series AND timestamp >= $from AND timestamp < $to
            ORDER BY timestamp, id",
        DeleteSql: "DELETE FROM inventory_value_history WHERE id IN (SELECT value FROM json_each($ids))");

    public static readonly IReadOnlyList<ThinningTarget> PriceHistoryTargets = new[] { InventoryValueSamples, InventoryValueTotals };

    /// <summary>
    /// Boundaries for <paramref name="utcNow"/>: rows at or after <c>HourlyFrom</c> keep full detail; rows before
    /// it and at or after <c>DailyFrom</c> are thinned to one per hour; older rows to one per day. Both are
    /// aligned (to the hour and the day) so a bucket never straddles a boundary.
    /// </summary>
    public static (long HourlyFrom, long DailyFrom) Boundaries(DateTime utcNow)
    {
        var now = utcNow.ToUniversalTime().Ticks;
        return (Floor(now - FullDetailFor.Ticks, TimeSpan.TicksPerHour), Floor(now - HourlyFor.Ticks, TimeSpan.TicksPerDay));
    }

    /// <summary>Start of the bucket a row falls in: its UTC day before <paramref name="dailyFrom"/>, else its UTC hour.</summary>
    public static long BucketOf(long timestamp, long dailyFrom)
        => timestamp < dailyFrom ? Floor(timestamp, TimeSpan.TicksPerDay) : Floor(timestamp, TimeSpan.TicksPerHour);

    /// <summary>
    /// Ids to delete among rows of one series, given in (timestamp, id) order and all older than the full-detail
    /// boundary: everything except the last row of each bucket.
    /// </summary>
    public static IEnumerable<long> RowsToDelete(IEnumerable<(long Id, long Timestamp)> orderedRows, long dailyFrom)
    {
        long? bucket = null;
        long keep = 0;
        foreach (var (id, ts) in orderedRows)
        {
            var b = BucketOf(ts, dailyFrom);
            if (b == bucket)
                yield return keep;   // a later row in the same bucket replaces the one kept so far
            bucket = b;
            keep = id;
        }
    }

    /// <summary>Thins one table. <paramref name="deleteBatch"/> runs one target's DeleteSql for the ids given.</summary>
    public static ThinningResult Thin(
        SqliteConnection reader,
        ThinningTarget target,
        Action<ThinningTarget, IReadOnlyList<long>> deleteBatch,
        DateTime utcNow,
        CancellationToken ct = default)
    {
        var (hourlyFrom, dailyFrom) = Boundaries(utcNow);
        long examined = 0, deleted = 0;
        var pending = new List<long>(DeleteBatchSize);

        void Flush()
        {
            if (pending.Count == 0) return;
            deleteBatch(target, pending);
            deleted += pending.Count;
            pending.Clear();
        }

        var seriesKeys = new List<long>();
        using (var cmd = reader.CreateCommand())
        {
            cmd.CommandText = target.ListSeriesSql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(0)) seriesKeys.Add(r.GetInt64(0));
        }

        foreach (var series in seriesKeys)
        {
            ct.ThrowIfCancellationRequested();

            long first;
            using (var cmd = reader.CreateCommand())
            {
                cmd.CommandText = target.FirstTimestampSql;
                cmd.Parameters.AddWithValue("$series", series);
                if (cmd.ExecuteScalar() is not long ts || ts >= hourlyFrom) continue;
                first = ts;
            }

            for (var from = Floor(first, TimeSpan.TicksPerDay); from < hourlyFrom; from += WindowDays * TimeSpan.TicksPerDay)
            {
                ct.ThrowIfCancellationRequested();
                var to = Math.Min(from + WindowDays * TimeSpan.TicksPerDay, hourlyFrom);

                var rows = new List<(long Id, long Timestamp)>();
                using (var cmd = reader.CreateCommand())
                {
                    cmd.CommandText = target.WindowSql;
                    cmd.Parameters.AddWithValue("$series", series);
                    cmd.Parameters.AddWithValue("$from", from);
                    cmd.Parameters.AddWithValue("$to", to);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                        rows.Add((r.GetInt64(0), r.GetInt64(1)));
                }
                examined += rows.Count;

                foreach (var id in RowsToDelete(rows, dailyFrom))
                {
                    pending.Add(id);
                    if (pending.Count >= DeleteBatchSize)
                        Flush();
                }
            }
        }

        Flush();
        return new ThinningResult(target.Name, examined, deleted, seriesKeys.Count);
    }

    /// <summary>Runs a target's DeleteSql for <paramref name="ids"/> on <paramref name="conn"/> in <paramref name="tx"/>.</summary>
    public static int DeleteIds(SqliteConnection conn, SqliteTransaction? tx, ThinningTarget target, IReadOnlyList<long> ids)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = target.DeleteSql;
        cmd.Parameters.AddWithValue("$ids", "[" + string.Join(",", ids.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]");
        return cmd.ExecuteNonQuery();
    }

    private static long Floor(long ticks, long unit) => ticks - ((ticks % unit) + unit) % unit;
}
