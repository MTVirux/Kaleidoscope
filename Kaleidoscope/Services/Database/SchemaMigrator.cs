using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Kaleidoscope.Services.Database;

/// <summary>One schema upgrade step. <see cref="Apply"/> runs inside the step's transaction and may return a summary to log.</summary>
public sealed record SchemaMigration(int Version, string Description, Func<SqliteConnection, SqliteTransaction, string?> Apply);

/// <summary>A schema upgrade step failed. Its transaction was rolled back; the database is still at the previous version.</summary>
public sealed class SchemaMigrationException : Exception
{
    public SchemaMigrationException(int fromVersion, SchemaMigration migration, Exception inner)
        : base($"Database upgrade to version {migration.Version} ({migration.Description}) failed and was rolled back; "
             + $"the database is unchanged at version {fromVersion}. {inner.Message}", inner)
    {
        FromVersion = fromVersion;
        Version = migration.Version;
    }

    public int FromVersion { get; }
    public int Version { get; }
}

/// <summary>
/// Runs schema upgrades. Each step and its version bump commit together in one transaction, so a failure rolls the
/// step back completely and leaves the recorded version pointing at the last step that did complete; the next start
/// retries from there. Kept free of Dalamud so the test project can run the real chain against old databases.
/// </summary>
public static class SchemaMigrator
{
    /// <summary>Current schema version. Add a step to <see cref="Migrations"/> and bump this together.</summary>
    public const int CurrentVersion = 9;

    /// <summary>
    /// The upgrade chain. 1=base, 2=last_sale, 3=value_items, 4=display_name, 5=color, 6=unified_resources,
    /// 7=drop_legacy_tables, 8=storage_optimization, 9=drop_cosmopouch.
    /// </summary>
    public static IReadOnlyList<SchemaMigration> Migrations { get; } = new SchemaMigration[]
    {
        new(2, "add last sale prices", (c, tx) =>
        {
            AddColumnIfMissing(c, tx, "item_prices", "last_sale_nq", "last_sale_nq INTEGER NOT NULL DEFAULT 0");
            AddColumnIfMissing(c, tx, "item_prices", "last_sale_hq", "last_sale_hq INTEGER NOT NULL DEFAULT 0");
            return null;
        }),
        // v3 created inventory_value_items, which v8 drops again: nothing to do for anyone upgrading now.
        new(3, "inventory value items (superseded)", (_, _) => null),
        new(4, "add character display names", (c, tx) =>
        {
            AddColumnIfMissing(c, tx, "character_names", "display_name", "display_name TEXT");
            return null;
        }),
        new(5, "add character colors", (c, tx) =>
        {
            AddColumnIfMissing(c, tx, "character_names", "time_series_color", "time_series_color INTEGER");
            return null;
        }),
        new(6, "copy inventories and history into resources", MigrateUnifiedResources),
        new(7, "drop legacy inventory and series tables", (c, tx) =>
        {
            // Dependent tables before parents. No VACUUM: it cannot run inside the step's transaction, and the
            // startup storage maintenance that follows reclaims the space once the free list is large.
            Exec(c, tx, "DROP TABLE IF EXISTS inventory_items; DROP TABLE IF EXISTS inventory_cache; " +
                        "DROP TABLE IF EXISTS points; DROP TABLE IF EXISTS series;");
            return "dropped inventory_cache, inventory_items, series and points";
        }),
        new(8, "storage optimization", MigrateStorageOptimization),
        new(9, "drop cosmopouch rows", (c, tx) =>
        {
            var items = Exec(c, tx, "DELETE FROM resources WHERE container IN (5000, 5001)");
            var history = Exec(c, tx, "DELETE FROM resource_history WHERE container IN (5000, 5001)");
            return $"removed {items} cosmopouch item row(s) and {history} history row(s)";
        }),
    };

