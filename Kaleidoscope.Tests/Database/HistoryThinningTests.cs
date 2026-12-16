using Microsoft.Data.Sqlite;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Tests.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Price history is thinned by age instead of deleted: every row for 7 days, the last row per UTC hour up to
/// 90 days, the last row per UTC day after that. Long-term totals must survive.
/// </summary>
public sealed class HistoryThinningTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 34, 56, DateTimeKind.Utc);
    private const long Owner = 4242;
    private const long OtherOwner = 777;

    private static SqliteConnection Conn()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, ResourceDbWriterTests.SchemaSql);
        Exec(conn, @"
            CREATE INDEX idx_history_item_time ON resource_history(item_id, owner_id, timestamp DESC);
            CREATE TABLE inventory_value_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT, character_id INTEGER NOT NULL, timestamp INTEGER NOT NULL,
                total_value INTEGER NOT NULL DEFAULT 0, gil_value INTEGER NOT NULL DEFAULT 0, item_value INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX idx_inventory_value_char ON inventory_value_history(character_id);");
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>Timestamps every <paramref name="minutes"/> minutes from <paramref name="days"/> days ago to now.</summary>
    private static List<long> Series(int days, int minutes)
    {
        var list = new List<long>();
        var step = TimeSpan.FromMinutes(minutes).Ticks;
        var start = Now.AddDays(-days).Ticks;
        start -= start % step;
        for (var t = start; t <= Now.Ticks; t += step)
            list.Add(t);
        return list;
    }

    private static void InsertHistory(SqliteConnection conn, long owner, uint item, int container, IEnumerable<long> timestamps)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp, quantity, change_amount)
                            VALUES ($o, 0, $c, $i, $t, $q, 0)";
        var o = cmd.Parameters.Add("$o", SqliteType.Integer);
        var c = cmd.Parameters.Add("$c", SqliteType.Integer);
        var i = cmd.Parameters.Add("$i", SqliteType.Integer);
        var t = cmd.Parameters.Add("$t", SqliteType.Integer);
        var q = cmd.Parameters.Add("$q", SqliteType.Integer);
        foreach (var ts in timestamps)
        {
            o.Value = owner; c.Value = container; i.Value = (long)item; t.Value = ts; q.Value = ts % 1_000_000;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void InsertTotals(SqliteConnection conn, long character, IEnumerable<long> timestamps)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO inventory_value_history (character_id, timestamp, total_value) VALUES ($c, $t, 1)";
        var c = cmd.Parameters.Add("$c", SqliteType.Integer);
        var t = cmd.Parameters.Add("$t", SqliteType.Integer);
        foreach (var ts in timestamps)
        {
            c.Value = character; t.Value = ts;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>What thinning should leave of <paramref name="timestamps"/>, worked out independently of the code under test.</summary>
    private static HashSet<long> ExpectedSurvivors(IEnumerable<long> timestamps)
    {
        var (hourlyFrom, dailyFrom) = HistoryThinning.Boundaries(Now);
        var all = timestamps.ToList();
        var kept = new HashSet<long>(all.Where(ts => ts >= hourlyFrom));
        foreach (var bucket in all.Where(ts => ts < hourlyFrom)
                                  .GroupBy(ts => ts < dailyFrom ? ts - ts % TimeSpan.TicksPerDay : ts - ts % TimeSpan.TicksPerHour))
            kept.Add(bucket.Max());
        return kept;
    }

    private static List<ThinningResult> Run(SqliteConnection conn)
        => HistoryThinning.PriceHistoryTargets
            .Select(target => HistoryThinning.Thin(conn, target, (t, ids) =>
            {
                using var tx = conn.BeginTransaction();
                HistoryThinning.DeleteIds(conn, tx, t, ids);
                tx.Commit();
            }, Now))
            .ToList();

    private static HashSet<long> Timestamps(SqliteConnection conn, string sql)
    {
        var set = new HashSet<long>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) Assert.True(set.Add(r.GetInt64(0)), "duplicate timestamp survived");
        return set;
    }

    [Fact]
    public void Boundaries_AreSevenAndNinetyDays_AlignedToHourAndDay()
    {
        var (hourlyFrom, dailyFrom) = HistoryThinning.Boundaries(Now);
        Assert.Equal(new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc).Ticks, hourlyFrom);
        Assert.Equal(new DateTime(2026, 9, 17, 0, 0, 0, DateTimeKind.Utc).Ticks, dailyFrom);
    }

    [Fact]
    public void RowsToDelete_KeepsTheLastRowOfEachBucket()
    {
        var (_, dailyFrom) = HistoryThinning.Boundaries(Now);
        var hour = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc).Ticks;
        var day = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var rows = new List<(long, long)>
        {
            (1, day + TimeSpan.TicksPerHour),          // daily zone, same day ...
            (2, day + 20 * TimeSpan.TicksPerHour),     // ... last of that day: kept
            (3, hour + TimeSpan.TicksPerMinute),       // hourly zone, same hour ...
            (4, hour + 30 * TimeSpan.TicksPerMinute),
            (5, hour + 59 * TimeSpan.TicksPerMinute),  // ... last of the hour: kept
            (6, hour + TimeSpan.TicksPerHour),         // next hour, alone: kept
        };

        Assert.Equal(new long[] { 1, 3, 4 }, HistoryThinning.RowsToDelete(rows, dailyFrom).ToArray());
    }

    [Fact]
    public void Thin_ValueSamples_FollowsTheThreeTiers_AndLeavesOtherSeriesAlone()
    {
        using var conn = Conn();
        var samples = Series(days: 130, minutes: 10);
        InsertHistory(conn, Owner, HistoryThinning.InventoryValueItemId, HistoryThinning.InventoryValueContainer, samples);
        InsertHistory(conn, OtherOwner, HistoryThinning.InventoryValueItemId, HistoryThinning.InventoryValueContainer, Series(days: 20, minutes: 30));
        // Real events in other series must never be thinned.
        var gil = Series(days: 130, minutes: 60);
        InsertHistory(conn, Owner, 1_000_001, 90000, gil);
        InsertHistory(conn, Owner, 5057, 0, gil);

        var results = Run(conn);

        var kept = Timestamps(conn, $"SELECT timestamp FROM resource_history WHERE item_id = {HistoryThinning.InventoryValueItemId} AND owner_id = {Owner}");
        Assert.Equal(ExpectedSurvivors(samples), kept);

        var (hourlyFrom, dailyFrom) = HistoryThinning.Boundaries(Now);
        Assert.Equal(samples.Count(ts => ts >= hourlyFrom), kept.Count(ts => ts >= hourlyFrom));       // full detail
        Assert.All(kept.Where(ts => ts < hourlyFrom && ts >= dailyFrom),
            ts => Assert.Equal(50, new DateTime(ts).Minute));                                           // last per hour (:50)
        Assert.All(kept.Where(ts => ts < dailyFrom),
            ts => Assert.Equal((23, 50), (new DateTime(ts).Hour, new DateTime(ts).Minute)));            // last per day
        Assert.True(kept.Count(ts => ts < dailyFrom) >= 39);                                            // ~40 old days, one each

        Assert.Equal(gil.Count, Scalar(conn, "SELECT COUNT(*) FROM resource_history WHERE item_id = 1000001"));
        Assert.Equal(gil.Count, Scalar(conn, "SELECT COUNT(*) FROM resource_history WHERE item_id = 5057"));

        var samplesResult = results.Single(r => r.Table.StartsWith("resource_history"));
        Assert.Equal(2, samplesResult.Series);
        Assert.Equal(samplesResult.RowsExamined - samplesResult.RowsDeleted,
            Scalar(conn, $"SELECT COUNT(*) FROM resource_history WHERE item_id = {HistoryThinning.InventoryValueItemId} AND timestamp < {hourlyFrom}"));
    }

    [Fact]
    public void Thin_KeepsLongTermTotals_OnePerDay()
    {
        using var conn = Conn();
        var totals = Series(days: 400, minutes: 15);
        InsertTotals(conn, Owner, totals);

        Run(conn);

        var kept = Timestamps(conn, $"SELECT timestamp FROM inventory_value_history WHERE character_id = {Owner}");
        Assert.Equal(ExpectedSurvivors(totals), kept);
        var (_, dailyFrom) = HistoryThinning.Boundaries(Now);
        // Every old day still has its total (this table used to be emptied of everything older than 7 days).
        var oldDays = totals.Where(ts => ts < dailyFrom).Select(ts => ts / TimeSpan.TicksPerDay).Distinct().Count();
        Assert.Equal(oldDays, kept.Count(ts => ts < dailyFrom));
        Assert.Contains(totals.Where(ts => ts < dailyFrom).Max(), kept);
    }

    [Fact]
    public void Thin_IsIdempotent()
    {
        using var conn = Conn();
        InsertHistory(conn, Owner, HistoryThinning.InventoryValueItemId, HistoryThinning.InventoryValueContainer, Series(days: 100, minutes: 5));
        InsertTotals(conn, Owner, Series(days: 100, minutes: 15));

        var first = Run(conn);
        var second = Run(conn);

        Assert.True(first.Sum(r => r.RowsDeleted) > 0);
        Assert.Equal(0, second.Sum(r => r.RowsDeleted));
    }

    [Fact]
    public void Thin_StopsWhenCancelled_WithoutLosingRowsItShouldKeep()
    {
        using var conn = Conn();
        var samples = Series(days: 100, minutes: 5);
        InsertHistory(conn, Owner, HistoryThinning.InventoryValueItemId, HistoryThinning.InventoryValueContainer, samples);
        using var cts = new CancellationTokenSource();
        var batches = 0;

        Assert.Throws<OperationCanceledException>(() => HistoryThinning.Thin(conn, HistoryThinning.InventoryValueSamples, (t, ids) =>
        {
            HistoryThinning.DeleteIds(conn, null, t, ids);
            if (++batches == 1) cts.Cancel();
        }, Now, cts.Token));

        // Whatever was deleted before cancelling was only rows thinning removes anyway.
        var kept = Timestamps(conn, $"SELECT timestamp FROM resource_history WHERE owner_id = {Owner}");
        Assert.Superset(ExpectedSurvivors(samples), kept);
        Run(conn);
        Assert.Equal(ExpectedSurvivors(samples), Timestamps(conn, $"SELECT timestamp FROM resource_history WHERE owner_id = {Owner}"));
    }
}
