using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Resources;
using Kaleidoscope.Tests.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Currency changes were stored twice: once by the resource writer (with change amount and source) and again,
/// ~15 ms later, as a plain sample by the currency tracker. These cover which series are affected and the
/// one-time cleanup of the extra rows.
/// </summary>
public sealed class DuplicateSampleTests
{
    private const long Pid = 4242;
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly long T0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).Ticks;

    private static SqliteConnection Conn()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = ResourceDbWriterTests.SchemaSql;
        cmd.ExecuteNonQuery();
        return conn;
    }

    /// <summary>A row as the resource writer writes it: real change amount and a source.</summary>
    private static long Writer(SqliteConnection c, long ts, long qty, long change, uint item = ResourceCatalog.GilItemId, int container = 90000, long owner = Pid)
        => Insert(c, owner, container, item, ts, qty, change, sourceKind: 1);

    /// <summary>A row as SaveSampleIfChanged writes it: change 0, no source.</summary>
    private static long Sample(SqliteConnection c, long ts, long qty, uint item = ResourceCatalog.GilItemId, int container = 90000, long owner = Pid)
        => Insert(c, owner, container, item, ts, qty, 0, sourceKind: 0);

    private static long Insert(SqliteConnection c, long owner, int container, uint item, long ts, long qty, long change, int sourceKind)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp, quantity, change_amount, source_kind)
                            VALUES ($o, 0, $c, $i, $t, $q, $ch, $sk); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$o", owner);
        cmd.Parameters.AddWithValue("$c", container);
        cmd.Parameters.AddWithValue("$i", (long)item);
        cmd.Parameters.AddWithValue("$t", ts);
        cmd.Parameters.AddWithValue("$q", qty);
        cmd.Parameters.AddWithValue("$ch", change);
        cmd.Parameters.AddWithValue("$sk", sourceKind);
        return (long)cmd.ExecuteScalar()!;
    }

    private static List<long> Find(SqliteConnection c)
        => DataRepairs.FindDuplicateSamples(c, ResourceCatalog.WriterRecordedSampleSeries)
                      .SelectMany(kv => kv.Value).OrderBy(id => id).ToList();

    [Theory]
    [InlineData("Gil", true)]
    [InlineData("MGP", true)]
    [InlineData("WolfMarks", true)]
    [InlineData("AlliedSeals", true)]
    [InlineData("FreeCompanyCredits", true)]
    [InlineData("TomestonePoetics", true)]
    [InlineData("Ventures", true)]
    [InlineData("RetainerGil", false)]          // per-character sum of retainer rows: a different series
    [InlineData("FreeCompanyGil", false)]       // stored under the character, captured under the FC
    [InlineData("CrystalsTotal", false)]        // aggregate, no capture writes it
    [InlineData("InventoryValueItems", false)]  // synthetic, written only as samples
    [InlineData("InventoryFreeSlots", false)]
    [InlineData("Item_5057", false)]
    public void IsRecordedByResourceWriter_CoversExactlyTheDoubleWrittenSeries(string variable, bool expected)
        => Assert.Equal(expected, ResourceCatalog.IsRecordedByResourceWriter(variable));

    [Fact]
    public void SampleAfterWriterRow_WithSameValue_IsADuplicate()
    {
        using var c = Conn();
        Writer(c, T0, 100, 100);
        var dup = Sample(c, T0 + 15 * Ms, 100);
        Writer(c, T0 + 60_000 * Ms, 150, 50);
        var dup2 = Sample(c, T0 + 60_015 * Ms, 150);

        Assert.Equal(new[] { dup, dup2 }, Find(c));
    }

    [Fact]
    public void SampleWrittenBeforeTheWriterFlushed_IsADuplicate()
    {
        using var c = Conn();
        Writer(c, T0, 100, 100);
        var early = Sample(c, T0 + 10_000 * Ms, 120);   // the sample landed first ...
        Writer(c, T0 + 10_400 * Ms, 120, 20);            // ... the writer's row for the same change 0.4 s later

        Assert.Equal(new[] { early }, Find(c));
    }

    [Fact]
    public void SampleThatIsTheOnlyRecordOfAChange_IsKept()
    {
        using var c = Conn();
        Writer(c, T0, 100, 100);
        Sample(c, T0 + 1000 * Ms, 130);                   // nothing else recorded 130
        Writer(c, T0 + 10 * 60_000 * Ms, 130, 30);        // same value much later: outside the window
        Sample(c, T0 + 20 * 60_000 * Ms, 90);             // a change, followed by a different value
        Writer(c, T0 + 20 * 60_000 * Ms + 5 * Ms, 95, 5);

        Assert.Empty(Find(c));
    }

    [Fact]
    public void WriterRows_AndOtherSeries_AreNeverTouched()
    {
        using var c = Conn();
        Writer(c, T0, 100, 100);
        Writer(c, T0 + Ms, 100, 1);                                              // writer rows are kept even if equal
        Sample(c, T0, 5, item: ResourceCatalog.GilItemId, container: 12000);    // RetainerGil series
        Sample(c, T0 + Ms, 5, item: ResourceCatalog.GilItemId, container: 12000);
        Sample(c, T0, 7, item: 1_000_007);                                       // InventoryValueItems
        Sample(c, T0 + Ms, 7, item: 1_000_007);
        Sample(c, T0, 3, item: 5057, container: (int)Container.PlayerAggregate);
        Sample(c, T0 + Ms, 3, item: 5057, container: (int)Container.PlayerAggregate);

        Assert.Empty(Find(c));
    }

    [Fact]
    public void SeriesAreSeparatedByOwner_AndCurrencyItemsAreCovered()
    {
        using var c = Conn();
        Writer(c, T0, 100, 100, owner: 1);
        Sample(c, T0 + Ms, 100, owner: 2);                                       // other owner: its own first row
        Writer(c, T0, 40, 40, item: 28, container: (int)Container.Currency);     // TomestonePoetics
        var dup = Sample(c, T0 + 15 * Ms, 40, item: 28, container: (int)Container.Currency);

        Assert.Equal(new[] { dup }, Find(c));
    }

    [Fact]
    public void DeletingTheFoundRows_LeavesOneRowPerChange()
    {
        using var c = Conn();
        long ts = T0;
        long qty = 0;
        for (var i = 0; i < 50; i++)
        {
            qty += 10;
            ts += 60_000 * Ms;
            if (i % 2 == 0)
            {
                Writer(c, ts, qty, 10);
                Sample(c, ts + 15 * Ms, qty);
            }
            else
            {
                Sample(c, ts, qty);
                Writer(c, ts + 700 * Ms, qty, 10);
            }
        }

        var ids = Find(c);
        using (var tx = c.BeginTransaction())
        {
            Assert.Equal(ids.Count, DataRepairs.DeleteHistoryRows(c, tx, ids));
            tx.Commit();
        }

        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COUNT(DISTINCT quantity), SUM(change_amount = 0) FROM resource_history";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal(50, r.GetInt64(0));
        Assert.Equal(50, r.GetInt64(1));
        Assert.Equal(0, r.GetInt64(2));
        Assert.Empty(Find(c));
    }
}
