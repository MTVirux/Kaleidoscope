using Microsoft.Data.Sqlite;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Tests.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Schema upgrades: every step commits with its version bump, a failing step is rolled back completely and stops
/// the chain, and the next run resumes from the last committed step.
/// </summary>
public sealed class SchemaMigratorTests
{
    /// <summary>
    /// An unversioned database from before v2: the legacy inventory and series tables with data, item_prices and
    /// character_names without their later columns, and the tables the base schema creates before upgrades run.
    /// </summary>
    private static SqliteConnection LegacyDb(bool withSaleRecords = true)
    {
        var conn = MigrationTests.NewLegacyDb();
        Exec(conn, @"
CREATE TABLE resource_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INTEGER NOT NULL, owner_kind INTEGER NOT NULL,
    container INTEGER NOT NULL, item_id INTEGER NOT NULL, timestamp INTEGER NOT NULL, quantity INTEGER NOT NULL,
    change_amount INTEGER NOT NULL, source_kind INTEGER NOT NULL DEFAULT 0, source_detail TEXT);
CREATE TABLE item_prices (
    id INTEGER PRIMARY KEY AUTOINCREMENT, item_id INTEGER NOT NULL, world_id INTEGER NOT NULL,
    min_price_nq INTEGER NOT NULL DEFAULT 0, last_updated INTEGER NOT NULL, UNIQUE (item_id, world_id));
CREATE TABLE character_names (character_id INTEGER PRIMARY KEY, name TEXT);
CREATE TABLE price_history (id INTEGER PRIMARY KEY, item_id INTEGER);
INSERT INTO price_history VALUES (1, 5057);
INSERT INTO item_prices (item_id, world_id, min_price_nq, last_updated) VALUES (5057, 33, 120, 1);
INSERT INTO character_names VALUES (1001, 'A Character');
INSERT INTO inventory_cache (id, character_id, source_type, retainer_id, gil, updated_at) VALUES (1, 1001, 0, 0, 5000, 100);
INSERT INTO inventory_items (cache_id, item_id, quantity, is_hq, slot, container_type) VALUES (1, 5057, 12, 1, 3, 0);
INSERT INTO inventory_items (cache_id, item_id, quantity, slot, container_type) VALUES (1, 9999, 1, 0, 5000);
INSERT INTO series (variable, character_id) VALUES ('Item_5057', 1001);
INSERT INTO points (series_id, timestamp, value) VALUES (1, 638000000000000000, 10), (1, 638000010000000000, 12);");
        if (withSaleRecords)
        {
            Exec(conn, @"
CREATE TABLE sale_records (
    id INTEGER PRIMARY KEY AUTOINCREMENT, item_id INTEGER NOT NULL, world_id INTEGER NOT NULL,
    price_per_unit INTEGER NOT NULL, quantity INTEGER NOT NULL DEFAULT 1, is_hq INTEGER NOT NULL DEFAULT 0,
    total INTEGER NOT NULL, timestamp INTEGER NOT NULL, buyer_name TEXT);
CREATE INDEX idx_sale_records_item ON sale_records(item_id);");
            for (var i = 0; i < StorageSql.SaleRingKeep + 20; i++)
                Exec(conn, $"INSERT INTO sale_records (item_id, world_id, price_per_unit, total, timestamp) VALUES (5057, 33, 100, 100, {i})");
        }
        return conn;
    }

    private static int Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static bool TableExists(SqliteConnection conn, string name)
        => Scalar(conn, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{name}'") == 1;

    private static bool ColumnExists(SqliteConnection conn, string table, string column)
        => Scalar(conn, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'") == 1;

    [Fact]
    public void Chain_IsContiguousAndEndsAtTheCurrentVersion()
    {
        var versions = SchemaMigrator.Migrations.Select(m => m.Version).ToList();
        Assert.Equal(Enumerable.Range(2, SchemaMigrator.CurrentVersion - 1), versions);
    }

    [Fact]
    public void LegacyDatabase_UpgradesAllTheWay_KeepingItsData()
    {
        using var conn = LegacyDb();
        var committed = new List<int>();

        var applied = SchemaMigrator.Run(conn, onApplied: (step, _) => committed.Add(step.Version));

        Assert.Equal(SchemaMigrator.CurrentVersion - 1, applied);
        Assert.Equal(Enumerable.Range(2, SchemaMigrator.CurrentVersion - 1), committed);
        Assert.Equal(SchemaMigrator.CurrentVersion, SchemaMigrator.ReadVersion(conn));
        Assert.Equal(1, Scalar(conn, "SELECT COUNT(*) FROM schema_version"));

        Assert.True(ColumnExists(conn, "item_prices", "last_sale_nq"));
        Assert.True(ColumnExists(conn, "item_prices", "last_sale_hq"));
        Assert.True(ColumnExists(conn, "character_names", "display_name"));
        Assert.True(ColumnExists(conn, "character_names", "time_series_color"));
        Assert.Equal(120, Scalar(conn, "SELECT min_price_nq FROM item_prices WHERE item_id = 5057"));
        Assert.Equal(1, Scalar(conn, "SELECT COUNT(*) FROM character_names"));

        // v6 copied the inventory, gil and history before v7 dropped the legacy tables; v9 removed the cosmopouch row.
        Assert.Equal(12, Scalar(conn, "SELECT quantity FROM resources WHERE item_id = 5057"));
        Assert.Equal(1, Scalar(conn, "SELECT flags FROM resources WHERE item_id = 5057"));
        Assert.Equal(5000, Scalar(conn, "SELECT quantity FROM resources WHERE item_id = 1000001"));
        Assert.Equal(0, Scalar(conn, "SELECT COUNT(*) FROM resources WHERE container IN (5000, 5001)"));
        Assert.Equal(2, Scalar(conn, "SELECT COUNT(*) FROM resource_history"));
        foreach (var dropped in new[] { "inventory_items", "inventory_cache", "series", "points", "price_history" })
            Assert.False(TableExists(conn, dropped), dropped);

        Assert.Equal(StorageSql.SaleRingKeep, Scalar(conn, "SELECT COUNT(*) FROM sale_records"));
        Assert.Equal(0, Scalar(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'idx_sale_records_item'"));
        Assert.Equal(1, Scalar(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'idx_sale_records_ring'"));
    }

    [Fact]
    public void UpToDateDatabase_RunsNothing()
    {
        using var conn = LegacyDb();
        SchemaMigrator.Run(conn);
        Assert.Equal(0, SchemaMigrator.Run(conn));
        Assert.Empty(SchemaMigrator.Pending(SchemaMigrator.ReadVersion(conn)));
    }

    [Fact]
    public void FailingStep_IsRolledBack_AndStopsTheChain()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER); INSERT INTO t VALUES (1, 10)");
        var ranAfterFailure = false;
        var steps = new SchemaMigration[]
        {
            new(2, "first", (c, tx) => { Run(c, tx, "UPDATE t SET v = 20"); return null; }),
            new(3, "breaks halfway", (c, tx) =>
            {
                Run(c, tx, "ALTER TABLE t ADD COLUMN extra INTEGER");
                Run(c, tx, "DELETE FROM t");
                Run(c, tx, "INSERT INTO missing_table VALUES (1)");
                return null;
            }),
            new(4, "never reached", (_, _) => { ranAfterFailure = true; return null; }),
        };

        var ex = Assert.Throws<SchemaMigrationException>(() => SchemaMigrator.Run(conn, steps));

        Assert.Equal(3, ex.Version);
        Assert.Equal(2, ex.FromVersion);
        Assert.False(ranAfterFailure);
        Assert.Equal(2, SchemaMigrator.ReadVersion(conn));
        Assert.Equal(20, Scalar(conn, "SELECT v FROM t WHERE id = 1"));   // step 2 committed, step 3's delete undone
        Assert.False(ColumnExists(conn, "t", "extra"));                      // and its schema change too
    }

    [Fact]
    public void RealChain_StopsAtTheFailingStep_AndResumesOnTheNextRun()
    {
        // Without sale_records, v8's index and trim fail: v8 must roll back entirely, keeping price_history.
        using var conn = LegacyDb(withSaleRecords: false);

        var ex = Assert.Throws<SchemaMigrationException>(() => SchemaMigrator.Run(conn));

        Assert.Equal(8, ex.Version);
        Assert.Equal(7, SchemaMigrator.ReadVersion(conn));
        Assert.True(TableExists(conn, "price_history"));
        Assert.False(TableExists(conn, "inventory_items"));                 // v7 had committed
        Assert.Equal(1, Scalar(conn, "SELECT COUNT(*) FROM resources WHERE container = 5000"));   // v9 never ran

        Exec(conn, "CREATE TABLE sale_records (id INTEGER PRIMARY KEY, item_id INTEGER, world_id INTEGER, is_hq INTEGER, timestamp INTEGER)");
        Assert.Equal(2, SchemaMigrator.Run(conn));
        Assert.Equal(SchemaMigrator.CurrentVersion, SchemaMigrator.ReadVersion(conn));
        Assert.False(TableExists(conn, "price_history"));
        Assert.Equal(0, Scalar(conn, "SELECT COUNT(*) FROM resources WHERE container = 5000"));
    }

    [Fact]
    public void HasUserData_IsFalseOnlyForEmptyTables()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, ResourceDbWriterTests.SchemaSql);
        Assert.False(SchemaMigrator.HasUserData(conn));

        Exec(conn, "INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp, quantity, change_amount) VALUES (1, 0, 0, 5057, 1, 1, 1)");
        Assert.True(SchemaMigrator.HasUserData(conn));
    }

    [Fact]
    public void FileDatabase_FailedStep_LeavesTheFileAtThePreviousVersion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kaleido-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "db.sqlite");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                Exec(conn, "PRAGMA journal_mode = WAL; CREATE TABLE t (v INTEGER); INSERT INTO t VALUES (1)");
                var steps = new SchemaMigration[]
                {
                    new(2, "ok", (c, tx) => { Run(c, tx, "INSERT INTO t VALUES (2)"); return null; }),
                    new(3, "fails", (c, tx) => { Run(c, tx, "INSERT INTO t VALUES (3)"); throw new InvalidOperationException("boom"); }),
                };
                Assert.Throws<SchemaMigrationException>(() => SchemaMigrator.Run(conn, steps));
            }

            using var reopened = new SqliteConnection($"Data Source={path};Pooling=False");
            reopened.Open();
            Assert.Equal(2, SchemaMigrator.ReadVersion(reopened));
            Assert.Equal(3, Scalar(reopened, "SELECT SUM(v) FROM t"));       // rows 1 and 2, not 3
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp dir */ }
        }
    }

    private static void Run(SqliteConnection c, SqliteTransaction tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