    /// <summary>The recorded schema version, or 0 for a database that never recorded one.</summary>
    public static int ReadVersion(SqliteConnection conn)
    {
        if (!TableExists(conn, null, "schema_version"))
            return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(version) FROM schema_version";
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    /// <summary>Steps that would run on a database at <paramref name="version"/>.</summary>
    public static List<SchemaMigration> Pending(int version, IReadOnlyList<SchemaMigration>? migrations = null)
        => (migrations ?? Migrations).Where(m => m.Version > version).OrderBy(m => m.Version).ToList();

    /// <summary>
    /// True when the database holds data worth backing up before an upgrade: anything beyond empty tables that
    /// the base schema has just created. A brand-new file runs its upgrades without a backup.
    /// </summary>
    public static bool HasUserData(SqliteConnection conn)
    {
        var tables = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }

        foreach (var table in tables)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM \"{table.Replace("\"", "\"\"")}\")";
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Runs every pending step in order, each in its own transaction with its version bump. Throws
    /// <see cref="SchemaMigrationException"/> on the first failure, after rolling that step back; steps before it
    /// stay committed. Calls <paramref name="onApplied"/> after each committed step.
    /// </summary>
    public static int Run(SqliteConnection conn, IReadOnlyList<SchemaMigration>? migrations = null,
                          Action<SchemaMigration, string?>? onApplied = null)
    {
        Exec(conn, null, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");

        var version = ReadVersion(conn);
        var applied = 0;
        foreach (var step in Pending(version, migrations))
        {
            string? summary;
            using (var tx = conn.BeginTransaction())
            {
                try
                {
                    summary = step.Apply(conn, tx);
                    Exec(conn, tx, "DELETE FROM schema_version");
                    Exec(conn, tx, $"INSERT INTO schema_version (version) VALUES ({step.Version})");
                    tx.Commit();
                }
                catch (Exception ex)
                {
                    try { tx.Rollback(); }
                    catch { /* SQLite already rolled back (e.g. after SQLITE_FULL); nothing left to undo */ }
                    throw new SchemaMigrationException(version, step, ex);
                }
            }

            version = step.Version;
            applied++;
            onApplied?.Invoke(step, summary);
        }
        return applied;
    }

    private static string MigrateUnifiedResources(SqliteConnection c, SqliteTransaction tx)
    {
        // The resources tables are created by the base schema before upgrades run.
        var parts = new List<string>();
        if (TableExists(c, tx, "inventory_items") && TableExists(c, tx, "inventory_cache"))
            parts.Add($"{Exec(c, tx, MigrationSql.BackfillResourcesFromInventoryItemsSql)} inventory row(s)");
        if (TableExists(c, tx, "inventory_cache"))
            parts.Add($"{Exec(c, tx, MigrationSql.BackfillGilRowsSql)} gil row(s)");
        if (TableExists(c, tx, "series") && TableExists(c, tx, "points"))
        {
            var (written, skipped) = MigrationSql.BackfillResourceHistoryFromSeries(c, tx);
            parts.Add($"{written} history row(s), {skipped} unrecognized series skipped");
        }
        return parts.Count == 0 ? "no legacy tables to copy" : "copied " + string.Join(", ", parts);
    }

    private static string MigrateStorageOptimization(SqliteConnection c, SqliteTransaction tx)
    {
        // Dead or retired tables (price_history was never written; inventory_value_items is no longer kept; the rest
        // are v7 leftovers an older base schema recreated), and the sale indexes replaced by the ring index.
        Exec(c, tx, @"
DROP TABLE IF EXISTS price_history;
DROP TABLE IF EXISTS inventory_value_items;
DROP TABLE IF EXISTS inventory_items;
DROP TABLE IF EXISTS inventory_cache;
DROP TABLE IF EXISTS points;
DROP TABLE IF EXISTS series;
DROP INDEX IF EXISTS idx_sale_records_item;
DROP INDEX IF EXISTS idx_sale_records_item_world;
DROP INDEX IF EXISTS idx_sale_records_world;
DROP INDEX IF EXISTS idx_sale_records_timestamp;
CREATE INDEX IF NOT EXISTS idx_sale_records_ring ON sale_records(item_id, world_id, is_hq, timestamp DESC);");

        using var trim = c.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = StorageSql.TrimSaleRingAllSql;
        trim.Parameters.AddWithValue("$keep", StorageSql.SaleRingKeep);
        var trimmed = trim.ExecuteNonQuery();
        return $"trimmed {trimmed} sale record(s) to the newest {StorageSql.SaleRingKeep} per item";
    }

    private static void AddColumnIfMissing(SqliteConnection c, SqliteTransaction tx, string table, string column, string columnDdl)
    {
        using (var check = c.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = $col";
            check.Parameters.AddWithValue("$col", column);
            if (check.ExecuteScalar() != null)
                return;
        }
        Exec(c, tx, $"ALTER TABLE {table} ADD COLUMN {columnDdl}");
    }

    private static bool TableExists(SqliteConnection c, SqliteTransaction? tx, string name)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() != null;
    }

    private static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }
}
